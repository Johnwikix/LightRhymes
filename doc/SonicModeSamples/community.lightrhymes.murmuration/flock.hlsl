float4 update(uint2 id, uint2 size) {
    float4 last = input0.Load(int3(id, 0));
    float4 rnd = input2.Load(int3(id.x % 128, (id.y + 31 * (id.x / 128)) % 128, 0));
    float u = (id.x + rnd.x) / size.x;
    float4 spiral = input1.SampleLevel(linearClamp, float2(u, 0.5), 0);
    float phase = spiral.w;
    float arm = (id.y & 1) ? 1 : -1;

    // Braid a few coherent streamlines into each arm. Looser particles drift above them.
    float stream = 2.399963 * (id.y / 2);
    float curl = sin(16 * u + stream - 3 * phase);
    float scatter = rnd.y * rnd.y * (0.6 + 0.8 * u) * param(1);
    float eddy = 6.2831853 * rnd.z + phase * (1 + (id.y % 4));
    float offset = (0.042 + 0.085 * u) * curl + 0.48 * scatter * sin(eddy);
    float angle = offset + 0.07 * sin(8 * u + arm * 1.8 + phase);
    float radius = 0.046 + 0.515 * u + 0.021 * sin(stream - 7 * u + phase);
    radius += 0.07 * scatter * cos(eddy) + 0.019 * spiral.y;
    float2 orbit = radius * arm * (spiral.xz * cos(angle) + float2(-spiral.z, spiral.x) * sin(angle));
    float depth = cos(eddy) * (0.21 + 0.79 * rnd.y);
    float3 target = float3(orbit, depth);
    float3 p = clockData.w > 0.5 ? target : lerp(last.xyz, target, 1 - exp(-clockData.y * 20));
    return float4(p, spiral.y);
}
