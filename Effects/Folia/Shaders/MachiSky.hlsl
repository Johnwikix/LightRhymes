// Directional sky for the open ocean. Both the trace and the atmosphere use
// the same horizon and zenith colours.
static const float MachiSkyPower = .52;
static const float MachiCelestialRadius = .526 * 3.14159265 / 360;
static const float MachiDiskRadianceScale = 1 / (3.14159265 * sin(MachiCelestialRadius) * sin(MachiCelestialRadius));

float3 MachiVisibleDiskRadiance(float3 irradiance, float scale, float limit)
{
    float peak = max(irradiance.r, max(irradiance.g, irradiance.b));
    return irradiance * min(scale, limit / max(peak, 1e-6));
}

float3 MachiVisibleCelestialDisks(float3 sun, float3 moon, float2 coverage)
{
    // The visible disks map into the camera's exposure and glare range. Lighting and
    // mirror paths still use the physical disk radiance in the tracer.
    return MachiVisibleDiskRadiance(sun, 6, 12) * coverage.x
        + MachiVisibleDiskRadiance(moon, 160, 4) * coverage.y;
}

float3 MachiSkyGradient(float3 direction, float3 horizon, float3 zenith)
{
    return lerp(horizon, zenith, pow(saturate(direction.y), MachiSkyPower));
}

static const float OceanSkyFalloff = .20;
static const float OceanSkyFloor = .32;

float3 MachiOceanSkyLobe(float elevation, float radius, float3 horizon, float3 zenith)
{
    // Average both sides of the reflected horizon over the roughness lobe.
    float2 bounds = elevation + float2(-radius, radius);
    float2 ramp = saturate(1 + bounds / OceanSkyFalloff);
    float2 lowerIntegral = OceanSkyFloor * bounds + (1 - OceanSkyFloor)
        * (.5 * OceanSkyFalloff * ramp * ramp + max(0, bounds));
    float2 upperIntegral = pow(saturate(bounds), 1 + MachiSkyPower) / (1 + MachiSkyPower)
        + max(0, bounds - 1);
    float2 average = float2(lowerIntegral.y - lowerIntegral.x, upperIntegral.y - upperIntegral.x) / (2 * radius);
    return horizon * average.x + (zenith - horizon) * average.y;
}

float CloudHash(uint2 cell) {
    uint bits = cell.x * 0x6d2b79f5u + cell.y * 0x9e3779b9u;
    bits ^= bits >> 16;
    bits *= 0x7feb352du;
    bits ^= bits >> 15;
    return (bits >> 8) * (1.0 / 16777216.0);
}
float CloudNoise(float2 p, uint mask) {
    uint2 cell = (uint2)(int2)floor(p);
    float2 t = frac(p);
    t = t * t * (3 - 2 * t);
    return lerp(lerp(CloudHash(cell & mask), CloudHash((cell + uint2(1,0)) & mask), t.x),
                lerp(CloudHash((cell + uint2(0,1)) & mask), CloudHash((cell + 1) & mask), t.x), t.y);
}
float MachiStarHash(float2 p) {
    return frac(sin(dot(p,float2(127.1,311.7)))*43758.5453123);
}

float3 MachiMist(float3 horizon, float daylight, float fog, bool cruise) {
    float3 mist=horizon*lerp(1.78,cruise?.84:.61,daylight);
    if (!cruise) mist=mist*(1-.20*daylight*fog)+float3(.012,.022,.037)*(1-daylight);
    return mist;
}

