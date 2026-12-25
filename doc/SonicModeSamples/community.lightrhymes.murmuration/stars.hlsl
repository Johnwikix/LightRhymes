float2 projectStar(float3 p) {
    return p.xy * min(viewport.x, viewport.y) / (1.08 - p.z);
}

SonicVertex vertex(uint id, uint instance) {
    int3 address = int3(instance % 128, instance / 128, 0);
    float3 p = input0.Load(address).xyz;
    float2 center = projectStar(p);
    float2 old = projectStar(input1.Load(address).xyz);
    float2 travel = clockData.w > 0.5 ? 0 : center - old;
    float speed = length(travel);
    float2 axis = speed > 0.001 ? travel / speed : float2(1, 0);
    float2 corner = float2(id == 1 || id == 4 || id == 5, id == 2 || id == 3 || id == 5) * 2 - 1;
    float size = max(1.5, min(viewport.x, viewport.y) * (0.004 + 0.006 * p.z));
    float halfTrail = min(0.45 * speed, 3 * size);
    float2 offset = axis * (corner.x * (size + halfTrail) - halfTrail);
    offset += float2(-axis.y, axis.x) * corner.y * size;

    float gold = smoothstep(-0.09, 0.09, p.z);
    float3 tint = lerp(float3(0.13, 0.57, 1.15), float3(1.25, 0.57, 0.12), gold);
    float level = saturate(3 * band(instance % 512));
    SonicVertex v = (SonicVertex)0;
    v.clip = float4((center + offset) * 2 / viewport.xy, 0.5, 1);
    v.previous = float4((center - travel + offset) * 2 / viewport.xy, 0.5, 1);
    v.a = float4(corner, 0, 0);
    float visible = smoothstep(0.085, 0.115, length(center) / min(viewport.x, viewport.y));
    v.b = float4(tint * (0.37 + level) * param(2) * visible, 1);
    return v;
}

float4 pixel(SonicVaryings v) {
    float d = dot(v.a.xy, v.a.xy);
    float core = exp2(-19 * d) + 0.16 * exp2(-5 * d);
    return float4(v.b.rgb * core, 0);
}
