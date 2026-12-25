SonicVertex vertex(uint id, uint instance) {
    uint i = 4 * instance;
    float power = saturate(band(i) + band(i + 1) + band(i + 2) + band(i + 3));
    float phi = 6.2831853 * instance / 128 + clockData.x * 0.06;
    float2 ray = float2(sin(phi), cos(phi));
    float2 corner = float2(id == 1 || id == 4 || id == 5, id == 2 || id == 3 || id == 5);
    float size = min(viewport.z, viewport.w);
    float thickness = max(1.5, 0.0032 * size);
    float extent = (instance % 8 == 0 ? 0.021 : 0.009) + 0.086 * power;
    float2 p = ray * (param(0) + corner.y * extent) * size;
    p += float2(-ray.y, ray.x) * (corner.x - 0.5) * thickness;
    SonicVertex v = (SonicVertex)0;
    v.clip = float4(2 * p / viewport.zw, 0.5, 1);
    v.previous = v.clip;
    v.a = float4(corner, power, ray.x);
    return v;
}

float4 pixel(SonicVaryings v) {
    float3 tint = lerp(float3(0.34, 0.96, 1.3), float3(1.3, 0.61, 0.19), 0.5 + v.a.w * 0.5);
    float strength = (0.54 + v.a.z) * (1 - 0.6 * v.a.y);
    return float4(tint * param(1) * strength, 0);
}
