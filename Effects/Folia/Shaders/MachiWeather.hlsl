// The trace and the post pass use separate constant buffers.
#define Lighting WeatherLighting
#define NeonPeakEnabled Scene.w
#define KowloonWindowLoudness WeatherLighting.x
#include "MachiEmission.hlsl"
#undef Lighting
#undef NeonPeakEnabled
#undef KowloonWindowLoudness

// Four nearby animated patches and four steady sources per cell.
// The grid is rigid in hull space on the cruise ship, in world space on land.
ByteAddressBuffer WeatherGrid : register(t5);
#ifdef WEATHER_INLINE
RaytracingAccelerationStructure WeatherGeometry : register(t11);
#endif

float WeatherVisibility(float3 world, float3 direction, float distance)
{
#ifdef WEATHER_INLINE
    // This is a visibility query against the existing model BLAS only.
    // Leave a margin at the source for recessed windows and their glazing.
    RayDesc ray = { world, .008, direction, distance };
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_FORCE_OPAQUE |
        RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
    query.TraceRayInline(WeatherGeometry, RAY_FLAG_NONE, 1, ray);
    query.Proceed();
    return query.CommittedStatus() == COMMITTED_NOTHING ? 1 : .18;
#else
    // DXR 1.0 uses the same baked roof planes as precipitation collisions.
    float3 p = SteamSunRadiance.w > .5 ? HullSpace(world) : world;
    float3 d = SteamSunRadiance.w > .5 ? mul((float3x3)HullToWorld, direction) : direction;
    if (abs(d.y) < .001) return 1;
    [unroll] for (int i = 0; i < 4; i++)
    {
        float t = (RoofY[i] - p.y) / d.y;
        float2 q = p.xz + d.xz * t;
        if (i < Precipitation.w && t > 0 && t < distance &&
            all(q > Roofs[i].xy) && all(q < Roofs[i].zw)) return .18;
    }
    return 1;
#endif
}

float3 WeatherEmission(uint material, float4 color, float2 controls, float3 normal, float3 offset)
{
    float gain = WeatherLighting.z;
    if (material == CruiseWindowMaterial)
        return CruiseWindowEmission(color.rgb * gain, (uint)controls.y >> CruiseWindowIdBits);
    if (material == SpectrumDisplayMaterial)
    {
        float u = dot(offset, float3(normal.z, 0, -normal.x)) / (controls.x * .91) + .5;
        uint column = min((uint)(saturate(u) * SpectrumColumns), SpectrumColumns - 1);
        float fill = Spectrum[column / 4][column % 4] * .2;
        // Integrate the filled height; gaps between the LED modules stay dark.
        return .49 * DisplayRadiance(column, (uint)color.w, fill);
    }
    if (material == KowloonWindowMaterial) return KowloonWindowEmission(color.w, WeatherLighting.x);
    if (material == 23)
    {
        float unused;
        return TidegateLightEmission(color, controls, unused);
    }
    if (material == 11 && SteamSunRadiance.w > .5 && controls.y >= 0)
        return TintCruiseNeon(color.rgb * gain, CruiseNeonColorShift[(uint)controls.y & NeonBandMask]);
    if (material == 12)
        return color.rgb * gain * lerp(.18, 1.9, step(.5, frac((controls.y - 6 * Scene.y) / 4)));
    return color.rgb * color.w * gain;
}

