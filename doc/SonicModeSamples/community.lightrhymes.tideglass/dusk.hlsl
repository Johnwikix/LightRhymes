float4 image(float2 uv) {
    float2 p = (uv - float2(0.5, 0.255)) * float2(viewport.x / viewport.y, 1);
    float radius = length(p);
    float aa = 1.2 / viewport.y;
    float halo = exp(-6.5 * radius);
    float3 sky = lerp(float3(0.021, 0.017, 0.085), float3(0.4, 0.13, 0.23),
                      smoothstep(0, 0.39, uv.y));
    sky += float3(1.1, 0.32, 0.09) * halo;
    float disc = 1 - smoothstep(0.07 - aa, 0.07 + aa, radius);
    float arc = 1 - smoothstep(0, 1.6 * aa, abs(radius - 0.103));
    float3 sun = lerp(float3(3, 2.1, 1.2), float3(2.1, 0.46, 0.12), saturate(p.y * 7 + 0.5));
    return float4(sky + sun * (disc + arc * 0.26), 1);
}
