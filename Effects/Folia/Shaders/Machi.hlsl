// Perspective atmosphere, steam, lens and weather in the Machi post passes.
struct SteamEmitter {
    float4 PositionHeight;
    float4 Profile; // base radius, tip radius, extinction per metre, weather response
    float4 Flow; // horizontal drift, turbulence, sunlight visibility
    float4 LightPosition, LightRadiance;
};
struct BoardFace {
    float4 Plane, U, V;
};
cbuffer MachiPost : register(b1) {
    row_major float4x4 Camera, RayBasis;
    float4 HorizonMist, Weather;
    float4 Scene; // Vertical view tangent, weather time, lightning, HDR neon coverage enabled.
    float3 SkyTop;
    float FocusDistance;
    float4 Precipitation, RoofY, Roofs[4], Glints[3], Drips[192];
    float2 DepthUvOffset;
    float ChromaticAberrationEnabled, DepthOfFieldEnabled;
    SteamEmitter Steam[2];
    float3 SteamAmbient;
    float ShipSpeed;
    float4 SteamSunDirection, SteamSunRadiance;
    row_major float4x4 HullToWorld;
    float4 SteamMoonDirection, SteamMoonRadiance; // W: fog amount, sky reconstructed with scene.
    float4 BoardLighting; // white radiance, diffuse limit, face count, tidegate
    BoardFace BoardFaces[3];
    float4 GlintColors[3];
};
float SampleDeviceDepth(float2 uv) {
    return BackgroundHistoryTexture.SampleLevel(LinearClamp,uv+DepthUvOffset,0).x;
}
float ViewDistance(float depth) {
    // Perspective device Z is -projection.M33 + projection.M43 / view distance.
    return RayBasis[1].w / (depth + RayBasis[0].w);
}
float3 CameraRay(float2 uv) {
    float2 ndc=uv*float2(2,-2)+float2(-1,1);
    return mul(float3(ndc,1),(float3x3)RayBasis);
}
float SurfaceDepth(float2 position) {
    uint width,height;
    BackgroundHistoryTexture.GetDimensions(width,height);
    uint2 size=uint2(width,height);
    int2 texel=int2(floor((position/Screen.xy+DepthUvOffset)*size));
    return BackgroundHistoryTexture.Load(int3(clamp(texel,0,int2(size)-1),0)).x;
}
// Integrate a quadratic density profile through the illuminated section of
// each rain volume. Clip the interval at the surface along this camera ray.
float3 LampScatter(float3 eye, float3 direction, float distance, bool cruise) {
    float3 scatter=0;
    [unroll] for (int i=0;i<3;i++) {
        float3 center=Glints[i].xyz;
        if (cruise) center=mul(float4(center,1),HullToWorld).xyz;
        float3 delta=center-eye;
        float radius=Glints[i].w;
        float along=dot(delta,direction);
        float3 side=delta-along*direction;
        float halfChord2=radius*radius-dot(side,side);
        if (halfChord2<=0) continue;
        float halfChord=sqrt(halfChord2);
        float a=clamp(-along,-halfChord,halfChord);
        float b=clamp(distance-along,-halfChord,halfChord);
        float integral=(b-a)*(halfChord2-(a*a+a*b+b*b)/3);
        scatter+=GlintColors[i].rgb*integral/max(.001,radius*radius);
    }
    return scatter;
}
// Color has already been reconstructed, but depth is still at trace resolution.
// Reserve a one-texel margin around in-focus silhouettes before the lens gather.
bool TidegateInFocus(float2 uv) {
    float2 p=uv+DepthUvOffset;
    float4 a=BackgroundHistoryTexture.GatherRed(LinearClamp,p,int2(-1,-1));
    float4 b=BackgroundHistoryTexture.GatherRed(LinearClamp,p,int2(1,-1));
    float4 c=BackgroundHistoryTexture.GatherRed(LinearClamp,p,int2(-1,1));
    float4 d=BackgroundHistoryTexture.GatherRed(LinearClamp,p,int2(1,1));
    float4 nearest=min(min(a,b),min(c,d));
    float depth=min(min(nearest.x,nearest.y),min(nearest.z,nearest.w));
    return abs(ViewDistance(depth)-FocusDistance)<3.4;
}

// Table 2 binds the current trace's quarter-size FogLight at t2.
float3 FogScatter(float2 uv,float distance) {
    uint w,h;
    BackgroundHistoryTexture.GetDimensions(w,h);
    // IntegrateFog has its own unjittered grid. Only the surface guide
    // sampled by AtmospherePS follows the reconstruction input offset.
    float2 cellPos=(uv*float2(w,h)-2.5)*.25;
    int2 base=(int2)floor(cellPos+.5);
    float2 f=cellPos-base;
    // Equal total weight for the two interleaved quadrature phases on
    // continuous surfaces, including directly over a cell center.
    float2 weights[3]={.25-.5*f,float2(.5,.5),.25+.5*f};
    // Reconstructed edges can alternate between two input depths while
    // the fog grid stays fixed. Soften the depth gate at those resolutions.
    float tolerance=SteamMoonRadiance.w>.5 ? .18 : .045;
    float4 sum=0;
    [unroll] for (int i=0;i<9;i++) {
        int2 delta=int2(i%3,i/3);
        int2 index=clamp(base+delta-1,0,(int2(w,h)-1)/4);
        float4 tap=NoiseTexture.Load(int3(index,0));
        // A filtered Z at a silhouette can fall between all nine depths.
        // Use a bounded relative error so the normalized filter still has
        // support there. A longer ray only contributes its shared segment.
        float separation=(tap.a-distance)/max(.35,tolerance*max(tap.a,distance));
        float weight=weights[delta.x].x*weights[delta.y].y/(1+separation*separation);
        float overlap=saturate(distance/max(.001,tap.a));
        sum+=weight*float4(tap.rgb*overlap,1);
    }
    return sum.rgb/sum.a;
}