float3 LocalWeatherLight(float3 world, float3 p, out float3 direction)
{
    direction = 0;
    bool cruise = SteamSunRadiance.w > .5;
    int3 size = cruise ? int3(28, 11, 20) : int3(20, 8, 20);
    float3 pitch = cruise ? float3(1.5, 1.5, 2) : float3(2, 2, 2);
    int3 cell = (int3)floor((p + float3(20, 2, 20)) / pitch);
    bool inside = all(cell >= 0) && all(cell < size);
    uint base = ((cell.y * size.z + cell.z) * size.x + cell.x) * 32;
    float3 sum = 0;
    float strongest = 0, distance = 0;
    [loop] for (uint group = 0; group < (inside ? 2u : 0u); group++)
    {
        uint4 lamps = WeatherGrid.Load4(base + 16 * group);
        [loop] for (uint i = 0; i < 4; i++)
        {
            uint address = lamps[i];
            if (!address) break;
            float4 source = asfloat(WeatherGrid.Load4(address));
            float4 normal = asfloat(WeatherGrid.Load4(address + 16));
            uint material = (uint)normal.w;
            float3 delta = p - source.xyz;
            float2 controls = asfloat(WeatherGrid.Load2(address + 48));
            float3 offset = delta;
            if (material == SpectrumDisplayMaterial)
            {
                // Place the representative sample on the panel near the receiver.
                float3 right = float3(normal.z, 0, -normal.x);
                float halfWidth = controls.x * .455;
                delta -= right * clamp(dot(delta, right), -halfWidth, halfWidth);
            }
            float r2 = max(.0001, dot(delta, delta));
            float reach = material == 0 ? min(9, source.w) : 7;
            if (r2 >= reach * reach) continue;
            float3 outgoing = delta * rsqrt(r2);
            float cosine = dot(outgoing, normal.xyz);
            bool analytic = material == 0 && controls.y < 0;
            float projected = analytic ? 1 : cosine;
            if (material == 3 || material == 23) projected = max(.2, abs(projected));
            if (projected <= 0) continue;
            float4 color = asfloat(WeatherGrid.Load4(address + 32));
            float falloff = 1 - r2 / (reach * reach);
            float3 energy;
            if (material == 0)
            {
                float beam = controls.y > 0
                    ? WeatherLighting.y * HeadlightAttenuation(normal.xyz, outgoing, (uint)controls.y)
                    : WeatherLighting.z * (analytic && controls.x < 0 ? 1 : smoothstep(controls.x, color.w, cosine));
                energy = color.rgb * beam / (.12 + r2);
            }
            else
            {
                float area = min(6, source.w);
                energy = WeatherEmission(material, color, controls, normal.xyz, offset) * area / (.09 + .32 * area + r2);
            }
            energy *= projected * falloff * falloff;
            sum += energy;
            float weight = dot(energy, float3(.25,.6,.15));
            if (weight > strongest)
            {
                direction = -outgoing;
                strongest = weight;
                distance = sqrt(r2);
            }
        }
    }
    if (cruise) direction = mul(direction, (float3x3)HullToWorld);

    // Only the moving vehicle's two beams can cross cell boundaries.
    // Use the same profile and quartic range fade as AnalyticLighting.
    [loop] for (uint beam = 0; beam < (uint)WeatherLighting.w; beam++)
    {
        uint slot = 3 * beam;
        float4 source = WeatherBeams[slot];
        float3 delta = world - source.xyz;
        float r2 = dot(delta, delta);
        if (r2 <= .0001 || r2 >= source.w * source.w) continue;
        float4 aim = WeatherBeams[slot + 1];
        float3 outgoing = delta * rsqrt(r2);
        float cosine = dot(outgoing, aim.xyz);
        if (cosine <= .15) continue;
        float4 intensity = WeatherBeams[slot + 2];
        float ratio2 = r2 / (source.w * source.w);
        float fade = 1 - ratio2 * ratio2;
        float attenuation = cosine * HeadlightAttenuation(aim.xyz, outgoing, (uint)aim.w);
        float3 energy = intensity.rgb * WeatherLighting.y * attenuation * fade * fade / max(r2, intensity.w * .012);
        sum += energy;
        float weight = dot(energy, float3(.25,.6,.15));
        if (weight > strongest)
        {
            direction = -outgoing;
            strongest = weight;
            distance = sqrt(r2);
        }
    }
    // Use the dominant source to shadow the cluster. No traversal per lamp or pixel.
    [branch] if (strongest > .001 && distance > .24)
        sum *= WeatherVisibility(world, direction, distance - .20);
    return sum;
}

float WeatherPhase(float3 light, float3 eye, float3 axis, bool snow)
{
    float back = saturate(-dot(eye, light));
    if (snow)
    {
        // Diffuse reflection on both faces, plus light passing through the flake.
        return .53 + .47 * abs(dot(axis, light)) + .62 * back * back;
    }
    // Approximate specular reflection off a cylinder aligned with the streak.
    float alignment = dot(axis, eye + light);
    return .32 + 1.4 * exp2(-9 * alignment * alignment) + .65 * back * back;
}

float3 WeatherColor(float3 world, float3 axis, bool snow)
{
    float3 eye = normalize(RayBasis[3].xyz - world);
    float3 localDirection;
    float3 local = LocalWeatherLight(world, SteamSunRadiance.w > .5 ? HullSpace(world) : world, localDirection);
    local *= WeatherPhase(localDirection, eye, axis, snow);
    // Retain a soft shoulder for close lights, preserving their hue and HDR range.
    local *= 2.8 / (1 + .65 * max(local.r, max(local.g, local.b)));
    float3 sun = SteamSunRadiance.rgb;
    float3 moon = SteamMoonRadiance.rgb;
    float3 direction = any(sun > 0) ? SteamSunDirection.xyz : SteamMoonDirection.xyz;
    // Overcast nights have no celestial disk. Test the sky above the particle
    // for cloud flashes and ambient occlusion instead.
    if (!any(sun + moon > 0)) direction = float3(0,1,0);
    float sky = WeatherVisibility(world, direction, 60);
    float3 direct = sun * WeatherPhase(SteamSunDirection.xyz, eye, axis, snow)
        + moon * WeatherPhase(SteamMoonDirection.xyz, eye, axis, snow);
    float3 flash = float3(.58,.69,1) * Scene.z * 2.6;
    float3 ambient = SteamAmbient * lerp(3.1, 1.25, Weather.w);
    float3 color = ambient * (.28 + .72 * sky) + sky * (.32 * direct + flash) + local;
    return color * (snow ? 1.19 : .92);
}
