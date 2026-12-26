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
    if (cruise) return horizon * lerp(1.78, .84, daylight);
    // Keep night aerial inscattering below the skyline horizon so distant
    // unlit facades stay darker than the open sky behind them.
    float3 night = horizon * lerp(.48, .68, fog);
    return lerp(night, horizon * (.61 * (1 - .20 * fog)), daylight);
}

// Angular lighting shared by visible sky and the water reflection lobe.
// Integrate the lunar aureole over the reflected cone.
// The solar/lunar discs themselves are sampled separately by the tracer.
float3 OceanMoonHalo(float3 ray, float3 moonDir, float3 moon, float radius) {
    float spread = radius * radius;
    float distanceSq = max(0, 2 - 2 * dot(ray, moonDir));
    float halo = .003 / (.003 + distanceSq + spread)
        + .00027 / (.00028 + distanceSq + spread);
    return moon * halo * .83;
}

float LunarBasin(float2 p, float2 center, float2 radius)
{
    float2 delta = (p - center) / radius;
    return 1 - smoothstep(.63, 1.32, dot(delta, delta));
}

// The apparent angular extent also drives the shadow cones. Paint the
// low-albedo maria on that sphere; at a wide angle only the large seas
// survive the pixel filter. The crater ejecta fade into the highlands.
float3 MoonRegolith(float3 direction, float3 axis, float halfPixel)
{
    float3 east = normalize(cross(axis, abs(axis.y) < .98 ? float3(0,1,0) : float3(1,0,0)));
    float3 north = cross(east, axis);
    float2 xy = float2(dot(direction, east), dot(direction, north)) / sin(MachiCelestialRadius);
    float z = sqrt(saturate(1 - dot(xy, xy)));
    float footprint = halfPixel / MachiCelestialRadius;
    float detail = 1 - smoothstep(.025, .12, footprint);
    float2 p = float2(.951 * xy.x - .309 * xy.y, .309 * xy.x + .951 * xy.y);
    float2 warp = float2(CloudNoise(8 * p, 63), CloudNoise(11 * p + 27, 63)) - .5;
    float2 q = p + .18 * warp;
    float basalt = max(LunarBasin(q,float2(-.57,.16),float2(.28,.41)),
                       LunarBasin(q,float2(-.23,.51),float2(.29,.233)));
    basalt = max(basalt,LunarBasin(q,float2(.25,.40),float2(.167,.174)));
    basalt = max(basalt,LunarBasin(q,float2(.45,.17),float2(.214,.157)));
    basalt = max(basalt,LunarBasin(q,float2(.76,.30),float2(.094,.104)));
    basalt = max(basalt,LunarBasin(q,float2(.69,-.12),float2(.114,.16)));
    basalt = max(basalt,LunarBasin(q,float2(-.21,-.23),float2(.23,.16)));
    float2 ejecta = p - float2(-.123,-.665);
    float rim = (1 - smoothstep(.02,.054,length(ejecta)))
        + .31 * pow(abs(sin(13 * atan2(ejecta.y, ejecta.x + 1e-5))),12) * exp(-length(ejecta) * 3);
    float grit = CloudNoise(41 * p + .31 * warp, 255) - .5;
    float value = (1.10 - .54 * basalt + .23 * warp.x + detail * (.32 * grit + .61 * rim));
    return float3(1.36,1.14,.95) * value * (.58 + .42 * z);
}

// Three-dimensional periodic noise. A complete hour of advection shifts
// each octave by its exact lattice period, including the self-shadow rays.
float CloudCell(int3 cell, uint mask)
{
    uint3 p = asuint(cell) & mask;
    return CloudHash(p.xy + p.z * uint2(1103, 5239));
}

float CloudField(float3 p, uint mask)
{
    int3 i = (int3)floor(p);
    float3 f = frac(p);
    float3 t = f * f * (3 - 2 * f);
    float a = lerp(CloudCell(i, mask), CloudCell(i + int3(1,0,0), mask), t.x);
    float b = lerp(CloudCell(i + int3(0,1,0), mask), CloudCell(i + int3(1,1,0), mask), t.x);
    float c = lerp(CloudCell(i + int3(0,0,1), mask), CloudCell(i + int3(1,0,1), mask), t.x);
    float d = lerp(CloudCell(i + int3(0,1,1), mask), CloudCell(i + 1, mask), t.x);
    return lerp(lerp(a,b,t.y),lerp(c,d,t.y),t.z);
}