float4 AtmospherePS(float4 pos:SV_Position,float2 uv:TEXCOORD0):SV_Target {
    float sampledDepth=SampleDeviceDepth(uv);
    float depth=sampledDepth;
    bool reconstructed=SteamMoonRadiance.w>.5;
    bool isCruise=SteamSunRadiance.w>.5;
    float skyCoverage=0;
    [branch] if (reconstructed && (isCruise || Scene.z>0) && depth<1) {
        // Interpolating device Z with infinity creates a fictitious distant
        // surface that erases thin wires. Fade only the foreground extinction.
        float2 p=uv+DepthUvOffset;
        float4 z=BackgroundHistoryTexture.GatherRed(LinearClamp,p);
        if (max(max(z.x,z.y),max(z.z,z.w))>=1) {
            uint w,h;
            BackgroundHistoryTexture.GetDimensions(w,h);
            float2 f=frac(p*float2(w,h)-.5);
            // Gather returns lower left, lower right, upper right, upper left.
            float4 weights=float4(1-f.x,f.x,f.x,1-f.x)*float4(f.y,f.y,1-f.y,1-f.y);
            float4 surface=weights*(1-step(1,z));
            float coverage=dot(surface,1);
            skyCoverage=saturate(1-coverage);
            if (coverage>1e-5) depth=dot(z,surface)/coverage;
        }
    }
    float3 eye=RayBasis[3].xyz, ray=CameraRay(uv);
    float rayLength=length(ray);
    float3 direction=ray/rayLength;
    float distance=ViewDistance(depth);
    float reach=distance*rayLength;
    float rain=Weather.x, snow=Weather.y;
    float fog=SteamMoonDirection.w;
    float daylight=Weather.w;
    float3 horizon=HorizonMist.rgb;
    float3 mist=MachiMist(horizon,daylight,fog,isCruise);
    float scatter=(.009*rain+.005*snow)*(1-.90*daylight);
    float3 lampLight=0;
    [branch] if (scatter>0) lampLight=scatter*LampScatter(eye,direction,reach,isCruise);
    [branch] if (fog>0) lampLight+=FogScatter(uv,ViewDistance(sampledDepth));
    bool sky=depth>=1;
    if (isCruise) {
        float margin=OceanHorizonMargin(eye,direction);
        float width=max(1e-6,fwidth(margin));
        sky=sky && (margin<=-.5*width || eye.y<=0);
        // Only the proxy depth needs an analytic distance. Reprojecting every
        // low point onto sea level puts moving fog seams on the hull and wake.
        float proxy=smoothstep(.955,.994,distance/ViewDistance(1));
        float oceanDistance;
        if (proxy>0 && IntersectDistantOcean(eye,direction,oceanDistance))
            reach=lerp(reach,oceanDistance,proxy);
    }
    [branch] if (sky) {
        [branch] if (reconstructed)
            return float4(BackdropTexture.SampleLevel(LinearClamp,uv,0).rgb+lampLight,1);
        float3 skyColor=SkyAtmosphere(eye,direction,horizon,SkyTop,
            SteamSunDirection.xyz,SteamSunRadiance.rgb,SteamMoonDirection.xyz,SteamMoonRadiance.rgb,
            float4(rain,snow,fog,daylight),Scene.y,Scene.z,Scene.x/Screen.y,isCruise);
        return float4(skyColor+lampLight,1);
    }

    float3 background=BackdropTexture.SampleLevel(LinearClamp,uv,0).rgb;
    // Temporal city inputs already contain atmospheric perspective. Only
    // deferred lighting masks still need the local transmission in post.
    bool prepared=reconstructed && !isCruise;
    float2 lighting=0;
    [branch] if (Scene.w>.5 || NativeLyric.y>0)
        lighting=PreviousStageTexture.SampleLevel(LinearClamp,uv+DepthUvOffset,0).xy;
    float transmittance=1;
    [branch] if (!prepared || any(lighting>0)) {
        float3 end=eye+direction*reach;
        float h0=max(0,eye.y-(isCruise?OceanCurvedHeight(eye.xz):Precipitation.x));
        float h1=max(0,end.y-(isCruise?OceanCurvedHeight(end.xz):Precipitation.x));
        float2 drift=(float2(isCruise?ShipSpeed:0,0)-1.8*Precipitation.yz)*Scene.y;
        transmittance=MachiTransmission(eye,direction,reach,FocusDistance,isCruise,
            h0,h1,drift,float4(rain,snow,fog,daylight));
    }
    // Keep the clear marine boundary layer's horizon colour; the tracer
    // already applies its long-distance extinction beyond the detailed mesh.
    float3 air=isCruise ? lerp(horizon,mist,fog) : mist;
    if (isCruise && depth>=1) transmittance*=1-fog;
    transmittance=lerp(transmittance,1,skyCoverage);
    float3 rgb=(prepared ? background : lerp(air,background,transmittance))+lampLight;
    rgb*=1+.18*Scene.z*(1-skyCoverage);
    float layerAlpha=1;
    [branch] if (Scene.w>.5 || NativeLyric.y>0) {
        // Steam blends both values towards one. Below one is fixture peak coverage.
        // Above one carries the fog transmittance for the board's deferred light.
        if (lighting.x>0)
            layerAlpha-=lighting.x*smoothstep(.15,.70,transmittance);
        else if (NativeLyric.y>0 && lighting.y>0)
            layerAlpha+=transmittance*(1+.18*Scene.z);
    }
    // Native traces include the text in depth. With SR the strip draw
    // supplies coverage directly, free of the jittered depth silhouette.
    [branch] if (BoardLighting.w>0 && !reconstructed && DepthOfFieldEnabled>.5 && layerAlpha==1)
        layerAlpha+=TidegateInFocus(uv) ? 1 : 0;
    return float4(rgb,layerAlpha);
}
// Word sweeps, scale and bounce change inside the atlas, independently
// of the strip's rigid motion. Reprojecting the whole strip through SR
// leaves the previous strokes behind. Rasterize the same curved surfaces
// at output resolution before steam, bloom and the lens. Secondary rays
// still see the animated ink in the acceleration structure.
struct TidegateVertex {
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};
TidegateVertex TidegateLyricsVS(uint vertex:SV_VertexID, uint band:SV_InstanceID) {
    // Match lyrics() in Build/FoliaMachi/cyberpunk.py, including the
    // half-texel inset and the diagonal across each of the 32 quads.
    uint corner=vertex%6;
    float u=(vertex/6+(corner==2 || corner>=4 ? 1 : 0))/32.0;
    float v=corner==1 || corner==2 || corner==4 ? 1 : 0;
    float q=2*u-1;
    float3 p=band==0 ? float3(4.2*q,2.42+(.5-v)*1.85,0)
                     : float3(3.7*q,1.155+(.5-v)*.5,.12);
    p.z-=.32*q*q;
    p+=BoardFaces[0].Plane.xyz;
    TidegateVertex o;
    o.position=mul(float4(p,1),Camera);
    o.uv=float2(.5+1023*u,band==0 ? .5+319*v : 320.5+79*v)/float2(1024,560);
    return o;
}
float4 TidegateLyricsPS(TidegateVertex input):SV_Target {
    float2 uv=input.position.xy/Screen.xy;
    float2 dx=.25*ddx(input.uv), dy=.25*ddy(input.uv);
    float4 ink=.25*(ModeAtlasTexture.SampleLevel(LinearClamp,input.uv-dx-dy,0)
                   +ModeAtlasTexture.SampleLevel(LinearClamp,input.uv+dx-dy,0)
                   +ModeAtlasTexture.SampleLevel(LinearClamp,input.uv-dx+dy,0)
                   +ModeAtlasTexture.SampleLevel(LinearClamp,input.uv+dx+dy,0));
    clip(ink.a-.001);
    clip(SampleDeviceDepth(uv)-input.position.z);
    float3 ray=CameraRay(uv), eye=RayBasis[3].xyz;
    float distance=ViewDistance(input.position.z);
    float3 direction=normalize(ray);
    float reach=distance*length(ray);
    float fog=SteamMoonDirection.w;
    float transmittance=MachiTransmission(eye,direction,reach,FocusDistance,false,
        max(0,eye.y-Precipitation.x),max(0,eye.y+ray.y*distance-Precipitation.x),
        -1.8*Precipitation.yz*Scene.y,float4(Weather.xy,fog,Weather.w));
    float3 air=MachiMist(HorizonMist.rgb,Weather.w,fog,false)*(1-transmittance);
    if (fog>0) air+=FogScatter(uv,distance);
    float scatter=(.009*Weather.x+.005*Weather.y)*(1-.90*Weather.w);
    if (scatter>0) air+=scatter*LampScatter(eye,direction,reach,false);
    // MachiPanelPS has already multiplied the ink by glyph coverage.
    float daylight=1-smoothstep(.55,1.45,BoardFaces[0].Plane.w);
    float gain=input.uv.y<320.0/560 ? lerp(1.55,2.05,daylight) : 1.15;
    float3 rgb=ink.rgb*(gain*transmittance)+air*ink.a;
    return float4(rgb*(1+.18*Scene.z),ink.a);
}

