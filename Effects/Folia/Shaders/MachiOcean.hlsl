// Displace the water in ship coordinates before refitting its acceleration structure.
struct Vertex { float4 positionMaterial, color, normalU, v; };
RWStructuredBuffer<Vertex> Vertices : register(u0);
cbuffer Sea : register(b0)
{
    uint VertexCount;
    float Time, ShipSpeed, SeaState;
    float4 PrimarySwell, SecondarySwell;
    uint FirstFrame;
    float Gravity;
}

[numthreads(64, 1, 1)]
void Displace(uint id : SV_DispatchThreadID)
{
    if (id >= VertexCount) return;
    Vertex v = Vertices[id];
    float2 p = v.positionMaterial.xz;
    float pitch = 64*v.normalU.w;
    SeaMotion motion = {Time, ShipSpeed, SeaState, Gravity};
    float4 wind;
    float3 wave = IncidentWaves(motion,p,pitch,PrimarySwell,SecondarySwell,wind);
    float radius = length(p);
    // Reuse the displaced crest and propeller envelopes. Color alpha is free
    // on the ocean mesh, so the ray passes only need to interpolate coverage.
    v.color.w = 0;
    if (p.x < 13.9 && abs(p.y) < 5.4 + .52*(12.75-p.x) && ShipSpeed > 0)
    {
        const float h = .035;
        float2 wake = Wake(motion,p,pitch);
        float dx = (Wake(motion,p+float2(h,0),pitch).x - Wake(motion,p-float2(h,0),pitch).x)/(2*h);
        float dz = (Wake(motion,p+float2(0,h),pitch).x - Wake(motion,p-float2(0,h),pitch).x)/(2*h);
        float strength = saturate(ShipSpeed/3);
        // A hull meeting a wind crest entrains more air than a trough.
        // Use the incident height and slope before adding the bow wave.
        // Leave the bow and twin propeller plumes mobile but continuous.
        float contact = smoothstep(-.15,.16, .56 * wave.x + .83 * wind.x - .11 * wave.y);
        float flank = smoothstep(-13,-9,p.x) * (1 - smoothstep(5,10,p.x));
        float spray = lerp(clamp(.89 + 1.38 * wind.x,.37,1.34), .16 + 1.14 * contact, flank);
        v.color.w = saturate(wake.y * spray) * strength;
        wave += strength*float3(wake.x,dx,dz);
    }
    // Finish the fixed mesh on the same curved surface the distant rays see.
    // Include the blend gradient so the reflected normal follows the joined surface.
    float blend = OceanDistanceBlend(radius);
    float longHeight = OceanCurvedHeight(p);
    float x = saturate((radius - OceanDetailStart) / (OceanDetailEnd - OceanDetailStart));
    float2 gradient = (6*x*(1-x) / (OceanDetailEnd - OceanDetailStart)) * p/max(1,radius);
    wave.yz = lerp(wave.yz, -OceanCurvature*p, blend) + (longHeight-wave.x)*gradient;
    wave.x = lerp(wave.x, longHeight, blend);
    float3 n = normalize(float3(-wave.y, 1, -wave.z));
    v.v.xyz = FirstFrame ? float3(wave.x,n.xz) : float3(v.positionMaterial.y,v.normalU.xz);
    // Broadening the lobe preserves unresolved wind energy as the mesh flattens.
    v.v.w = lerp(OceanWindSlopeVariance(SeaState), wind.w, (1 - blend) * (1 - blend));
    v.positionMaterial.y = wave.x;
    v.normalU.xyz = n;
    Vertices[id] = v;
}