float CloudBank(float3 p, float height, float overcast, bool coarse)
{
    float2 span = p.xz;
    float weather = CloudNoise(span * .5 + float2(7.1,3.8),31);
    float mass = CloudField(p,63);
    float3 q = p + float3(-.16,.34,.25) * mass;
    float lobes = CloudField(q * 2 + float3(17.2,.71,3.3),127);
    float top = .56 + .41 * mass;
    float profile = smoothstep(0, .22, height) * (1 - smoothstep(top - .36, top, height));
    float threshold = (.538 - .138 * overcast) + .073 * (1 - profile);
    float baseField = .27 * weather + .27 * mass + .21 * lobes;
    if (profile <= 0 || baseField + (coarse ? .20 : .25) <= threshold) return 0;
    float rolls = CloudField(q * 4 + float3(2.4,19.4,.8),255);
    float wisps = .5;
    [branch] if (!coarse)
        wisps = .65 * CloudField(q * 8 + .51 * rolls,511)
            + .35 * CloudField(q * 16 + float3(.4,.2,.87),1023);
    float field = baseField + .15 * rolls + .10 * wisps;
    float density = saturate((field - threshold) * 7);
    return profile * density;
}

// Thin upper-level ice clouds are visible through breaks in the lower deck.
// The anisotropy comes from wind shear, with very little optical thickness.
float3 HighCloud(float3 ray, float3 sky, float3 horizon, float3 sunDir, float3 sun,
    float3 moonDir, float3 moon, float time)
{
    float2 p = ray.xz / sqrt(ray.y * ray.y + .006);
    p = float2(1.7 * p.x - .44 * p.y, .46 * p.x + 1.07 * p.y);
    p += float2(64 * time / 3600, 9.73);
    float broad = CloudNoise(p,63);
    float2 warp = float2(CloudNoise(2*p+4.32,127),CloudNoise(2*p-7.25,127));
    p += .51 * warp;
    p.y += .21 * sin(4.2 * (p.x - 64 * time / 3600));
    float wisp = .38 * CloudNoise(p * float2(2,4),127)
        + .28 * CloudNoise(p * float2(4,8) + .49,255)
        + .19 * CloudNoise(p * float2(8,16) + 7.1,511)
        + .10 * CloudNoise(p * float2(16,32),1023)
        + .05 * CloudNoise(p * float2(32,64),2047);
    float density = smoothstep(.46,.75,.34*broad + .66*wisp) * smoothstep(.032,.126,ray.y);
    float phase = pow(saturate(dot(ray, moonDir)),32);
    float3 color = 1.14 * horizon + .105 * sun * pow(saturate(dot(ray, sunDir)), 12)
        + (.098 + .37 * phase) * moon;
    return lerp(sky, color, .42 * density);
}

// Diffuse skylight leaking through the lower deck. The same broad field
// modulates overcast reflections, filtered to the rough water's cone.
float CloudDeckLight(float3 eye, float3 ray, float time, float spread)
{
    // Diffuse light arrives from a broad range of elevations. Project on
    // a curved dome to avoid thin, stretched bands at grazing angles.
    float extent = rcp(.39 + max(0, ray.y));
    float2 span = eye.xz * .001 + ray.xz * (extent * 2.4);
    span += float2(32 * time / 3600, 11.7);
    float broad = CloudNoise(span + float2(7.1, 3.8), 31);
    float rolls = CloudNoise(span * 2 + 1.83 * broad, 63);
    float ripple = CloudNoise(span * 4 + 1.6 * rolls, 127);
    float footprint = spread * extent * extent;
    float banks = (.5 - broad) / (1 + footprint);
    float detail = (.5 - rolls) / (1 + 4 * footprint) + .48 * (.5 - ripple) / (1 + 8 * footprint);
    return 1 + (.74 * banks + .52 * detail) * smoothstep(.015, .10, ray.y);
}

