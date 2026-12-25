// One texel per vertex. Keeping the complete position also preserves lateral drift.
float4 update(uint2 id, uint2 size) {
    float2 uv = float2(id) / float2(size - 1);
    float u = 2 * uv.x - 1;
    float z = 1 + 32 * uv.y;
    float phase = uniforms[0].x;
    float bend = sin(0.31 * z - 0.4 * phase) + 0.28 * sin(0.77 * z - phase);
    float x = u * (3 + 2.1 * z) + bend;
    float bank = smoothstep(0.02, 0.42, abs(u));

    // Low frequencies enter at the river. Advect the signal with fractional row offsets.
    float bin = 511 * u * u;
    uint i = (uint)bin;
    float level = lerp(band(i), band(min(511u, i + 1)), frac(bin));
    float source = saturate(2.5 * level + uniforms[0].y * 0.45);
    float advance = 26 * clockData.y * param(1);
    float2 origin = (float2(id) + float2(0.5, 0.5 - advance)) / float2(size);
    float old = input0.SampleLevel(linearClamp, origin, 0).w;
    float energy = lerp(old * exp(-0.34 * clockData.y), source, saturate(advance + 1 - id.y));
    if (clockData.w > 0.5) energy = source * exp(-1.8 * uv.y);

    float swell = sin(0.9 * z + 7 * u - 1.4 * phase) + 0.45 * cos(1.8 * z - 21 * u - 2.2 * phase);
    float ridge = bank * (1.38 + 0.79 * swell + 0.27 * sin(51 * u + 0.8 * z));
    float height = 0.085 * swell + param(0) * (ridge + (0.48 + 1.8 * bank) * energy);
    // Lower the near edge below the view frustum even at maximum relief.
    height = lerp(-0.5, height, smoothstep(1, 3.6, z));
    return float4(x, height, z, energy);
}
