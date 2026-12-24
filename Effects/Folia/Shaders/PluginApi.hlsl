// LightRhymes Folia Community Plugin HLSL API (v1)
// All plugin shader inputs and outputs are LINEAR Rec.709 / sRGB.
// The host wrapper clamps output with FoliaSafeColor() and encodes back to
// extended sRGB so Folia's CopyPS (ToLinear) never double-decodes.

cbuffer FoliaPluginFrame : register(b0)
{
    float4 _fpSize;          // x=width, y=height, z=outputWidth, w=outputHeight
    float4 _fpTime;          // x=animTime, y=position, z=energy, w=delta
    float4 _fpFlags;         // x=hasCover, y=isHdr, z=hdrPeakToWhite, w=lightTheme
    float4 _fpMedia;         // x=coverWidth, y=coverHeight, z=bass, w=dpi
    float4 _fpPalette[10];   // linear sRGB palette
    float4 _fpParams[32];    // typed plugin parameters (slots 0..31)
};

cbuffer FoliaPluginAudio : register(b1)
{
    float4 _fpBands[128];    // 512 spectrum bands packed as float4
    float4 _fpFeatures[5];   // features 0..17 packed as float4 (18..19 zero)
};

Texture2D<float4> _fpSource : register(t0);
Texture2D<float4> _fpCover  : register(t1);
Texture2D<float>  _fpLyricCoverage : register(t2);
Texture2D<float4> _fpTex0   : register(t4);
Texture2D<float4> _fpTex1   : register(t5);
Texture2D<float4> _fpTex2   : register(t6);
Texture2D<float4> _fpTex3   : register(t7);

SamplerState _fpLinearClamp : register(s0);
SamplerState _fpLinearWrap  : register(s1);
SamplerState _fpPointClamp  : register(s2);
SamplerState _fpPointWrap   : register(s3);

float3 FoliaToLinear(float3 srgb)
{
    float3 a = max(srgb, 0.0);
    return lerp(a / 12.92, pow(max((a + 0.055) / 1.055, 0.0), 2.4), step(0.04045, a));
}

float3 FoliaToSrgb(float3 lin)
{
    float3 a = max(lin, 0.0);
    return lerp(a * 12.92, 1.055 * pow(max(a, 0.0), 1.0 / 2.4) - 0.055, step(0.0031308, a));
}

float4 FoliaSafeColor(float4 color)
{
    float3 safe = isfinite(color.rgb) ? clamp(color.rgb, 0.0, 16.0) : 0.0;
    float a = isfinite(color.a) ? saturate(color.a) : 1.0;
    return float4(safe, a);
}

float4 FoliaSource(float2 uv)
{
    float4 c = _fpSource.Sample(_fpLinearClamp, uv);
    return float4(FoliaToLinear(c.rgb), saturate(c.a));
}

float4 FoliaCover(float2 uv)
{
    float4 c = _fpCover.Sample(_fpLinearClamp, uv);
    return float4(FoliaToLinear(c.rgb), saturate(c.a));
}

float4 FoliaTexture(int slot, float2 uv, bool wrap = false, bool pointFilter = false)
{
    if (slot == 0) return pointFilter ? (wrap ? _fpTex0.Sample(_fpPointWrap, uv) : _fpTex0.Sample(_fpPointClamp, uv)) : (wrap ? _fpTex0.Sample(_fpLinearWrap, uv) : _fpTex0.Sample(_fpLinearClamp, uv));
    if (slot == 1) return pointFilter ? (wrap ? _fpTex1.Sample(_fpPointWrap, uv) : _fpTex1.Sample(_fpPointClamp, uv)) : (wrap ? _fpTex1.Sample(_fpLinearWrap, uv) : _fpTex1.Sample(_fpLinearClamp, uv));
    if (slot == 2) return pointFilter ? (wrap ? _fpTex2.Sample(_fpPointWrap, uv) : _fpTex2.Sample(_fpPointClamp, uv)) : (wrap ? _fpTex2.Sample(_fpLinearWrap, uv) : _fpTex2.Sample(_fpLinearClamp, uv));
    if (slot == 3) return pointFilter ? (wrap ? _fpTex3.Sample(_fpPointWrap, uv) : _fpTex3.Sample(_fpPointClamp, uv)) : (wrap ? _fpTex3.Sample(_fpLinearWrap, uv) : _fpTex3.Sample(_fpLinearClamp, uv));
    return float4(0.0, 0.0, 0.0, 1.0);
}

float4 FoliaPalette(int index)
{
    return _fpPalette[clamp(index, 0, 9)];
}

float4 FoliaParam(int slot)
{
    return _fpParams[clamp(slot, 0, 31)];
}

float FoliaBand(int index)
{
    int i = clamp(index, 0, 511);
    return _fpBands[i >> 2][i & 3];
}

float FoliaFeature(int index)
{
    int i = clamp(index, 0, 17);
    return _fpFeatures[i >> 2][i & 3];
}

float FoliaLyricCoverage(float2 uv)
{
    return _fpLyricCoverage.Sample(_fpLinearClamp, uv);
}

bool FoliaHasCover() { return _fpFlags.x > 0.5; }
bool FoliaIsHdr()    { return _fpFlags.y > 0.5; }
float2 FoliaResolution() { return _fpSize.xy; }
float FoliaTime()    { return _fpTime.x; }
float FoliaPosition(){ return _fpTime.y; }
float FoliaEnergy()  { return _fpTime.z; }
float FoliaDelta()   { return _fpTime.w; }
float FoliaBass()    { return _fpMedia.z; }
