#include "NRD.hlsli"
#include "MachiDxrCamera.hlsl"
#include "Microfacet.hlsli"
#include "NoiseAndSequences.hlsli"

#if defined(MACHI_SOLID_RR) || defined(MACHI_RR_ONE)
// Specialize after the camera declaration so the shared constant buffer keeps its layout.
#define TraceGuideMode 3.0f
#define RestirMode 0u
#define SamplesPerPixel 1u
#define ShadowLight 0u
#elif defined(MACHI_RAW_SR_ONE)
#define TraceGuideMode 2.0f
#define RestirMode 0u
#define SamplesPerPixel 1u
#define ShadowLight 0u
#elif defined(MACHI_NRD_SR_ONE)
#define TraceGuideMode 4.0f
#define SamplesPerPixel 1u
#endif

#ifdef MACHI_LAND
// Selected only with no ocean triangles and a zero ocean parameter vector.
#define OceanParams float4(0, 0, 0, 0)
#endif

// Fold the disk sampling and all associated paths out of kernels dispatched
// with two black sources. Ambient sky, lightning and local lights stay live.
#ifdef MACHI_NO_DISKS
static const float3 SolarIrradiance = 0, LunarIrradiance = 0;
#else
#define SolarIrradiance SunRadianceFar.rgb
#define LunarIrradiance MoonRadiance.rgb
#endif

struct Vertex { float4 positionMaterial, color, normalU, v; };
struct Hit { float t; uint primitive; float2 bary; uint instance; };
struct Surface
{
    float3 p, previousP, n, previousNormal, face, base, emission;
    float roughness, metal, coatRoughness, waterRoughness, wetCoverage, neonPeak, foam;
    uint material, entering;
    bool reflectsSky;
};
struct Plane
{
    bool cachedIndirect;
    float3 position, previousPosition, normal, color, deterministic;
    float3 albedo, specularAlbedo, materialFactor;
    float hitDistance, roughness;
};

RaytracingAccelerationStructure Scene : register(t0);
// PointData and FinishData are two uint4s each. The upper 26 bits of a
// point tag address the attributes directly, preserving float32 precision.
StructuredBuffer<uint4> Vertices : register(t1);

Vertex ReadVertex(uint index)
{
    uint4 xyzTag = Vertices[2 * index];
    uint attributes = (xyzTag.w >> 6) * 2;
    Vertex v;
    v.positionMaterial = float4(asfloat(xyzTag.xyz), xyzTag.w & 63);
    v.normalU = asfloat(Vertices[2 * index + 1]);
    v.color = asfloat(Vertices[attributes]);
    v.v = asfloat(Vertices[attributes + 1]);
    return v;
}

StructuredBuffer<uint> Indices : register(t2);
Texture2D<float4> Lyrics : register(t3);
Texture2D<float4> Sign : register(t4);
struct SceneInstance
{
    row_major float4x4 current;
    row_major float4x4 previous;
    uint firstIndex;
    uint visible;
    uint2 padding;
    float4 guardMin, guardMax;
};
struct SceneEmitter { uint instance, primitive, alias; float threshold, areaPdf; };
static const uint AnalyticProfileMask = 3u;
struct AnalyticEmitter
{
    float4 positionRange, directionOuter, radianceInner;
    uint firstFace, faceCount;
    float radius, area;
    uint alias;
    float threshold, probability;
    uint flags;
};
StructuredBuffer<SceneInstance> Instances : register(t5);
StructuredBuffer<SceneEmitter> Emitters : register(t6);
// Exactly one word per triangle. See InitializeEmitters. A non-negative
// float is an area PDF. Tagged triangles are never selected as emitters.
StructuredBuffer<uint> TriangleInfo : register(t7);
static const uint GlassTag = 0x80000000u;
static const uint PoolTag  = 0xc0000000u;
static const uint OceanTag = 0xe0000000u;
StructuredBuffer<AnalyticEmitter> AnalyticLights : register(t8);
struct BeamFace
{
    float3 origin;
    uint instance;
    float3 u;
    uint alias;
    float3 v;
    float threshold;
};
StructuredBuffer<BeamFace> BeamFaces : register(t11);
Texture2D<float4> ReflectionSky : register(t12);
SamplerState SkyWrap : register(s2);
SamplerState LinearClamp : register(s0);
RWTexture2D<float4> Diffuse : register(u0);
RWTexture2D<float4> DiffuseSh : register(u1);
RWTexture2D<float4> Specular : register(u2);
RWTexture2D<float4> SpecularSh : register(u3);
RWTexture2D<float4> Normal : register(u4);
RWTexture2D<float> ViewZ : register(u5);
RWTexture2D<float2> Motion : register(u6);
RWTexture2D<float4> DiffuseFactor : register(u7);
RWTexture2D<float4> SpecularFactor : register(u8);
RWTexture2D<float4> Deterministic : register(u9);
RWTexture2D<float4> Reflection : register(u10);
RWTexture2D<float4> ReflectionNormal : register(u11);
RWTexture2D<float> ReflectionZ : register(u12);
RWTexture2D<float2> ReflectionMotion : register(u13);
RWTexture2D<float4> Transmission : register(u14);
RWTexture2D<float4> TransmissionNormal : register(u15);
RWTexture2D<float> TransmissionZ : register(u16);
RWTexture2D<float2> TransmissionMotion : register(u17);
RWTexture2D<float4> Noisy : register(u18);
RWTexture2D<float4> Albedo : register(u19);
RWTexture2D<float4> SpecularAlbedo : register(u20);
RWTexture2D<float4> LinearNormal : register(u21);
RWTexture2D<float> Depth : register(u22);
RWTexture2D<float> SpecularDistance : register(u23);
RWTexture2D<float> ReconstructionDepth : register(u24);
RWTexture2D<float2> ReconstructionMotion : register(u25);
RWTexture2D<float2> NeonPeak : register(u26); // fixture weight, steady board diffuser
RWTexture2D<float4> Unshadowed : register(u27);
RWTexture2D<float> Penumbra : register(u28);
RWTexture2D<float4> ShadowTranslucency : register(u29);
RWTexture2D<float4> FogLight : register(u30);
RWTexture2D<float4> BeamFogLight : register(u31);

static const float WaterEta = 1.0 / 1.333;
static const float WaterF0 = ((1.333 - 1.0) / (1.333 + 1.0)) * ((1.333 - 1.0) / (1.333 + 1.0));
static const float3 OceanBodyColor = float3(0.008, 0.051, 0.083);
static const float Pi = 3.141592653589793;
static const float Epsilon = .001;
bool UsesNrd() { return TraceGuideMode == NrdGuides || TraceGuideMode == NrdSuperResolutionGuides; }
bool UseLightTable() { return SamplesPerPixel == 1 && LightSampleCount != 0; }

// These are sampling decisions, independent of UAV layout and history.
// Constant guide modes fold this policy away in the specialized kernels.
struct PathSampling
{
    uint beamSamples, opticalLights;
    bool splitLobes, sampleOneEndpoint;
    float lightingFloor, minSurvival, maxSurvival;
};
PathSampling Sampling()
{
    PathSampling policy = { 8, 4, true, false, 1, .18, .92 };
    if (SamplesPerPixel != 1) return policy;

    if (TraceGuideMode == RayReconstructionGuides)
    {
        // Both virtual planes keep geometry and emission. RR can use a
        // single weighted lighting estimate across them.
        policy.beamSamples = 2;
        policy.opticalLights = 2;
        policy.splitLobes = false;
        policy.sampleOneEndpoint = true;
        policy.lightingFloor = .25;
        policy.minSurvival = .12;
        policy.maxSurvival = .24;
    }
    else if (UsesNrd())
    {
        // RELAX reconstructs wet lobes from nearby hit distances but
        // filters the two glass planes independently.
        policy.beamSamples = 2;
        policy.opticalLights = 2;
        policy.splitLobes = false;
        policy.lightingFloor = .4;
        policy.maxSurvival = .32;
    }
    else
    {
        // Preserve both wet lobes. Without temporal reconstruction retain
        // every local light sample and skip the weak-path lighting test.
        if (TraceGuideMode == RawMotionGuides)
        {
            policy.beamSamples = 4;
            policy.lightingFloor = .85;
        }
        policy.maxSurvival = .52;
    }
    return policy;
}

static const uint SolidGroup = 0, OpticalGroup = 1, OceanGroup = 2, AllGroups = 3, EmitterGroup = 4;
static const uint GlassMaterial = 1, OceanMaterial = 17, PoolMaterial = 18;

bool IsOceanMaterial(uint material)
{
#ifdef MACHI_LAND
    return false;
#else
    return material == OceanMaterial;
#endif
}

bool IsOpticalMaterial(uint material)
{
    return material == GlassMaterial || material == PoolMaterial;
}

uint PathSeed(uint2 pixel, uint vertex, uint effect)
{
    return Hash32Combine(Hash32Combine(Hash32(pixel.x + 0x035f9f29u), pixel.y), Hash32Combine(vertex, effect));
}
float3 PathSample(uint3 path, uint vertex, uint effect)
{
    uint seed = PathSeed(path.xy, vertex, effect);
    uint shuffled = bhos_owen_scramble(path.z, Hash32Combine(seed, 0));
    uint x = bhos_reverse_bits(shuffled);
    // Dimension 2 of the Sobol sequence is the binary Pascal matrix.
    // Apply its five butterfly steps to reproduce the vendor direction numbers.
    uint y = x;
    y ^= (y & 0x55555555u) << 1;
    y ^= (y & 0x33333333u) << 2;
    y ^= (y & 0x0f0f0f0fu) << 4;
    y ^= (y & 0x00ff00ffu) << 8;
    y ^= y << 16;
    // Third Sobol dimension. In blocks of two the direction matrix has
    // rows t^(2j + k) / (1 + t + t^2)^(j + 1), k = 0,1 (mod t^32).
    // Apply the transposed 32, 16, 8 and 4-bit blocks to the same bits
    // as the 32 reference direction numbers in NoiseAndSequences.
    uint z = x ^ (((x << 8) ^ (x << 24)) & 0xffff0000u);
    z ^= ((z << 4) ^ (z << 8)) & 0xff00ff00u;
    z ^= ((z << 2) ^ (z << 4)) & 0xf0f0f0f0u;
    z ^= ((z << 1) ^ (z << 2)) & 0xccccccccu;
    return Hash32ToFloat(uint3(bhos_owen_scramble(x, Hash32Combine(seed, 1)),
        bhos_owen_scramble(y, Hash32Combine(seed, 2)), bhos_owen_scramble(z, Hash32Combine(seed, 3))));
}

// The 3x3 NRD hit-distance reconstruction needs both lobes nearby at 1 spp.
// Every 2x2 footprint covers all four strata, and each pixel visits them all in four samples.
float StratifiedLobeSample(uint3 path)
{
    uint bayer = (((path.x ^ path.y) & 1u) << 1) | (path.y & 1u);
    // Rotate the order between quartets so lobe choice cannot lock to low bits of BSDF Sobol indices.
    uint stratum = bayer ^ ((path.z ^ Hash32(path.z >> 2)) & 3u);
    float offset = burley_shuffled_scrambled_sobol_1D(path.z >> 2, PathSeed(path.xy, 0, 5));
    return (stratum + offset) * .25;
}

void AddSpecularHitDistance(inout float distance, float hitDistance, bool nrd)
{
    if (nrd)
        NRD_FrontEnd_SpecHitDistAveraging_Add(distance, hitDistance);
    else
        distance += hitDistance;
}
float3 CelestialDisk(float3 direction)
{
    // Each packed source RGB is normal-incidence irradiance integrated over its disk.
    float3 sun = dot(direction, SunDirectionFrame.xyz) >= cos(MachiCelestialRadius) ? SolarIrradiance : 0;
    float3 moon = dot(direction, MoonDirection.xyz) >= cos(MachiCelestialRadius) ? LunarIrradiance : 0;
    return (sun + moon) * MachiDiskRadianceScale;
}

float3 VisibleCelestialDisk(float3 direction)
{
    float2 angle = float2(dot(direction, SunDirectionFrame.xyz), dot(direction, MoonDirection.xyz));
    return MachiVisibleCelestialDisks(SolarIrradiance, LunarIrradiance, step(cos(MachiCelestialRadius), angle));
}

float3 EnvironmentRadiance(float3 direction)
{
    // Unoccluded paths see the strongest urban spill near the skyline.
    // Keep below-horizon reflections distinct from the open sky.
    float skyline = saturate(1 - abs(direction.y));
    float3 sky = lerp(HemiGroundTime.rgb, HemiSkyRain.rgb, smoothstep(-.45, .84, direction.y));
    if (OceanParams.z > 0)
    {
        float grazing = exp(-abs(direction.y) * 4.6);
        return sky + grazing * HemiSkyRain.rgb * .77
            + OceanMoonHalo(direction, MoonDirection.xyz, LunarIrradiance, .046);
    }
    return sky + CityGlow.rgb * (.48 + 1.18 * skyline * skyline);
}

float4 SampleReflectionSky(float3 origin, float3 direction, float lod)
{
    // Project from the hit point back to the world-centred hemisphere at
    // the middle of CloudRadiance's 1.12–1.43 km deck. Keep its horizon curvature.
    float grazing = sqrt(direction.y * direction.y + .0021);
    float2 span = direction.xz * (1 - origin.y / 1275) + origin.xz * (grazing / 1275);
    float azimuth = any(span) ? atan2(span.y, span.x) : 0;
    float2 uv = float2(azimuth / 6.283185307 + .5,
        atan2(direction.y, length(span)) / 1.570796327);
    return ReflectionSky.SampleLevel(SkyWrap, uv, lod);
}

float3 OceanSkyRadiance(float3 origin, float3 direction, float radius)
{
    float3 sky;
    float visible;
    if (radius > 0)
    {
        sky = MachiOceanSkyLobe(direction.y, radius, SkyBottom.rgb, SkyWetness.rgb);
        visible = saturate(.5 + .5 * direction.y / radius);
    }
    else
    {
        sky = MachiSkyGradient(direction, SkyBottom.rgb, SkyWetness.rgb);
        sky *= lerp(OceanSkyFloor, 1.0, saturate(1.0 + direction.y / OceanSkyFalloff));
        visible = direction.y > 0 ? 1 : 0;
    }
    float4 cloud = 0;
    [branch] if (visible > 0 && ReflectionSkyStride != 0)
    {
        // Wave directions sampled by DXR already include the roughness. Only
        // analytic reflections need to average the unresolved angular footprint.
        uint width, height;
        ReflectionSky.GetDimensions(width, height);
        float lod = log2(max(1, radius * height / 1.570796327));
        cloud = SampleReflectionSky(origin, direction, lod) * visible;
    }
    sky = max(0, sky + cloud.rgb);
    sky += OceanMoonHalo(direction, MoonDirection.xyz, LunarIrradiance, radius) * (1 - .67 * cloud.a);
    return SkyVeil(sky, cloud.a, direction.y, SkyBottom.rgb, SkyWeather, SkyFlash, true);
}

// Sample only on a miss. The horizon retains the analytic ground and city glow.
float3 ReflectedEnvironment(float3 origin, float3 direction, float3 skyWeight)
{
    float3 env = EnvironmentRadiance(direction);
    [branch] if (ReflectionSkyStride == 0 || !any(skyWeight) || direction.y <= 0) return env;
    float3 clouds;
    if (OceanParams.z > 0)
        clouds = OceanSkyRadiance(origin, direction, 0);
    else
    {
        float4 sky = SampleReflectionSky(origin, direction, 0);
        clouds = SkyVeil(sky.rgb, sky.a, direction.y, SkyBottom.rgb, SkyWeather, SkyFlash, false);
    }
    return lerp(env, clouds, skyWeight * smoothstep(0, .035, direction.y));
}

float3 FromLocal(float3 position, float3 normal)
{
    float3 tangent = normalize(cross(abs(normal.y) < .95 ? float3(0,1,0) : float3(1,0,0), normal));
    return tangent * position.x + cross(normal, tangent) * position.y + normal * position.z;
}
float3 ToLocal(float3 direction, float3 normal)
{
    float3 tangent = normalize(cross(abs(normal.y) < .95 ? float3(0,1,0) : float3(1,0,0), normal));
    return float3(dot(direction, tangent), dot(direction, cross(normal, tangent)), dot(direction, normal));
}
float3 CosineSample(float3 axis, float2 sample)
{
    float phi = 2 * Pi * sample.x;
    float z = sqrt(max(sample.y, 1e-6));
    float radius = sqrt(max(1 - z*z, 0));
    return FromLocal(float3(cos(phi) * radius, sin(phi) * radius, z), axis);
}

bool IsTransparentLyric(uint instanceId, uint primitive, float2 bary)
{
    uint offset = Instances[instanceId].firstIndex + primitive * 3;
    Vertex a = ReadVertex(Indices[offset]);
    if ((uint)a.positionMaterial.w != 8) return false;
    Vertex b = ReadVertex(Indices[offset + 1]), c = ReadVertex(Indices[offset + 2]);
    float2 uv = lerp(float2(a.normalU.w, a.v.x), float2(b.normalU.w, b.v.x), bary.x)
        + (float2(c.normalU.w, c.v.x) - float2(a.normalU.w, a.v.x)) * bary.y;
    return Lyrics.SampleLevel(LinearClamp, uv, 0).a < .04;
}

