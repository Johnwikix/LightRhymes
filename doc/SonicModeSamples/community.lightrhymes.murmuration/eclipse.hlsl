float4 image(float2 uv) {
    float2 p = (uv - 0.5) * viewport.xy / min(viewport.x, viewport.y);
    float r = length(p);
    float aa = max(0.0005, fwidth(r));
    float disc = smoothstep(0.081 - aa, 0.081 + aa, r);
    float outer = max(r - 0.081, 0);
    float3 cloud = lerp(float3(0.24, 0.048, 0.14), float3(0.037, 0.094, 0.25), saturate(0.5 + p.x + p.y));
    float3 light = cloud * exp(-4 * outer);
    light += float3(0.84, 0.45, 0.2) * exp(-85 * outer) * (0.73 + saturate(feature(1)));
    return float4(float3(0.004, 0.003, 0.016) + light * disc, 1);
}
