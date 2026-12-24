float4 mainImage(float2 uv)
{
    float4 src = FoliaSource(uv);
    float energy = FoliaEnergy();
    float shift = 0.0012 * energy;
    float r = FoliaSource(uv + float2(shift, 0.0)).r;
    float b = FoliaSource(uv - float2(shift, 0.0)).b;
    float3 graded = float3(r, src.g, b);

    float2 c = uv - 0.5;
    float vig = saturate(1.0 - dot(c, c) * 0.35);
    return float4(graded * vig, src.a);
}