// A reconstructed pixel can straddle both a wire and the sky. Only
// defocus it when the entire depth footprint lies on one side of focus.
// Gather in device Z, which increases monotonically with view distance.
float2 BlurRadii(float2 uv, float2 aperture) {
    float4 z=BackgroundHistoryTexture.GatherRed(LinearClamp,uv+DepthUvOffset);
    float nearest=min(min(z.x,z.y),min(z.z,z.w));
    float farthest=max(max(z.x,z.y),max(z.z,z.w));
    float2 bounds=float2(nearest,farthest);
    if (SteamSunRadiance.w>.5) {
        // On the wide ocean set, scale defocus by the inverse distance
        // difference so changing the camera orbit keeps the hull resolved.
        float2 relative=1-FocusDistance*((bounds+RayBasis[0].w)/RayBasis[1].w);
        return aperture*smoothstep(.35,.95,relative*float2(1,-1));
    }
    float2 distance=RayBasis[1].w/(bounds+RayBasis[0].w);
    float2 offset=(distance-FocusDistance)*float2(1,-1);
    // Keep the resting lyric plane sharp. Let the near field roll off
    // more slowly to retain detail across the street and shop entrances.
    return aperture*smoothstep(3.4,float2(12.5,16),offset);
}
float3 BoardRadiance(float2 uv) {
    float diffuser=PreviousStageTexture.SampleLevel(LinearClamp,uv+DepthUvOffset,0).y;
    if (diffuser<=0) return 0;
    float3 eye=RayBasis[3].xyz;
    float3 ray=CameraRay(uv);
    float sceneDistance=ViewDistance(SampleDeviceDepth(uv));
    float tolerance=max(.035,.004*sceneDistance);
    float4 ink=0;
    [loop] for (uint i=0;i<(uint)BoardLighting.z;i++) {
        BoardFace face=BoardFaces[i];
        float denominator=dot(ray,face.Plane.xyz);
        if (denominator>=-1e-5) continue;
        float distance=-dot(float4(eye,1),face.Plane)/denominator;
        // Use trace depth to reject an occluding object and the exact face UV to keep
        // thin strokes and their counters independent of the reconstruction scale.
        if (distance<=0 || abs(sceneDistance-distance)>tolerance) continue;
        float4 worldPosition=float4(eye+ray*distance,1);
        float2 boardUV=float2(dot(worldPosition,face.U),dot(worldPosition,face.V));
        if (any(boardUV<0) || boardUV.x>1 || boardUV.y>320.0/560) continue;
        ink=ModeAtlasTexture.SampleLevel(LinearClamp,boardUV,0);
        break;
    }
    float3 lit=ink.rgb*BoardLighting.x;
    float high=max(lit.r,max(lit.g,lit.b));
    float fraction=1-min(1,BoardLighting.y/max(high,1e-6));
    return lit*(fraction*diffuser*smoothstep(.16,.80,ink.a));
}
float4 LensPS(float4 pos:SV_Position,float2 uv:TEXCOORD0):SV_Target {
    float2 centered=uv-.5;
    float4 atmosphere=LayerTexture.SampleLevel(LinearClamp,uv,0);
    float3 color=atmosphere.rgb;
    float neonPeak=saturate(1-atmosphere.a);
    bool tidegate=BoardLighting.w>0;
    float boardVisibility=tidegate ? 0 : max(0,atmosphere.a-1);
    [branch] if (ChromaticAberrationEnabled>.5) {
        float2 shift=centered*dot(centered,centered)*.003;
        color.r=LayerTexture.SampleLevel(LinearClamp,uv+shift,0).r;
        color.b=LayerTexture.SampleLevel(LinearClamp,uv-shift,0).b;
    }
    [branch] if (DepthOfFieldEnabled>.5) {
        // Far and near circle-of-confusion limits as fractions of image height.
        float2 aperture=SteamSunRadiance.w>.5 ? float2(.00135,.00160)
            : tidegate ? float2(.00072,.00090) : float2(.00245,.00165);
        aperture*=Screen.y;
        float radius=max(aperture.x,aperture.y);
        float2 mid=BlurRadii(uv,aperture);
        if (tidegate && atmosphere.a>1) mid=0;
        float coreFocus=1-.65*saturate(max(mid.x,mid.y));
        neonPeak*=coreFocus;
        boardVisibility*=coreFocus;
        float2 dir=float2(1,0);
        // The center anchors a barely defocused edge. Opposite taps enter the aperture
        // together so changing focus cannot translate a straight pole sideways.
        float4 nearSum=0,farSum=float4(color,1);
        const int pairs=6;
        [unroll] for(int i=0;i<pairs;i++) {
            float ring=(i+.5)/pairs;
            float r=ring*radius;
            float area=2*ring;
            float2 delta=dir*r/Screen.xy;
            dir=float2(-.73736888*dir.x-.67549029*dir.y,.67549029*dir.x-.73736888*dir.y);
            float2 plus=BlurRadii(uv+delta,aperture),minus=BlurRadii(uv-delta,aperture);
            float4 a=LayerTexture.SampleLevel(LinearClamp,uv+delta,0);
            float4 b=LayerTexture.SampleLevel(LinearClamp,uv-delta,0);
            float farRadius=min(mid.x,min(plus.x,minus.x));
            float farWeight=area*saturate(farRadius-r+.5)*saturate(farRadius);
            if (tidegate && max(a.a,b.a)>1) farWeight=0;
            farSum+=float4(a.rgb+b.rgb,2)*farWeight;
            float2 nearRadius=float2(plus.y,minus.y);
            float2 weight=saturate(nearRadius-r+.5)*smoothstep(0,1,nearRadius);
            // Within a foreground surface preserve its centroid. At a silhouette
            // the near tap alone can still spread over the background.
            float inside=smoothstep(0,1,min(mid.y,min(plus.y,minus.y)));
            weight=lerp(weight,min(weight.x,weight.y),inside);
            nearSum+=area*float4(a.rgb*weight.x+b.rgb*weight.y,weight.x+weight.y);
        }
        color=lerp(color,farSum.rgb/farSum.a,saturate(mid.x));
        // The paired rings already integrate the unit disk (sum of area
        // weights = 2*pairs). A subpixel aperture keeps its sharp center.
        float coverage=saturate(nearSum.a/(2*pairs));
        if (atmosphere.a>1) coverage=0;
        color=lerp(color,nearSum.rgb/max(nearSum.a,.0001),coverage);
    }
    [branch] if (boardVisibility>0)
        color+=BoardRadiance(uv)*boardVisibility;
    float2 v=centered*float2(Screen.x/Screen.y,1);
    color*=1-.18*smoothstep(.35,1.15,length(v)*1.15);
    // Expose for the street after dusk. Keep the toe linear so low-reflectance
    // asphalt and dark lacquer retain detail under indirect illumination.
    color=max(color,0)*lerp(1.65,1,Weather.w);
    return float4(color,1-neonPeak);
}