float3 CloudRadiance(float3 eye, float3 ray, float3 sky, float3 horizon, float3 zenith,
    float3 sunDir, float3 sun, float3 moonDir, float3 moon, float4 weather, float time, bool cruise, out float cloud)
{
    cloud = 0;
    if (ray.y < .012) return sky;
    sky = HighCloud(ray, sky, horizon, sunDir, sun, moonDir, moon, time);
    float overcast = saturate(max(max(weather.x, weather.y * .83), weather.z));
    float daylight = weather.w;
    float3 key = any(sun > 0) ? sunDir : moonDir;
    float alignment = saturate(dot(key, ray));
    float corona = .015 / (.016 + 2 * (1 - alignment));
    float3 ambient = lerp(zenith, horizon, .55);
    float3 keyLight = sun * (.12 + .62 * corona) + moon * (.19 + 1.26 * corona);
    // Horizontal distance is in kilometres. Curvature bounds the slant
    // path at the horizon. The 310 m deep deck starts at 1.12 km.
    float grazing = sqrt(ray.y * ray.y + .0021);
    float3 drift = float3(64 * time / 3600, 0, 11.7);
    float3 scale = float3(1.93, 4.7, 2.78);
    float3 base = float3(eye.x * .001, 0, eye.z * .001) + ray * ((1.12 - eye.y * .001) / grazing);
    base.y = 1.12;
    float3 path = float3(ray.x / grazing, 1, ray.z / grazing) * .31;
    float deckLight = 1;
    [branch] if (overcast > .4)
        deckLight = lerp(1, CloudDeckLight(eye, ray, time, 0), smoothstep(.4, 1, overcast));
    float3 underlight = cruise ? float3(.009,.0045,.0034) : float3(.006,.0055,.0067);
    float3 sum = 0;
    float throughput = 1;
    // At low elevation the short axis of a cloud lobe is crossed in
    // very few vertical steps. Keep the ray spacing below the lobe width.
    uint layers = (uint)clamp(20 / grazing, 32, 132);
    [loop] for (uint i = 0; i < layers; ++i)
    {
        float h = (i + .5) / layers;
        float3 p = (base + h * path) * scale + drift;
        float density = CloudBank(p, h, overcast, false);
        if (density < .002) continue;
        float shadow = 0;
        float stepSize = .037;
        float distance = 0;
        [loop] for (uint j = 0; j < 5; j++)
        {
            float sampleAt = distance + .5 * stepSize;
            float sampleHeight = h + key.y * (sampleAt / .31);
            if (sampleHeight > 1 || sampleHeight < 0) break;
            shadow += stepSize * CloudBank(p + key * sampleAt * scale, sampleHeight, overcast, true);
            distance += stepSize;
            stepSize *= 1.81;
        }
        // A narrow silver edge from single scattering plus a softer multiple
        // scattering lobe. The cloud base receives warm light from below.
        float visibility = .78 * exp(-28 * shadow) + .22 * exp(-6 * shadow);
        float3 indirect = ambient * lerp(.41,1.16,h)
            + (1 - daylight) * underlight * (1 - h);
        float3 lighting = deckLight * indirect + visibility * keyLight;
        float alpha = 1 - exp(-density * (5.6 / (layers * grazing)));
        sum += throughput * alpha * lighting;
        throughput *= 1 - alpha;
        if (throughput < .005) break;
    }
    float fade = smoothstep(.012,.105,ray.y);
    cloud = fade * (1 - throughput);
    return sky * (1 - cloud) + sum * fade;
}

// Keep lightning at frame rate even when the reflected cloud deck is interleaved.
float3 SkyVeil(float3 sky, float cloud, float elevation, float3 horizon, float4 weather, float flash, bool cruise)
{
    sky += float3(.58,.69,1) * flash * (.18 + 1.1 * cloud);
    float nearHorizon = 1 - smoothstep(.015, .36, max(elevation, 0));
    return lerp(sky, MachiMist(horizon, weather.w, weather.z, cruise), weather.z * lerp(.18, 1, nearHorizon));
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
    sky += MachiVisibleDiskRadiance(sun, 6, 12) * disk.x;
    [branch] if (disk.y > 0 && any(moon > 0))
        sky += MachiVisibleDiskRadiance(moon, 160, 4) * disk.y * MoonRegolith(direction, moonDir, halfPixel);
    float cloud;
    sky = CloudRadiance(eye,direction,sky,horizon,zenith,sunDir,sun,moonDir,moon,weather,time,cruise,cloud);

    float stars = (1 - max(max(weather.x,weather.y),haze)) * (1 - smoothstep(.05,.35,daylight)) * (1 - cloud);
    [branch] if (stars > .001 && direction.y > .08) {
        // Angular coordinates prevent stars stretching into vertical streaks
        // where the horizontal projection becomes singular at the horizon.
        float2 grid = float2(atan2(direction.z, direction.x) * (1536 / 6.2831853),
            asin(clamp(direction.y, -1, 1)) * 244);
        float2 cell = floor(grid);
        float seed = MachiStarHash(cell);
        float2 at = .25 + .5 * float2(MachiStarHash(cell + 3.7), MachiStarHash(cell + 9.1));
        float radius = max(.082, halfPixel * 360);
        float dist = length((frac(grid) - at) * float2(max(.2, length(direction.xz)), 1));
        float star = step(.986,seed) * exp(-dist * dist / (radius * radius)) * min(1, .013 / (radius * radius));
        sky += float3(.85,.9,1) * star * stars * smoothstep(.07,.21,direction.y) * .62;
    }

    if (cruise) {
        sky += OceanMoonHalo(direction,moonDir,moon,halfPixel) * (1 - .67*cloud);
    }
    return SkyVeil(sky, cloud, direction.y, horizon, weather, flash, cruise);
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
    float background=max(0, reach-focus);
    // The layer close to the road is denser than the air over the roofs.
    // Additional range haze starts behind the subject. Rain and ground
    // mist still integrate along the real ray below, including the foreground.
    float urbanHaze = lerp(.0052, .0065, daylight) * lerp(1, .71, smoothstep(3, 32, h1));
    float opticalDepth = cruise ? 0 : urbanHaze * background;
    // Clear air uses only the weak background aerosol term. At sea
    // long-range atmospheric extinction is integrated by the horizon pass.
    float aerosol=(1-daylight)*(1-fog)*(cruise?.026:.063);
    float visiblePath=min(reach,cruise?34:21);
    opticalDepth+=aerosol*visiblePath*(.0035+.009*MeanDensity(h0,h1,16)
        +.016*MeanDensity(h0,h1,cruise?3.3:1.8));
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
