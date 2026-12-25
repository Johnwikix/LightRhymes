float4 image(float2 uv) {
    float2 p = 2 * uv - 1;
    float size = min(viewport.z, viewport.w);
    float spread = param(0) * (0.55 + 1.5 * saturate(feature(1)));
    float2 delta = p * dot(p, p) * (spread * size / 1080) / viewport.zw;
    float4 color = sceneColor.SampleLevel(linearClamp, uv, 0);
    color.r = sceneColor.SampleLevel(linearClamp, uv + delta, 0).r;
    color.b = sceneColor.SampleLevel(linearClamp, uv - delta, 0).b;
    return color;
}
