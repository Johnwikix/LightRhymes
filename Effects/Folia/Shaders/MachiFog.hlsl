// Single scattering at one sample per 4x4 trace pixels. Sample the
// influential part of each local light instead of marching the entire ray
// in fixed steps. This is deterministic even without temporal reconstruction.
float FogPhase(float cosine)
{
    const float g = .42;
    float d = 1 + g*g - 2*g*cosine;
    return (1-g*g) * rsqrt(d*d*d) / (4*Pi);
}

float FogDensity(float height)
{
    bool sea = OceanParams.z > 0;
    float scale = min(1, (sea ? 34 : 21) / max(FogFocus, .1));
    height = max(0, height);
    return FogAmount * scale * (.0035 + .009*exp(-height/16) + .016*exp(-height/(sea ? 3.3 : 1.8)));
}

float3 FogSun(float3 eye, float3 ray, float limit, float3 direction, float3 irradiance, float phase)
{
    if (!any(irradiance > 0)) return 0;
    float reach = min(limit, FogFocus + 14);
    float3 amount = 0;
    const uint steps = 12;
    [loop] for (uint i = 0; i < steps; i++)
    {
        float t = reach * (i + phase) / steps;
        float3 p = eye + ray * t;
        float density = FogDensity(p.y);
        float2 uv = frac(float2(.7548777, .5698403) * i + phase);
        float3 toDisk = FromLocal(CelestialCap(uv), direction);
        float unused;
        float3 light = LightTransmission(p, toDisk, 90, TransportRays, unused);
        amount += light * FogPhase(dot(ray, toDisk)) * density * exp(-density * t);
    }
    return irradiance * (amount * reach / steps);
}

#ifdef MACHI_FOG_CACHE
// Guard each aperture sample independently when filling the cache.
// MovingMask is an additional TLAS bit on all moving instances.
static const uint MovingMask = 16u;
static const uint FogCacheSlots = MACHI_FOG_CACHE;
static const uint FogCellStride = 2 + FogCacheSlots / 2;
bool MovingShadow(float3 p, float3 toLight, float distance, uint guards)
{
    float3 safe = float3(abs(toLight.x) < 1e-7 ? 1e-7 : toLight.x,
        abs(toLight.y) < 1e-7 ? 1e-7 : toLight.y, abs(toLight.z) < 1e-7 ? 1e-7 : toLight.z);
    float3 inv = rcp(safe);
    [loop] while (guards != 0)
    {
        uint actor = firstbitlow(guards) + 1;
        guards &= guards - 1;
        float3 a = (Instances[actor].guardMin.xyz - p) * inv;
        float3 b = (Instances[actor].guardMax.xyz - p) * inv;
        float3 lo = min(a, b), hi = max(a, b);
        float entry = max(max(lo.x, lo.y), max(lo.z, 0));
        float exit = min(min(hi.x, hi.y), min(hi.z, distance));
        if (entry <= exit) return true;
    }
    return false;
}
#endif

