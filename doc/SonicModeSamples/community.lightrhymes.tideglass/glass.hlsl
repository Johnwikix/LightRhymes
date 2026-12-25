// A fixed camera at (0, 2.6, 0) tilted down by 9 degrees, looking along +Z.
float4 projectRidge(float3 world) {
    float2 yz = world.yz - float2(2.6, 0);
    float y = dot(yz, float2(0.98768834, 0.15643447));
    float z = dot(yz, float2(-0.15643447, 0.98768834));
    float scale = 1 / tan(0.5 * lens.z);
    float depth = (z - lens.x) * lens.y / (lens.y - lens.x);
    return float4(world.x * scale * viewport.y / viewport.x, y * scale, depth, z);
}

SonicVertex vertex(uint id, uint instance) {
    // Each instance is one strip of 256 independent pairs of triangles.
    uint k = id % 6;
    uint2 corner = uint2(k == 1 || k == 4 || k == 5, k == 2 || k == 3 || k == 5);
    int3 texel = int3(uint2(id / 6, instance) + corner, 0);
    float4 ridge = input0.Load(texel);
    SonicVertex v = (SonicVertex)0;
    v.clip = projectRidge(ridge.xyz);
    v.previous = projectRidge(input1.Load(texel).xyz);
    v.a = ridge;
    return v;
}

float4 pixel(SonicVaryings v) {
    float3 p = v.a.xyz;
    float3 n = normalize(cross(ddy(p), ddx(p)));
    float3 viewDir = normalize(float3(0, 2.6, 0) - p);
    if (dot(n, viewDir) < 0) n = -n;
    float3 reflected = reflect(-viewDir, n);
    float rim = pow(1 - saturate(dot(n, viewDir)), 3);
    float glint = pow(saturate(dot(reflected, normalize(float3(0, 0.09, 1)))), 96);
    float3 sea = lerp(float3(0.006, 0.025, 0.085), float3(0.025, 0.47, 0.52),
                      saturate(0.38 + 0.4 * n.x + 0.42 * v.a.w));
    sea += rim * float3(0.13, 0.24, 0.42) + glint * float3(2.7, 1.08, 0.43);

    // Fade contour lines once the spacing approaches a pixel.
    float level = p.y * 2.5;
    float footprint = max(0.001, fwidth(level));
    float contour = 1 - smoothstep(0, footprint, abs(frac(level + 0.5) - 0.5));
    float gilding = contour * (1 - smoothstep(0.16, 0.56, footprint)) * param(2);
    sea += gilding * float3(1.4, 0.63, 0.18) * (0.48 + v.a.w);
    float haze = smoothstep(6, 34, p.z);
    float3 mist = float3(0.46, 0.17, 0.25) + float3(0.48, 0.14, 0.04) * exp(-0.22 * abs(p.x));
    return float4(lerp(sea, mist, haze), 1 - saturate(0.62 * glint + 0.32 * gilding));
}
