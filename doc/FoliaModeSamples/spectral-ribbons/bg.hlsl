#include "common.hlsli"

float4 mainImage(float2 uv)
{
    float intensity = FoliaParam(0).x;
    int style = (int)round(FoliaParam(2).x);
    float3 accent = FoliaParam(3).rgb;
    float t = FoliaTime();
    float energy = FoliaEnergy();

    float3 baseCol = FoliaPalette(0).rgb * 0.45 + float3(0.015, 0.02, 0.035);
    float grain = FoliaTexture(0, uv * 2.5 + float2(t * 0.02, -t * 0.015), true, false).r;
    float bandLow = 0.5 * (FoliaFeature(0) + FoliaFeature(1));
    float bandMid = 0.5 * (FoliaFeature(2) + FoliaFeature(3));
    float bandHigh = 0.5 * (FoliaFeature(5) + FoliaFeature(6));

    float w0 = RibbonWave(uv, t, 0.0, energy + bandLow * 0.65, style);
    float w1 = RibbonWave(uv, t * 0.85, 2.1, energy + bandMid * 0.65, style);
    float w2 = RibbonWave(uv, t * 1.15, 4.2, energy + bandHigh * 0.65, style);

    float3 color = baseCol;
    color += accent * (w0 * 0.55 + w2 * 0.25) * intensity;
    color += FoliaPalette(3).rgb * w1 * 0.35 * intensity;
    color += (grain - 0.5) * 0.02;

    float2 c = uv - 0.5;
    color *= saturate(1.15 - dot(c, c) * 1.1);
    return float4(max(color, 0.0), 1.0);
}