#ifdef MACHI_FOG_PANES
// No blocker distance is required for scattering. A single opaque hit
// blocks the segment. Accumulate up to two pane tints in traversal order,
// with the ordinary sorted trace for thicker stacks or touching surfaces.
float3 FogTransmittance(float3 origin, float3 direction, float limit, uint traceMask, out bool staticBlocker)
{
    staticBlocker = false;
    RayDesc ray = {origin, Epsilon, direction, limit};
    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES | RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> query;
    query.TraceRayInline(Scene, RAY_FLAG_NONE, traceMask, ray);
    uint count = 0, info = 0, second = 0;
    float paneT = 0;
    while (query.Proceed())
    {
        uint inst = query.CandidateInstanceID();
        uint tri = query.CandidatePrimitiveIndex();
        uint entry = TriangleInfo[(inst == 0 ? 0 : Instances[inst].firstIndex / 3) + tri];
        if (entry >= GlassTag && entry != OceanTag)
        {
            float t = query.CandidateTriangleRayT();
            if (count == 0)
            {
                info = entry;
                paneT = t;
            }
            else if (abs(t - paneT) <= 5 * Epsilon)
                count = 3;
            else
                second = entry;
            count++;
        }
        else if (!IsTransparentLyric(inst, tri, query.CandidateTriangleBarycentrics()))
            query.CommitNonOpaqueTriangleHit();
    }
    if (query.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
    {
        staticBlocker = query.CommittedInstanceID() == 0;
        return 0;
    }
    if (count == 0) return 1;
    if (count <= 2)
    {
        float3 filter = PaneFilter(info);
        if (count == 2) filter *= PaneFilter(second);
        return filter;
    }
    float unused;
    return LightTransmission(origin, direction, limit, traceMask, unused);
}
#endif

// The subset and checkerboard phase form a permutation of 0..7
// over every 4x2 footprint. FogScatter gives each pair the same weight
// on a continuous surface. Never rotate the pattern between frames.
uint FogSubset(uint2 cell)
{
    return ((cell.x & 1u) << 1) | ((cell.x ^ cell.y ^ (cell.x >> 1)) & 1u);
}

bool ClipHalfSpace(float3 o, float3 r, float3 n, float rhs, inout float nearT, inout float farT)
{
    float num = rhs - dot(o, n);
    float den = dot(r, n);
    if (abs(den) < 1e-7) return num >= 0;
    if (den > 0) farT = min(farT, num / den);
    else nearT = max(nearT, num / den);
    return nearT < farT;
}

bool ClipBeamFrustum(float3 eye, float3 ray, AnalyticEmitter light, inout float nearT, inout float farT)
{
    float3 axis = light.directionOuter.xyz;
    float3 right = normalize(cross(abs(axis.y) < .99 ? float3(0, 1, 0) : float3(1, 0, 0), axis));
    float3 up = cross(axis, right);
    float3 o = eye - light.positionRange.xyz;
    float pad = light.radius + .005;
    if (!ClipHalfSpace(o, ray, -axis, pad, nearT, farT)) return false;
    if (!ClipHalfSpace(o, ray, up - .75 * axis, 1.251 * pad, nearT, farT)) return false;
    if (!ClipHalfSpace(o, ray, right - 1.30 * axis, 1.641 * pad, nearT, farT)) return false;
    if (!ClipHalfSpace(o, ray, -right - 1.30 * axis, 1.641 * pad, nearT, farT)) return false;
    if (!ClipHalfSpace(o, ray, -up - 4.90 * axis, 5.001 * pad, nearT, farT)) return false;
    return true;
}

// Each component of work has one bit per sample. X requests traversal,
// Y records a clear static segment. Together they encode a cached result
// (00), current radiance with clear visibility (01), ordinary traversal
// (10) or testing moving actors only (11). Tinted panes keep their filter.
float3 FogLocal(float3 eye, float3 ray, float limit, uint fixture, AnalyticEmitter light, bool mesh,
                float center, float halfChord, float phase, uint subset, bool fill, uint2 work, out uint2 active, out float3 cached)
{
    active = 0;
    cached = 0;
    bool animated = (light.flags & 0x80000000u) != 0;
    float range = light.positionRange.w;
    float near = max(.1, center - halfChord);
    float far = min(limit, center + halfChord);
    if (far <= near) return 0;
    if (!mesh && (light.flags & AnalyticProfileMask) == 0 && light.directionOuter.w >= 0 &&
        !ClipHalfSpace(eye - light.positionRange.xyz, ray, -light.directionOuter.xyz, light.radius + .005, near, far))
        return 0;
    float3 radial = light.positionRange.xyz - eye - center * ray;
    // Integrate in angle around the fixture centre. The inverse-square
    // falloff uses the sampled point, so retain the full change of variables.
    float width = sqrt(dot(radial, radial) + max(.0001, light.area / Pi));
    float a = atan((near - center) / width);
    float stepAngle = (atan((far - center) / width) - a) / FogStrata;
    float3 energy = 0;
    // High sample counts retain the full per-cell integral. Changing
    // SamplesPerPixel also invalidates the stationary cache on the CPU.
    uint stride = SamplesPerPixel == 1 ? 8u : 1u;
    uint stratum = ((subset << 1) | (phase > .5 ? 1u : 0u)) ^ (fixture & 7u);
    [loop] for (uint block = 0; block < FogStrata / stride; block++)
    {
        // At 1 spp, integrate three groups of eight angular strata.
        // Permute within each group to vary the aperture coordinates
        // without dropping or repeating a stratum in the footprint.
        uint shift = block == 0 ? 0u : block == 1 ? 5u : 3u;
        uint i = stride == 1 ? block : 8 * block + (stratum ^ shift);
        uint bit = 1u << i;
        if (((work.x | work.y) & bit) == 0) continue;
        float offset = width * tan(a + (i + phase) * stepAngle);
        float along = center + offset;
        float3 p = eye + ray * along;
        FogSample lamp = ReadFogSample(fixture, light, mesh, i, phase);
        float3 delta = lamp.p - p;
        float r = length(delta);
        if (r < .01 || r >= range) continue;
        float3 toLight = delta / r;
        float falloff = saturate(1 - pow(r / range, 4));
        float3 normal = lamp.twoSided && dot(lamp.normal, -toLight) < 0 ? -lamp.normal : lamp.normal;
        float3 source = lamp.radiance;
        falloff *= falloff * BeamProfile(light, normal, -toLight, mesh);
        // A dark patch of a stationary lyric panel may light up next frame.
        if (falloff < .001 || (!any(source) && !(fill && animated))) continue;
        bool guarded = false;
        bool staticBlocker = false;
#ifdef MACHI_FOG_CACHE
        [branch] if (fill)
            guarded = MovingShadow(p, toLight, r, (light.flags & 0x7fffffffu) >> 3);
#endif
        float3 lightPath = 1;
        [branch] if ((work.x & bit) != 0)
        {
#ifdef MACHI_FOG_PANES
            uint mask = TransportRays;
#ifdef MACHI_FOG_CACHE
            if ((work.y & bit) != 0) mask = MovingMask;
#endif
            lightPath = FogTransmittance(p, toLight, r - Epsilon, mask, staticBlocker);
#else
            // Ocean samples share the lamp origin for coherent traversal.
            float unused;
            bool sea = OceanParams.z > 0;
            lightPath = LightTransmission(sea ? lamp.p : p, sea ? -toLight : toLight, r - Epsilon, TransportRays, unused);
#endif
        }
        if (fill)
        {
            if (staticBlocker || (!guarded && !any(lightPath))) continue;
            if (guarded || animated)
            {
                bool clear = all(lightPath == 1);
                if (clear) active.y |= bit;
                if (guarded || !clear) active.x |= bit;
            }
        }
        float density = FogDensity(p.y);
        float jacobian = (width * width + offset * offset) / max(r * r, light.area * .012);
        float3 contribution = source * lightPath * jacobian * falloff * FogPhase(dot(ray, toLight)) * density * exp(-density * (along + r));
        if (fill && !guarded && !animated) cached += contribution;
        else energy += contribution;
    }
    float weight = stride * stepAngle / width;
    cached *= weight;
    return energy * weight;
}

void IntegrateFog(uint2 cell)
{
    uint2 size = (uint2)SizeJitter.xy;
    if (any(cell*4>=size)) return;
    uint2 pixel = min(cell*4+2,size-1);
    float3 eye = RayBasis[3].xyz;
    // Scatter is composited after reconstruction. Anchor its rays to the
    // output camera so jitter cannot move a lamp or its blocker between cells.
    float3 eyeRay = WorldEyeRay(pixel, 0);
    float rayLength = length(eyeRay);
    float3 ray = eyeRay / rayLength;
    float depth;
    if (SkyHalfPixel > 0 && CenterPostDepth == 0)
    {
        float nearZ = RayBasis[2].w;
        Hit blocker = TracePrimarySurface(eye + nearZ * eyeRay, ray, (SunRadianceFar.w - nearZ) * rayLength);
        float oceanDistance;
        if (blocker.primitive != 0xffffffff)
            depth = nearZ + blocker.t / rayLength;
        else if (OceanParams.z > 0 && IntersectDistantOcean(eye, ray, oceanDistance))
            depth = min(oceanDistance / rayLength, SunRadianceFar.w);
        else
            depth = SunRadianceFar.w;
    }
    else
        depth = RayBasis[1].w/(Depth[pixel]+RayBasis[0].w);
    float limit = depth*rayLength;
    // Interleave the two halves of each stratum across adjacent cells.
    // The post filter combines both phases, so a moving shadow no longer
    // switches an entire neighbourhood at once. No frame history required.
    float phase = ((cell.x ^ cell.y) & 1) ? .75 : .25;
    uint subset = FogSubset(cell);
    float3 sum = FogSun(eye,ray,limit,SunDirectionFrame.xyz,SolarIrradiance,phase);
    sum += FogSun(eye,ray,limit,MoonDirection.xyz,LunarIrradiance,phase);
    uint analyticCount = (uint)AnalyticLightControl.x;
    float3 fixedLight = 0;
#ifdef MACHI_FOG_CACHE
    // One writer per cell. Every static value has an exact depth key.
    // Motion, changing weather and moving emitters use fresh integration.
    // Slots are consumed in light order by stationary, partially live
    // fixtures. Moving lamps and overflow recompute this cell's subset.
    uint slot = 0;
    uint2 pending = 0;
    uint cellAddress = FogCellOffset + FogCellStride * (cell.y * ((size.x + 3) / 4) + cell.x);
    uint4 mask = 0;
    bool reuse = false;
    [branch] if (FogReuse == 2)
    {
        uint4 entry = PrimaryHits[cellAddress];
        reuse = entry.w == asuint(depth);
        if (reuse)
        {
            fixedLight = asfloat(entry.xyz);
            mask = PrimaryHits[cellAddress + 1];
        }
    }
#endif
    [loop] for (uint i = 0; i < analyticCount + FogEmitterCount; i++)
    {
#ifdef MACHI_FOG_CACHE
        uint word = (i >> 5) & 3;
        uint flag = 1u << (i & 31);
        if (reuse && (mask[word] & flag) == 0) continue;
#endif
        AnalyticEmitter light = AnalyticLights[i];
        if (i < analyticCount && (light.flags & AnalyticProfileMask) != 0) continue;
#ifdef MACHI_FOG_CACHE
        // A moving emitter might be completely outside its range on the fill frame.
        if (FogReuse == 1 && (light.flags & 4u) != 0) mask[word] |= flag;
#endif
        float radius = light.positionRange.w + light.radius;
        float3 delta = light.positionRange.xyz - eye;
        float along = dot(delta, ray);
        float3 side = delta - along * ray;
        float d2 = dot(side, side);
        if (d2 >= radius * radius) continue;
        uint2 work = uint2((1u << FogStrata) - 1u, 0);
        bool fill = false;
#ifdef MACHI_FOG_CACHE
        bool stationary = (light.flags & 4u) == 0;
        fill = FogReuse == 1 && stationary;
        if (reuse && stationary && slot < FogCacheSlots)
        {
            uint4 pair = PrimaryHits[cellAddress + 2 + (slot >> 1)];
            work = (slot & 1u) != 0 ? pair.zw : pair.xy;
            slot++;
        }
#endif
        uint2 active;
        float3 cached;
        float3 value = FogLocal(eye, ray, limit, i, light, i >= analyticCount, along,
            sqrt(radius * radius - d2), phase, subset, fill, work, active, cached);
#ifdef MACHI_FOG_CACHE
        if (FogReuse == 1)
        {
            if (fill && !any(active))
            {
                fixedLight += cached;
                continue;
            }
            if (fill && slot < FogCacheSlots)
            {
                fixedLight += cached;
                if ((slot & 1u) != 0) PrimaryHits[cellAddress + 2 + (slot >> 1)] = uint4(pending, active);
                else pending = active;
                slot++;
            }
            else
            {
                // The next frame will recompute the entire fixture.
                value += cached;
            }
            mask[word] |= flag;
        }
#endif
        sum += value;
    }
#ifdef MACHI_FOG_CACHE
    if (FogReuse == 1)
    {
        PrimaryHits[cellAddress] = asuint(float4(fixedLight, depth));
        PrimaryHits[cellAddress + 1] = mask;
        if ((slot & 1u) != 0) PrimaryHits[cellAddress + 2 + (slot >> 1)] = uint4(pending, 0, 0);
    }
#endif
    FogLight[cell] = float4(min(sum + fixedLight, 24), depth);
}

float3 BeamFogLocal(float3 eye, float3 ray, float limit, uint fixture, AnalyticEmitter light,
                    float center, float halfChord, float phase, bool fill, out bool guarded)
{
    guarded = false;
    float range = light.positionRange.w;
    float near = max(.1, center - halfChord);
    float far = min(limit, center + halfChord);
    if (far <= near) return 0;
    if (!ClipBeamFrustum(eye, ray, light, near, far)) return 0;
    float3 radial = light.positionRange.xyz - eye - center * ray;
    float width = sqrt(dot(radial, radial) + max(.0001, light.area / Pi));
    float a = atan((near - center) / width);
    float stepAngle = (atan((far - center) / width) - a) / FogStrata;
    float minR2 = max(light.area * .012, .35 * light.radius * light.radius);
    float3 energy = 0;
    [loop] for (uint i = 0; i < FogStrata; i++)
    {
        float offset = width * tan(a + (i + phase) * stepAngle);
        float along = center + offset;
        float3 p = eye + ray * along;
        FogSample lamp = ReadFogSample(fixture, light, false, i, phase);
        float3 delta = lamp.p - p;
        float r2 = dot(delta, delta);
        float r = sqrt(r2);
        if (r < .01 || r >= range) continue;
        float3 toLight = delta / r;
        float falloff = saturate(1 - pow(r / range, 4));
        falloff *= falloff * BeamProfile(light, lamp.normal, -toLight, false);
        if (falloff < .001 || !any(lamp.radiance > 0)) continue;
        bool sampleGuarded = false;
#ifdef MACHI_FOG_CACHE
        [branch] if (fill)
            sampleGuarded = MovingShadow(p, toLight, r, (light.flags & 0x7fffffffu) >> 3);
#endif
        bool staticBlocker = false;
#ifdef MACHI_FOG_PANES
        float3 lightPath = FogTransmittance(p, toLight, r - Epsilon, TransportRays, staticBlocker);
#else
        float unused;
        float3 lightPath = LightTransmission(p, toLight, r - Epsilon, TransportRays, unused);
#endif
        if (staticBlocker) continue;
        if (sampleGuarded) guarded = true;
        if (!any(lightPath)) continue;
        float density = FogDensity(p.y);
        float jacobian = (width * width + offset * offset) / max(r2, minR2);
        energy += lamp.radiance * lightPath * jacobian * falloff * FogPhase(dot(ray, toLight)) * density * exp(-density * (along + r));
    }
    return energy * (stepAngle / width);
}

void IntegrateBeamFog(uint2 cell)
{
    uint2 size = (uint2)SizeJitter.xy;
    uint2 beamSize = (size + 1) / 2;
    if (any(cell >= beamSize)) return;
    uint2 pixel = min(cell * 2 + 1, size - 1);
    float3 eye = RayBasis[3].xyz;
    float3 eyeRay = WorldEyeRay(pixel, 0);
    float rayLength = length(eyeRay);
    float3 ray = eyeRay / rayLength;
    float depth;
    if (SkyHalfPixel > 0 && CenterPostDepth == 0)
    {
        float nearZ = RayBasis[2].w;
        Hit blocker = TracePrimarySurface(eye + nearZ * eyeRay, ray, (SunRadianceFar.w - nearZ) * rayLength);
        float oceanDistance;
        if (blocker.primitive != 0xffffffff)
            depth = nearZ + blocker.t / rayLength;
        else if (OceanParams.z > 0 && IntersectDistantOcean(eye, ray, oceanDistance))
            depth = min(oceanDistance / rayLength, SunRadianceFar.w);
        else
            depth = SunRadianceFar.w;
    }
    else
        depth = RayBasis[1].w / (Depth[pixel] + RayBasis[0].w);
    float limit = depth * rayLength;
    float phase = ((cell.x ^ cell.y) & 1) ? .75 : .25;
    uint analyticCount = (uint)AnalyticLightControl.x;
    float3 sum = 0;
    float3 fixedLight = 0;
#ifdef MACHI_FOG_CACHE
    uint beamFogOffset = FogCellOffset + FogCellStride * ((size.x + 3) / 4) * ((size.y + 3) / 4);
    uint beamAddress = beamFogOffset + cell.y * beamSize.x + cell.x;
    bool reuse = false;
    bool cellGuarded = false;
    [branch] if (FogReuse == 2)
    {
        uint4 entry = PrimaryHits[beamAddress];
        reuse = entry.w == asuint(depth);
        if (reuse) fixedLight = asfloat(entry.xyz);
    }
#endif
    [loop] for (uint i = 0; i < analyticCount; i++)
    {
        AnalyticEmitter light = AnalyticLights[i];
        if ((light.flags & AnalyticProfileMask) == 0) continue;
        bool fill = false;
#ifdef MACHI_FOG_CACHE
        bool stationary = (light.flags & 4u) == 0;
        if (reuse && stationary) continue;
        fill = FogReuse == 1 && stationary;
#endif
        float radius = light.positionRange.w + light.radius;
        float3 delta = light.positionRange.xyz - eye;
        float along = dot(delta, ray);
        float3 side = delta - along * ray;
        float d2 = dot(side, side);
        if (d2 >= radius * radius) continue;
        bool guarded = false;
        float3 value = BeamFogLocal(eye, ray, limit, i, light, along,
            sqrt(radius * radius - d2), phase, fill, guarded);
#ifdef MACHI_FOG_CACHE
        if (fill)
        {
            fixedLight += value;
            cellGuarded |= guarded;
        }
        else
#endif
            sum += value;
    }
#ifdef MACHI_FOG_CACHE
    if (FogReuse == 1)
        PrimaryHits[beamAddress] = cellGuarded ? uint4(0, 0, 0, 0xffffffffu) : asuint(float4(fixedLight, depth));
#endif
    BeamFogLight[cell] = float4(min(sum + fixedLight, 32), depth);
}