float4 MachiSdrOutputPS(float4 pos:SV_Position,float2 uv:TEXCOORD0):SV_Target {
    // Apply the SDR shoulder to the composited scene. Subtitles are drawn at display white afterwards.
    float3 color=max(BackdropTexture.SampleLevel(LinearClamp,uv,0).rgb,0);
    float peak=max(color.r,max(color.g,color.b));
    const float shoulder=.76;
    if(peak>shoulder) {
        const float range=1-shoulder;
        float mapped=1-range*range/(peak-shoulder+range);
        color=lerp(color*(mapped/peak),mapped,1-1/(1+.15*(peak-mapped)));
    }
    return float4(color,1);
}
// Roof bounds and downspout cycles are baked from the corresponding upstream set.
float GroundHeight(float3 p,float2 slope) {
    float y=Precipitation.x;
    [unroll] for(int i=0;i<4;++i) {
        float4 r=Roofs[i];
        // Trace the incoming trajectory back to the roof plane. Also keep
        // enclosed rooms dry directly below the eaves in crosswinds.
        float2 atRoof=p.xz-slope*max(0,RoofY[i]-p.y);
        bool sheltered=all(p.xz>r.xy) && all(p.xz<r.zw);
        if(i<Precipitation.w && (sheltered || (all(atRoof>r.xy) && all(atRoof<r.zw)))) y=max(y,RoofY[i]);
    }
    return y;
}
struct Particle {float4 pos:SV_Position;float2 uv:TEXCOORD0;nointerpolation uint kind:TEXCOORD1;float strength:TEXCOORD2;float3 glint:TEXCOORD3;};
// Paired with the instance count in RayscapeGpuEffect.RecordMachiWeather.
static const uint RainParticles = 3072, SnowParticles = 6144, DripStart = RainParticles + SnowParticles;
cbuffer WeatherDraw : register(b2) { uint FirstSkippedParticle; };
float2 ApparentWind() {
    // The layout gives wind slant at the nominal rain terminal speed.
    // In the camera's translating frame every airborne particle loses the ship velocity.
    return 11*Precipitation.yz - float2(ShipSpeed,0);
}
float3 HullSpace(float3 world) {
    return mul((float3x3)HullToWorld, world-HullToWorld[3].xyz);
}
float3 WeatherPosition(float3 seed, float3 motion, float centerDepth, out float opacity) {
    // Lens parameters keep the wrap periods independent of camera rotation.
    float diagonalSlope = length(Scene.x * float2(Screen.z / Screen.w, 1));
    float depthRadius = centerDepth * clamp(1.1 * diagonalSlope, .23, .49);
    float farDepth = centerDepth + depthRadius;
    // Enclose the foreground frustum at any camera orientation, with room for the edge fade.
    // The camera's right vector is horizontal, so the horizontal FOV contributes no height.
    float horizontalRadius = length(float2(farDepth * diagonalSlope, depthRadius));
    float verticalRadius = length(float2(farDepth * Scene.x, depthRadius));
    float3 halfSize = float3(horizontalRadius, verticalRadius, horizontalRadius) + .7;
    float3 center = RayBasis[3].xyz + RayBasis[2].xyz * centerDepth;
    float3 period = 2 * halfSize;
    // The camera selects a repeat of each world-space trajectory as the volume moves.
    float3 local = (frac(seed + (motion - center) / period + .5) - .5) * period;
    float3 margin = halfSize - abs(local);
    opacity = smoothstep(0, .65, min(margin.x, min(margin.y, margin.z)));
    return center + local;
}
Particle WeatherVS(uint vertex:SV_VertexID,uint id:SV_InstanceID) {
    // Keep the original particle seeds and drip indices when either layer is absent.
    if (id >= FirstSkippedParticle) id += FirstSkippedParticle == 0 ? RainParticles : SnowParticles;
    Particle o=(Particle)0;
    float2 q=float2(vertex<2,vertex&1);
    o.uv=q;
    if (id>=DripStart) {
        uint drip=(id-DripStart)*2;
        float4 d=Drips[drip], timing=Drips[drip+1];
        float t=fmod(Scene.y+timing.y*timing.x,timing.x);
        float falling=sqrt(2*max(0,d.z-d.w)/9.8);
        float3 p=float3(d.x,d.z-.5*9.8*t*t,d.y);
        if (SteamSunRadiance.w>.5) {
            p=mul(float4(p,1),HullToWorld).xyz;
            // A drop leaving the scupper initially shares the ship's velocity.
            const float dragTime=.32;
            p.xz+=ApparentWind()*(t-dragTime*(1-exp(-t/dragTime)));
        }
        p.xz+=(q-.5)*.025;
        p.y+=(q.y-.5)*(.03+.05*t/max(falling,.001));
        o.kind=2;
        o.strength=t<falling ? Weather.x : 0;
        o.pos=mul(float4(p,1),Camera);
        return o;
    }
    bool snow=id>=RainParticles;
    bool cruise=SteamSunRadiance.w>.5;
    float seed=Hash(float2(id,41)), phase=Hash(float2(id,27));
    float speed=snow?.61+.71*seed:11*(.78+.44*seed);
    // Each layer has a repeat volume fixed in world space. Keep only a
    // sparse near layer to avoid drawing a wall of streaks across lyrics.
    float layer=Hash(float2(id,73));
    float center=layer<.14 ? 4.8 : layer<.58 ? 10 : (cruise ? 37 : 21);
    float2 velocity=cruise ? ApparentWind() : speed*Precipitation.yz;
    if (snow && !cruise) velocity*=2.4;
    float2 gustAxis=normalize(float2(1,.34)+Precipitation.yz);
    float rate=.73+.27*seed;
    float gust=Scene.y*rate+phase*6.283;
    float excursion=snow?.34:.74;
    float3 motion=float3(velocity.x,-speed,velocity.y)*Scene.y;
    motion.xz+=gustAxis*excursion*sin(gust);
    velocity+=gustAxis*excursion*rate*cos(gust);
    if(snow) {
        float sway=Scene.y*2.3+seed*23;
        motion.xz+=float2(-.05,.13)*sin(sway);
        velocity+=float2(-.05,.13)*2.3*cos(sway);
    }
    float opacity;
    float3 head=WeatherPosition(float3(Hash(float2(id,3)),phase,Hash(float2(id,8))),motion,center,opacity);
    float4 clipPos=mul(float4(head,1),Camera);
    float padding=snow ? 12 : .065*Screen.y+1;
    [branch] if (clipPos.w<=1.5 || any((abs(clipPos.xy)-clipPos.w)*Screen.xy > 2*padding*clipPos.w)) return o;
    opacity*=smoothstep(1.5,3.3,clipPos.w);
    float3 lightingPosition=cruise ? HullSpace(head) : head;
    float roof=GroundHeight(lightingPosition,velocity/speed);
    float clearance=lightingPosition.y-roof;
    if (cruise && roof<=Precipitation.x) clearance=head.y+1.5;
    bool splash=!cruise && !snow && clearance<0 && roof==Precipitation.x;
    float age=saturate(-clearance/(speed*.09));
    float visibility=splash ? 1-age : smoothstep(0,.19,clearance);
    o.strength=(snow?Weather.y:Weather.x)*visibility*opacity;
    if (o.strength<=0) return o;

    [unroll]for(int i=0;i<3;i++){
        float3 d=lightingPosition-Glints[i].xyz;
        o.glint+=GlintColors[i].rgb*exp(-dot(d,d)/max(.001,Glints[i].w*Glints[i].w));
    }
    float pixelsPerMeter=Screen.y/(2*Scene.x*clipPos.w);
    if (splash) {
        // A short fan leaves the same impact point as the incoming streak.
        head.xz-=velocity*(.09*age);
        head.y=roof+.014+.044*4*age*(1-age);
        o.pos=mul(float4(head,1),Camera);
        o.pos.xy+=(q-.5)*float2(2,1)*min(9,pixelsPerMeter*(.026+.07*age))*2*o.pos.w/Screen.xy;
        o.kind=3;
        return o;
    }
    float3 upstream=float3(-velocity.x,speed,-velocity.y);
    float3 trail=upstream*(snow?.009:lerp(.017,.039,phase));
    float4 tail=mul(float4(head+trail,1),Camera);
    float2 delta=(tail.xy/tail.w-clipPos.xy/clipPos.w)*Screen.xy*.5;
    float span=length(delta);
    float2 along=span>.001 ? delta/span : float2(0,1);
    float2 across=float2(along.y,-along.x);
    float blur=saturate((6-clipPos.w)*.21);
    float diameter=clamp(pixelsPerMeter*lerp(.011,.026,seed),1.45,6)+4*blur;
    float width=snow ? diameter : clamp(1.18+.0025*pixelsPerMeter,1.3,3.2)+blur;
    float2 offset=(q.x-.5)*across*width;
    o.pos=snow ? clipPos : lerp(clipPos,tail,q.y*min(1,.052*Screen.y/max(span,.001)));
    if(snow) offset+=(q.y-.5)*along*(diameter+min(.75*diameter,span));
    o.pos.xy+=offset*2*o.pos.w/Screen.xy;
    o.kind=snow?1:0;
    o.strength*=lerp(.62,1,seed)*(1-.73*blur);
    if (snow) o.strength*=.86+.14*sin(Scene.y*3.7+phase*29);
    return o;
}
float4 WeatherPS(Particle p):SV_Target {
    float depth=SurfaceDepth(p.pos.xy);
    clip(depth-p.pos.z);
    float2 q=p.uv*2-1;
    float3 lit=saturate(p.glint)*(1-.78*Weather.w);
    float3 color=lerp(float3(.21,.32,.49),float3(.63,.76,.88),Weather.w)+lit;
    float a;
    if(p.kind==0) {
        float core=1-smoothstep(.03,1,abs(q.x));
        a=.38*core*smoothstep(0,.11,p.uv.y)*(1-p.uv.y*p.uv.y);
    } else if(p.kind==1) {
        float r2=dot(q,q);
        a=.87*(1-smoothstep(.09,1,r2));
        color=lerp(float3(.57,.70,.91),float3(.92,.96,1),Weather.w)+.69*lit;
    } else if(p.kind==3) {
        a=.46*(1-smoothstep(.04,.34,abs(q.y-.95*abs(q.x)+.57)))*(1-abs(q.x));
    } else a=.43*(1-smoothstep(.1,1,dot(q,q)));
    // Soften particles as they meet the reconstructed surface, including
    // the actual displaced water rather than a horizontal sea-level plane.
    float gap=ViewDistance(depth)-ViewDistance(p.pos.z);
    a*=p.strength*smoothstep(0,.054,gap);
    // The SR depth texture excludes the strips. Only attenuate flakes and
    // drops behind the actual ink, leaving the holes between strokes open.
    [branch] if (BoardLighting.w>0 && SteamMoonRadiance.w>.5) {
        float coverage=saturate(LayerTexture.Load(int3(int2(p.pos.xy),0)).a-1);
        [branch] if (coverage>0) {
            float3 eye=RayBasis[3].xyz-BoardFaces[0].Plane.xyz;
            float3 ray=CameraRay(p.pos.xy/Screen.xy);
            float3 atPlane=eye-ray*(eye.z/ray.z);
            bool lower=atPlane.y<1.45;
            float q=atPlane.x/(lower ? 3.7 : 4.2);
            float stripZ=(lower ? .12 : 0)-.32*q*q;
            float stripDistance=(stripZ-eye.z)/ray.z;
            a*=1-coverage*smoothstep(-.03,.03,ViewDistance(p.pos.z)-stripDistance);
        }
    }
    return float4(color*a,a);
}

