float4 update(uint2 id, uint2 size) {
    float4 last = input0.Load(int3(id, 0));
    float seed = id.y * size.x + id.x;
    float3 random = frac((seed + 0.5) * float3(0.618034, 0.754878, 0.569840));
    float volume = saturate(3 * band(id.x + 128 * (id.y % 4)));
    float dt = clockData.y;
    bool reset = clockData.w > 0.5;

    // The fourth component is a persistent phase in turns. Louder particles overtake neighbours.
    float turns = reset ? random.x : frac(last.w + dt * param(0) * (0.022 + 0.012 * random.z + 0.036 * volume));
    float a = turns * 6.2831853;
    float angle = 2 * a + 0.09 * clockData.x;
    float scatter = param(1) * (0.012 + 0.078 * random.y * random.y + 0.033 * volume);
    float twist = random.z * 6.2831853 + 7 * a + clockData.x;
    float radius = 0.267 + 0.106 * cos(3 * a) + scatter * cos(twist);
    float3 target = float3(radius * cos(angle), radius * sin(angle), 0.135 * sin(3 * a) + scatter * sin(twist));
    float follow = 1 - exp(-dt * (5 + 11 * random.z));
    return float4(reset ? target : lerp(last.xyz, target, follow), turns);
}
