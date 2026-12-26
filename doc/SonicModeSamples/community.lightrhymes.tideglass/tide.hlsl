// Pool each log interval instead of sampling a single bin in the upper octaves.
float4 update(uint2 id, uint2 size) {
    float t = (id.x + 0.5) / size.x;
    float bin = exp2(9 * t) - 1;
    uint i = (uint)bin;
    float level = lerp(band(i), band(i + 1), frac(bin));
    uint lo = (uint)ceil(exp2(9 * id.x / (float)size.x) - 1);
    uint hi = (uint)(exp2(9 * (id.x + 1) / (float)size.x) - 1);
    for (uint b = lo; b <= hi; ++b)
        level = max(level, band(b));

    float target = 1 - exp(-5 * sqrt(max(0, level)));
    float old = input0.Load(int3(id, 0)).x;
    float energy = clockData.w > 0.5 ? target : lerp(target, old,
        exp(-clockData.y * (target > old ? 38 : 6)));
    return float4(energy, 0, 0, 0);
}