struct SteamVertex {
    float4 pos:SV_Position;
    nointerpolation uint emitter:TEXCOORD0;
};

static const float ExhaustLifetime = 3.2;
float2 SteamDrift(SteamEmitter source) {
    return source.Flow.xy + (SteamSunRadiance.w>.5 ? ApparentWind()*ExhaustLifetime : Precipitation.yz*.6);
}
float3x3 ExhaustBasis(float2 drift, float height) {
    float3 downwind=normalize(float3(drift.x,height,drift.y));
    float3 across=normalize(float3(-drift.y,0,drift.x));
    return float3x3(downwind,across,cross(across,downwind));
}

struct SteamVolume {
    float3x3 basis;
    float3 lower, upper, settled;
    float2 drift;
    float extent;
};
SteamVolume SteamBounds(SteamEmitter source) {
    SteamVolume v;
    v.drift = SteamDrift(source);
    float radius = max(source.Profile.x, source.Profile.y) + source.Flow.z;
    if (SteamSunRadiance.w>.5) {
        // A tight volume aligned with the exhaust axis serves both the screen
        // quad and the raymarch. Allow for the rising bend and the funnel heave.
        v.basis=ExhaustBasis(v.drift,source.PositionHeight.w);
        v.extent=length(float3(v.drift,source.PositionHeight.w));
        v.settled=mul(v.basis,HullSpace(source.PositionHeight.xyz)-source.PositionHeight.xyz);
        v.lower=float3(0,-radius,-radius)+min(0,v.settled);
        v.upper=float3(v.extent,radius,.5*source.PositionHeight.w+radius)+max(0,v.settled);
    } else {
        v.basis=float3x3(1,0,0,0,1,0,0,0,1);
        v.extent=1;
        v.settled=0;
        v.lower=float3(min(v.drift.x,0)-radius,0,min(v.drift.y,0)-radius);
        v.upper=float3(max(v.drift.x,0)+radius,source.PositionHeight.w,max(v.drift.y,0)+radius);
    }
    return v;
}