// Transport uses the shared opaque model, water and lyric cutouts (bits 0..2).
static const uint TransportRays = 7, TransportModel = 1;
Hit Trace(float3 origin, float3 direction, float limit, uint instanceMask = TransportRays)
{
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = direction;
    ray.TMin = Epsilon;
    ray.TMax = limit;
    Hit hit = {0, 0xffffffff, float2(0, 0), 0};
#if MACHI_INLINE_TRACE
    // Keep the path state in ray generation while the hardware traverses triangles.
#ifdef MACHI_OPAQUE
    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES | RAY_FLAG_FORCE_OPAQUE> query;
    query.TraceRayInline(Scene, RAY_FLAG_NONE, instanceMask, ray);
    query.Proceed();
#else
    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
    query.TraceRayInline(Scene, RAY_FLAG_NONE, instanceMask, ray);
    while (query.Proceed())
    {
        if (!IsTransparentLyric(query.CandidateInstanceID(), query.CandidatePrimitiveIndex(), query.CandidateTriangleBarycentrics()))
            query.CommitNonOpaqueTriangleHit();
    }
#endif
    if (query.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
    {
        hit.t = query.CommittedRayT();
        hit.primitive = query.CommittedPrimitiveIndex();
        hit.bary = query.CommittedTriangleBarycentrics();
        hit.instance = query.CommittedInstanceID();
    }
#else
    TraceRay(Scene, RAY_FLAG_NONE, instanceMask, 0, 0, 0, ray, hit);
#endif
    return hit;
}
bool Occluded(float3 origin, float3 direction, float limit)
{
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = direction;
    ray.TMin = Epsilon;
    ray.TMax = limit;
#if MACHI_INLINE_TRACE
    // The first accepted blocker is sufficient. Reject transparent lyrics before committing it.
#ifdef MACHI_OPAQUE
    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES | RAY_FLAG_FORCE_OPAQUE | RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> query;
    query.TraceRayInline(Scene, RAY_FLAG_NONE, TransportRays, ray);
    query.Proceed();
#else
    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES | RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> query;
    query.TraceRayInline(Scene, RAY_FLAG_NONE, TransportRays, ray);
    while (query.Proceed())
    {
        if (!IsTransparentLyric(query.CandidateInstanceID(), query.CandidatePrimitiveIndex(), query.CandidateTriangleBarycentrics()))
            query.CommitNonOpaqueTriangleHit();
    }
#endif
    return query.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
#else
    Hit hit = {0, 0, float2(0, 0), 0};
    // The first accepted blocker is sufficient. Any-hit still rejects transparent hologram texels.
    TraceRay(Scene, RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_CLOSEST_HIT_SHADER,
        TransportRays, 0, 0, 0, ray, hit);
    return hit.primitive != 0xffffffff;
#endif
}
#if !MACHI_INLINE_TRACE
[shader("closesthit")]
void ClosestHit(inout Hit hit, BuiltInTriangleIntersectionAttributes attrs)
{
    hit.t = RayTCurrent();
    hit.primitive = PrimitiveIndex();
    hit.bary = attrs.barycentrics;
    hit.instance = InstanceID();
}
[shader("miss")]
void Miss(inout Hit hit) { hit.primitive = 0xffffffff; }

[shader("anyhit")]
void AnyHit(inout Hit hit, BuiltInTriangleIntersectionAttributes attrs)
{
    if (IsTransparentLyric(InstanceID(), PrimitiveIndex(), attrs.barycentrics)) IgnoreHit();
}
#endif

uint TriangleOffset(Hit hit) { return Instances[hit.instance].firstIndex + hit.primitive * 3; }

uint TriangleRecord(Hit hit)
{
    uint first = hit.instance == 0 ? 0 : Instances[hit.instance].firstIndex / 3;
    return TriangleInfo[first + hit.primitive];
}

float EmissionPdf(Hit hit)
{
    uint info = TriangleRecord(hit);
    return info < GlassTag ? asfloat(info) : 0;
}

static const uint StreetAsphaltMaterial = 22, TidegateLightMaterial = 23;

static const uint RoadPaintMaterial = 39, BannerMaterial = 40;
static const float FabricTransmission = .115;
bool TownRoad(uint material) { return material == 4 || material == RoadPaintMaterial; }
bool GroundMaterial(uint material) { return TownRoad(material) || material == 9 || material == StreetAsphaltMaterial; }

float WorldPixelWidth(float3 position)
{
    return abs(mul(float4(position, 1), WorldToView).z) * PixelWidthAtUnitDepth;
}

float PuddleHash(float2 cell);
float PuddleNoise(float2 position);

#include "MachiMaterials.hlsl"

float PuddleHash(float2 cell)
{
    precise float phase = cell.x * 127.1 + cell.y * 311.7;
    return frac(sin(phase) * 43758.5453);
}
float PuddleNoise(float2 position)
{
    float2 cell = floor(position);
    float2 f = frac(position);
    float2 smooth = f * f * (3 - 2 * f);
    return lerp(lerp(PuddleHash(cell), PuddleHash(cell + float2(1, 0)), smooth.x),
        lerp(PuddleHash(cell + float2(0, 1)), PuddleHash(cell + 1), smooth.x), smooth.y);
}

float Shelter(float3 p)
{
    float shelter = 0;
    [unroll] for (uint i = 0; i < 4; i++)
    {
        float rise = ShelterHeights[i] - p.y;
        float2 atRoof = p.xz - RainSlope*max(0,rise);
        float2 inset = min(atRoof - RainShelters[i].xy, RainShelters[i].zw - atRoof);
        float2 vertical = min(p.xz - RainShelters[i].xy, RainShelters[i].zw - p.xz);
        float interior = max(min(inset.x,inset.y),min(vertical.x,vertical.y));
        shelter = max(shelter, smoothstep(.06,.5,rise)*smoothstep(-.1,.34,interior));
    }
    return shelter;
}

float SnowRoof(float2 offset, float2 halfSize, float clearance, float feather)
{
    float2 inset = halfSize - abs(offset);
    return smoothstep(.02, .23, clearance) * smoothstep(-feather, feather, min(inset.x, inset.y));
}

float SnowShelter(float3 p)
{
    float shelter = Shelter(p);
    if (SnowShelters == 1)
    {
        // cyberpunk.py viaduct(): 84 x 3.41 m deck, yaw -atan(.22).
        float2 axis = normalize(float2(1, .22));
        float2 q = p.xz - float2(0, -12);
        float2 local = float2(dot(q, axis), dot(q, float2(-axis.y, axis.x)));
        return max(shelter, SnowRoof(local, float2(42, 1.705), 4.895 - p.y, .75));
    }
    if (SnowShelters == 2)
    {
        // Kowloon: street_details.py produce stand and the eight sloping
        // fabric panels in kowloon.machi. Keep their upper faces exposed.
        float stall = SnowRoof(p.xz - float2(-5.12, 7.55), float2(1.05, .655), 2.132 - p.y, .18);
        float hem = lerp(2.338, 1.970, saturate((p.z - 1.198) / 1.813));
        float tarp = SnowRoof(p.xz - float2(4.975, 2.105), float2(1.025, .907), hem - p.y, .22);
        return max(shelter, max(stall, tarp));
    }
    return shelter;
}

// Camera and optical rays follow the same continuous snow cover.
// Indirect lighting only needs average coverage and analytic shelters.
static const uint IndirectDetail = 0, OpticalDetail = 1, PrimaryDetail = 2;

float SnowCoverage(Surface s, float3 incident, float3 localPosition, uint surfaceDetail)
{
    float accumulation = saturate(Lighting.y);
    [branch] if (accumulation <= 0 || s.face.y < .24 || s.n.y < .3) return 0;
    float3 upstream = normalize(float3(-RainSlope.x,1,-RainSlope.y));
    float upward = smoothstep(.34,.93,dot(upstream,s.n));
    if (upward<=0) return 0;
    float exposure = 1 - SnowShelter(s.p);
    [branch] if (exposure <= 0) return 0;
    if (surfaceDetail == IndirectDetail)
        return GroundMaterial(s.material) ? .65 * upward * accumulation * exposure : 0;
    float2 p=localPosition.xz;
    float drift=.67*PuddleNoise(p*float2(.94,.46))+.33*PuddleNoise(p*float2(3.2,1.8)+1.7);
    // Roofs use the soft shelter bounds above. Wind fills in beneath wires
    // and signs, so only nearby geometry (e.g. a chassis) reduces deposition.
    // Use the nearest surface, independent of traversal order or frame jitter.
    const float contactRange = 1.2;
    Hit blocker = Trace(s.p + .006 * s.face, upstream, contactRange);
    if (blocker.primitive != 0xffffffff)
    {
        float contact = 1 - smoothstep(.06, contactRange, blocker.t);
        exposure *= 1 - (.90 - .25 * drift) * contact * contact;
    }
    float footprint = WorldPixelWidth(s.p) / max(.12, abs(dot(normalize(incident), s.face)));
    float scour = 0;
    [branch] if (surfaceDetail == PrimaryDetail && footprint < .14)
        scour = (PuddleNoise(p * float2(14,6.8)) - .5) * (1 - smoothstep(.035,.14,footprint));
    float compacted=0;
    if (s.material==StreetAsphaltMaterial)
    {
        // Wheels of one axle follow the same turn. Each rut fills back
        // independently, leaving a narrow core and a displaced snow lip.
        float lane = p.x < 0 ? -1 : 1;
        float bend = .48 * (PuddleNoise(float2(lane * 7, p.y * .21)) - .5);
        float x = abs(p.x) + bend + .078 * scour;
        float track = min(abs(x - 1.14), abs(x - 2.63));
        float width = .20 + .12 * (drift - .5) + .10 * scour;
        float rut = 1 - smoothstep(.035, width, track);
        float lip = 1 - smoothstep(0, .09, abs(track - width));
        compacted = rut * (.94 - .50 * (drift - .5) + .36 * scour) - .12 * lip;
    }
    else if (GroundMaterial(s.material))
        compacted=.54*(1-smoothstep(.20,.53,drift));
    // Resolve drifts and compressed tracks, integrating individual ice
    // crystals into the diffuse layer even at the closest camera position.
    float depth = accumulation * (.62 + .49 * drift - .52 * compacted + .105 * scour);
    float cover = smoothstep(.025, .94, depth);
    return upward * cover * exposure;
}

float2 RainRipple(float2 position, float scale, float time, float salt)
{
    float2 gridPosition = position * scale;
    float2 cell = floor(gridPosition);
    float2 center = cell + .22 + .56 * float2(PuddleHash(cell + salt), PuddleHash(cell + salt + 7.13));
    float period = .75 + .9 * PuddleHash(cell + salt + 3.31);
    float progress = time / period + PuddleHash(cell + salt + 11.7);
    float phase = frac(progress);
    if (HemiSkyRain.w < 1 && PuddleHash(cell + salt + floor(progress) * .37) > HemiSkyRain.w) return 0;
    float2 delta = gridPosition - center;
    float distance = length(delta);
    float wave = distance - sqrt(phase) * .43;
    // Damp both the expanding primary rim and its trailing capillary ring
    // before reaching a cell boundary.
    float edge = .5 - max(abs(frac(gridPosition.x)-.5),abs(frac(gridPosition.y)-.5));
    float ring = 1-smoothstep(.015,.11,abs(wave+.026));
    return (delta/max(distance,1e-4))*sin(wave*63)*ring*(1-phase)*smoothstep(0,.085,edge);
}
void WetGround(inout Surface s, float exposed, float footprint, bool filtered)
{
    bool asphalt = s.material == StreetAsphaltMaterial;
    if (exposed <= 0 || s.face.y <= .5 || (!asphalt && max(SkyWetness.w, Puddles.w) <= 0)) return;
    float2 p = s.p.xz;
    float shelter = Shelter(s.p);
    // Residual water collects in ruts and against the kerb. The crown and
    // aggregate break up the reflection even at peak rainfall.
    float fill = Puddles.w;
    float low = 0;
    if (asphalt)
    {
        float x = abs(p.x);
        float rut = min(abs(x - 1.14), abs(x - 2.63));
        low = 1 - smoothstep(.21, .83, min(rut, abs(x - 4.08)));
        fill = saturate(lerp(.63, .91, fill) + .16 * low);
    }
    fill *= 1 - .94 * shelter;
    float film = max(SkyWetness.w, fill) * (1 - .82 * shelter);
    // Keep the same ruts, shelter, moisture and snow response on
    // indirect paths. Average the subpixel puddles and ripple normals.
    if (filtered)
    {
        if (asphalt) s.base *= .80 * (1 - .56 * film);
        if (TownRoad(s.material)) s.base *= 1 - .26 * film;
        s.base *= 1 - .12 * film;
        s.wetCoverage = film * (asphalt ? .8 : .62) * exposed;
        s.waterRoughness = asphalt ? .12 : .19;
        return;
    }
    float basin = .61 * PuddleNoise(p * .34 + Puddles.xy) + .29 * PuddleNoise(p * .89 - Puddles.xy)
        + .10 * PuddleNoise(p * 2.7 + Puddles.xy);
    float2 flow = p * float2(1.54, .96);
    float edge = PuddleNoise(flow * 5.3 + 1.3 * PuddleNoise(flow * 1.81));
    float detail = 1 - smoothstep(.023, .16, footprint);
    basin += .095 * (edge - .5) * detail;
    float bank = lerp(.82, .40, fill) + .06 * (.5 - Puddles.z) + (s.material == 9 ? .009 : 0);
    // Gravel crests interrupt the shallow margin. Higher water joins the same fixed depressions.
    if (asphalt)
    {
        // Keep the fine aggregate in the margins, not across the entire road.
        float resolved = 1 - smoothstep(.025, .12, footprint);
        float grain = (PuddleNoise(p * float2(9.7, 5.3)) - .5) * resolved;
        basin = .50 + .60 * (basin - .5) + .085 * grain + .12 * low;
        basin += .10 * (PuddleNoise(p * float2(3.4, 1.6)) - .5);
        s.base *= .80 * (1 - .56 * film);
    }
    // Scattered shallow pools on the older town streets hug patches
    // worn smooth by traffic. Keep sheltered forecourts mostly dry.
    if (TownRoad(s.material))
    {
        float2 tracks = p * float2(.65, 2.78) + Puddles.xy;
        basin += .13 * (PuddleNoise(tracks + .37 * edge) - .5);
        s.base *= 1 - .26 * film;
    }
    float depth = basin - bank - .10 * length(s.n.xz);
    float edgeWidth = clamp(.48 * footprint, .012, .065);
    float pool = smoothstep(-edgeWidth, .045 + edgeWidth, depth) * smoothstep(0, .14, fill);
    float dampBank = smoothstep(-.14, -.015, depth) * film;
    s.base *= 1 - .17 * dampBank;
    s.wetCoverage = lerp(film * (.26 + .23 * basin + .17 * dampBank), 1, pool) * exposed;
    float surfaceGloss = asphalt ? .19 : TownRoad(s.material) ? .22 : .266;
    s.waterRoughness = lerp(surfaceGloss - .07 * dampBank, .058, pool);
    float2 wobble = float2(PuddleNoise(p * 2.7 + 3.1), PuddleNoise(p * 2.7 - 11.4)) - .5;
    float2 micro = float2(edge, PuddleNoise(flow * 9.8 + .42 * wobble)) - .5;
    float2 slope = wobble * lerp(.045, .014, pool) + micro * lerp(.067, .016, pool) * detail;
    if (HemiSkyRain.w > 0 && pool > 0 && shelter < 1 && footprint < .12)
    {
        float time = SkyBottom.w;
        float2 ripple = RainRipple(p, 2.3, time, 0) + .7 * RainRipple(p, 3.9, time * 1.13, 19);
        float resolved = 1-smoothstep(.026,.12,footprint);
        slope += ripple * ((asphalt ? .018 : .032) * pool * (1 - shelter) * resolved);
    }
    float3 up = float3(0, 1, 0);
    float3 rippleNormal = float3(slope.x, 0, slope.y) * (film * exposed);
    float exposedPool = pool * exposed;
    s.n = normalize(lerp(s.n, up, .97 * exposedPool) + rippleNormal);
    // Reuse the small local perturbation for the prior rigid normal. The
    // moving ripple itself is stochastic shading, not geometric screen motion.
    s.previousNormal = normalize(lerp(s.previousNormal, up, .97 * exposedPool) + rippleNormal);
}

float PanelDots(float2 uv, uint material, Vertex a, Vertex b, Vertex c, SceneInstance instance, float3 position)
{
    float2 cells = a.v.yz * 1024;
    if (any(cells < 1)) return 1;
    float start = material == 6 ? 320 : 0;
    float span = material == 6 ? 79 : 319;
    float2 coordinates = float2(uv.x, (uv.y * 560 - start - .5) / span) * cells;
    float2 abUv = float2(b.normalU.w - a.normalU.w, (b.v.x - a.v.x) * (560 / span)) * cells;
    float2 acUv = float2(c.normalU.w - a.normalU.w, (c.v.x - a.v.x) * (560 / span)) * cells;
    float3 ab = mul(float4(b.positionMaterial.xyz - a.positionMaterial.xyz, 0), instance.current).xyz;
    float3 ac = mul(float4(c.positionMaterial.xyz - a.positionMaterial.xyz, 0), instance.current).xyz;
    // Differentiate clip.xy / clip.w at the hit, including foreshortening across the sign.
    float4 clip = mul(float4(position, 1), ViewProjection);
    if (clip.w < .001) return .73;
    float4 abClip = mul(float4(ab, 0), ViewProjection);
    float4 acClip = mul(float4(ac, 0), ViewProjection);
    float2 ndc = clip.xy / clip.w;
    float2 scale = .5 * ShadingSize / clip.w;
    float2 abScreen = (abClip.xy - ndc * abClip.w) * scale;
    float2 acScreen = (acClip.xy - ndc * acClip.w) * scale;
    float determinant = abScreen.x * acScreen.y - acScreen.x * abScreen.y;
    float2 dX = abUv * acScreen.y - acUv * abScreen.y;
    float2 dY = acUv * abScreen.x - abUv * acScreen.x;
    float footprint = max(1e-3, max(length(dX), length(dY)) / max(abs(determinant), 1e-6));
    float mask = 1 - smoothstep(.30 - .28 * footprint, .30 + .28 * footprint, length(frac(coordinates) - .5));
    return lerp(.73, .45 + .9 * mask, 1 - smoothstep(.22, .9, footprint));
}

#include "MachiEmission.hlsl"

float3 SpectrumDisplayEmission(float2 uv, float2 size, uint palette, float3 position, float3 normal)
{
    float activity = Spectrum[4].w;
    if (activity <= 0) return 0;

    const float2 fieldSize = float2(.91, .78);
    float2 field = (uv - (1 - fieldSize) * .5) / fieldSize;
    if (any(field < 0) || any(field >= 1)) return 0;

    // Estimate the projected display footprint even when the primary pass is
    // running at the lower render resolution of a temporal upscaler.
    float3 toCamera = RayBasis[3].xyz - position;
    float cosine = max(.30, abs(dot(normal, normalize(toCamera))));
    float2 footprint = WorldPixelWidth(position) / (cosine * size * fieldSize);
    float columnPosition = field.x * SpectrumColumns;
    uint column = min((uint)columnPosition, SpectrumColumns - 1);
    float height = Spectrum[column / 4][column % 4] * .2;
    float columnWidth = clamp(footprint.x * SpectrumColumns * .5, .02, .27);
    float columnMask = 1 - smoothstep(.37 - columnWidth, .37 + columnWidth, abs(frac(columnPosition) - .5));
    float verticalWidth = clamp(footprint.y * .5, .004, .07);
    float fill = height > 0 ? 1 - smoothstep(height - verticalWidth, height + verticalWidth, field.y) : 0;

    // Horizontal seams suggest separate LED modules. Let them fade when their
    // spacing becomes too fine at a wider field of view.
    const float rows = 7;
    float seamWidth = clamp(footprint.y * rows * .35, .025, .15);
    float seam = smoothstep(.39 - seamWidth, .39 + seamWidth, abs(frac(field.y * rows) - .5));
    float modules = 1 - .72 * seam * (1 - smoothstep(.30, .70, footprint.y * rows));
    return columnMask * modules * DisplayRadiance(column, palette, fill);
}

float CruiseReflectionWeight(float3 position, float3 direction)
{
    // Allow for the spread of glossy rays around the wave facet's reflection.
    float3 toShip = float3(0.0, 4.0, 0.0) - position;
    float along = max(0.0, dot(toShip, direction));
    float3 lateral = toShip - direction * along;
    float reach = 15.0 + 0.48 * along;
    float edge = reach + 6.0;
    return 1.0 - smoothstep(reach * reach, edge * edge, dot(lateral, lateral));
}

void EvaluatePoolWater(inout Surface s)
{
    float time = HemiGroundTime.w;
    float2 p = s.p.xz * 3.4;
    float2 slope = float2(
        cos(p.x * 1.7 + p.y * 0.9 - time * 2.1) * 0.022 + sin(p.x * 2.9 - p.y * 2.3 + time * 2.7) * 0.015,
        sin(p.x * 1.3 - p.y * 2.1 + time * 1.9) * 0.022 + cos(p.x * 2.5 + p.y * 2.8 - time * 2.5) * 0.015);
    if (HemiSkyRain.w > 0)
        slope += RainRipple(s.p.xz, 3.6, time, 53.0) * (0.045 * HemiSkyRain.w);
    s.n = normalize(s.n + float3(-slope.x, 0.0, -slope.y));
    s.previousNormal = s.n;
    s.roughness = 0.025;
}

float3 GlassTransmission(float4 finish)
{
    float clear = finish.a > 0 && finish.a < 1 ? finish.a : .93;
    return lerp(clear, 1, sqrt(saturate(finish.rgb)));
}

// A luminous blind is seen by the camera, wet surfaces and next-event samples.
// Evaluate all three against the same fabric in the plane of the window.
// The bounds of either triangle of a rectangular insert give the same origin.
float WindowDiffuser(float3 pointOnPane, float3 edgeNormal, float3 a, float3 b, float3 c)
{
    float area = length(edgeNormal);
    float3 across = float3(-edgeNormal.z, 0, edgeNormal.x) / area;
    float2 p0 = float2(dot(a, across), a.y);
    float2 p1 = float2(dot(b, across), b.y);
    float2 p2 = float2(dot(c, across), c.y);
    float2 lo = min(p0, min(p1, p2));
    float2 size = max(p0, max(p1, p2)) - lo;
    // Preserve signs, moulded lenses, narrow bars and non-rectangular fixtures.
    if (any(size < float2(.46, .41)) || any(size > float2(5.0, 2.2)) ||
        abs(area - size.x * size.y) > .002 * area) return 1;

    float2 pos = float2(dot(pointOnPane, across), pointOnPane.y) - lo;
    float2 uv = pos / size;
    float2 key = round((lo + .5 * size) * 32);
    float style = PuddleHash(key);
    float offset = PuddleHash(key + 37);
    float bias = PuddleHash(key - 13);
    float footprint = WorldPixelWidth(pointOnPane);

    // A local pool of light behind a sheer curtain, with a heavier gathered
    // panel at one jamb. Place a desk or floor source lower than a pendant.
    float2 source = float2(.19 + .62 * offset, bias < .41 ? .21 : .85);
    float2 delta = (uv - source) * size;
    float distance2 = .11 + .42 * bias;
    float diffused = .26 + .98 * distance2 / (distance2 + dot(delta, delta));
    float edge = min(min(pos.x, size.x - pos.x), min(pos.y, size.y - pos.y));
    diffused *= .54 + .46 * smoothstep(-.01, .122, edge);

    float nearJamb = offset > .5 ? uv.x : 1 - uv.x;
    if (style < .63)
    {
        float gather = .12 + style * .34 + .27 * (uv.y - .45) * (uv.y - .45);
        float hem = (nearJamb - gather) * size.x;
        float soft = .017 + footprint;
        diffused *= .18 + .82 * smoothstep(-soft, soft, hem);
        float fold = 7.4 * (pos.x + .054 * uv.y * uv.y) + PuddleNoise(pos * float2(3.8, .82));
        diffused *= 1 + .19 * cos(6.2831853 * fold) * (1 - smoothstep(.029, .091, footprint));
    }
    else
    {
        // The half-lowered slats converge to their mean transmission in the distance.
        float height = size.y * (.12 + bias * .72);
        float slats = .54 + .26 * sin(pos.y * 112) * (1 - smoothstep(.011, .034, footprint));
        diffused *= lerp(1, slats, smoothstep(height - .01 - footprint, height + .01 + footprint, pos.y));
    }
    return diffused;
}

// Geometry can reject a direct connection before we sample a sign, curtain,
// lyric or other emissive material. Use exactly the same barycentrics and
// winding normal for a sampled light as for a ray hitting its surface.
struct TriangleSample
{
    Vertex a, b, c;
    SceneInstance instance;
    float3 weights, localPosition, crossNormal;
    float3 position, face;
};

TriangleSample LoadTriangle(Hit hit)
{
    uint offset = TriangleOffset(hit);
    TriangleSample t;
    t.a = ReadVertex(Indices[offset]);
    t.b = ReadVertex(Indices[offset + 1]);
    t.c = ReadVertex(Indices[offset + 2]);
    t.instance = Instances[hit.instance];
    t.weights = float3(1 - hit.bary.x - hit.bary.y, hit.bary);
    t.localPosition = t.a.positionMaterial.xyz * t.weights.x + t.b.positionMaterial.xyz * t.weights.y
        + t.c.positionMaterial.xyz * t.weights.z;
    t.crossNormal = cross(t.b.positionMaterial.xyz - t.a.positionMaterial.xyz, t.c.positionMaterial.xyz - t.a.positionMaterial.xyz);
    t.position = mul(float4(t.localPosition, 1), t.instance.current).xyz;
    t.face = normalize(mul(float4(t.crossNormal, 0), t.instance.current).xyz);
    return t;
}

Surface Evaluate(Hit hit, float3 rayOrigin, uint group = AllGroups, uint surfaceDetail = IndirectDetail)
{
    TriangleSample t = LoadTriangle(hit);
    Vertex a = t.a, b = t.b, c = t.c;
    float3 weights = t.weights, localPosition = t.localPosition, crossNormal = t.crossNormal;
    SceneInstance instance = t.instance;
    // Never change the visible surface or either optical guide. A
    // stochastic continuation gets the low-frequency material response.
    bool filtered = surfaceDetail == IndirectDetail && SamplesPerPixel == 1;
    Surface s;
    s.p = t.position;
    float3 direction = s.p - rayOrigin;
    s.previousP = mul(float4(localPosition, 1), instance.previous).xyz;
    s.face = t.face;
    // Presampled lights have no receiver yet. Keep the winding normal and
    // front-side radiance until the actual connection is evaluated.
    bool frontFace = group == EmitterGroup || dot(s.face, direction) < 0;
    if (!frontFace) s.face = -s.face;
    float3 localNormal = a.normalU.xyz * weights.x + b.normalU.xyz * weights.y + c.normalU.xyz * weights.z;
    s.n = normalize(mul(float4(localNormal, 0), instance.current).xyz);
    float orientation = dot(s.n, direction) > 0 ? -1 : 1;
    s.entering = orientation > 0;
    s.n *= orientation;
    s.previousNormal = normalize(mul(float4(localNormal * orientation, 0), instance.previous).xyz);
    s.material = group == OceanGroup ? OceanMaterial : (uint)a.positionMaterial.w;
    float4 color = a.color * weights.x + b.color * weights.y + c.color * weights.z;
    float2 uv = float2(a.normalU.w, a.v.x) * weights.x + float2(b.normalU.w, b.v.x) * weights.y
        + float2(c.normalU.w, c.v.x) * weights.z;
    s.base = saturate(color.rgb);
    s.emission = 0;
    s.neonPeak = 0;
    s.coatRoughness = .09;
    s.waterRoughness = 0;
    s.wetCoverage = 0;
    s.foam = 0;
    uint materialParameters = (uint)a.v.w;
    // Match the scene-load material scan. Include tinted opaque glazing, coated
    // optics and polished metal, without treating media panels as mirrors.
    s.reflectsSky = s.material == 13 || s.material == CruiseWindowMaterial ||
        (s.material == 11 && materialParameters == 0x1e) ||
        ((s.material == 0 || s.material == 5 || (s.material >= 14 && s.material <= 16)) &&
            materialParameters > 0 && materialParameters < 0x60);
    s.roughness = materialParameters == 0 ? .72 : max(.03, (materialParameters >> 4) / 15.0);
    s.metal = (materialParameters & 15) / 15.0;
    // Inline primary rays already classified the hit, so their shading pass
    // can compile out material code for the other groups.
    if (group == OpticalGroup || (group == AllGroups && IsOpticalMaterial(s.material)))
    {
        if (s.material == PoolMaterial)
            EvaluatePoolWater(s);
        else
        {
            s.base = GlassTransmission(color);
            s.roughness = .035;
        }
        return s;
    }
    if (group == OceanGroup || (group == AllGroups && IsOceanMaterial(s.material)))
    {
        // The water instance is in world space. Its vertex history follows
        // the same barycentrics as the deformed triangle intersected by DXR.
        float3 history = a.v.xyz * weights.x + b.v.xyz * weights.y + c.v.xyz * weights.z;
        s.previousP.y = history.x;
        s.previousNormal = normalize(float3(history.y, sqrt(saturate(1 - dot(history.yz, history.yz))), history.z)) * orientation;
        // Aerated water scatters more of the incident light and breaks up
        // glossy reflections. Keep its guide albedo consistent with the volume.
        float foam = color.w;
        [branch] if (foam > .001 && !filtered)
        {
            // Advect ribbons with the sea. The bow shoulders spread faster
            // than the propeller trails. Bend both with the low frequency wash.
            float2 sea = s.p.xz + float2(OceanParams.w * OceanParams.z, 0);
            float footprint = WorldPixelWidth(s.p) / max(.18, abs(dot(normalize(direction), s.face)));
            float wash = PuddleNoise(sea * float2(.87,1.83)) - .5;
            float spread = lerp(.08,.26,smoothstep(-15,0,s.p.x));
            sea.y += spread * s.p.x * clamp(s.p.z,-1,1) + .28 * wash;
            float ribbon = (PuddleNoise(sea * float2(2.9,9.5)) - .5) * (1 - smoothstep(.04,.17,footprint));
            float bubbles = (PuddleNoise(sea * float2(12,24) + 3.7) - .5) * (1 - smoothstep(.014,.055,footprint));
            // Stretch and shear the foam cells downstream. Collapse the
            // smallest bubbles into the ribbon when viewed near grazing.
            float2 cells = sea * float2(4.1, 8.7) + float2(.44, 1.87) * wash;
            float pores = PuddleNoise(cells + .78 * ribbon) - .5;
            float veins = .6 - smoothstep(.02,.19,abs(pores));
            float details = 1 - smoothstep(.045,.23,footprint);
            float gaps = smoothstep(.12, .49, abs(pores + .38 * ribbon));
            float froth = .94 + 1.17 * wash + 1.61 * ribbon + 1.18 * bubbles;
            float coverage = foam * (froth + details * (.92 * veins - .71 * gaps));
            float flank = smoothstep(-13,-9,s.p.x) * (1 - smoothstep(5,10,s.p.x));
            float washout = smoothstep(.025,.28,coverage + .053 * gaps);
            // The alternating bow waves tear into clusters. Keep these large
            // gaps even when individual bubbles are smaller than a pixel.
            float bow = smoothstep(6.5, 10.4, s.p.x);
            float2 drift = sea * float2(1.78, 3.23) + float2(1.13, .79) * wash;
            float breakers = PuddleNoise(drift + .16 * ribbon);
            float holes = smoothstep(.24, .57, breakers + .28 * wash);
            float clumps = lerp(1, .27 + .91 * holes, bow);
            foam = saturate(coverage * clumps) * lerp(1, washout, .84 * flank);
        }
        // The geometry face decides which side was hit, even if an
        // interpolated crest passes through the horizon of the view ray.
        float slopeVariance = dot(float3(a.v.w,b.v.w,c.v.w),weights);
        if (s.face.y > 0)
        {
            if (s.n.y < 0)
            {
                s.n = -s.n;
                s.previousNormal = -s.previousNormal;
                s.entering = 1;
            }
            float3 ray = normalize(direction);
            float2 sea = s.p.xz + float2(OceanParams.w * OceanParams.z, 0);
            float3 ripples = filtered ? 0 : OceanShortWaves(sea, OceanParams.w, OceanParams.y,
                ray, s.face, WorldPixelWidth(s.p));
            // Short waves are a shading normal. Preserve the displaced
            // surface's actual depth and previous position for reprojection.
            float3 shading = s.n - float3(ripples.x, 0, ripples.y) * s.n.y;
            s.n = OceanFacingNormal(shading, ray);
            slopeVariance += ripples.z;
        }
        s.foam = foam;
        // Submerged bubbles return blue-green light. Only the collapsing
        // crest holds enough air at the surface for a neutral whitecap.
        float whitecap = smoothstep(.19, .79, foam);
        float3 froth = lerp(float3(.085,.36,.42), float3(.85,.91,.92), whitecap);
        s.base = lerp(OceanBodyColor, froth, foam);
        s.waterRoughness = lerp(OceanRoughness(slopeVariance, HemiSkyRain.w), .54, foam);
        s.roughness = s.waterRoughness;
        s.wetCoverage = 1;
        s.metal = 0;
        return s;
    }
    if (s.material == TidegateLightMaterial)
    {
        s.emission = TidegateLightEmission(a.color, a.v.yz, s.neonPeak);
        s.base *= .08;
        return s;
    }
    if (s.material == 2)
    {
        if (frontFace)
        {
            float4 pixels = Lyrics.SampleLevel(LinearClamp, uv, 0);
            float diffuser = PanelDots(uv, s.material, a, b, c, instance, s.p);
            s.emission = BoardWhiteRadiance * pixels.rgb * diffuser;
            if (SteadyBoardDiffuseLimit > 0)
            {
                float high = max(s.emission.r, max(s.emission.g, s.emission.b));
                s.emission *= min(1, SteadyBoardDiffuseLimit * diffuser / max(high, 1e-6));
                // The lens resolves the excess from the glyph atlas at output resolution.
                // Paths that feed scene lighting and bloom receive the bounded emission.
                s.neonPeak = -diffuser;
            }
        }
        s.base *= .14;
        s.roughness = .45;
    }
    if (s.material == 6)
    {
        float3 letters = max(Lyrics.SampleLevel(LinearClamp, uv, 0).rgb, 0) * 1.55;
        float peak = max(letters.r, max(letters.g, letters.b));
        letters *= min(1, 1.25 / max(peak, 1e-6));
        // The fleet cab uses a cool phosphor matrix under blue-green glass.
        float3 phosphor = s.base.b > s.base.r ? float3(.49,1.08,1.63) : 1;
        s.emission = s.base * .06 + letters * phosphor * PanelDots(uv, s.material, a, b, c, instance, s.p);
        s.base *= .14;
        s.roughness = .45;
    }
    if (s.material == 3)
    {
        s.emission = s.base * color.w * Lighting.z;
        if (hit.instance == 0 && abs(s.face.y) < .05 && min(a.positionMaterial.y, min(b.positionMaterial.y, c.positionMaterial.y)) > 2.9 &&
            dot(crossNormal, crossNormal) > .035)
            s.emission *= WindowDiffuser(s.p, crossNormal, a.positionMaterial.xyz, b.positionMaterial.xyz, c.positionMaterial.xyz);
    }
    if (s.material == KowloonWindowMaterial)
    {
        if (frontFace)
            s.emission = KowloonWindowEmission(a.color.w, KowloonWindowLoudness);
        return s;
    }
    if (s.material == SpectrumDisplayMaterial)
    {
        if (frontFace)
            s.emission = SpectrumDisplayEmission(uv, a.v.yz, (uint)a.color.w, s.p, s.face);
        // Dark, matte glass inside the painted casing.
        if (all(uv > float2(.024, .055)) && all(uv < float2(.976, .945)))
            s.base *= .14;
        return s;
    }
    if ((s.material == 11 || s.material == CruiseWindowMaterial) && frontFace)
    {
        bool isHeadlight = s.material == 11 && a.v.z < -1.5;
        s.emission = float3(a.normalU.w, a.v.xy) * (isHeadlight ? HeadlightIntensity : Lighting.z);
        if (hit.instance == 0 && s.material == 11 && abs(s.face.y) < .05 &&
            dot(crossNormal, crossNormal) > .035 && max(a.normalU.w, max(a.v.x, a.v.y)) < 1.4)
            s.emission *= WindowDiffuser(s.p, crossNormal, a.positionMaterial.xyz, b.positionMaterial.xyz, c.positionMaterial.xyz);
        if (s.material == CruiseWindowMaterial)
        {
            uint fixture = (uint)a.v.z;
            s.emission = CruiseWindowEmission(s.emission, fixture >> CruiseWindowIdBits);
        }
        else if (NeonPeakEnabled != 0 && a.v.z == CruiseBuoyLampFixture)
        {
            // Give the lamp a small share of the configured HDR headroom after dusk.
            s.neonPeak = .22 * smoothstep(.55, 1.45, Lighting.z);
        }
        else if (a.v.z >= 0)
        {
            uint band = (uint)a.v.z;
            if (OceanParams.z > 0)
                s.emission = TintCruiseNeon(s.emission, CruiseNeonColorShift[band & NeonBandMask]);
            if (NeonPeakEnabled != 0 && (band & NeonCoreFlag) != 0)
            {
                // The station column's short center segment is a steady diffuser core.
                // Cruise funnel wings expose their full crest length as HDR highlight cores.
                float core = OceanParams.z > 0 ? 1.0 : 1 - smoothstep(.10, .16, abs(s.p.y - 2.57));
                s.neonPeak = core * smoothstep(.35, .85, Lighting.z);
            }
        }
    }
    if (s.material == 12)
    {
        float phase = frac((a.normalU.w - 6 * HemiGroundTime.w) / 4);
        if (frontFace) s.emission = s.base * lerp(.18, 1.9, step(.5, phase)) * Lighting.z;
        s.base = 0;
    }
    if (s.material == 8)
    {
        float4 hologram = Lyrics.SampleLevel(LinearClamp, uv, 0);
        if (a.v.z == 6)
        {
            // Light sampling can bypass AnyHit. Preserve its cutout threshold
            // and the single coverage multiplication from MachiPanelPS.
            float daylight = 1 - smoothstep(.55, 1.45, Lighting.z);
            float gain = uv.y < 320.0 / 560.0 ? lerp(1.55, 2.05, daylight) : 1.15;
            s.emission = hologram.a >= .04 ? hologram.rgb * gain : 0;
        }
        else
        {
#ifdef MACHI_POINT_LIGHTS
            // Community LED panels keep their background in RGB with zero
            // coverage. Emitter and fog samples do not go through AnyHit.
            if (hologram.a < .04) hologram.rgb = 0;
#endif
            s.emission = hologram.rgb * float3(.28, 1.05, 1.27) * 2.8;
        }
        s.base = 0;
    }
    bool ground = GroundMaterial(s.material);
    bool scannedProp = s.material >= 24 && s.material <= 38;
    bool sheet = s.material == 16 || (s.material == 14 && OceanParams.z <= 0 && s.metal >= .05);
    bool finish = sheet || s.material == 0 || s.material == 13 || (s.material == 15 && s.metal > .16);
    bool textured = finish || scannedProp || ground || (s.material >= 14 && s.material <= 16);
    float snow = textured ? SnowCoverage(s, direction, localPosition, surfaceDetail) : 0;
    if (textured)
    {
        float3 smoothNormal = s.n;
        float3 previousSmoothNormal = s.previousNormal;
        if (filtered)
        {
            // Tiled finishes modulate the mesh albedo. Scanned props
            // carry their actual colour and metalness in the map pair.
            if (scannedProp)
            {
                uint layer = MaterialSlice(PropLayers, s.material - 24);
                float4 base = ScannedProps.SampleLevel(MaterialWrap, float3(uv, layer), 4);
                float4 detail = ScannedProps.SampleLevel(MaterialWrap, float3(uv, layer + 1), 4);
                ApplyPropMaterial(s, base, detail);
            }
        }
        else if (scannedProp)
            PropSurface(s, a, b, c, uv, direction, crossNormal, orientation, instance);
        else if (finish)
            WeatherFinish(s, direction, localPosition, localNormal, normalize(crossNormal), orientation, instance);
        else
            SurfaceTexture(s, direction, localPosition, crossNormal, instance);
        if (ground)
        {
            // Fade both the film and its darkening before skipping buried pools.
            float3 dry = s.base;
            float buried = smoothstep(.30, .60, snow);
            float footprint = WorldPixelWidth(s.p) / max(.12, abs(dot(normalize(direction), s.face)));
            WetGround(s, (1 - snow) * (1 - buried), footprint, filtered);
            s.base = lerp(s.base, dry, buried);
        }
        if (snow > 0)
        {
            s.n = normalize(lerp(s.n, smoothNormal, .96 * snow));
            s.previousNormal = normalize(lerp(s.previousNormal, previousSmoothNormal, .96 * snow));
        }
    }
    if (s.material == 5 || s.material == 7 || s.material == 10 || s.material == BannerMaterial)
    {
        float2 alternateUv = a.v.yz * weights.x + b.v.yz * weights.y + c.v.yz * weights.z;
        if (s.material == 10 && NoVacancy > .5)
            uv = alternateUv;
        float4 sign = Sign.SampleLevel(LinearClamp, uv, 0);
        sign.rgb *= sign.a;
        if (s.material == 7)
        {
            float2 overlayUv = alternateUv;
            if (all(overlayUv >= 0) && all(overlayUv <= 1))
            {
                float4 overlay = Lyrics.SampleLevel(LinearClamp, overlayUv, 0);
                sign.rgb = sign.rgb * (1 - overlay.a) + overlay.rgb;
                sign.a = sign.a * (1 - overlay.a) + overlay.a;
            }
        }
        // Translucent acrylic reflects only part of the incident diffuse
        // light. Broad white fascia panels have less output than neon tubes.
        float backlight = saturate(color.w);
        float diffuser = s.material == 7 ? .68 : 1;
        s.base = s.base * (1 - sign.a) + sign.rgb * (1 - .59 * backlight);
        s.emission = sign.rgb * (color.w * Lighting.z * diffuser);
        if (s.material == 5 && a.v.z >= 0 && frontFace && NeonPeakEnabled != 0)
        {
            // The convenience store uses the nearly white ink. In Kowloon only
            // a short cyan corner of the original border carries the extra headroom.
            float whiteInk = min(sign.r, min(sign.g, sign.b));
            float core = smoothstep(.88, .98, whiteInk);
            if (((uint)a.v.z & NeonCoreFlag) != 0)
                core = smoothstep(.18, .42, min(sign.g, sign.b) - sign.r) * (1 - smoothstep(.35, .50, s.p.x));
            s.neonPeak = core * smoothstep(.35, .85, Lighting.z);
        }
    }
    if (snow > 0)
    {
        float powder = PuddleNoise(localPosition.xz*float2(6.7,3.4));
        s.base = lerp(s.base, float3(.71,.79,.89)*(.905+.14*powder), snow);
        s.roughness = lerp(s.roughness, .82, snow);
        s.coatRoughness = lerp(s.coatRoughness, .82, snow);
        s.metal *= 1-snow;
    }
    return s;
}

float3 Offset(Surface s, float3 direction)
{
    // Some moulded lens covers are only 1.7 mm thick. Together with
    // RayDesc.TMin the normal offset must still leave their exit in range.
    float bias = s.material == GlassMaterial ? .16 * Epsilon : 3 * Epsilon;
    return s.p + s.face * (dot(direction, s.face) >= 0 ? bias : -bias);
}
float3 DryF0(Surface s)
{
    // The pigment binder sits under varnish with a similar refractive index.
    // Its interface is weaker than an exposed dielectric/air boundary.
    return lerp(s.material == 13 ? .004 : .04, s.base, s.metal);
}
float3 F0(Surface s) { return s.material == 13 ? .04 + (.96 * .96) * DryF0(s) : lerp(DryF0(s), WaterF0, s.wetCoverage); }
float GuideRoughness(Surface s) { return s.material == 13 ? s.coatRoughness : lerp(s.roughness, s.waterRoughness, s.wetCoverage); }
float3 Fresnel(float3 f0, float cosine) { return f0 + (1 - f0) * pow(1 - saturate(cosine), 5); }
float GlassFresnel(float cosine, float eta)
{
    float sin2 = eta * eta * max(0, 1 - cosine * cosine);
    if (sin2 >= 1) return 1;
    float transmittedCosine = sqrt(1 - sin2);
    float rs = (eta * cosine - transmittedCosine) / max(eta * cosine + transmittedCosine, 1e-7);
    float rp = (cosine - eta * transmittedCosine) / max(cosine + eta * transmittedCosine, 1e-7);
    return .5 * (rs * rs + rp * rp);
}

// Keep the virtual surface used by the denoisers on the transmitted side of
// each interface. Sampling Fresnel here makes identical pixels randomly report
// an interior shelf, an exterior reflector, or no surface at all.
void ContinueOpticalPath(Surface s, inout float3 direction, inout float3 throughput)
{
    float n1n2 = s.material == 18 ? WaterEta : 1.0 / 1.5;
    float eta = s.entering ? n1n2 : 1.0 / n1n2;
    float fresnel = GlassFresnel(saturate(dot(s.n, -direction)), eta);
    if (fresnel >= 1)
        direction = reflect(direction, s.n);
    else
    {
        float3 refracted = refract(direction, s.n, eta);
        if (dot(refracted, refracted) == 0)
            direction = reflect(direction, s.n);
        else
        {
            direction = refracted;
            throughput *= (1 - fresnel) * (s.material == 18 ? 1.0 : s.base);
        }
    }
}
float GgxAlpha(Surface s) { return max(.0025, s.roughness * s.roughness); }
float StableGgxNdf(float alpha, float nh)
{
    precise float nh2 = nh * nh;
    precise float d = (1 - nh2) + alpha * alpha * nh2;
    float ratio = alpha / max(d, 1e-8);
    return ratio * ratio / Pi;
}
float PowerHeuristic(float a, float b)
{
    float scale = max(a, b);
    if (scale <= 0) return 0;
    a /= scale;
    b /= scale;
    return a * a / (a * a + b * b);
}
float WaterAlpha(Surface s) { return max(.0025, s.waterRoughness * s.waterRoughness); }

float OceanSkyReflectance(Surface s, float nv)
{
    // Integrate sky energy over the same rough lobe used for sun and ship
    // reflections. A single perfect-mirror Fresnel term exaggerates long
    // grazing highlights after individual short waves become unresolved.
    float alpha = WaterAlpha(s);
    float smoothWater = GlassFresnel(nv, WaterEta);
    float roughWater = saturate(approxSpecularIntegralGGX(WaterF0.xxx,alpha,nv).x);
    return lerp(smoothWater,roughWater,smoothstep(.012,.08,alpha));
}

float SpecularProbability(Surface s, float3 view)
{
    float nv = saturate(dot(s.n, view));
    const float3 luminance = float3(.2126, .7152, .0722);
    float dry = saturate(dot(approxSpecularIntegralGGX(DryF0(s), GgxAlpha(s), nv), luminance));
    float reflectance = s.wetCoverage > 0 ? lerp(dry, GlassFresnel(nv, WaterEta), s.wetCoverage) : dry;
    if (s.material == 13)
    {
        float coat = Fresnel(.04, nv).x;
        reflectance = coat + (1-coat)*(1-coat)*dry;
    }
    float diffuse = dot(s.base, luminance) * (1 - s.metal) * (1 - reflectance);
    return clamp(reflectance / max(reflectance + diffuse, 1e-6), .06, .94);
}

// Conditional probability of choosing the water or dry microfacet distribution.
// The BRDF and MIS PDF still evaluate both distributions at the resulting ray.
float WaterSpecularProbability(Surface s, float nv)
{
    if (s.wetCoverage <= 0) return 0;
    if (s.wetCoverage >= 1) return 1;
    const float3 luminance = float3(.2126, .7152, .0722);
    float wet = s.wetCoverage * GlassFresnel(nv, WaterEta);
    float dry = (1 - s.wetCoverage) * dot(approxSpecularIntegralGGX(DryF0(s), GgxAlpha(s), nv), luminance);
    return wet / max(wet + dry, 1e-6);
}

float2 EvaluateGgx(float alpha, float nh, float nv, float nl)
{
    float ndf = StableGgxNdf(alpha, nh);
    return float2(ndf * evalMaskingSmithGGXCorrelated(alpha, nv, nl) / max(4 * nv * nl, 1e-6),
        ndf * evalG1GGX(alpha * alpha, nv) / max(4 * nv, 1e-6));
}

// A clear dielectric varnish overlays the pigmented, partially metallic base.
// Sample the same mixture of normal distributions used for the MIS density.
float CoatProbability(Surface s, float nv)
{
    float coat = Fresnel(.04, nv).x;
    float base = dot(approxSpecularIntegralGGX(DryF0(s), GgxAlpha(s), nv), float3(.2126,.7152,.0722));
    return coat / max(coat + (1-coat)*(1-coat)*base, 1e-6);
}

bool ReflectingHemisphere(uint material, float nv, float nl, float faceLight)
{
    return nv > 0 && nl > 0 && (material == OceanMaterial || faceLight > 0);
}

bool BacklitFabric(uint material, float nl, float faceLight)
{
    return material == BannerMaterial && nl < 0 && faceLight < 0;
}

float2 EvaluateBsdf(Surface s, float3 view, float3 l, out float3 diffuse, out float3 specular, out float waterSpecular)
{
    diffuse = specular = 0;
    waterSpecular = 0;
    float nv = dot(s.n, view);
    float nl = dot(s.n, l);
    if (!ReflectingHemisphere(s.material, nv, nl, dot(s.face, l))) return 0;
    float3 h = normalize(view + l);
    float nh = saturate(dot(s.n, h));
    float vh = saturate(dot(view, h));
    bool oceanWater = IsOceanMaterial(s.material);
    float3 substrate = s.base * (1 - s.metal);
    if (s.material == BannerMaterial) substrate *= 1 - FabricTransmission;
    float dryPdf = 0;
    if (s.wetCoverage < 1)
    {
        float2 dry = EvaluateGgx(GgxAlpha(s), nh, nv, nl);
        float3 fresnel = Fresnel(DryF0(s), vh);
        specular = dry.x * fresnel * (1 - s.wetCoverage);
        diffuse = substrate * (1 - fresnel) * ((1 - s.wetCoverage) / Pi);
        dryPdf = dry.y;
    }
    float specularPdf = dryPdf;
    if (s.material == 13)
    {
        float2 coat = EvaluateGgx(s.coatRoughness * s.coatRoughness, nh, nv, nl);
        float transmission = (1 - Fresnel(.04, nv).x) * (1 - Fresnel(.04, nl).x);
        diffuse *= transmission;
        specular = specular * transmission + Fresnel(.04, vh).x * coat.x;
        specularPdf = lerp(dryPdf, coat.y, CoatProbability(s, nv));
    }
    if (s.wetCoverage > 0)
    {
        float2 wet = EvaluateGgx(WaterAlpha(s), nh, nv, nl);
        waterSpecular = wet.x * GlassFresnel(vh, WaterEta) * s.wetCoverage;
        specular += waterSpecular;
        if (!oceanWater)
        {
            // A wet solid still has a diffuse substrate beneath the air/water boundary.
            float transmission = (1 - GlassFresnel(nv, WaterEta)) * (1 - GlassFresnel(nl, WaterEta));
            diffuse += substrate * (WaterEta * WaterEta * transmission * s.wetCoverage / Pi);
        }
        specularPdf = lerp(dryPdf, wet.y, WaterSpecularProbability(s, nv));
    }
    return float2(nl / Pi, specularPdf);
}

float2 EvaluateBsdf(Surface s, float3 view, float3 l, out float3 diffuse, out float3 specular)
{
    float unusedWaterSpecular;
    return EvaluateBsdf(s, view, l, diffuse, specular, unusedWaterSpecular);
}

// Only the printed sail of a nobori transmits light. Split its diffuse
// budget between reflection and transmission. The ink colours both sides.
// The BSDF continuation sampler draws the front hemisphere only, so its
// competing PDF for a direct connection behind the fabric must be zero.
float2 DirectResponse(Surface s, float3 view, float3 l, out float cosine, out float3 diffuse, out float3 specular)
{
    cosine = dot(s.n, l);
    if (BacklitFabric(s.material, cosine, dot(s.face, l)))
    {
        cosine = -cosine;
        diffuse = s.base * (FabricTransmission / Pi);
        specular = 0;
        return 0;
    }
    return EvaluateBsdf(s, view, l, diffuse, specular);
}

float3 SampleSpecular(Surface s, float3 view, float2 sample, float layerSample)
{
    float alpha = layerSample < WaterSpecularProbability(s, saturate(dot(s.n, view))) ? WaterAlpha(s) : GgxAlpha(s);
    if (s.material == 13 && layerSample < CoatProbability(s, saturate(dot(s.n, view))))
        alpha = s.coatRoughness * s.coatRoughness;
    float3 micro = FromLocal(sampleGGX_VNDF(alpha, ToLocal(view, s.n), sample), s.n);
    return reflect(-view, micro);
}

float3 PaneFilter(uint info)
{
    if (info == PoolTag) return float3(.95, .99, 1);
    return .96 * GlassTransmission(asfloat(Vertices[2 * (info & ~GlassTag)]));
}

float3 LightTransmission(float3 origin, float3 direction, float limit, uint instanceMask, out float blockerDistance)
{
    blockerDistance = NRD_FP16_MAX;
    float traveled = 0;
    float3 transmission = 1;
    [loop]
    for (uint i = 0; i < 5 && limit > Epsilon; i++)
    {
        // A glass hit must be the nearest intersection. Accepting arbitrary
        // candidates can jump across an opaque occluder in front of a pane.
        Hit h = Trace(origin, direction, limit, instanceMask);
        if (h.primitive == 0xffffffff) return transmission;
        uint info = TriangleRecord(h);
        if (info < GlassTag || info == OceanTag)
        {
            blockerDistance = traveled + h.t;
            return 0;
        }
        blockerDistance = min(blockerDistance, traveled + h.t);
        float stepLength = h.t + (info == PoolTag ? 3 : .16) * Epsilon;
        traveled += stepLength;
        limit -= stepLength;
        origin += direction * stepLength;
        transmission *= PaneFilter(info);
    }
    return limit <= Epsilon ? transmission : 0;
}

float3 AnalyticVisibility(Surface s, float3 direction, float limit, uint instanceMask, out float blockerDistance)
{
    return LightTransmission(Offset(s, direction), direction, limit, instanceMask, blockerDistance);
}

float3 AnalyticVisibility(Surface s, float3 direction, float limit, uint instanceMask = TransportRays)
{
    float unused;
    return AnalyticVisibility(s, direction, limit, instanceMask, unused);
}

// Uniform solid angle on the apparent solar or lunar disc.
float3 CelestialCap(float2 sample)
{
    float height = 2 * sin(.5 * MachiCelestialRadius) * sin(.5 * MachiCelestialRadius) * sample.x;
    float radial = sqrt(height * (2 - height));
    float phi = 2 * Pi * sample.y;
    return float3(radial * cos(phi), radial * sin(phi), 1 - height);
}

// Integrate the projected source over a deterministic spiral. The volume
// and far horizon are composed outside the stochastic denoiser.
static const uint OceanLightSamples = 8;
float3 OceanLightRay(float3 axis, uint i)
{
    float2 uv = float2((i + .5) / OceanLightSamples, frac(i * .618033989));
    return FromLocal(CelestialCap(uv), axis);
}

float OceanLightWeight()
{
    float projection = cos(.5 * MachiCelestialRadius);
    return rcp(OceanLightSamples * projection * projection);
}

float3 OceanVolumeLight(Surface s, float3 view, float3 axis, float3 irradiance)
{
    [branch] if (!any(irradiance > 0)) return 0;
    float3 result = 0;
    // Volume scattering is broad. Keep a fixed, evenly spaced subset
    // of the disk radii, with full weight. Specular glints use all taps.
    uint count = SamplesPerPixel == 1 ? 2u : OceanLightSamples;
    [loop] for (uint i = 0; i < count; i++)
    {
        float3 l = OceanLightRay(axis, (i * OceanLightSamples + OceanLightSamples / 2) / count);
        float height = saturate(l.y);
        float shadowReach = 14.0 + 9.0 / max(0.05, height);
        float incidence = saturate(dot(s.n, l));
        // Sloping shoulders transmit more light into the shallow side of a crest.
        float forwardScatter = .35 + .65 * saturate(-dot(view, l));
        float shoulder = smoothstep(-.24, .52, s.p.y) * saturate(.35 + 2.2 * (incidence - height));
        if (incidence == 0 && shoulder == 0) continue;
        float3 visibility = 1;
        if (height > 0 && dot(s.p.xz, s.p.xz) < shadowReach * shadowReach)
            visibility = AnalyticVisibility(s, l, SunRadianceFar.w, TransportModel);
        result += visibility * (s.base * (.18 * incidence)
            + float3(.004, .054, .076) * (shoulder * forwardScatter));
    }
    return result * irradiance * (OceanLightWeight() * (OceanLightSamples / count));
}

float3 SubmergedLight(float3 n, float3 axis, float3 irradiance, float depth, float3 extinction)
{
    [branch] if (!any(irradiance > 0)) return 0;
    float3 result = 0;
    [loop] for (uint i = 0; i < OceanLightSamples; i++)
    {
        float3 l = OceanLightRay(axis, i);
        float3 underwater = -refract(-l, float3(0,1,0), WaterEta);
        result += saturate(dot(n, underwater)) * exp(-extinction * depth / max(.01, underwater.y));
    }
    return result * irradiance * (.45 * OceanLightWeight());
}

float3 OceanVolumeRadiance(Surface s, float3 view)
{
    // Broad in-scattering averages over the ripples. Use the surface angle for transmission,
    // so the sky-lit water stays visible when a single wave facet turns away from the eye.
    float transmitted = s.wetCoverage * (1.0 - OceanSkyReflectance(s, saturate(dot(s.n, view))));
    return transmitted * (s.base * (HemiSkyRain.rgb * .78)
        + OceanVolumeLight(s, view, SunDirectionFrame.xyz, SolarIrradiance)
        + OceanVolumeLight(s, view, MoonDirection.xyz, LunarIrradiance));
}

float3 PrimaryOceanVolume(Surface s, float3 primary, float clearWater, float nearShipSq)
{
    float3 volume = OceanVolumeRadiance(s, -primary);
    // Aerated crests catch the near-horizontal rim light on both flanks.
    float rim = saturate(1 - abs(dot(s.n, MoonDirection.xyz)));
    volume += s.foam * s.base * (HemiSkyRain.rgb * .64 + LunarIrradiance * (.44 + .63 * rim));
    // Refracted underwater hull, bulbous bow & bronze propellers.
    // Bubbles scatter light before it reaches the submerged hull.
    // Otherwise its dark plating replaces even pure white froth.
    float openWater = (1 - s.foam) * (1 - s.foam);
    if (nearShipSq < 22.0 * 22.0 && clearWater * openWater > 0.01)
    {
        float3 subDir = refract(primary, s.n, WaterEta);
        if (subDir.y < -0.02)
        {
            Hit subHit = Trace(Offset(s, subDir), subDir, 6.0);
            // Skip the water before evaluating another wave surface.
            if (subHit.primitive == 0xffffffff) return volume;
            if (TriangleRecord(subHit) != OceanTag)
            {
                Surface sub = Evaluate(subHit, s.p);
                // Light crosses the surface twice on its way to and from the hull.
                float depth = max(0, s.p.y - sub.p.y);
                const float3 extinction = float3(1.45, .36, .18);
                float3 subLight = HemiSkyRain.rgb * .56 * exp(-depth * extinction)
                    + SubmergedLight(sub.n, SunDirectionFrame.xyz, SolarIrradiance, depth, extinction)
                    + SubmergedLight(sub.n, MoonDirection.xyz, LunarIrradiance, depth, extinction);
                // Only the hit's return path is shared by all incident directions.
                volume = lerp(volume, clearWater * sub.base * subLight, exp(-subHit.t * extinction) * openWater);
            }
        }
    }
    return volume;
}

float4 DistantOceanSurface(float2 position, float3 direction, float distance)
{
    float4 waves = OceanDistanceWaves(position, direction, distance, PixelWidthAtUnitDepth,
        OceanParams.w, OceanParams.y, OceanParams.z);
    return float4(waves.xyz, OceanRoughness(waves.w, HemiSkyRain.w));
}

float3 DistantOceanLight(Surface water, float3 view, float3 axis, float3 irradiance, inout float3 illumination)
{
    [branch] if (!any(irradiance > 0)) return 0;
    float3 highlight = 0;
    float projected = 0;
    [loop] for (uint i = 0; i < OceanLightSamples; i++)
    {
        float3 l = OceanLightRay(axis, i);
        float incidence = saturate(dot(water.n, l));
        float3 diffuse, specular;
        EvaluateBsdf(water, view, l, diffuse, specular);
        projected += incidence;
        highlight += specular * incidence;
    }
    illumination += irradiance * (.18 * projected * OceanLightWeight());
    return highlight * irradiance * OceanLightWeight();
}

float3 DistantOceanRadiance(float3 position, float4 surface, float3 direction)
{
    Surface water = (Surface)0;
    water.n = surface.xyz;
    water.wetCoverage = 1;
    water.material = OceanMaterial;
    water.waterRoughness = water.roughness = surface.w;
    float3 view = -direction;
    float3 reflected = reflect(direction, water.n);
    float fresnel = OceanSkyReflectance(water, saturate(dot(water.n, view)));
    float3 sky = OceanSkyRadiance(position, reflected, 2 * WaterAlpha(water));
    float3 illumination = HemiSkyRain.rgb * .78;
    float3 highlights = DistantOceanLight(water, view, SunDirectionFrame.xyz, SolarIrradiance, illumination);
    highlights += DistantOceanLight(water, view, MoonDirection.xyz, LunarIrradiance, illumination);
    // At a shallow grazing angle intervening swells mask the lower facets
    // along the return path. The mean surface alone has no such occluders.
    float swellVisibility = lerp(.255, 1, smoothstep(.007, .095, -direction.y));
    return lerp(OceanBodyColor * illumination, sky, fresnel) + highlights * swellVisibility;
}

bool DistantOceanEnvironment(float3 origin, float3 direction, out float3 color)
{
    color = 0;
    float distance;
    if (OceanParams.z <= 0 || !IntersectDistantOcean(origin, direction, distance)) return false;
    float3 position = origin + direction * distance;
    // Only extend the open water. Local interactions still trace the displaced mesh.
    if (dot(position.xz, position.xz) < OceanDetailEnd * OceanDetailEnd) return false;
    float4 surface = DistantOceanSurface(position.xz, direction, distance);
    color = lerp(SkyBottom.rgb, DistantOceanRadiance(position, surface, direction), OceanAirTransmittance(distance, OceanParams.x));
    return true;
}

SceneEmitter SelectEmitter(float sample, bool local = false)
{
    uint count = local ? CabinLightCount : (uint)Lighting.x;
    uint start = local ? (uint)Lighting.x : 0;
    float column = sample * count;
    SceneEmitter candidate = Emitters[start + min((uint)column, count - 1)];
    if (frac(column) >= candidate.threshold) return Emitters[candidate.alias];
    return candidate;
}

// Keep one global stratum for exterior sources. The other strata use the
// conditional density of the vehicle's own luminaires. Both techniques can
// reach the same fixture, so the BSDF and light estimators need the mixture.
float CabinDensity(uint instance, uint material)
{
    float local = instance == CabinInstance && material == 11 ? CabinPdfScale : 0;
    uint count = Sampling().opticalLights;
    return (1 + (count - 1) * local) / count;
}

AnalyticEmitter SelectAnalytic(float sample)
{
    float column = sample * AnalyticLightControl.x;
    AnalyticEmitter candidate = AnalyticLights[min((uint)column, (uint)AnalyticLightControl.x - 1)];
    if (frac(column) >= candidate.threshold) return AnalyticLights[candidate.alias];
    return candidate;
}

// Each source owns an area-weighted alias table over its mesh. Remap the
// random variate after the discrete choice to keep the barycentrics uniform.
float3 SampleAperture(AnalyticEmitter light, float2 uv, out float3 normal, out Hit hit)
{
    float column = uv.x * light.faceCount;
    uint slot = min((uint)column, light.faceCount - 1);
    SceneEmitter face = Emitters[light.firstFace + slot];
    float x = column - slot;
    if (x < face.threshold)
        x /= max(face.threshold, 1e-8);
    else
    {
        x = (x - face.threshold) / max(1 - face.threshold, 1e-8);
        face = Emitters[face.alias];
    }
    SceneInstance instance = Instances[face.instance];
    uint index = instance.firstIndex + face.primitive * 3;
    float3 origin = ReadVertex(Indices[index]).positionMaterial.xyz;
    float3 u = ReadVertex(Indices[index + 1]).positionMaterial.xyz - origin;
    float3 v = ReadVertex(Indices[index + 2]).positionMaterial.xyz - origin;
    float root = sqrt(saturate(x));
    hit.t = 0;
    hit.primitive = face.primitive;
    hit.instance = face.instance;
    hit.bary = root * float2(1 - uv.y, uv.y);
    float3 p = origin + root * lerp(u, v, uv.y);
    normal = normalize(mul(float4(cross(u, v), 0), instance.current).xyz);
    return mul(float4(p, 1), instance.current).xyz;
}

// Area sampling uses the same alias probabilities and barycentrics for
// static panels and moving headlights. Only the latter need an instance read.
float3 SampleBeam(AnalyticEmitter light, float2 uv, out float3 normal)
{
#ifdef MACHI_POINT_LIGHTS
    // Community lights have a position and an optional cone, with no aperture.
    normal = light.directionOuter.xyz;
    return light.positionRange.xyz;
#else
    float column = uv.x * light.faceCount;
    uint slot = min((uint)column, light.faceCount - 1);
    BeamFace face = BeamFaces[light.firstFace + slot];
    float x = column - slot;
    if (x < face.threshold)
        x /= max(face.threshold, 1e-8);
    else
    {
        x = (x - face.threshold) / max(1 - face.threshold, 1e-8);
        face = BeamFaces[face.alias];
    }
    float3 p = face.origin + sqrt(saturate(x)) * lerp(face.u, face.v, uv.y);
    normal = cross(face.u, face.v);
    [branch] if (face.instance != 0)
    {
        SceneInstance instance = Instances[face.instance];
        p = mul(float4(p, 1), instance.current).xyz;
        normal = mul(float4(normal, 0), instance.current).xyz;
    }
    normal = normalize(normal);
    return p;
#endif
}

// The authored intensity is for the complete fixture. Its area PDF cancels
// the area in the radiance conversion. Keep the projected emitting cosine.
float BeamProfile(AnalyticEmitter light, float3 normal, float3 outgoing, bool diffusePanel)
{
    float projected = saturate(dot(outgoing, normal));
    if (diffusePanel) return projected;
#ifdef MACHI_POINT_LIGHTS
    if (light.directionOuter.w < 0) return 1;
    return smoothstep(light.directionOuter.w, light.radianceInner.w, dot(outgoing, light.directionOuter.xyz));
#else
    uint profile = light.flags & AnalyticProfileMask;
    if (profile != 0)
        return projected * HeadlightAttenuation(light.directionOuter.xyz, outgoing, profile);
    float cone = dot(outgoing, light.directionOuter.xyz);
    return projected * smoothstep(light.directionOuter.w, light.radianceInner.w, cone);
#endif
}

void AnalyticLighting(Surface s, float3 view, AnalyticEmitter light, float2 apertureSample,
    out float3 diffuse, out float3 specular, out float3 lightDirection)
{
    diffuse = specular = lightDirection = 0;
    float lightScale = (light.flags & AnalyticProfileMask) != 0 ? HeadlightIntensity : Lighting.z;
    if (lightScale <= 0) return;
    float3 lampNormal;
    float3 delta = SampleBeam(light, apertureSample, lampNormal) - s.p;
    float distanceSquared = dot(delta, delta);
    float distance = sqrt(distanceSquared);
    if (distance < Epsilon * 8 || distance >= light.positionRange.w) return;
    float3 direction = delta / distance;
    float attenuation = BeamProfile(light, lampNormal, -direction, false);
    if (attenuation <= 0) return;
    float ratio = distance / light.positionRange.w;
    float fade = saturate(1 - ratio * ratio * ratio * ratio);
    attenuation *= fade * fade / max(distanceSquared, light.area * .012);
    float cosine;
    DirectResponse(s, view, direction, cosine, diffuse, specular);
    if (!any(diffuse + specular > 0)) return;
    float3 energy = light.radianceInner.rgb * lightScale * attenuation * cosine
        * AnalyticVisibility(s, direction, distance - Epsilon * 7);
    diffuse *= energy;
    specular *= energy;
    lightDirection = direction;
}

// Keep soft shadows in the sampled lighting signals, including when seen
// through glass. The emission of the visible lens stays deterministic.
void DirectBeams(Surface s, float3 view, uint3 path, uint vertex, bool accumulateMoments,
    float3 dFactor, float3 sFactor, out float3 diffuse, out float3 specular, out float3 momentD, out float3 momentS)
{
    diffuse = specular = momentD = momentS = 0;
#ifdef MACHI_POINT_LIGHTS
    // Every sample of a point light would trace the same visibility ray.
    const uint strata = 1;
#else
    uint strata = Sampling().beamSamples;
#endif
    [loop]
    for (uint i = 0; i < (uint)AnalyticLightControl.x; i++)
    {
        AnalyticEmitter light = AnalyticLights[i];
        float3 toCenter = light.positionRange.xyz - s.p;
        float maxRange = light.positionRange.w + light.radius;
        if (dot(toCenter, toCenter) >= maxRange * maxRange ||
            (s.material != BannerMaterial && s.material != OceanMaterial && dot(toCenter, s.face) < -light.radius - .0005)) continue;

        // Bound the cone over the whole emitting mesh. The support
        // function of the aperture sphere is its radius along any axis.
        float minimumCos = (light.flags & AnalyticProfileMask) != 0 ? .15 : light.directionOuter.w;
        float padding = light.radius + .0005;
        if (minimumCos >= 0)
        {
            // Signed distance to the tangent plane of the cone in the axial section.
            float d = dot(-toCenter, light.directionOuter.xyz);
            if (d < -padding) continue;
            float r = sqrt(saturate(1 - minimumCos * minimumCos));
            float3 plane = toCenter + light.directionOuter.xyz * d;
            if (minimumCos * length(plane) > r * d + padding) continue;
        }
        if (s.material != BannerMaterial && dot(toCenter, s.n) < -padding) continue;
        if ((light.flags & AnalyticProfileMask) != 0)
        {
            // The upper spill vanishes at tanV=.75, after both the core
            // and flood have already vanished. At abs(tanH)=2 even the
            // widest core has exp(-2.4*4/.28^2) below the smallest float.
            // The two support distances use the lengths of the unnormalized
            // plane normals (sqrt(1+slope^2)), rounded up.
            float3 axis = light.directionOuter.xyz;
            float3 right = normalize(cross(float3(0,1,0), axis));
            float3 up = cross(axis, right);
            float forward = dot(-toCenter, axis);
            if (dot(-toCenter, up) - .75 * forward > 1.251 * padding ||
                abs(dot(toCenter, right)) - 2 * forward > 2.237 * padding) continue;
        }
        float2 shift = PathSample(path, vertex, 160 + i).xy;
        [loop]
        for (uint j = 0; j < strata; j++)
        {
            float2 uv = float2((j + shift.x) / strata, frac(shift.y + (5.0 / strata) * j));
            float3 ld, lr, dir;
            AnalyticLighting(s, view, light, uv, ld, lr, dir);
            diffuse += ld;
            specular += lr;
            if (accumulateMoments)
            {
                momentD += dir * _NRD_Luminance(ld / dFactor);
                momentS += dir * _NRD_Luminance(lr / sFactor);
            }
        }
    }
    diffuse /= strata;
    specular /= strata;
    momentD /= strata;
    momentS /= strata;
}

struct CelestialShadow
{
    float3 unshadowed, visible;
    float blocker;
};

void DirectCelestialLighting(Surface s, float3 view, float2 sample, bool accumulateMoments, float3 dFactor, float3 sFactor,
    out float3 d, out float3 r, out float3 momentD, out float3 momentS, uint shadowLight, inout CelestialShadow shadow)
{
    d = r = momentD = momentS = 0;
    bool hasSun = any(SolarIrradiance > 0);
    bool hasMoon = any(LunarIrradiance > 0);
    [branch] if (!hasSun && !hasMoon) return;
    float3 cap = CelestialCap(sample);
    [loop]
    for (uint source = hasSun ? 0 : 1; source < (hasMoon ? 2 : 1); source++)
    {
        float3 irradiance = source == 0 ? SolarIrradiance : LunarIrradiance;
        float3 center = source == 0 ? SunDirectionFrame.xyz : MoonDirection.xyz;
        float3 lightDirection = FromLocal(cap, center);
        float cosine;
        float3 ds, rs;
        DirectResponse(s, view, lightDirection, cosine, ds, rs);
        if (!any(ds + rs > 0)) continue;

        float blocker;
        float3 visibility = AnalyticVisibility(s, lightDirection, SunRadianceFar.w, TransportRays, blocker);
        float3 energy = irradiance * (cosine / (cos(.5 * MachiCelestialRadius) * cos(.5 * MachiCelestialRadius)));
        if (source + 1 == shadowLight)
        {
            float3 unshadowed = (ds + rs) * energy;
            shadow.unshadowed += unshadowed;
            shadow.visible += unshadowed * visibility;
            shadow.blocker = min(shadow.blocker, blocker);
            continue;
        }
        energy *= visibility;
        ds *= energy;
        rs *= energy;
        d += ds;
        r += rs;
        if (accumulateMoments)
        {
            momentD += lightDirection * _NRD_Luminance(ds / dFactor);
            momentS += lightDirection * _NRD_Luminance(rs / sFactor);
        }
    }
}

// Secondary paths and ocean lighting have no corresponding primary shadow guide.
void DirectCelestialLighting(Surface s, float3 view, float2 sample, bool accumulateMoments, float3 dFactor, float3 sFactor,
    out float3 d, out float3 r, out float3 momentD, out float3 momentS)
{
    CelestialShadow unused = (CelestialShadow)0;
    DirectCelestialLighting(s, view, sample, accumulateMoments, dFactor, sFactor, d, r, momentD, momentS, 0, unused);
}

#if MACHI_INLINE_TRACE
RWStructuredBuffer<uint4> PrimaryHits : register(u32);
// A separate view of the tail of PrimaryHits. Index zero counts queued
// pixels. The original pixel coordinates also select the sample sequence.
RWStructuredBuffer<uint> OpticalPixels : register(u34);

[numthreads(1, 1, 1)]
void ResetOpticalQueue()
{
    OpticalPixels[0] = 0;
}

uint LightAddress(uint index)
{
    uint2 size = (uint2)SizeJitter.xy;
    return size.x * size.y + 3 * index;
}

// Share current-frame emitter samples. For ReSTIR regenerate history
// from the previous seed using current geometry, sign textures and lighting.
void PresampleEmitter(uint index)
{
    bool previous = index >= LightSampleCount;
    if (previous && RestirMode != 2) return;
    uint slot = previous ? index - LightSampleCount : index;
    uint frame = ((uint)SunDirectionFrame.w - (uint)previous) & 65535;
    float3 random = PathSample(uint3(slot, 0, frame), 0, 24);
    float column = min((slot + random.x) / LightSampleCount, asfloat(0x3f7fffffu));
    SceneEmitter emitter = SelectEmitter(column);
    float radial = sqrt(random.y);
    Hit hit = {0, emitter.primitive, radial * float2(1 - random.z, random.z), emitter.instance};
    Surface light = Evaluate(hit, 0, EmitterGroup);
    // Match the frontFace tests on emission in Evaluate. A receiver behind
    // a two-sided emitter can still sample it with the absolute cosine.
    bool oneSided = OneSidedLight(light.material);
    uint address = LightAddress(index);
    PrimaryHits[address] = asuint(float4(light.p, emitter.areaPdf));
    PrimaryHits[address + 1] = asuint(float4(light.face, (float)oneSided));
    PrimaryHits[address + 2] = asuint(float4(Instances[emitter.instance].visible ? light.emission : 0, 0));
}
#endif

void EvaluateEmitter(Surface s, float3 view, float3 lightSample, bool separated, float primarySpecularRate,
    bool allAnalytic, out float3 d, out float3 r, out float3 l, uint emitterSamples, bool testVisibility, out float lightDistance,
    bool presampled, bool previous = false, bool cabin = false)
{
    d = r = l = 0;
    lightDistance = 0;
    float cosine;
    float analyticChance = allAnalytic ? 0 : AnalyticLightControl.y;
    if (lightSample.x < analyticChance)
    {
        AnalyticEmitter light = SelectAnalytic(lightSample.x / analyticChance);
        float3 da, ra;
        AnalyticLighting(s, view, light, lightSample.yz, da, ra, l);
        float sampling = rcp(max(light.probability * analyticChance, 1e-6));
        d += da * sampling;
        r += ra * sampling;
        return;
    }
    if (Lighting.x == 0) return;

    float column = (lightSample.x - analyticChance) / max(1 - analyticChance, 1e-6);
    float areaPdf;
    float3 position, face;
    float3 emission = 0;
    Hit lightHit = (Hit)0;
#if MACHI_INLINE_TRACE
    if (presampled)
    {
        uint slot = min((uint)(column * LightSampleCount), LightSampleCount - 1);
        uint address = LightAddress(slot + (previous ? LightSampleCount : 0));
        float4 pointPdf = asfloat(PrimaryHits[address]);
        float4 normal = asfloat(PrimaryHits[address + 1]);
        position = pointPdf.xyz;
        areaPdf = pointPdf.w;
        face = normal.xyz;
        if (normal.w != 0 && dot(face, position - s.p) >= 0) return;
        emission = asfloat(PrimaryHits[address + 2].xyz);
        if (!any(emission > 0)) return;
    }
    else
#endif
    {
        uint strata = Sampling().opticalLights;
        bool local = cabin && column >= 1.0 / strata;
        if (cabin)
            column = local ? (column * strata - 1) / (strata - 1) : column * strata;
        SceneEmitter emitter = SelectEmitter(column, local);
        if (!Instances[emitter.instance].visible) return;
        float radial = sqrt(lightSample.y);
        lightHit.primitive = emitter.primitive;
        lightHit.bary = radial * float2(1 - lightSample.z, lightSample.z);
        lightHit.instance = emitter.instance;
        TriangleSample light = LoadTriangle(lightHit);
        uint material = (uint)light.a.positionMaterial.w;
        position = light.position;
        face = light.face;
        if (OneSidedLight(material) && dot(face, position - s.p) >= 0) return;
        areaPdf = emitter.areaPdf * (cabin ? CabinDensity(emitter.instance, material) : 1);
    }
    float3 delta = position - s.p;
    float distance = length(delta);
    l = delta / max(distance, 1e-6);
    float lightCosine = abs(dot(face, -l));
    if (lightCosine <= 0 || distance < Epsilon * 8) return;

    float nl = dot(s.n, l);
    float faceLight = dot(s.face, l);
    if (!ReflectingHemisphere(s.material, dot(s.n, view), nl, faceLight)
        && !BacklitFabric(s.material, nl, faceLight)) return;
    // Occluded samples have zero contribution. Keep all sample indices, PDFs
    // and the separate visibility test of the selected ReSTIR candidate.
    if (testVisibility && Occluded(Offset(s, l), l, distance - Epsilon * 7)) return;
#if MACHI_INLINE_TRACE
    if (!presampled)
#endif
        emission = Evaluate(lightHit, s.p, EmitterGroup).emission;
    if (!any(emission > 0)) return;
    float3 ds, rs;
    float2 conditionalPdf = DirectResponse(s, view, l, cosine, ds, rs);
    if (!any(ds + rs > 0)) return;
    lightDistance = distance;
    float lightPdf = (1 - analyticChance) * areaPdf * distance * distance / lightCosine;
    float3 contribution = emission * (cosine / max(lightPdf, 1e-6));
    if (separated)
    {
        float diffuseRate = primarySpecularRate < 0 ? 1 : 1 - primarySpecularRate;
        float specularRate = primarySpecularRate < 0 ? 1 : primarySpecularRate;
        d += ds * contribution * PowerHeuristic(lightPdf * emitterSamples, conditionalPdf.x * diffuseRate);
        r += rs * contribution * PowerHeuristic(lightPdf * emitterSamples, conditionalPdf.y * specularRate);
    }
    else
    {
        float combined = lerp(conditionalPdf.x, conditionalPdf.y, SpecularProbability(s, view));
        float weight = PowerHeuristic(lightPdf * emitterSamples, combined);
        d += ds * contribution * weight;
        r += rs * contribution * weight;
    }
}

void DirectEmitters(Surface s, float3 view, float3 lightSample, bool separated, float primarySpecularRate,
    bool allAnalytic, out float3 d, out float3 r, out float3 l, uint emitterSamples = 1, bool presampled = false, bool cabin = false)
{
    float unusedDistance;
    EvaluateEmitter(s, view, lightSample, separated, primarySpecularRate, allAnalytic,
        d, r, l, emitterSamples, true, unusedDistance, presampled, false, cabin);
}

bool Scatter(Surface s, float3 samples, inout float3 direction, inout float3 throughput, out float bsdfPdf)
{
    float3 view = -direction;
    bsdfPdf = 0;
    if (s.material == 1 || s.material == 18)
    {
        float n1n2 = s.material == 18 ? WaterEta : 1.0 / 1.5;
        float eta = s.entering ? n1n2 : 1.0 / n1n2;
        float fresnel = GlassFresnel(saturate(dot(s.n, view)), eta);
        if (samples.z < fresnel)
            direction = reflect(direction, s.n);
        else
        {
            float3 refracted = refract(direction, s.n, eta);
            if (dot(refracted, refracted) == 0)
                direction = reflect(direction, s.n);
            else
            {
                direction = refracted;
                if (s.material == 1) throughput *= s.base;
            }
        }
        return true;
    }

    float probability = SpecularProbability(s, view);
    bool specular = samples.z < probability;
    float layerSample = (samples.z / probability);
    direction = specular ? SampleSpecular(s, view, samples.xy, layerSample) : CosineSample(s.n, samples.xy);
    float3 d, r;
    float2 pdf = EvaluateBsdf(s, view, direction, d, r);
    bsdfPdf = lerp(pdf.x, pdf.y, probability);
    if (bsdfPdf <= 0) return false;
    throughput *= (d + r) * (saturate(dot(s.n, direction)) / bsdfPdf);
    return true;
}

#if MACHI_SHARC
#include "MachiSharc.hlsl"
#endif

Plane FollowPath(float3 origin, float3 direction, float3 throughput, float bsdfPdf,
    uint3 path, uint stream, uint remaining, uint firstLightSamples, bool oceanReflect,
    bool splitIndirect, out float3 firstEmission, out float3 connectionNormal, bool presampled = false, bool cabin = false,
    float3 skyWeight = 0)
{
    firstEmission = connectionNormal = 0;
    Plane result = (Plane)0;
    result.roughness = 1;
    result.normal = -direction;
    result.hitDistance = SunRadianceFar.w;
    bool priorAnalytic = true;
    [loop]
    for (uint step = 0; step <= remaining; step++)
    {
        Hit hit = Trace(origin, direction, SunRadianceFar.w);
        if (hit.primitive == 0xffffffff)
        {
            float3 env;
            if (DistantOceanEnvironment(origin, direction, env))
            {
                result.color += throughput * env;
                break;
            }
            env = (oceanReflect && step == 0) ? OceanSkyRadiance(origin, direction, 0)
                : ReflectedEnvironment(origin, direction, step == 0 ? skyWeight : 0);
            result.color += throughput * env;
            // Non-delta vertices already integrate the disk by direct light sampling.
            if (bsdfPdf == 0) result.color += throughput * CelestialDisk(direction);
            break;
        }
        Surface s = Evaluate(hit, origin);
        bool firstSurface = result.hitDistance == SunRadianceFar.w;
        uint vertex = stream * 64 + step;
        if (firstSurface)
        {
            result.hitDistance = hit.t;
            result.position = s.p;
            result.previousPosition = s.previousP;
            result.normal = s.n;
            result.roughness = GuideRoughness(s);
        }
        if (any(s.emission > 0))
        {
            float analyticChance = priorAnalytic ? 0 : AnalyticLightControl.y;
            float emitterPdf = (1 - analyticChance) * EmissionPdf(hit)
                * hit.t * hit.t / max(abs(dot(s.face, direction)), 1e-6);
            uint lightSamples = step == 0 ? firstLightSamples : 1;
            if (step == 0 && cabin) emitterPdf *= CabinDensity(hit.instance, s.material);
            float weight = bsdfPdf > 0 ? PowerHeuristic(bsdfPdf, emitterPdf * lightSamples) : 1;
            result.color += throughput * s.emission * weight;
        }
        if (IsOceanMaterial(s.material) && s.entering)
            result.color += throughput * OceanVolumeRadiance(s, -direction);
        // At the budget boundary the last ray may still see a light or the sky.
        if (step == remaining) break;
        // Keep direct MIS and first-hit guides. Only replace the indirect tail on static diffuse receivers.
        bool diffuseReceiver = step == 0 && hit.instance == 0 && !IsOpticalMaterial(s.material)
            && !IsOceanMaterial(s.material) && s.roughness >= .45 && s.metal < .5 && s.wetCoverage < .1;
#if MACHI_SHARC && !SHARC_UPDATE
        [branch] if (SharcCellSize != 0 && stream == 3 && diffuseReceiver)
        {
            float3 cached;
            if (SharcGetCachedRadiance(MachiGrid(), GridSurface(s, 0), cached, false))
            {
                result.color += throughput * cached;
                result.cachedIndirect = true;
                break;
            }
        }
#endif
        if (splitIndirect && diffuseReceiver)
        {
            firstEmission = result.color;
            connectionNormal = s.face;
            result.color = 0;
            throughput = 1;
        }
        bool isOptical = s.material == 1 || s.material == 18;
        // Emission, guides and the water volume are already accounted for.
        // Sample the remaining lighting on faint paths independently, with
        // at most 4x compensation. Don't roulette through layers of glass.
        if (!isOptical && Sampling().lightingFloor < 1)
        {
            float energy = max(throughput.r, max(throughput.g, throughput.b));
            float probability = clamp(1.5 * energy, Sampling().lightingFloor, 1);
            if (PathSample(path, vertex, 8).x >= probability) break;
            throughput /= probability;
        }
        if (!isOptical)
        {
            float3 d, r, celestialD, celestialR, unusedDirection, unusedMomentD, unusedMomentS;
            DirectEmitters(s, -direction, PathSample(path, vertex, 3), false, 0, false, d, r, unusedDirection,
                1, presampled || UseLightTable());
            DirectCelestialLighting(s, -direction, PathSample(path, vertex, 4).xy, false, 1, 1,
                celestialD, celestialR, unusedMomentD, unusedMomentS);
            result.color += throughput * (d + r + celestialD + celestialR);
        }
        priorAnalytic = false;
        // A per-pixel sample above the survival ceiling cannot continue,
        // regardless of the scattered energy. Use the same variate below
        // so this is one roulette decision. Keep delta interfaces intact.
        float ceiling = Sampling().maxSurvival;
        float roulette = PathSample(path, vertex, 6).x;
        [branch] if (!isOptical && roulette >= ceiling) break;
        if (!Scatter(s, PathSample(path, vertex, 1), direction, throughput, bsdfPdf)) break;
        if (!isOptical)
        {
            float energy = max(throughput.r, max(throughput.g, throughput.b));
            float survive = clamp(energy, Sampling().minSurvival, ceiling);
            if (roulette >= survive) break;
            throughput /= survive;
        }
        origin = Offset(s, direction);
    }
    result.color = min(max(result.color, 0), 320);
    return result;
}
Plane Follow(float3 origin, float3 direction, float3 throughput, float bsdfPdf,
    uint3 path, uint stream, uint remaining, uint firstLightSamples, bool oceanReflect = false, bool cabin = false)
{
    float3 unusedEmission, unusedNormal;
    return FollowPath(origin, direction, throughput, bsdfPdf, path, stream, remaining, firstLightSamples,
        oceanReflect, false, unusedEmission, unusedNormal, false, cabin);
}

// Store the first non-delta surface after a chain of panes. A zero
// depth denotes a miss or an exhausted bounce budget.
struct OpticalEndpoint
{
    Surface surface;
    float3 direction, throughput;
    uint instance, stream, depth;
};
float3 ShadeEndpoint(OpticalEndpoint endpoint, uint3 path, float3 color)
{
    Surface s = endpoint.surface;
    float3 direction = endpoint.direction;
    float3 throughput = endpoint.throughput;
    uint instance = endpoint.instance, stream = endpoint.stream, depth = endpoint.depth;
    uint vertex = stream * 64 + depth;
    float3 celestialD, celestialS, beamDiffuse, beamSpecular, unusedMomentD, unusedMomentS, unusedDirection;
    DirectCelestialLighting(s, -direction, PathSample(path, vertex, 4).xy, false, 1, 1,
        celestialD, celestialS, unusedMomentD, unusedMomentS);
    DirectBeams(s, -direction, path, vertex, false, 1, 1, beamDiffuse, beamSpecular, unusedMomentD, unusedMomentS);
    color += throughput * (celestialD + celestialS + beamDiffuse + beamSpecular);
    bool cabin = CabinLightCount != 0 && instance == CabinInstance;
    // Keep both lobes and the original light samples behind raw glass.
    // Without a denoiser, sampling just one can pulse in bright shop windows.
    bool singleLobe = !Sampling().splitLobes;
    float specularRate = singleLobe ? clamp(SpecularProbability(s, -direction), .2, .8) : -1;
    uint lightCount = Sampling().opticalLights;
    // Stratify the triangle alias-table sample. Use the same number of
    // light samples in the matching BSDF-path MIS weight.
    [loop]
    for (uint stratum = 0; stratum < lightCount; stratum++)
    {
        float3 sample = PathSample(path, vertex, 3 + 32 * stratum);
        sample.x = (sample.x + stratum) / lightCount;
        float3 d, r;
        DirectEmitters(s, -direction, sample, true, specularRate, true, d, r, unusedDirection,
            lightCount, !cabin && singleLobe && UseLightTable(), cabin);
        color += throughput * (d + r) / lightCount;
    }
    // The light and BSDF estimators must agree on the probability of
    // selecting each lobe. A split path samples both with probability one.
    [loop]
    for (uint k = 0; k < (singleLobe ? 1 : 2); k++)
    {
        uint lobe = singleLobe ? uint(PathSample(path, vertex, 5).x < specularRate) : k;
        float3 sample = PathSample(path, vertex, 1 + lobe);
        float3 outgoing = lobe == 0 ? CosineSample(s.n, sample.xy) : SampleSpecular(s, -direction, sample.xy, sample.z);
        float3 diffuse, specular;
        float2 pdf = EvaluateBsdf(s, -direction, outgoing, diffuse, specular);
        float probability = lobe == 0 ? pdf.x : pdf.y;
        if (singleLobe) probability *= lobe == 0 ? 1 - specularRate : specularRate;
        if (probability <= 0) continue;
        float3 bsdf = lobe == 0 ? diffuse : specular;
        float3 weight = throughput * bsdf * (saturate(dot(s.n, outgoing)) / probability);
        if (!any(weight)) continue;
        Plane samplePath = Follow(Offset(s, outgoing), outgoing, weight, probability, path,
            stream * 2 + lobe + 9, MaxBounces - depth - 1, lightCount, false, cabin);
        color += samplePath.color;
    }
    return clamp(color, 0, 320);
}

Plane FollowOptical(float3 origin, float3 direction, float3 throughput, uint3 path, uint stream,
    bool inWater, bool reflectSky, out OpticalEndpoint endpoint)
{
    endpoint = (OpticalEndpoint)0;
    Plane result = (Plane)0;
    result.hitDistance = SunRadianceFar.w;
    result.roughness = 1;
    result.normal = -direction;
    float traveled = 0;
    [loop]
    for (uint depth = 1; depth <= MaxBounces; depth++)
    {
        Hit hit = Trace(origin, direction, SunRadianceFar.w);
        if (hit.primitive == 0xffffffff)
        {
            float3 env;
            if (DistantOceanEnvironment(origin, direction, env))
                result.deterministic = throughput * env;
            else
            {
                // Keep the transmitted cabin view and subsequent interfaces on their existing lighting path.
                env = ReflectedEnvironment(origin, direction, reflectSky && depth == 1 ? 1 : 0);
                result.deterministic = throughput * (env + CelestialDisk(direction));
            }
            return result;
        }
        traveled += hit.t;
        if (inWater)
        {
            throughput *= exp(-hit.t * float3(0.42, 0.075, 0.04));
            inWater = false;
        }
        Surface s = Evaluate(hit, origin, AllGroups, OpticalDetail);
        uint vertex = stream * 64 + depth;
        if (s.material == 1 || s.material == 18)
        {
            if (depth == MaxBounces) return result;
            // Keep the transmitted guide stable while sampling the secondary interface's reflected energy.
            float n1n2 = s.material == 18 ? WaterEta : 1.0 / 1.5;
            float eta = s.entering ? n1n2 : 1.0 / n1n2;
            float fresnel = GlassFresnel(saturate(dot(s.n, -direction)), eta);
            if (fresnel < 1 && PathSample(path, vertex, 7).x < fresnel)
            {
                float3 reflected = reflect(direction, s.n);
                Plane side = Follow(Offset(s, reflected), reflected, throughput, 0, path, stream * 64 + depth,
                    MaxBounces - depth - 1, 1);
                result.color += side.color;
            }
            float3 incoming = direction;
            ContinueOpticalPath(s, direction, throughput);
            bool reflected = dot(direction, s.n) * dot(incoming, s.n) < 0;
            inWater = s.material == 18 && (s.entering ? !reflected : reflected);
            origin = Offset(s, direction);
            continue;
        }

        result.hitDistance = traveled;
        result.position = s.p;
        result.previousPosition = s.previousP;
        result.normal = s.n;
        result.roughness = GuideRoughness(s);
        if (Lighting.w > 0)
        {
            result.albedo = s.base * (1 - s.metal);
            result.specularAlbedo = F0(s);
        }
        else if (TraceGuideMode == NrdGuides || TraceGuideMode == NrdSuperResolutionGuides)
        {
            float3 diffuseFactor, specularFactor;
            NRD_MaterialFactors(s.n, -direction, s.base * (1 - s.metal), F0(s), result.roughness, diffuseFactor, specularFactor);
            // Avoid amplifying noise through near-black absorption and grazing Fresnel weights.
            result.materialFactor = max(.04, throughput * (diffuseFactor + specularFactor));
        }
        // Preserve camera-visible emission along the ideal glass path.
        result.deterministic = throughput * s.emission;
        if (IsOceanMaterial(s.material) && s.entering)
            result.deterministic += throughput * OceanVolumeRadiance(s, -direction);
        if (depth == MaxBounces) return result;
        endpoint.surface = s;
        endpoint.direction = direction;
        endpoint.throughput = throughput;
        endpoint.instance = hit.instance;
        endpoint.stream = stream;
        endpoint.depth = depth;
        if (!Sampling().sampleOneEndpoint) result.color = ShadeEndpoint(endpoint, path, result.color);
        return result;
    }
    return result;
}

float2 MotionFromClip(float4 current, float4 previous)
{
    // A virtual reflection can cross the eye plane. Send its history lookup
    // off screen and keep even a grazing projection representable in RG16F.
    if (min(current.w, previous.w) <= .0001) return -SizeJitter.xy;
    float2 delta = previous.xy / previous.w - current.xy / current.w;
    return clamp(delta, -2, 2) * float2(.5, -.5) * SizeJitter.xy;
}
float2 Reproject(float3 p, float3 previous)
{
    return MotionFromClip(mul(float4(p, 1), ViewProjection), mul(float4(previous, 1), PreviousViewProjection));
}
float SignedViewZ(float3 p) { return mul(float4(p, 1), WorldToView).z; }
void ReflectPlane(Surface s, inout Plane plane)
{
    plane.position -= 2 * dot(plane.position - s.p, s.n) * s.n;
    plane.previousPosition -= 2 * dot(plane.previousPosition - s.previousP, s.previousNormal) * s.previousNormal;
    plane.normal = reflect(plane.normal, s.n);
}

float DeviceDepth(float3 position)
{
    float4 clip = mul(float4(position, 1), ViewProjection);
    return saturate(clip.z / clip.w);
}

float OceanViewDepthLimit() { return SunRadianceFar.w * .995; }

float OceanDeviceDepth(float3 position)
{
    // Both forms of water must stay below depth 1, even where a mesh hit
    // rounds to the far plane. Depth 1 identifies sky in the post passes.
    float depthLimit = -RayBasis[0].w + RayBasis[1].w / OceanViewDepthLimit();
    return min(DeviceDepth(position), depthLimit);
}

void CameraRay(uint2 pixel, out float3 origin, out float3 primary, out float limit)
{
    // Generating the ray directly avoids cancellation from unprojecting device Z=1.
    float3 eyeRay = WorldEyeRay(pixel);
    float nearDistance = RayBasis[2].w;
    float rayLength = length(eyeRay);
    origin = RayBasis[3].xyz + eyeRay * nearDistance;
    primary = eyeRay / rayLength;
    limit = (SunRadianceFar.w - nearDistance) * rayLength;
}

uint CameraInstanceMask()
{
    // Match MachiDxrBackend.TidegateLyricMask. The glyphs animate inside
    // their surface and are composited after temporal reconstruction.
    const uint tidegateLyrics = 4;
    return SkyHalfPixel > 0 ? (TransportRays & ~tidegateLyrics) : TransportRays;
}

Hit TracePrimarySurface(float3 origin, float3 direction, float limit)
{
    Hit hit = Trace(origin, direction, limit, CameraInstanceMask());
    if (hit.primitive != 0xffffffff || OceanParams.z <= 0) return hit;

    float meanDistance;
    if (!IntersectDistantOcean(origin, direction, meanDistance)) return hit;
    float2 meanPosition = origin.xz + direction.xz * meanDistance;
    if (dot(meanPosition, meanPosition) >= OceanDetailEnd * OceanDetailEnd) return hit;

    // The camera's far plane can cross the moving waves when the camera is
    // outside the detailed patch. Include this part of the ocean in the ray
    // before switching to the analytic surface at the end of the wave detail.
    const uint oceanInstanceMask = 2;
    return Trace(origin, direction, max(limit, meanDistance) + OceanDetailEnd, oceanInstanceMask);
}


// The lens resolves after temporal reconstruction. At a silhouette the
// jittered primary pixel can alternate between an object and the sky.
// Trace visibility only at the pixel centre, without shading the hit again.
float PostDepth(uint2 pixel)
{
    float3 ray = WorldEyeRay(pixel, 0);
    float len = length(ray);
    float nearZ = RayBasis[2].w;
    float3 eye = RayBasis[3].xyz;
    float3 direction = ray / len;
    Hit hit = TracePrimarySurface(eye + nearZ * ray, direction, (SunRadianceFar.w - nearZ) * len);
    float distance;
    if (hit.primitive != 0xffffffff)
        distance = nearZ + hit.t / len;
    else if (OceanParams.z > 0 && IntersectDistantOcean(eye, direction, distance))
        distance /= len;
    else
        return 1;
    return saturate(RayBasis[1].w / min(distance, OceanViewDepthLimit()) - RayBasis[0].w);
}

void StoreSurfaceDepth(uint2 pixel, float depth)
{
    if (CenterPostDepth == 0) Depth[pixel] = depth;
#if !MACHI_INLINE_TRACE
    else Depth[pixel] = PostDepth(pixel);
#endif
}

// Two spatial phases are shared by every eye ray. Resolve each sample
// on the real emitting mesh once, including its animated radiance.
static const uint FogStrata = 24;
static const uint FogSamples = FogStrata * 2;
struct FogSample
{
    float3 p, normal, radiance;
    bool twoSided;
};

FogSample SampleFogLight(AnalyticEmitter light, bool mesh, uint i, float phase)
{
    FogSample result;
    float2 uv = frac(float2(.7548777, .5698403) * i + phase);
    result.twoSided = false;
    if (mesh)
    {
        Hit hit;
        result.p = SampleAperture(light, uv, result.normal, hit);
        Surface lamp = Evaluate(hit, 0, EmitterGroup);
        result.radiance = lamp.emission * light.area;
        result.twoSided = !OneSidedLight(lamp.material);
    }
    else
    {
        uint profile = light.flags & AnalyticProfileMask;
        result.p = SampleBeam(light, uv, result.normal);
        result.radiance = light.radianceInner.rgb * (profile != 0 ? HeadlightIntensity : Lighting.z);
    }
    return result;
}

#if MACHI_INLINE_TRACE
void PresampleFog(uint index)
{
    uint fixture = index / FogSamples;
    uint phaseSlot = index % FogSamples;
    float phase = phaseSlot >= FogStrata ? .75 : .25;
    FogSample s = SampleFogLight(AnalyticLights[fixture], fixture >= (uint)AnalyticLightControl.x, phaseSlot % FogStrata, phase);
    uint address = LightAddress(2 * LightSampleCount + index);
    PrimaryHits[address] = asuint(float4(s.p, 0));
    PrimaryHits[address + 1] = asuint(float4(s.normal, (float)s.twoSided));
    PrimaryHits[address + 2] = asuint(float4(s.radiance, 0));
}
#endif

FogSample ReadFogSample(uint fixture, AnalyticEmitter light, bool mesh, uint i, float phase)
{
#if MACHI_INLINE_TRACE
    if (fixture >= FogTableCount) return SampleFogLight(light, mesh, i, phase);
    uint index = fixture * FogSamples + (phase > .5 ? FogStrata : 0) + i;
    uint address = LightAddress(2 * LightSampleCount + index);
    FogSample s;
    s.p = asfloat(PrimaryHits[address].xyz);
    float4 packed = asfloat(PrimaryHits[address + 1]);
    s.normal = packed.xyz;
    s.twoSided = packed.w != 0;
    s.radiance = asfloat(PrimaryHits[address + 2].xyz);
    return s;
#else
    return SampleFogLight(light, mesh, i, phase);
#endif
}
#if MACHI_INLINE_TRACE
[numthreads(8, 8, 1)]
void TracePrimary(uint2 pixel : SV_DispatchThreadID)
{
    if (any(pixel >= (uint2)SizeJitter.xy)) return;
    float3 origin, primary;
    float limit;
    CameraRay(pixel, origin, primary, limit);
    Hit hit = TracePrimarySurface(origin, primary, limit);
    uint group = SolidGroup;
    if (hit.primitive != 0xffffffff)
    {
        uint info = TriangleRecord(hit);
        group = info == OceanTag ? OceanGroup : info >= GlassTag ? OpticalGroup : SolidGroup;
    }
    // DXR instance IDs occupy the lower 24 bits. Each pixel belongs to exactly one shading dispatch.
    uint index = pixel.y * (uint)SizeJitter.x + pixel.x;
    PrimaryHits[index] = uint4(hit.primitive, hit.instance | (group << 24), asuint(hit.bary));
    if (CenterPostDepth != 0) Depth[pixel] = PostDepth(pixel);
    if (SamplesPerPixel == 1 && group == OpticalGroup)
    {
        // One reservation per wave, regardless of how sparse the glass is.
        uint base = 0;
        uint count = WaveActiveCountBits(true);
        if (WaveIsFirstLane()) InterlockedAdd(OpticalPixels[0], count, base);
        uint slot = WaveReadLaneFirst(base) + WavePrefixCountBits(true);
        OpticalPixels[1 + slot] = pixel.x | (pixel.y << 16);
    }
    if (index < 2 * LightSampleCount && Lighting.x > 0) PresampleEmitter(index);
    if (FogAmount > 0)
    {
        uint total = FogTableCount * FogSamples;
        [loop] for (uint i = index; i < total; i += (uint)SizeJitter.x * (uint)SizeJitter.y)
            PresampleFog(i);
    }
}
#endif

#include "MachiRestir.hlsl"

struct SolidRay
{
    float3 origin, direction, weight;
    float pdf;
    float3 skyWeight;
};

SolidRay SpawnSolidRay(Surface s, float3 view, uint3 path, bool specular, bool splitLobes, float specularRate,
    out float probability)
{
    float3 samples = PathSample(path, 0, specular ? 2 : 1);
    float3 direction = specular ? SampleSpecular(s, view, samples.xy, samples.z) : CosineSample(s.n, samples.xy);
    probability = splitLobes ? 1 : specular ? specularRate : 1 - specularRate;
    float3 sampledDiffuse, sampledSpecular;
    float waterSpecular;
    float2 conditionalPdf = EvaluateBsdf(s, view, direction, sampledDiffuse, sampledSpecular, waterSpecular);
    float pdf = (specular ? conditionalPdf.y : conditionalPdf.x) * probability;
    SolidRay ray = (SolidRay)0;
    if (pdf <= 0) return ray;
    float3 value = specular ? sampledSpecular : sampledDiffuse;
    ray.weight = value * saturate(dot(s.n, direction)) / pdf;
    ray.origin = Offset(s, direction);
    ray.direction = direction;
    ray.pdf = pdf;
    // Both microfacet lobes contribute to a sampled direction. The substrate
    // may have a coloured specular response in authored community scenes.
    if (specular)
        ray.skyWeight = s.reflectsSky ? 1 : waterSpecular / max(sampledSpecular, 1e-12);
    return ray;
}

// Use the actual primary depth before virtual reflection/transmission
// guides override it. Sky misses already carry their own atmospheric veil.
float PrimaryTransmission(uint2 pixel, float3 primary, float depth)
{
    float transmissionToEye = 1;
    [branch] if (SkyHalfPixel>0 && OceanParams.z<=0 && depth<1)
    {
        float3 eye=RayBasis[3].xyz;
        float reach=RayBasis[1].w/(depth+RayBasis[0].w)*length(WorldEyeRay(pixel));
        float h0=max(0,eye.y-GroundY);
        float h1=max(0,eye.y+primary.y*reach-GroundY);
        transmissionToEye=MachiTransmission(eye,primary,reach,FogFocus,false,
            h0,h1,-1.8*RainSlope*HemiGroundTime.w,SkyWeather);
    }
    return transmissionToEye;
}

void StoreNoisy(uint2 pixel, float3 noisyColor, float transmissionToEye)
{
    if (SkyHalfPixel>0 && OceanParams.z<=0)
        noisyColor=lerp(MachiMist(SkyBottom.rgb,SkyWeather.w,SkyWeather.z,false),noisyColor,transmissionToEye);
    Noisy[pixel] = float4(min(NRD_FP16_MAX, noisyColor), 1);
}

void ShadeScene(uint2 pixel, uint group, uint sampleLane = 0, uint sampleStride = 1, bool resample = false)
{
#if MACHI_INLINE_TRACE
    if (any(pixel >= (uint2)SizeJitter.xy)) return;
    uint4 packed = PrimaryHits[pixel.y * (uint)SizeJitter.x + pixel.x];
    if ((packed.y >> 24) != group)
    {
        if (resample) StoreReservoirs(pixel, (RestirRecord)0);
        return;
    }
    Hit hit = { 0, packed.x, asfloat(packed.zw), packed.y & 0xffffff };
#endif
    float3 origin, primary;
    float limit;
    CameraRay(pixel, origin, primary, limit);
    bool writeDenoiser = UsesNrd();
    bool writeMoments = writeDenoiser && DirectionalNrd != 0;
    bool writeRayReconstruction = TraceGuideMode == RayReconstructionGuides;
    bool needsGeometryGuides = writeDenoiser || writeRayReconstruction;
    bool writeMotion = writeDenoiser || TraceGuideMode == RawMotionGuides;

    RestirRecord reservoirs = (RestirRecord)0;
    uint firstSample = (uint)SunDirectionFrame.w * SamplesPerPixel;
    float inverseSpp = rcp((float)SamplesPerPixel);
    float3 d = 0, r = 0, dFactor = 1, sFactor = 1;
    CelestialShadow shadow = (CelestialShadow)0;
    shadow.blocker = NRD_FP16_MAX;
    float3 skyColor = MachiSkyGradient(primary, SkyBottom.rgb, SkyWetness.rgb) + VisibleCelestialDisk(primary);
    float3 deterministic = skyColor;
    float3 dDirection = -primary, sDirection = -primary;
    float dDistance = 0, sDistance = 0;
    float3 worldNormal = -primary;
    float roughness = 1, z = -1e6, depth = 1;
    float2 motion = 0;
    float3 rawAlbedo = 0, rawSpecular = 0;
    float reflectionDominance = 0, neonPeak = 0;
    Plane reflection = (Plane)0, transmission = (Plane)0;
    reflection.hitDistance = transmission.hitDistance = SunRadianceFar.w;
    reflection.normal = transmission.normal = -primary;
    reflection.roughness = transmission.roughness = 1;
    bool hasGlossyR = false;
    float3 glossyPos = 0, glossyPrevPos = 0;
#if !MACHI_INLINE_TRACE
    Hit hit = TracePrimarySurface(origin, primary, limit);
#endif
    // TracePrimary sends misses to SolidGroup. An inline ocean pixel always has a water hit.
    if (group == OceanGroup || hit.primitive != 0xffffffff)
    {
        Surface s = Evaluate(hit, origin, group, PrimaryDetail);
        deterministic = s.emission;
        neonPeak = s.neonPeak;
        bool opticalSurface = group == OpticalGroup || (group == AllGroups && IsOpticalMaterial(s.material));
        bool oceanSurface = group == OceanGroup || (group == AllGroups && s.material == OceanMaterial);
        float oceanBlend = oceanSurface ? OceanDistanceBlend(length(s.p.xz)) : 0;
        float oceanDistance = 0;
        float4 distantWater = float4(s.n, s.roughness);
        if (oceanSurface)
        {
            oceanDistance = length(s.p - RayBasis[3].xyz);
            if (oceanBlend > 0) distantWater = DistantOceanSurface(s.p.xz, primary, oceanDistance);
        }
        if (needsGeometryGuides)
        {
            worldNormal = oceanBlend > 0 ? normalize(lerp(s.n, distantWater.xyz, oceanBlend)) : s.n;
            roughness = lerp(GuideRoughness(s), distantWater.w, oceanBlend);
            rawAlbedo = opticalSurface ? 0 : s.base * (1 - s.metal);
            rawSpecular = F0(s);
            // Glass has no primary diffuse or specular lighting. Its reflection and transmission use their
            // own view depths, so exclude the empty lobes from neighboring surface histories.
            if (!opticalSurface)
            {
                z = SignedViewZ(s.p);
                if (oceanSurface) z = max(z, -OceanViewDepthLimit());
            }
        }
        depth = oceanSurface ? OceanDeviceDepth(s.p) : DeviceDepth(s.p);
        if (writeMotion || writeRayReconstruction) motion = Reproject(s.p, s.previousP);
        if (opticalSurface)
        {
            float3 reflected = reflect(primary, s.n);
            float n1n2 = s.material == 18 ? WaterEta : 1.0 / 1.5;
            float eta = s.entering ? n1n2 : 1.0 / n1n2;
            float fresnel = GlassFresnel(saturate(dot(s.n, -primary)), eta);
            float3 refracted = fresnel < 1 ? refract(primary, s.n, eta) : 0;
            bool tir = fresnel >= 1 || dot(refracted, refracted) == 0;
            float3 transmissionDirection = tir ? reflected : refracted;
            float3 transmissionOrigin = Offset(s, transmissionDirection);
            float3 transmissionWeight = tir ? 0 : (1 - fresnel) * (s.material == 18 ? 1.0 : s.base);
            float3 reflectionWeight = tir ? 1 : fresnel;
            const float3 luma = float3(.2126, .7152, .0722);
            reflectionDominance = dot(reflectionWeight - transmissionWeight, luma);
            OpticalEndpoint selected = (OpticalEndpoint)0;
            float endpointWeight = 0;
            [loop]
            for (uint optical = 0; optical < (tir ? 1 : 2); optical++)
            {
                float3 direction = optical == 0 ? reflected : transmissionDirection;
                float3 originOnPane = optical == 0 ? Offset(s, direction) : transmissionOrigin;
                float3 throughput = optical == 0 ? reflectionWeight : transmissionWeight;
                bool inWater = s.material == 18 && optical == 1 && s.entering;
                Plane branch = (Plane)0;
                float3 radiance = 0;
                [loop]
                for (uint i = sampleLane; i < SamplesPerPixel; i += sampleStride)
                {
                    OpticalEndpoint endpoint;
                    Plane sample = FollowOptical(originOnPane, direction, throughput, uint3(pixel, firstSample + i),
                        optical + 1, inWater, optical == 0, endpoint);
                    if (Sampling().sampleOneEndpoint && endpoint.depth != 0)
                    {
                        // Both paths keep their guides, sky and visible emission.
                        // Only RR can combine both guides with one lighting integral.
                        // A weak reflection still gets a chance to see bright lamps.
                        float weight = max(.12, dot(endpoint.throughput, luma));
                        endpointWeight += weight;
                        if (selected.depth == 0 || PathSample(uint3(pixel, firstSample), 0, 10).x * endpointWeight < weight)
                            selected = endpoint;
                    }
                    // Ideal transmission/reflection geometry is shared by all samples.
                    if (i == 0) branch = sample;
                    radiance += sample.color;
                }
#if MACHI_INLINE_TRACE
                if (sampleStride == 4)
                {
                    radiance += QuadReadAcrossX(radiance);
                    radiance += QuadReadAcrossY(radiance);
                }
#endif
                branch.color = radiance * inverseSpp;
                if (optical == 0) reflection = branch;
                else transmission = branch;
            }
            if (Sampling().sampleOneEndpoint && selected.depth != 0)
            {
                // Compensate only this estimate by its selection probability.
                selected.throughput *= endpointWeight / max(.12, dot(selected.throughput, luma));
                float3 radiance = ShadeEndpoint(selected, uint3(pixel, firstSample), 0);
                if (selected.stream == 1) reflection.color += radiance;
                else transmission.color += radiance;
            }
            if (sampleLane != 0) return;
            // Reflect the first non-glass world point and normal into the incident camera space.
            ReflectPlane(s, reflection);
            sDistance = reflection.hitDistance;
        }
        else if (oceanBlend >= 1)
        {
            deterministic = DistantOceanRadiance(s.p, distantWater, primary);
            sDistance = SunRadianceFar.w;
        }
        else if (oceanSurface)
        {
            float3 view = -primary;
            if (writeDenoiser)
                NRD_MaterialFactors(s.n, view, 0, rawSpecular, roughness, dFactor, sFactor);
            float nv = saturate(dot(s.n, view));
            float waterF = OceanSkyReflectance(s, nv);
            float clearWater = (1.0 - waterF) * s.wetCoverage;
            float3 reflected = reflect(primary, s.n);
            // A change in microfacet slope moves the reflection by twice that angle.
            float reflectionRadius = min(.5, 2 * WaterAlpha(s));
            float3 skyReflection = OceanSkyRadiance(s.p, reflected, reflectionRadius) * waterF;
            // Keep traced sky misses and ship hits in the same denoiser signal.
            float reflectionWeight = CruiseReflectionWeight(s.p, reflected) * (1 - oceanBlend);
            float nearShipSq = dot(s.p.xz, s.p.xz);
            // Finish refraction before the reflection path so foam, depth and
            // transmission weights need not survive its bounce loop.
            float3 volume = PrimaryOceanVolume(s, primary, clearWater, nearShipSq);
            deterministic += skyReflection * (1.0 - reflectionWeight);
            deterministic += volume;
            if (oceanBlend > 0)
                deterministic = lerp(deterministic, DistantOceanRadiance(s.p, distantWater, primary), oceanBlend);
            float3 momentS = 0;
            uint specularRays = 0;
            if (writeDenoiser) sDistance = NRD_FrontEnd_SpecHitDistAveraging_Begin();
            [loop]
            for (uint i = 0; i < SamplesPerPixel; i++)
            {
                uint3 path = uint3(pixel, firstSample + i);
                float3 sampleD, sampleS, unusedMomentD, celestialMomentS;
                DirectCelestialLighting(s, view, PathSample(path, 0, 4).xy, writeMoments, 1, sFactor,
                    sampleD, sampleS, unusedMomentD, celestialMomentS);
                if (writeMoments) momentS += celestialMomentS;
                if (nearShipSq < 40.0 * 40.0)
                {
                    float3 emitD, emitS, lightDirection;
                    DirectEmitters(s, view, PathSample(path, 0, 3), true, -1, true, emitD, emitS, lightDirection);
                    sampleD += emitD;
                    sampleS += emitS;
                    if (writeMoments) momentS += lightDirection * _NRD_Luminance(emitS / sFactor);
                }
                d += sampleD;
                r += sampleS;
            }
            if (reflectionWeight > 0)
            {
                // Balance a strong nearby hull reflection with the opposite azimuth of
                // the same visible-normal sample.
                float pairWeight = SamplesPerPixel == 1 && !writeRayReconstruction
                    ? .5 * smoothstep(.15, .55, reflectionWeight) * (1 - smoothstep(18 * 18, 25 * 25, nearShipSq)) : 0;
                uint reflectionSamples = SamplesPerPixel + (pairWeight > 0 ? 1u : 0u);
                [loop] for (uint i = 0; i < reflectionSamples; ++i)
                {
                    bool paired = i == SamplesPerPixel;
                    uint3 path = uint3(pixel, firstSample + (paired ? 0u : i));
                    float3 outgoingS = reflected;
                    float3 samples = PathSample(path, 0, 2);
                    if (paired) samples.y = frac(samples.y + .5);
                    float3 direction = SampleSpecular(s, view, samples.xy, samples.z);
                    float3 sampledDiffuse, sampledSpecular;
                    float2 conditionalPdf = EvaluateBsdf(s, view, direction, sampledDiffuse, sampledSpecular);
                    float3 tracedReflection = skyReflection;
                    if (conditionalPdf.y > 0)
                    {
                        float3 weight = sampledSpecular * saturate(dot(s.n, direction)) / conditionalPdf.y;
                        Plane sample = Follow(Offset(s, direction), direction, weight, conditionalPdf.y, path, paired ? 5u : 4u,
                            min(MaxBounces - 1, 3u), 1, true);
                        tracedReflection = sample.color;
                        AddSpecularHitDistance(sDistance, sample.hitDistance, writeDenoiser);
                        specularRays++;
                        outgoingS = direction;
                    }
                    float3 reflectionSample = tracedReflection * (reflectionWeight * (paired ? pairWeight : 1 - pairWeight));
                    r += reflectionSample;
                    if (writeMoments) momentS += outgoingS * _NRD_Luminance(reflectionSample / sFactor);
                }
            }
            if (writeDenoiser)
            {
                dDirection = s.n;
                dDistance = 4.0;
                if (writeMoments) sDirection = momentS / max(1e-8, _NRD_Luminance(r / sFactor));
            }
            d *= inverseSpp;
            r *= inverseSpp;
            if (writeDenoiser)
            {
                NRD_FrontEnd_SpecHitDistAveraging_End(sDistance);
                if (reflectionWeight == 0) sDistance = SunRadianceFar.w; // Only distant sky and direct lighting.
            }
            else if (writeRayReconstruction)
                sDistance = specularRays > 0 ? sDistance / specularRays : SunRadianceFar.w;
            if (writeDenoiser && Lighting.w == 0 && reflectionWeight > 0.0 && s.wetCoverage > .45 && nearShipSq < 42.0 * 42.0)
            {
                Hit guideHit = Trace(Offset(s, reflected), reflected, SunRadianceFar.w);
                if (guideHit.primitive != 0xffffffff) sDistance = sDistance > 0 ? min(sDistance, guideHit.t) : guideHit.t;
            }
            if (oceanBlend > 0)
            {
                d *= 1 - oceanBlend;
                r *= 1 - oceanBlend;
            }
        }
        else
        {
#ifdef MACHI_SOLID_RR
            // A solid hit has no virtual optical planes. Retire all primary guides
            // except specular distance and glossy reflection motion before tracing.
            StoreSurfaceDepth(pixel, depth);
            ReconstructionDepth[pixel] = depth;
            ReconstructionMotion[pixel] = motion;
            Albedo[pixel] = float4(rawAlbedo, 1);
            SpecularAlbedo[pixel] = float4(rawSpecular, 1);
            LinearNormal[pixel] = float4(worldNormal, roughness);
            if (NeonPeakEnabled != 0 || SteadyBoardDiffuseLimit > 0)
                NeonPeak[pixel] = float2(max(neonPeak, 0), max(-neonPeak, 0));
            float solidTransmission = PrimaryTransmission(pixel, primary, depth);
#endif
            float3 view = -primary;
            // The two denoisers can reconstruct a missing lobe from nearby
            // samples. Keep both wet lobes in the raw image.
            bool splitLobes = s.wetCoverage > .02 && Sampling().splitLobes;
            float specularRate = clamp(SpecularProbability(s, view), .25, .75);
            bool reuse = resample && hit.instance == 0;
            if (reuse) InitializeReceiver(s, reservoirs);
            if (writeDenoiser) NRD_MaterialFactors(s.n, view, rawAlbedo, rawSpecular, roughness, dFactor, sFactor);
            float3 momentD = 0, momentS = 0;
            uint diffuseRays = 0, specularRays = 0;
            if (writeDenoiser) sDistance = NRD_FrontEnd_SpecHitDistAveraging_Begin();
#ifdef MACHI_SOLID_RR
            const uint i = 0;
#else
            [loop]
            for (uint i = 0; i < SamplesPerPixel; i++)
#endif
            {
                uint3 path = uint3(pixel, firstSample + i);
                float3 sampleD, sampleS, celestialD, celestialS, celestialMomentD, celestialMomentS;
                float3 lightDirection, beamD, beamS, beamMomentD, beamMomentS;
                bool reuseSample = reuse && i == 0;
                // Additional samples can cheaply compare two fresh points in the
                // inline table. Only the first sample reads and writes history.
#if MACHI_INLINE_TRACE
                bool resampleLight = reuse;
#else
                bool resampleLight = reuseSample;
#endif
                if (resampleLight && Lighting.x > 0)
                    ResampleDirect(s, view, path, reuseSample, splitLobes ? -1 : specularRate,
                        reservoirs, sampleD, sampleS, lightDirection);
                else
                    DirectEmitters(s, view, PathSample(path, 0, 3), true, splitLobes ? -1 : specularRate, true,
                        sampleD, sampleS, lightDirection, 1, resample || (needsGeometryGuides && UseLightTable()));
                DirectCelestialLighting(s, view, PathSample(path, 0, 4).xy, writeMoments, dFactor, sFactor,
                    celestialD, celestialS, celestialMomentD, celestialMomentS, ShadowLight, shadow);
                DirectBeams(s, view, path, 0, writeMoments, dFactor, sFactor, beamD, beamS, beamMomentD, beamMomentS);
                if (writeMoments)
                {
                    momentD += lightDirection * _NRD_Luminance(sampleD / dFactor) + celestialMomentD + beamMomentD;
                    momentS += lightDirection * _NRD_Luminance(sampleS / sFactor) + celestialMomentS + beamMomentS;
                }
                sampleD += celestialD;
                sampleS += celestialS;
                bool stratify = writeDenoiser || (writeRayReconstruction && SamplesPerPixel == 1);
                float choice = stratify ? StratifiedLobeSample(path) : PathSample(path, 0, 5).x;
                [loop]
                for (uint lobe = 0; lobe < (splitLobes ? 2 : 1); lobe++)
                {
                    bool specular = splitLobes ? lobe == 1 : choice < specularRate;
                    float probability;
                    SolidRay ray = SpawnSolidRay(s, view, path, specular, splitLobes, specularRate, probability);
                    if (ray.pdf <= 0) continue;
                    bool reuseDiffuse = reuseSample && !specular && MaxBounces > 1;
                    float3 firstEmission, connectionNormal;
                    Plane sample = FollowPath(ray.origin, ray.direction, ray.weight, ray.pdf, path, specular ? 4 : 3,
                        MaxBounces - 1, 1, false, reuseDiffuse, firstEmission, connectionNormal, resample,
                        false, ray.skyWeight);
                    if (reuseDiffuse && !sample.cachedIndirect)
                        ResampleIndirect(s, view, path, probability, ray.weight, firstEmission, connectionNormal,
                            reservoirs, sample, ray.direction);
                    if (specular)
                    {
                        sampleS += sample.color;
                        if (writeMoments) momentS += ray.direction * _NRD_Luminance(sample.color / sFactor);
                        AddSpecularHitDistance(sDistance, sample.hitDistance, writeDenoiser);
                        if (writeRayReconstruction && !hasGlossyR && roughness < .35 &&
                            sample.hitDistance > 0 && sample.hitDistance < SunRadianceFar.w)
                        {
                            float3 reflectedPos = sample.position - 2 * dot(sample.position - s.p, s.n) * s.n;
                            float reflectedZ = SignedViewZ(reflectedPos);
                            if (reflectedZ < -.1 && reflectedZ > -SunRadianceFar.w)
                            {
                                hasGlossyR = true;
                                glossyPos = reflectedPos;
                                glossyPrevPos = sample.previousPosition - 2 * dot(sample.previousPosition - s.previousP, s.previousNormal) * s.previousNormal;
                            }
                        }
                        specularRays++;
                    }
                    else
                    {
                        sampleD += sample.color;
                        if (writeMoments) momentD += ray.direction * _NRD_Luminance(sample.color / dFactor);
                        dDistance += sample.hitDistance;
                        diffuseRays++;
                    }
                }
                d += sampleD + beamD;
                r += sampleS + beamS;
            }
#ifdef MACHI_SOLID_RR
            // The single sampled lobe contributes at most one specular distance.
            ReflectionMotion[pixel] = hasGlossyR ? Reproject(glossyPos, glossyPrevPos) : motion;
            SpecularDistance[pixel] = sDistance;
            StoreNoisy(pixel, deterministic + d + r, solidTransmission);
            return;
#else
            if (writeMoments)
            {
                // RELAX stores the luminance-weighted first moment in SH1.
                dDirection = momentD / max(1e-8, _NRD_Luminance(d / dFactor));
                sDirection = momentS / max(1e-8, _NRD_Luminance(r / sFactor));
            }
            if (writeDenoiser)
            {
                dDistance /= max(1u, diffuseRays);
                NRD_FrontEnd_SpecHitDistAveraging_End(sDistance);
            }
            else if (writeRayReconstruction) sDistance /= max(1u, specularRays);
            d *= inverseSpp;
            r *= inverseSpp;
            // Keep the NRD hit distance stable when wet microfacets sample
            // different geometry. This ray supplies a guide, never radiance.
            if (writeDenoiser && Lighting.w == 0 && s.wetCoverage > .45)
            {
                float3 direction = reflect(primary, s.n);
                if (dot(direction, s.face) > 0)
                {
                    Hit guideHit = Trace(Offset(s, direction), direction, SunRadianceFar.w);
                    if (guideHit.primitive != 0xffffffff) sDistance = sDistance > 0 ? min(sDistance, guideHit.t) : guideHit.t;
                }
            }
#endif
        }
        if (oceanSurface)
        {
            float air = OceanAirTransmittance(oceanDistance, OceanParams.x);
            d *= air;
            r *= air;
            deterministic = lerp(SkyBottom.rgb, deterministic, air);
        }
    }
    else
    {
        float3 eye = RayBasis[3].xyz;
        float oceanDistance;
        if (OceanParams.z > 0 && IntersectDistantOcean(eye, primary, oceanDistance))
        {
            float3 position = eye + primary * oceanDistance;
            float4 distantWater = DistantOceanSurface(position.xz, primary, oceanDistance);
            worldNormal = distantWater.xyz;
            deterministic = lerp(SkyBottom.rgb, DistantOceanRadiance(position, distantWater, primary), OceanAirTransmittance(oceanDistance, OceanParams.x));
            roughness = distantWater.w;
            rawAlbedo = OceanBodyColor;
            rawSpecular = WaterF0;
            sDistance = SunRadianceFar.w;
            // Separate the distant surface from sky in depth while reprojecting
            // its actual world position, which lies beyond the finite camera range.
            z = max(SignedViewZ(position), -OceanViewDepthLimit());
            depth = OceanDeviceDepth(position);
            if (writeMotion || writeRayReconstruction) motion = Reproject(position, position);
        }
        else if (writeMotion || writeRayReconstruction)
        {
            // Keep subpixel geometry against the sky in the reconstructed
            // color. Secondary lighting paths still use the analytic sky.
            if (SkyHalfPixel>0)
                deterministic = SkyAtmosphere(eye, primary, SkyBottom.rgb, SkyWetness.rgb,
                    SunDirectionFrame.xyz, SolarIrradiance, MoonDirection.xyz, LunarIrradiance,
                    SkyWeather, HemiGroundTime.w, SkyFlash, SkyHalfPixel, OceanParams.z>0);
            // A sky direction reprojects under camera rotation, independently of translation.
            motion = MotionFromClip(mul(float4(primary, 0), ViewProjection), mul(float4(primary, 0), PreviousViewProjection));
        }
    }

    if (resample) StoreReservoirs(pixel, reservoirs);
    bool validR = false, validT = false;
    float reflectedZ = 0, transmittedZ = 0;
    float2 reflectionMotion = 0, transmissionMotion = 0;
    if (needsGeometryGuides)
    {
        reflectedZ = SignedViewZ(reflection.position);
        transmittedZ = SignedViewZ(transmission.position);
        validR = reflection.hitDistance < SunRadianceFar.w && reflectedZ < -.1 && reflectedZ > -SunRadianceFar.w;
        validT = transmission.hitDistance < SunRadianceFar.w && transmittedZ < -.1 && transmittedZ > -SunRadianceFar.w;
        if (validR) reflectionMotion = Reproject(reflection.position, reflection.previousPosition);
        else if (writeRayReconstruction && hasGlossyR) reflectionMotion = Reproject(glossyPos, glossyPrevPos);
        else reflectionMotion = motion;
        transmissionMotion = validT ? Reproject(transmission.position, transmission.previousPosition) : 0;
        ReflectionMotion[pixel] = reflectionMotion;
    }
    float transmissionToEye = PrimaryTransmission(pixel, primary, depth);
    if (writeDenoiser)
    {
        // REBLUR uses normalized distance and YCoCg. Optical signals below stay in RELAX format.
        if (UseReblur != 0)
        {
            float3 parameters = float3(3, .1, 20); // nrd::ReblurHitDistanceParameters
            float diffuseHit = REBLUR_FrontEnd_GetNormHitDist(dDistance, z, parameters, 1);
            float specularHit = REBLUR_FrontEnd_GetNormHitDist(sDistance, z, parameters, roughness);
            if (writeMoments)
            {
                float4 dSh, sSh;
                Diffuse[pixel] = REBLUR_FrontEnd_PackSh(d / dFactor, diffuseHit, dDirection, dSh, true);
                Specular[pixel] = REBLUR_FrontEnd_PackSh(r / sFactor, specularHit, sDirection, sSh, true);
                DiffuseSh[pixel] = dSh;
                SpecularSh[pixel] = sSh;
            }
            else
            {
                Diffuse[pixel] = REBLUR_FrontEnd_PackRadianceAndNormHitDist(d / dFactor, diffuseHit, true);
                Specular[pixel] = REBLUR_FrontEnd_PackRadianceAndNormHitDist(r / sFactor, specularHit, true);
            }
        }
        else if (writeMoments)
        {
            float4 dSh, sSh;
            Diffuse[pixel] = RELAX_FrontEnd_PackSh(d / dFactor, dDistance, dDirection, dSh, true);
            Specular[pixel] = RELAX_FrontEnd_PackSh(r / sFactor, sDistance, sDirection, sSh, true);
            DiffuseSh[pixel] = dSh;
            SpecularSh[pixel] = sSh;
        }
        else
        {
            Diffuse[pixel] = RELAX_FrontEnd_PackRadianceAndHitDist(d / dFactor, dDistance, true);
            Specular[pixel] = RELAX_FrontEnd_PackRadianceAndHitDist(r / sFactor, sDistance, true);
        }
        Normal[pixel] = NRD_FrontEnd_PackNormalAndRoughness(worldNormal, roughness, 0);
        ViewZ[pixel] = z;
        if (ShadowLight != 0)
        {
            // Energy-weighted visibility retains partial coverage at higher spp and colored transmission.
            float blocker = any(shadow.unshadowed > 0) ? shadow.blocker : 0;
            float3 visibility = shadow.visible / max(1e-8, shadow.unshadowed);
            Unshadowed[pixel] = float4(min(NRD_FP16_MAX, shadow.unshadowed * inverseSpp), 1);
            Penumbra[pixel] = SIGMA_FrontEnd_PackPenumbra(blocker, tan(MachiCelestialRadius));
            ShadowTranslucency[pixel] = SIGMA_FrontEnd_PackTranslucency(blocker, visibility);
        }

        // Glass excludes the primary SH lobes, so their factor textures can hold both virtual materials.
        if (validR) dFactor = reflection.materialFactor;
        if (validT) sFactor = transmission.materialFactor;
        DiffuseFactor[pixel] = float4(dFactor, transmissionToEye);
        SpecularFactor[pixel] = float4(sFactor, 1);

        Reflection[pixel] = RELAX_FrontEnd_PackRadianceAndHitDist(validR ? reflection.color / dFactor : 0, reflection.hitDistance, true);
        ReflectionNormal[pixel] = NRD_FrontEnd_PackNormalAndRoughness(reflection.normal, reflection.roughness, 0);
        ReflectionZ[pixel] = validR ? reflectedZ : -1e6;
        Transmission[pixel] = RELAX_FrontEnd_PackRadianceAndHitDist(validT ? transmission.color / sFactor : 0, transmission.hitDistance, true);
        TransmissionNormal[pixel] = NRD_FrontEnd_PackNormalAndRoughness(transmission.normal, transmission.roughness, 0);
        TransmissionZ[pixel] = validT ? transmittedZ : -1e6;
        TransmissionMotion[pixel] = transmissionMotion;
        float3 direct = deterministic + reflection.deterministic + transmission.deterministic
            + (validR ? 0 : reflection.color) + (validT ? 0 : transmission.color);
        // Keep the current glass sample's luminance separate from emission for the SR resolve.
        float opticalLuma = _NRD_Luminance((validR ? reflection.color : 0) + (validT ? transmission.color : 0));
        Deterministic[pixel] = min(NRD_FP16_MAX, float4(direct, opticalLuma));
    }
    if (writeMotion) Motion[pixel] = motion;
    float3 noisyColor = deterministic + reflection.deterministic + transmission.deterministic
        + d + r + shadow.visible * inverseSpp + reflection.color + transmission.color;
    StoreNoisy(pixel, noisyColor, transmissionToEye);
    StoreSurfaceDepth(pixel, depth);
    if (TraceGuideMode == RawMotionGuides) ReconstructionDepth[pixel] = depth;
    if (NeonPeakEnabled != 0 || SteadyBoardDiffuseLimit > 0)
        NeonPeak[pixel] = float2(max(neonPeak, 0), max(-neonPeak, 0));
    if (writeRayReconstruction || TraceGuideMode == NrdSuperResolutionGuides)
    {
        // SR reprojects the composed glass color. Select one optical path by its
        // Fresnel weight, keeping the actual pane depth for weather and DOF.
        bool useReflection = validR && (!validT || reflectionDominance > 0);
        if (useReflection || validT)
        {
            Plane guide = transmission;
            if (useReflection) guide = reflection;
            depth = DeviceDepth(guide.position);
            motion = useReflection ? reflectionMotion : transmissionMotion;
            if (writeRayReconstruction)
            {
                worldNormal = guide.normal;
                roughness = guide.roughness;
                rawAlbedo = guide.albedo;
                rawSpecular = guide.specularAlbedo;
            }
        }
        ReconstructionDepth[pixel] = depth;
        ReconstructionMotion[pixel] = motion;
    }
    if (writeRayReconstruction)
    {
        Albedo[pixel] = float4(rawAlbedo, 1);
        SpecularAlbedo[pixel] = float4(rawSpecular, 1);
        LinearNormal[pixel] = float4(worldNormal, roughness);
        SpecularDistance[pixel] = sDistance;
    }
}

#include "MachiFog.hlsl"

#if MACHI_INLINE_TRACE
[numthreads(8, 8, 1)]
#ifdef MACHI_SOLID_RR
void ShadeSolidRR(uint2 pixel : SV_DispatchThreadID) { ShadeScene(pixel, SolidGroup); }
#else
void ShadeSolid(uint2 pixel : SV_DispatchThreadID) { ShadeScene(pixel, SolidGroup); }
#endif
[numthreads(8, 8, 1)]
void ShadeResampled(uint2 pixel : SV_DispatchThreadID) { ShadeScene(pixel, SolidGroup, 0, 1, true); }
[numthreads(64, 1, 1)]
void ShadeOptical(uint2 tile : SV_GroupID, uint index : SV_GroupIndex)
{
    bool parallel = SamplesPerPixel >= 4;
    uint2 pixel;
    if (SamplesPerPixel == 1)
    {
        uint tilesX = ((uint)SizeJitter.x + 7) / 8;
        uint item = (tile.y * tilesX + tile.x) * 64 + index;
        if (item >= OpticalPixels[0]) return;
        uint packed = OpticalPixels[item + 1];
        pixel = uint2(packed & 65535, packed >> 16);
    }
    else
    {
        // At high spp, all four consecutive lanes share a pixel and take
        // the same bounds check, including along partially covered tiles.
        pixel = parallel ? tile * 4 + uint2((index >> 2) & 3, index >> 4)
                         : tile * 8 + uint2(index & 7, index >> 3);
    }
    ShadeScene(pixel, OpticalGroup, parallel ? index & 3 : 0, parallel ? 4 : 1);
}
[numthreads(8, 8, 1)]
void ShadeOcean(uint2 pixel : SV_DispatchThreadID) { ShadeScene(pixel, OceanGroup); }
[numthreads(8, 8, 1)]
void TraceFog(uint2 tile : SV_GroupID, uint lane : SV_GroupIndex)
{
    // Within each 8x8 tile, group the two checkerboard phases into
    // consecutive sets of 32 lanes. Neighbours share the aperture phase
    // while every cell keeps its original position.
    uint u = lane & 3;
    uint v = (lane >> 2) & 7;
    uint phase = lane >> 5;
    uint2 local = uint2(2 * u + ((v ^ phase) & 1), v);
    IntegrateFog(tile * 8 + local);
}
[numthreads(8, 8, 1)]
void TraceBeamFog(uint2 tile : SV_GroupID, uint lane : SV_GroupIndex)
{
    uint u = lane & 3;
    uint v = (lane >> 2) & 7;
    uint phase = lane >> 5;
    uint2 local = uint2(2 * u + ((v ^ phase) & 1), v);
    IntegrateBeamFog(tile * 8 + local);
}
#else
[shader("raygeneration")]
void FogRayGen() { IntegrateFog(DispatchRaysIndex().xy); }
[shader("raygeneration")]
void BeamFogRayGen() { IntegrateBeamFog(DispatchRaysIndex().xy); }
[shader("raygeneration")]
void RayGen() { ShadeScene(DispatchRaysIndex().xy, AllGroups, 0, 1, RestirMode != 0); }
#endif
