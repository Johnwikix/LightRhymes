float2 projectStar(float3 p) {
    // Align the arms to the long axis while keeping the particles themselves isotropic.
    float turn = 1.5707963 * smoothstep(0.38, 0.62, viewport.y / (viewport.x + viewport.y));
    float2 xy = p.xy * cos(turn) + float2(-p.y, p.x) * sin(turn);
    return xy * viewport.xy * (1 + 0.047 * p.z);
}

SonicVertex vertex(uint id, uint instance) {
    int3 address = int3(instance % 256, instance / 256, 0);
    float4 state = input0.Load(address);
    float2 center = projectStar(state.xyz);
    float2 old = projectStar(input1.Load(address).xyz);
    float2 travel = clockData.w > 0.5 ? 0 : center - old;
    float speed = length(travel);
    float2 axis = speed > 0.001 ? travel / speed : float2(1, 0);
    float2 corner = float2(id == 1 || id == 4 || id == 5, id == 2 || id == 3 || id == 5) * 2 - 1;
    float shortSide = min(viewport.x, viewport.y);
    float level = state.w;
    float u = (address.x + 0.5) / 256;
    float seed = frac(instance * 0.75487767);
    float brilliance = seed * seed * seed * seed;
    float star = smoothstep(0.992, 1, seed);
    float radius = shortSide * (0.00165 + 0.0027 * brilliance + 0.014 * star)
        * (1 + 0.65 * level + 0.35 * state.z);
    // Preserve integrated light when a subpixel particle widens to the filter footprint.
    float size = max(1.45, radius);
    float coverage = radius / size;
    float halfTrail = min(0.37 * speed, 2 * size);
    float2 offset = axis * (corner.x * (size + halfTrail) - halfTrail);
    offset += float2(-axis.y, axis.x) * corner.y * size;

    float warm = (address.y & 1) ? 0 : 0.16;
    float3 tint = lerp(float3(1.25, 0.43, 0.095), float3(0.52, 0.22, 1.25),
        smoothstep(0.10, 0.55, u - warm));
    tint = lerp(tint, float3(0.051, 0.64, 1.14), smoothstep(0.45, 0.85, u - warm));
    tint = lerp(tint, float3(1, 0.9, 0.74), 0.23 * level + 0.32 * star);
    float visible = smoothstep(0.05, 0.10, length(center) / shortSide);
    float twinkle = 0.85 + 0.15 * sin(172 * seed + clockData.x * (2 + 3 * seed));
    float flux = (0.115 + 0.84 * brilliance + star) * (0.64 + 1.23 * level) * twinkle;
    SonicVertex v = (SonicVertex)0;
    v.clip = float4((center + offset) * 2 / viewport.xy, 0.5, 1);
    v.previous = float4((center - travel + offset) * 2 / viewport.xy, 0.5, 1);
    v.a = float4(corner, star, 0);
    v.b = float4(tint * flux * param(2) * visible * (coverage * coverage), 1);
    return v;
}

float4 pixel(SonicVaryings v) {
    float2 p = v.a.xy;
    float d = dot(p, p);
    float star = v.a.z;
    float core = exp2(-d * (19 + star * 80)) + 0.12 * exp2(-6 * d);
    float rays = exp2(-min(abs(p.x), abs(p.y)) * 42 - d * 5);
    return float4(v.b.rgb * (core + star * rays), 0);
}
