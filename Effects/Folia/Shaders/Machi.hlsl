// Perspective atmosphere, steam, lens and weather in the Machi post passes.
struct SteamEmitter {
    float4 PositionHeight;
    float4 Profile; // base radius, tip radius, extinction per metre, weather response
    float4 Flow; // horizontal drift, turbulence, sunlight visibility
    float4 Radiance[4]; // Spherical mean at four heights, [0].w = daylight-dependent gain
    float4 MeanDirection[4]; // Length encodes angular concentration, in the emitting set's coordinates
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
    float4 Precipitation, RoofY, Roofs[4], Drips[192];
    float2 LightingUvOffset;
    float ChromaticAberrationEnabled, DepthOfFieldStrength;
    SteamEmitter Steam[2];
    float3 SteamAmbient;
    float ShipSpeed;
    float4 SteamSunDirection, SteamSunRadiance; // W: local scattering density, cruise flag
    row_major float4x4 HullToWorld;
    float4 SteamMoonDirection, SteamMoonRadiance; // W: fog amount, sky reconstructed with scene.
    float4 BoardLighting; // white radiance, diffuse limit, face count, tidegate
    BoardFace BoardFaces[3];
    SeaMotion Water;
    float4 WaterPrimary, WaterSecondary;
    float4 WeatherLighting, CruiseNeonColorShift, CruiseEndSpectrum, Spectrum[5];
    float4 WeatherBeams[6]; // Two moving headlights, three vectors per beam.
};
// Lighting follows the jittered trace. With the lens enabled, surface
// visibility is traced separately at pixel centres for all post passes.
float2 PostDepthOffset() {
    return DepthOfFieldStrength > 0 ? float2(0,0) : LightingUvOffset;
}
float SampleDeviceDepth(float2 uv) {
    return BackgroundHistoryTexture.SampleLevel(LinearClamp,uv+PostDepthOffset(),0).x;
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
    int2 texel=int2(floor((position/Screen.xy+PostDepthOffset())*size));
    return BackgroundHistoryTexture.Load(int3(clamp(texel,0,int2(size)-1),0)).x;
}

bool TidegateInFocus(float2 uv) {
    float2 p=uv+PostDepthOffset();
    float4 a=BackgroundHistoryTexture.GatherRed(LinearClamp,p,int2(-1,-1));
    float4 b=BackgroundHistoryTexture.GatherRed(LinearClamp,p,int2(1,-1));
    float4 c=BackgroundHistoryTexture.GatherRed(LinearClamp,p,int2(-1,1));
    float4 d=BackgroundHistoryTexture.GatherRed(LinearClamp,p,int2(1,1));
    float4 nearest=min(min(a,b),min(c,d));
    float depth=min(min(nearest.x,nearest.y),min(nearest.z,nearest.w));
    return abs(ViewDistance(depth)-FocusDistance)<3.4;
}

bool SceneReconstructed() { return ((uint)(SteamMoonRadiance.w + .5) & 1u) != 0; }
bool HasBeamFog() { return ((uint)(SteamMoonRadiance.w + .5) & 2u) != 0; }

// Table 2 binds the current trace's quarter-size FogLight at t2.
float3 FogScatter(float2 uv,float distance) {
    uint w,h;
    BackgroundHistoryTexture.GetDimensions(w,h);
    // IntegrateFog has its own unjittered grid. Only the surface guide
    // sampled by AtmospherePS follows the reconstruction input offset.
    float2 cellPos=(uv*float2(w,h)-2.5)*.25;
    int2 base=(int2)floor(cellPos+.5);
    float2 f=cellPos-base;
    // Interpolate neighbouring 4x2 box averages. The split end taps
    // always add up to 1/4 in X and 1/2 in Y. This cancels the four-column
    // fog pattern before depth rejection, even at fractional UVs.
    float wx[5]={.125-.25*f.x,.25,.25,.25,.125+.25*f.x};
    float wy[3]={.25-.5*f.y,.5,.25+.5*f.y};
    // Reconstructed edges can alternate between two input depths while
    // the fog grid stays fixed. Soften the depth gate at those resolutions.
    float tolerance=SceneReconstructed() ? .18 : .045;
    float4 sum=0;
    [unroll] for (int i=0;i<15;i++) {
        int2 delta=int2(i%5,i/5);
        int2 index=clamp(base+delta-int2(2,1),0,(int2(w,h)-1)/4);
        float4 tap=NoiseTexture.Load(int3(index,0));
        // A filtered Z at a silhouette can fall between the sampled depths.
        // Use a bounded relative error so the normalized filter still has
        // support there. A longer ray only contributes its shared segment.
        float separation=(tap.a-distance)/max(.35,tolerance*max(tap.a,distance));
        float weight=wx[delta.x]*wy[delta.y]/(1+separation*separation);
        float overlap=saturate(distance/max(.001,tap.a));
        sum+=weight*float4(tap.rgb*overlap,1);
    }
    return sum.rgb/sum.a;
}