SteamVertex SteamVS(uint vertex:SV_VertexID,uint id:SV_InstanceID) {
    SteamEmitter source=Steam[id];
    SteamVolume volume=SteamBounds(source);
    float2 minimum = 1, maximum = -1;
    // The projected bounds keep the ray integration off the rest of the target.
    [unroll] for (uint corner = 0; corner < 8; ++corner) {
        float3 cornerBits = float3(corner & 1, (corner >> 1) & 1, (corner >> 2) & 1);
        float3 local=lerp(volume.lower,volume.upper,cornerBits);
        float3 world=source.PositionHeight.xyz+mul(local,volume.basis);
        float4 clipPos = mul(float4(world,1),Camera);
        float2 ndc = clipPos.xy / max(clipPos.w, .0001);
        minimum = min(minimum, ndc);
        maximum = max(maximum, ndc);
    }
    float2 quad = float2(vertex == 1 || vertex == 2 || vertex == 4, vertex >= 2 && vertex <= 4);
    SteamVertex o;
    o.pos = float4(clamp(lerp(minimum, maximum, quad), -1, 1), 0, 1);
    o.emitter = id;
    return o;
}

float SteamHash(float3 p) {
    p = frac(p * .1031);
    p += dot(p, p.yzx + 33.33);
    return frac((p.x + p.y) * p.z);
}

