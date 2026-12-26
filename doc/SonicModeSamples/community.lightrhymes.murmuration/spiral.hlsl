// Both the clouds and stars look up the same winding angle and audio envelope.
float4 update(uint2 id, uint2 size) {
    float4 last = input0.Load(int3(id, 0));
    bool reset = clockData.w > 0.5;
    float u = (id.x + 0.5) / size.x;
    float bandPos = clamp(19 * u - 0.5, 0, 18);
    uint k = min(17u, (uint)bandPos);
    float power = lerp(feature(18 + k), feature(19 + k), smoothstep(0, 1, bandPos - k));
    float target = max(0, power) / (max(0, power) + 0.015);
    float energy = reset ? target : lerp(last.y, target,
        1 - exp(-clockData.y * (target > last.y ? 33 : 5)));

    float phase = reset ? 0 : last.w + clockData.y * param(0) * 0.27;
    phase = phase >= 6.2831853 ? phase - 6.2831853 : phase;
    float bend = 0.23 * sin(phase - 6 * u) + 0.12 * sin(phase * 2 - 3 * u);
    float angle = 0.19 + (1 - u) * (1.65 + 3.95 * (1 - u)) + bend;
    angle += (0.27 - 0.14 * u) * energy;
    return float4(cos(angle), energy, sin(angle), phase);
}