// Table 2 binds the current trace's half-size BeamFogLight at t1.
float3 BeamFogScatter(float2 uv,float distance) {
    uint w,h;
    BackgroundHistoryTexture.GetDimensions(w,h);
    int2 beamMax=(int2(w,h)-1)/2;
    float2 cellPos=(uv*float2(w,h)-1.5)*.5;
    int2 p0=(int2)floor(cellPos);
    float2 f=saturate(cellPos-p0);
    float wx[2]={1-f.x,f.x};
    float wy[2]={1-f.y,f.y};
    float tolerance=SceneReconstructed() ? .10 : .04;
    float4 sum=0;
    [unroll] for (int dy=0;dy<2;dy++) {
        [unroll] for (int dx=0;dx<2;dx++) {
            int2 index=clamp(p0+int2(dx,dy),0,beamMax);
            float4 tap=CoverTexture.Load(int3(index,0));
            float separation=(tap.a-distance)/max(.25,tolerance*max(tap.a,distance));
            float weight=wx[dx]*wy[dy]/(1+4*separation*separation);
            float overlap=saturate(distance/max(.001,tap.a));
            sum+=weight*float4(tap.rgb*overlap,1);
        }
    }
    return sum.rgb/max(sum.a,1e-6);
}

float4 AtmospherePS(float4 pos:SV_Position,float2 uv:TEXCOORD0):SV_Target {
    float sampledDepth=SampleDeviceDepth(uv);
    float depth=sampledDepth;
    bool reconstructed=SceneReconstructed();
    bool isCruise=SteamSunRadiance.w>.5;
    float skyCoverage=0;
    [branch] if (reconstructed && (isCruise || Scene.z>0) && depth<1) {
        // Interpolating device Z with infinity creates a fictitious distant
        // surface that erases thin wires. Fade only the foreground extinction.
        float2 p=uv+PostDepthOffset();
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
    float3 lampLight=0;
    // This grid contains the integrated rays through the true apertures.
    // A second spherical halo would illuminate the back of every lamp.
    [branch] if (SteamSunDirection.w>0) {
        float surfaceDistance=ViewDistance(sampledDepth);
        lampLight=FogScatter(uv,surfaceDistance);
        [branch] if (HasBeamFog()) lampLight+=BeamFogScatter(uv,surfaceDistance);
    }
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
        lighting=PreviousStageTexture.SampleLevel(LinearClamp,uv+LightingUvOffset,0).xy;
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
    [branch] if (BoardLighting.w>0 && !reconstructed && DepthOfFieldStrength>0 && layerAlpha==1)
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
struct TidegateOutput {
    float4 color : SV_Target0;
    float4 coverage : SV_Target1;
};
TidegateOutput TidegateLyricsPS(TidegateVertex input) {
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
    if (SteamSunDirection.w>0) {
        air+=FogScatter(uv,distance);
        [branch] if (HasBeamFog()) air+=BeamFogScatter(uv,distance);
    }
    // MachiPanelPS has already multiplied the ink by glyph coverage.
    float daylight=1-smoothstep(.55,1.45,BoardFaces[0].Plane.w);
    float gain=input.uv.y<320.0/560 ? lerp(1.55,2.05,daylight) : 1.15;
    float3 rgb=ink.rgb*(gain*transmittance)+air*ink.a;
    // Dual-source output keeps RGB blend factor (1 - ink.a) uncorrupted by the >1 alpha sentinel on FP16 RTVs.
    TidegateOutput o;
    o.color=float4(rgb*(1+.18*Scene.z),ink.a>.001 ? 1.0+ink.a : 0.0);
    o.coverage=float4(0,0,0,ink.a);
    return o;
}

// Radius of the thin-lens circle of confusion on a 35 mm full-frame diagonal (43.27 mm).
// Positive values lie behind focus. Device Z is affine in reciprocal depth,
// so there is no need to reconstruct a world position for every lens tap.
float InfinityRadius()
{
    const float halfDiagonalMm = 21.633308;
    float diagonalSlope = length(Scene.x * float2(Screen.z / max(Screen.w, 1), 1));
    float focalMm = halfDiagonalMm / max(diagonalSlope, .001);
    const float fNumber = 2.4;
    float optical = focalMm * focalMm / (4 * halfDiagonalMm * fNumber * max(1, 1000 * FocusDistance - focalMm));
    // The camera pulls back to fit the lyric board, especially in portrait.
    // Add a screen-relative aperture so distant streets still separate from
    // the subject. CoC keeps the focus plane sharp at every strength.
    return length(Screen.xy) * (optical + .0019) * DepthOfFieldStrength;
}

float CoC(float z, float infinityRadius, float limit)
{
    float inverseDepth = (z + RayBasis[0].w) / RayBasis[1].w;
    return clamp(infinityRadius * (1 - FocusDistance * inverseDepth), -limit, limit);
}

float MaxLensRadius()
{
    return .0075 * length(Screen.xy);
}

float LensLimit(float infinityRadius)
{
    return min(MaxLensRadius(), max(1, 5 * infinityRadius));
}

// Detect a near silhouette before the colour gather. The outer edge of its
// disc can cover the sky or the focused street even when the centre is sharp.
float ForegroundRadius(float2 uv, float infinityRadius, float limit)
{
    // CoC is monotone in device depth. Test only the closest
    // silhouette on each ring, keeping all four texels per gather.
    float3 closest = 1;
    float2 direction = float2(1, 0);
    [unroll] for (uint i = 0; i < 8; i++)
    {
        [unroll] for (uint j = 0; j < 3; j++)
        {
            float distance = limit * (.12 + .32 * j);
            float4 z = BackgroundHistoryTexture.GatherRed(LinearClamp,
                uv + PostDepthOffset() + distance * direction / Screen.xy);
            closest[j] = min(closest[j], min(min(z.x, z.y), min(z.z, z.w)));
        }
        direction = float2(direction.x - direction.y, direction.x + direction.y) * .70710678;
    }
    float extent = 0;
    [unroll] for (uint ring = 0; ring < 3; ring++)
    {
        float radius = -CoC(closest[ring], infinityRadius, limit);
        if (radius + 1 > limit * (.12 + .32 * ring)) extent = max(extent, radius);
    }
    return extent;
}

// Equal-area samples of a circular aperture. Integrate the far layer through
// the centre's disc. A near sample instead scatters over its own disc with
// inverse-area weighting, including on the far side of a silhouette.
float3 LensDefocus(float2 uv, float3 centerColor, float centerAlpha, out float coreFocus)
{
    coreFocus = 1;
    if (centerAlpha > 1) return centerColor;

    float infinityRadius = InfinityRadius();
    float limit = LensLimit(infinityRadius);
    float mid = CoC(SurfaceDepth(uv * Screen.xy), infinityRadius, limit);
    float nearExtent = max(-mid, ForegroundRadius(uv, infinityRadius, limit));
    float extent = max(mid, nearExtent);
    [branch] if (extent < .40) return centerColor;
    float foreground = smoothstep(.38, 1.15, -mid);
    float background = smoothstep(.38, 1.15, mid);
    // A signed circle of confusion has at most one contributing
    // background layer. Share its colour weights across the two cases.
    float4 nearLayer = 0, backLayer = 0;
    // Radius is in output pixels. Small discs repeatedly fetch the same
    // texels at 96 taps. Keep the full aperture for wide foreground blur.
    int pairs = extent <= 3 ? 4 : extent <= 6 ? 8 : extent <= 12 ? 16 : 48;
    float2 direction = float2(.92387953, .38268343);
    float2 step = extent / Screen.xy;
    uint w,h;
    BackgroundHistoryTexture.GetDimensions(w,h);
    float2 depthSize = float2(w,h);
    int2 last = int2(w-1,h-1);
    float2 center = (uv + PostDepthOffset()) * depthSize;
    [loop] for (int i = 0; i < pairs; i++)
    {
        float ring = sqrt((i + .5) / pairs);
        float r = ring * extent;
        float2 delta = direction * ring * step;
        float2 depthDelta = delta * depthSize;
        direction = float2(-.73736888 * direction.x - .67549029 * direction.y,
                            .67549029 * direction.x - .73736888 * direction.y);
        [unroll] for (int side = -1; side <= 1; side += 2)
        {
            float2 coord = uv + delta * side;
            float4 tap = LayerTexture.SampleLevel(LinearClamp, coord, 0);
            int2 at = clamp(int2(floor(center + depthDelta * side)), 0, last);
            float radius = CoC(BackgroundHistoryTexture.Load(int3(at,0)).x, infinityRadius, limit);
            if (tap.a > 1) radius = 0;
            float4 sample = float4(tap.rgb, 1);
            float nearRadius = max(0, -radius);
            float nearWeight = smoothstep(.38, 1.15, nearRadius) * saturate(nearRadius - r + .5);
            nearLayer += sample * (nearWeight / max(.56, nearRadius * nearRadius));
            float farWeight = saturate(min(mid, radius) - r + .5) * smoothstep(0, .75, radius);
            // Estimate the uncovered background at the near edge. Keep
            // thin in-focus wires out of gathers for the distant skyline.
            float uncovered = saturate(radius - mid - .8) * saturate(-mid - r + .5);
            backLayer += sample * (mid < 0 ? uncovered : farWeight);
        }
    }
    float3 back = centerColor;
    if (backLayer.w > .001)
        back = lerp(back, backLayer.rgb / backLayer.w, foreground + background);
    float coverage = saturate(nearLayer.w * extent * extent / (2 * pairs));
    if (backLayer.w < .001) coverage = max(coverage, foreground);
    coreFocus = (1 - .75 * background) * (1 - .75 * coverage);
    return nearLayer.w > .00001 ? lerp(back, nearLayer.rgb / nearLayer.w, coverage) : back;
}

float3 BoardRadiance(float2 uv) {
    float diffuser=PreviousStageTexture.SampleLevel(LinearClamp,uv+LightingUvOffset,0).y;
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
        float2 shift=centered*dot(centered,centered)*.00058;
        color.r=LayerTexture.SampleLevel(LinearClamp,uv+shift,0).r;
        color.b=LayerTexture.SampleLevel(LinearClamp,uv-shift,0).b;
    }
    [branch] if (DepthOfFieldStrength>0) {
        float coreFocus;
        color=LensDefocus(uv,color,atmosphere.a,coreFocus);
        neonPeak*=coreFocus;
        boardVisibility*=coreFocus;
    }
    [branch] if (boardVisibility>0)
        color+=BoardRadiance(uv)*boardVisibility;
    float2 v=centered*float2(Screen.x/Screen.y,1);
    color*=1-.18*smoothstep(.35,1.15,length(v)*1.15);
    // Expose for the street after dusk. Keep the toe linear so low-reflectance
    // asphalt and dark lacquer retain detail under indirect illumination.
    color=max(color,0)*lerp(1.56,1,Weather.w);
    // Cool the fill in the shadows and gradually neutralize the colour
    // cast at diffuse white. Preserve the radiance of HDR light sources.
    float luminance=dot(color,float3(.2126,.7152,.0722));
    float lowKey=(1-Weather.w)*(1-smoothstep(.018,.23,luminance));
    color*=lerp(1,float3(.81,1.01,1.09),lowKey);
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
struct Particle {float4 pos:SV_Position;float2 uv:TEXCOORD0;nointerpolation uint kind:TEXCOORD1;float strength:TEXCOORD2;nointerpolation float3 color:TEXCOORD3;};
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
float VolumeHash(float3 p) {
    p = frac(p * .1031);
    p += dot(p, p.yzx + 33.33);
    return frac((p.x + p.y) * p.z);
}

float VolumeNoise(float3 p) {
    float3 cell = floor(p), f = frac(p);
    f = f * f * (3 - 2 * f);
    float4 lower = float4(VolumeHash(cell), VolumeHash(cell + float3(1, 0, 0)),
                          VolumeHash(cell + float3(0, 1, 0)), VolumeHash(cell + float3(1, 1, 0)));
    cell.z++;
    float4 upper = float4(VolumeHash(cell), VolumeHash(cell + float3(1, 0, 0)),
                          VolumeHash(cell + float3(0, 1, 0)), VolumeHash(cell + float3(1, 1, 0)));
    float4 z = lerp(lower, upper, f.z);
    float2 x = lerp(z.xz, z.yw, f.x);
    return lerp(x.x, x.y, f.y);
}

// Trace a ballistic droplet from the surface at birth, not the wave under it
// now. A stable per-birth seed keeps the fine spray attached to each breaker.
float4 EarlierBand(float4 band, float age)
{
    band.w -= age*(Water.speed*band.x - sqrt(Water.gravity*length(band.xy)));
    return band;
}

float SprayRandom(uint x)
{
    x = (x ^ (x >> 16))*0x7feb352du;
    x = (x ^ (x >> 15))*0x846ca68bu;
    return ((x ^ (x >> 16)) & 0xffffffu) * (1.0/16777216.0);
}

Particle BowSprayVS(uint vertex:SV_VertexID, uint id:SV_InstanceID)
{
    Particle o = (Particle)0;
    float cycle = Water.time + SprayRandom(id + 71);
    float age = frac(cycle);
    if (age > .76) return o;
    uint batch = id*461u + (uint)floor(cycle)*8273u;
    float side = (id & 1) != 0 ? 1 : -1;
    float aft = .53 + 3.62*SprayRandom(batch+1);
    float offset = SprayRandom(batch+2) - .5;
    float2 origin = float2(12.75-aft, side*(BowBeam(aft)+.38*offset));
    SeaMotion launch = Water;
    launch.time -= age;
    // Matches the fine grid around the bow in cruise.py.
    const float pitch = .055;
    float4 wind;
    float3 incident = IncidentWaves(launch,origin,pitch,EarlierBand(WaterPrimary,age),
        EarlierBand(WaterSecondary,age),wind);
    float2 wake = Wake(launch,origin,pitch);
    float breaking = smoothstep(-.13,.16, .34*incident.x + .85*wind.x - .12*incident.y);
    float crest = saturate(wake.y) * smoothstep(.48,1.1,aft)*(1-smoothstep(3.1,4.2,aft));
    // Packets of entrained air are carried aft. The same packet drives
    // neighbouring launches, leaving dark water between successive fans.
    float air = VolumeNoise(float3(1.76*(aft-.60*launch.time), .93*launch.time, 7.36*side));
    float pocket = smoothstep(.30,.63,air+.27*wind.x);
    float energy = crest*(.11 + .89*breaking)*(.09+.91*pocket);
    if (energy < .015) return o;

    bool mist = SprayRandom(batch+3) < .83;
    float up = (.55+1.04*SprayRandom(batch+4))*(.78+.34*energy);
    if (mist) up *= .88;
    float flight = 2*up / Water.gravity;
    float fade = smoothstep(0,.09,age)*(1-smoothstep(.64,1.15,age/flight));
    if (fade <= 0) return o;
    float2 drift = float2(-Water.speed*(.32+.56*SprayRandom(batch+5)),side*(.56+.85*SprayRandom(batch+6)));
    float2 p = origin + drift*age;
    p += ApparentWind()*age*age*(mist?.32:.13);
    float height = incident.x + saturate(Water.speed/3)*wake.x + age*(up-.5*Water.gravity*age);
    float4 clipPos = mul(float4(p.x,height,p.y,1),Camera);
    if (clipPos.w <= .5) return o;
    float pixelsPerMeter = Screen.y/(2*Scene.x*clipPos.w);
    float diameter = mist ? (.051+.12*age+.033*offset) : .016+.011*offset;
    float width = max(1.38,pixelsPerMeter*diameter);
    o.uv = float2(vertex < 2,vertex & 1);
    o.pos = clipPos;
    float2 span = (o.uv*2-1)*width;
    if (mist)
    {
        float2 along = mul(float4(drift.x,up-Water.gravity*age,drift.y,0),Camera).xy*Screen.xy;
        along *= rsqrt(max(.0001,dot(along,along)));
        span += .65*along*dot(span,along);
    }
    o.pos.xy += span*o.pos.w/Screen.xy;
    o.kind = mist ? 4 : 5;
    o.strength = energy*fade*saturate(diameter*pixelsPerMeter/width);
    return o;
}

// Transparent particles are drawn after the lens. Spread each projected
// footprint at its own depth and conserve integrated opacity as it grows.
float2 DefocusParticle(float2 size, float viewZ, inout float strength)
{
    if (DepthOfFieldStrength <= 0) return size;
    float radius = InfinityRadius();
    float diameter = 2 * min(LensLimit(radius), radius * abs(1 - FocusDistance / max(viewZ, .01)));
    float2 spread = sqrt(size * size + diameter * diameter);
    strength *= size.x * size.y / max(.0001, spread.x * spread.y);
    return spread;
}

#include "MachiWeather.hlsl"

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
        o.kind=2;
        o.strength=t<falling ? Weather.x : 0;
        o.pos=mul(float4(p,1),Camera);
        if (o.pos.w <= .01 || o.strength <= 0) return (Particle)0;
        o.color=WeatherColor(p,float3(0,1,0),false);
        float2 size=float2(.025,.03+.05*t/max(falling,.001))*Screen.y/(2*Scene.x*o.pos.w);
        size=DefocusParticle(size,o.pos.w,o.strength);
        o.pos.xy+=(q-.5)*size*2*o.pos.w/Screen.xy;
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
    float2 gustAxis=float2(1,.34)+Precipitation.yz;
    gustAxis=dot(gustAxis,gustAxis)>1e-8 ? normalize(gustAxis) : float2(1,0);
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
    // Land scenes can limit precipitation to their authored footprint.
    if (!cruise && Water.time>0)
        opacity*=1-smoothstep(.9*Water.time,Water.time,max(abs(head.x),abs(head.z)));
    float4 clipPos=mul(float4(head,1),Camera);
    float padding=(snow ? 12 : .065*Screen.y+1)+MaxLensRadius();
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

    float pixelsPerMeter=Screen.y/(2*Scene.x*clipPos.w);
    if (splash) {
        // A short fan leaves the same impact point as the incoming streak.
        head.xz-=velocity*(.09*age);
        head.y=roof+.014+.044*4*age*(1-age);
        o.pos=mul(float4(head,1),Camera);
        float2 size=float2(2,1)*min(9,pixelsPerMeter*(.026+.07*age));
        size=DefocusParticle(size,o.pos.w,o.strength);
        o.pos.xy+=(q-.5)*size*2*o.pos.w/Screen.xy;
        o.kind=3;
        o.color=WeatherColor(head,float3(0,1,0),false);
        return o;
    }
    float3 upstream=float3(-velocity.x,speed,-velocity.y);
    float3 axis=normalize(upstream);
    if (snow) {
        float tilt=seed*31+Scene.y*(1+phase);
        axis=normalize(float3(sin(tilt),.6,cos(tilt)));
    }
    o.color=WeatherColor(head,axis,snow);
    float3 trail=upstream*(snow?.009:lerp(.017,.039,phase));
    float4 tail=mul(float4(head+trail,1),Camera);
    if (tail.w<=.01) return o;
    float2 delta=(tail.xy/tail.w-clipPos.xy/clipPos.w)*Screen.xy*.5;
    float span=length(delta);
    float2 along=span>.001 ? delta/span : float2(0,1);
    float2 across=float2(along.y,-along.x);
    float diameter=clamp(pixelsPerMeter*lerp(.011,.026,seed),1.45,6);
    float width=snow ? diameter : clamp(1.18+.0025*pixelsPerMeter,1.3,3.2);
    float exposure=min(1,.052*Screen.y/max(span,.001));
    if (cruise && !snow) {
        // Integrate a shorter shutter with a soft limit instead of cutting
        // every close trail off at exactly the same screen-space length.
        float limit=Screen.y*lerp(.029,.049,Hash(float2(id,111)));
        float shutter=lerp(.64,.87,seed);
        float projected=span*shutter/limit;
        exposure=shutter*rsqrt(1+projected*projected);
        float illumination=max(o.color.r,max(o.color.g,o.color.b));
        o.strength*=lerp(.65,1,saturate(illumination*3));
    }
    float height=snow ? diameter+min(.75*diameter,span) : span*exposure;
    float2 footprint=DefocusParticle(float2(width,height),clipPos.w,o.strength);
    float2 offset=(q.x-.5)*across*footprint.x;
    o.pos=snow ? clipPos : lerp(clipPos,tail,q.y*exposure);
    offset+=(q.y-.5)*along*(snow ? footprint.y : footprint.y-height);
    o.pos.xy+=offset*2*o.pos.w/Screen.xy;
    o.kind=snow?1:0;
    o.strength*=lerp(.62,1,seed);
    if (snow) o.strength*=.86+.14*sin(Scene.y*3.7+phase*29);
    return o;
}
float4 WeatherPS(Particle p):SV_Target {
    float depth=SurfaceDepth(p.pos.xy);
    clip(depth-p.pos.z);
    float2 q=p.uv*2-1;
    float3 color=p.color;
    float a;
    if(p.kind==0) {
        float core=1-smoothstep(.03,1,abs(q.x));
        a=.38*core*smoothstep(0,.11,p.uv.y)*(1-p.uv.y*p.uv.y);
    } else if(p.kind==1) {
        float r2=dot(q,q);
        a=.87*(1-smoothstep(.09,1,r2));
    } else if(p.kind==3) {
        a=.46*(1-smoothstep(.04,.34,abs(q.y-.95*abs(q.x)+.57)))*(1-abs(q.x));
    } else if (p.kind>=4) {
        // The same cool sky and cloud attenuation as the whitewater below.
        float3 sky=lerp(float3(.22,.36,.62),float3(.73,.83,.91),Weather.w);
        color=sky*(1-.70*Weather.x-.23*Weather.z)+.62*Scene.z;
        float radial=saturate(1-dot(q,q));
        a=p.kind==4 ? .042*radial*radial : .54*radial;
    } else a=.43*(1-smoothstep(.1,1,dot(q,q)));
    // Soften particles as they meet the reconstructed surface, including
    // the actual displaced water rather than a horizontal sea-level plane.
    float gap=ViewDistance(depth)-ViewDistance(p.pos.z);
    a*=p.strength*smoothstep(0,.054,gap);
    // The SR depth texture excludes the strips. Only attenuate flakes and
    // drops behind the actual ink, leaving the holes between strokes open.
    [branch] if (BoardLighting.w>0 && SceneReconstructed()) {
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
    float eddies=.68*VolumeNoise(field)+.32*VolumeNoise(field*2.07+float3(7,3,11));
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
        float noise = .68 * VolumeNoise(field) + .32 * VolumeNoise(field * 2.31 + float3(7, 3, 11));
        float strands = lerp(.13, 1, smoothstep(.27, .77, noise));
        float dilution = smoothstep(0, .07, h) * (1 - smoothstep(.59, 1, h));
        density = source.Profile.z * dilution * core * core * strands;
    }
    return density;
}

// Integrate the phase function at each irradiance sample before interpolating
// along the plume. The original mean already contains the isotropic 1/(4*pi).
float3 SteamScattering(SteamEmitter source, float3 ray, float age) {
    float t = saturate(age) * 3;
    float3 value = 0;
    [unroll] for (uint k = 0; k < 4; k++) {
        float3 g = .38 * source.MeanDirection[k].xyz;
        float gg = dot(g, g);
        float phase = 1 + gg - 2 * dot(ray, g);
        value += source.Radiance[k].rgb * ((1 - gg) * rsqrt(phase * phase * phase) * saturate(1 - abs(t - k)));
    }
    return value * source.Radiance[0].w;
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
    // Local scattering follows the plume. The liner's light field is in hull space.
    float3 sourceRay = cruise ? mul((float3x3)HullToWorld, ray) : ray;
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
            float age = cruise ? densityPosition.x / volume.extent : densityPosition.y / source.PositionHeight.w;
            float3 light = sky + SteamScattering(source, sourceRay, age);
            float segmentTransmission = exp(-density * strength * stepLength);
            scattering += transmission * (1 - segmentTransmission) * light;
            transmission *= segmentTransmission;
        }
        samplePosition += ray * stepLength;
        densityPosition += densityRay*stepLength;
    }
    return float4(scattering, 1 - transmission);
}