float SteamNoise(float3 p) {
    float3 cell = floor(p), f = frac(p);
    f = f * f * (3 - 2 * f);
    float4 lower = float4(SteamHash(cell), SteamHash(cell + float3(1, 0, 0)),
                          SteamHash(cell + float3(0, 1, 0)), SteamHash(cell + float3(1, 1, 0)));
    cell.z++;
    float4 upper = float4(SteamHash(cell), SteamHash(cell + float3(1, 0, 0)),
                          SteamHash(cell + float3(0, 1, 0)), SteamHash(cell + float3(1, 1, 0)));
    float4 z = lerp(lower, upper, f.z);
    float2 x = lerp(z.xz, z.yw, f.x);
    return lerp(x.x, x.y, f.y);
}

float CruiseSteamDensity(SteamEmitter source, float3 local, float3 settled, float extent, float seed) {
    // In this frame x is distance along the exhaust axis; y and z span a puff.
    // Recently emitted smoke follows the funnel. Older puffs mix into the moving air.
    local -= settled*smoothstep(0,.55,local.x/extent);
    float age=local.x/extent;
    if (age<=0 || age>=1) return 0;
    float height=source.PositionHeight.w;
    local.z-=height*((1-exp(-4*age))/(1-exp(-4.0))-age);

    float born=Scene.y-age*ExhaustLifetime;
    float pulse=.5+.5*sin(5.7*born+seed+.78*sin(2.1*born+seed));
    float2 meander=sin(born*float2(2.8,3.6)+float2(seed,seed+1.8));
    float2 crossSection=local.yz-meander*(source.Flow.z*smoothstep(0,.55,age));
    float radius=lerp(source.Profile.x,source.Profile.y,age)*lerp(.78,1,pulse);
    float core=saturate(1-dot(crossSection,crossSection)/(radius*radius));
    if (core<=0) return 0;
    // Texture and emission pulses share a birth time, so features travel aft
    // together and remain recognisable across successive frames.
    float3 field=float3(crossSection*(1.6/radius),1.8*born+seed);
    float eddies=.68*SteamNoise(field)+.32*SteamNoise(field*2.07+float3(7,3,11));
    float opacity=lerp(.24,1,pulse)*lerp(.24,1,smoothstep(.27,.75,eddies));
    // As the cross section expands the same exhaust mixes into more air.
    // This also keeps overlapping plumes from forming a bright cap downwind.
    float expansion=lerp(source.Profile.x,source.Profile.y,age)/source.Profile.x;
    float dilution=smoothstep(0,.018,age)*(1-smoothstep(.53,1,age))/expansion;
    return source.Profile.z*dilution*core*core*opacity;
}