// Primary misses before temporal reconstruction and the native post pass
// share this sky. Weather contains rain, snow, fog and daylight in order.
float3 SkyAtmosphere(float3 eye, float3 direction, float3 horizon, float3 zenith,
    float3 sunDir, float3 sun, float3 moonDir, float3 moon, float4 weather,
    float time, float flash, float halfPixel, bool cruise) {
    float haze = weather.z;
    float daylight = weather.w;
    float3 sky = MachiSkyGradient(direction, horizon, zenith);

    // Use an angular footprint for the small sun and moon disks at the output resolution.
    float nearEdge = max(0, MachiCelestialRadius - halfPixel);
    float farEdge = MachiCelestialRadius + halfPixel;
    float2 cosineDistance = 1 - float2(dot(direction, sunDir), dot(direction, moonDir));
    float2 disk = 1 - smoothstep(.5 * nearEdge * nearEdge, .5 * farEdge * farEdge, cosineDistance);
    sky += MachiVisibleCelestialDisks(sun,moon,disk);

    float cloud = 0;
    float cloudHeight = smoothstep(0,.125,direction.y);
    [branch] if (cloudHeight > 0) {
        // A distant layer in world directions. The bounded denominator limits
        // the grazing-angle footprint and avoids an azimuth seam.
        float2 p = direction.xz * float2(2.7,5.3) / (.17 + .83 * direction.y);
        p += eye.xz * .001 + float2(time * (64.0 / 3600.0),11);
        // Every octave repeats after the same 64-cell wind cycle.
        float broad = CloudNoise(p,63);
        p += .29 * float2(broad, CloudNoise(p + 7.4,63));
        float density = .44 * broad
                      + .25 * CloudNoise(p * 2 + float2(3.4,7.7),127)
                      + .16 * CloudNoise(p * 4 + float2(9.2,4.6),255)
                      + .10 * CloudNoise(p * 8 + 2.7,511)
                      + .05 * CloudNoise(p * 16,1023);
        float overcast = max(max(weather.x,weather.y * .78),haze);
        float edge = lerp(.46,.31,overcast);
        float body = smoothstep(edge,edge + .19,density);
        cloud = body * cloudHeight * lerp(.81,.95,overcast);
        // Light penetrates the thin windward edge. Thicker banks present
        // their darker underside to the camera.
        float rim = smoothstep(edge,edge + .11,density);
        float lit = rim * (1 - .74 * smoothstep(.55,.78,density));
        float3 nightCloud = horizon * lerp(.31,1.17,lit);
        float3 dayCloud = lerp(horizon * .48, horizon * .99 + .22,lit);
        float3 silver = sun * pow(saturate(dot(direction, sunDir)), 10)
            + moon * pow(saturate(dot(direction, moonDir)), 10);
        float3 radiance = lerp(nightCloud,dayCloud,daylight) + silver * (.018 * lit);
        sky = lerp(sky,radiance,cloud);
    }

    float stars = (1 - max(max(weather.x,weather.y),haze)) * (1 - smoothstep(.05,.35,daylight)) * (1 - cloud);
    [branch] if (stars > .001 && direction.y > .08) {
        float2 grid = direction.xz * 221;
        float2 cell = floor(grid);
        float seed = MachiStarHash(cell);
        float2 starAt = .25 + .5 * float2(MachiStarHash(cell + 3.7),MachiStarHash(cell + 9.1));
        float star = step(.992,seed) * (1 - smoothstep(0,.21,length(frac(grid) - starAt)));
        sky += float3(.85,.9,1) * star * stars * smoothstep(.08,.32,direction.y) * .7;
    }

    sky += float3(.58,.69,1) * flash * (.18 + 1.1 * cloud);
    float nearHorizon=1-smoothstep(.015,.36,max(direction.y,0));
    return lerp(sky,MachiMist(horizon,daylight,haze,cruise),haze*lerp(.18,1,nearHorizon));
}

// Mean density of an exponential height layer along a straight ray. At
// grazing incidence the midpoint limit avoids subtracting equal densities.
float MeanDensity(float h0, float h1, float height) {
    float delta=abs(h1-h0)/height;
    float integral=(1-exp(-delta))/max(delta,.001);
    return exp(-min(h0,h1)/height)*(delta<.01 ? 1-.5*delta : integral);
}

// Wind advects broad banks across the line of sight. Integer lattice hashes
// give the same value on both sides of a cell boundary. Filter out banks the
// ray crosses completely rather than projecting a tiled mask onto the water.
float FogBanks(float3 eye,float3 ray,float reach,float2 drift) {
    float2 origin=(eye.xz+drift)*.09;
    float2 span=ray.xz*reach*.09;
    float2 mid=origin+.5*span;
    float broad=CloudNoise(mid-.29*span,1023)+CloudNoise(mid+.29*span,1023)-1;
    float detail=CloudNoise(mid*2.7+3.17,1023)-.5;
    float cells=length(span);
    return 1+.54*broad/(1+.17*cells)+.33*detail/(1+.8*cells);
}

float MachiTransmission(float3 eye,float3 direction,float reach,float focus,bool cruise,
    float h0,float h1,float2 drift,float4 weather) {
    float rain=weather.x, snow=weather.y, fog=weather.z, daylight=weather.w;
    float opticalDepth=cruise ? 0 : .006*max(0,reach-focus);
    [branch] if (fog+rain+snow>.0001) {
        // Scale visibility for long-lens dolly shots without moving a layer
        // boundary through the scene. The high layer remains above rooftops.
        float scale=min(1,(cruise?34:21)/max(focus,.1));
        float banks=FogBanks(eye,direction,reach,drift);
        float low=MeanDensity(h0,h1,cruise?3.3:1.8);
        float high=MeanDensity(h0,h1,16);
        // Bright diffuse sky light can bury the unlit lettering. Give the
        // foreground clearer air, with the full optical slope beyond the set.
        float foreground=min(1,1.18*focus/max(.1,reach));
        float volume=fog*(1-daylight*foreground*(cruise?.78:.64));
        float density=volume*(.0035+.009*high+.016*low*banks)
            + rain*(.0012*high+.0036*low*banks)+snow*(.0038*high+.0024*low);
        opticalDepth+=reach*scale*density;
    }
    return exp(-opticalDepth);
}
