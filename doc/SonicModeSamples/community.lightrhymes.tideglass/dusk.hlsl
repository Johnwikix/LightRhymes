float4 grain(float2 p) {
    return input0.SampleLevel(linearWrap, p / 128, 0);
}

float3 moonlight(float2 p) {
    float r = length(p);
    float d = length(p - float2(-0.026, -0.018));
    float aa = max(0.0004, fwidth(r));
    float disc = 1 - smoothstep(0.082 - aa, 0.082 + aa, r);
    float crescent = disc * smoothstep(0.085 - aa, 0.085 + aa, d);
    float3 cream = float3(1.85, 1.32, 0.69);
    float3 air = float3(0.36, 0.32, 0.14) * exp(-8 * r);
    air += float3(0.35, 0.22, 0.055) * exp(-abs(r - 0.082) * 68) * smoothstep(0.064, 0.1, d);
    return air + cream * crescent;
}

float sparkles(float2 p) {
    float2 grid = 22 * p;
    float4 seed = input0.Load(int3(int2(floor(grid)) & 127, 0));
    float2 d = abs(frac(grid) - 0.18 - 0.64 * seed.xy);
    float star = exp2(-dot(d, d) * 940);
    star += 0.5 * exp2(-min(d.x, d.y) * 68 - max(d.x, d.y) * 14);
    return star * pow(saturate(seed.w), 6) * (0.8 + 0.17 * cos(seed.z * 40 + uniforms[0].x));
}

float4 image(float2 uv) {
    float2 p = (uv - float2(0.694, 0.14)) * viewport.xy / min(viewport.x, viewport.y);
    float3 sky = lerp(float3(0.002, 0.007, 0.034), float3(0.037, 0.23, 0.31), smoothstep(0, 0.34, uv.y));
    sky = lerp(sky, float3(0.89, 0.44, 0.24), smoothstep(0.22, 0.48, uv.y));
    sky += float3(0.65, 0.37, 0.13) * exp(-9 * length((uv - float2(0.32, 0.43)) * float2(1, 2)));
    float stars = sparkles(p) * smoothstep(0.08, 0.13, length(p)) * (1 - smoothstep(0.14, 0.35, uv.y));
    sky += moonlight(p) + float3(0.89, 0.83, 0.75) * stars;

    float2 wind = uv * float2(5.5, 24);
    wind.y += 1.2 * sin(uv.x * 4.5) + 0.29 * sin(uv.x * 11.5);
    float2 warp = grain(wind * 0.5).xy;
    float2 wisps = wind + 0.75 * warp;
    float clouds = 0.53 * grain(wisps).x + 0.28 * grain(wisps * 2.3).y
        + 0.13 * grain(wisps * 5.1).z + 0.06 * grain(wisps * 12).w;
    float haze = smoothstep(0.53, 0.74, clouds) * smoothstep(0.03, 0.34, uv.y);
    sky = lerp(sky, float3(1.04, 0.54, 0.33), haze * 0.7);

    // Three headlands recede into the same light that shines through the glass.
    float x = uv.x * 7;
    float3 peaks = 0.54 * grain(float2(x, 0)).xyz + 0.23 * grain(float2(x * 2.2, 3)).xyz
        + 0.14 * grain(float2(x * 5.4, 9)).xyz + 0.09 * grain(float2(x * 13, 5)).xyz;
    float3 ridge = float3(0.429, 0.467, 0.511) - 0.126 * peaks - 0.07 * abs(uv.x - 0.5);
    float3 mountains = smoothstep(ridge - 0.001, ridge + 0.001, uv.y);
    sky = lerp(sky, float3(0.35, 0.25, 0.254), mountains.x);
    sky = lerp(sky, float3(0.11, 0.18, 0.214), mountains.y);
    sky = lerp(sky, float3(0.021, 0.095, 0.134), mountains.z);
    sky += float3(0.25, 0.11, 0.05) * smoothstep(0.34, 0.54, uv.y);
    return float4(sky, 1);
}