float SteamDensity(SteamEmitter source, float3 world, float2 drift) {
    float3 local = world - source.PositionHeight.xyz;
    float h = saturate(local.y / source.PositionHeight.w);
    float time = Scene.y;
    float seed = dot(source.PositionHeight.xz, float2(1.82, .71));
    float2 twist = sin(h * float2(7.7, 5.9) + time * float2(-1.4, -1.12) + float2(seed, seed + 1.9));
    float2 plume = local.xz - drift * (h * (2 - h)) - twist * (source.Flow.z * h);
    float radius = lerp(source.Profile.x, source.Profile.y, h);
    float core = saturate(1 - dot(plume, plume) / (radius * radius));
    float density = 0;
    [branch] if (core > 0) {
        // Noise advects through the plume in world space as the steam rises and dilutes.
        float3 field = float3(plume.x * 7.3, local.y * 4.4, plume.y * 7.3) + seed;
        field.y -= time * .86;
        float noise = .68 * SteamNoise(field) + .32 * SteamNoise(field * 2.31 + float3(7, 3, 11));
        float strands = lerp(.13, 1, smoothstep(.27, .77, noise));
        float dilution = smoothstep(0, .07, h) * (1 - smoothstep(.59, 1, h));
        density = source.Profile.z * dilution * core * core * strands;
    }
    return density;
}

float4 SteamPS(SteamVertex i):SV_Target {
    SteamEmitter source = Steam[i.emitter];
    float3 eyeRay = CameraRay(i.pos.xy / Screen.xy);
    float nearDistance = RayBasis[2].w;
    float rayLength = length(eyeRay);
    float3 origin = RayBasis[3].xyz + eyeRay * nearDistance;
    float3 ray = eyeRay / rayLength;
    SteamVolume volume=SteamBounds(source);
    float3 densityOrigin=mul(volume.basis,origin-source.PositionHeight.xyz);
    float3 densityRay=mul(volume.basis,ray);
    bool cruise=SteamSunRadiance.w>.5;
    float3 inverseRay = (2 * step(0, densityRay) - 1) / max(abs(densityRay), .00001);
    float3 a = (volume.lower - densityOrigin) * inverseRay, b = (volume.upper - densityOrigin) * inverseRay;
    float3 first = min(a, b), last = max(a, b);
    float start = max(0, max(first.x, max(first.y, first.z)));
    float end = min(last.x, min(last.y, last.z));
    [branch] if (end <= start) return 0;

    float depth = SurfaceDepth(i.pos.xy);
    // DXR depth is device Z. Clip the ray segment at the first surface
    // before sampling density so thin roofs and rails occlude the whole volume behind them.
    [branch] if (depth < 1) {
        end = min(end, (ViewDistance(depth) - nearDistance) * rayLength - .008);
    }
    [branch] if (end <= start) return 0;

    const int sampleCount = 16;
    float stepLength = (end - start) / sampleCount;
    float3 samplePosition = origin + ray * (start + .5 * stepLength);
    float3 densityPosition=densityOrigin+densityRay*(start+.5*stepLength);
    float moisture = max(Weather.x, max(Weather.y, Weather.z));
    float strength = 1 + source.Profile.w * moisture;
    // Single scattering uses both celestial sources and one nearby practical light per emitter.
    const float g = .38;
    float2 angle = 1 + g*g - 2*g*float2(dot(ray, SteamSunDirection.xyz), dot(ray, SteamMoonDirection.xyz));
    float2 phase = ((1 - g*g) / 12.56637) * rsqrt(angle * angle * angle);
    float3 sky = SteamAmbient.rgb * lerp(.48, 1, source.Flow.w)
               + (SteamSunRadiance.rgb * phase.x + SteamMoonRadiance.rgb * phase.y) * source.Flow.w
               + float3(.070, .086, .12) * Scene.z;
    float3 scattering = 0;
    float transmission = 1;
    [loop] for (int stepIndex = 0; stepIndex < sampleCount; ++stepIndex) {
        float density;
        [branch] if (cruise)
            density=CruiseSteamDensity(source,densityPosition,volume.settled,volume.extent,5.31*i.emitter);
        else
            density=SteamDensity(source,samplePosition,volume.drift);
        [branch] if (density > .0001) {
            float3 toLight = source.LightPosition.xyz - samplePosition;
            float3 light = sky + source.LightRadiance.rgb / (.24 + 3 * dot(toLight, toLight));
            float segmentTransmission = exp(-density * strength * stepLength);
            scattering += transmission * (1 - segmentTransmission) * light;
            transmission *= segmentTransmission;
        }
        samplePosition += ray * stepLength;
        densityPosition += densityRay*stepLength;
    }
    return float4(scattering, 1 - transmission);
}
