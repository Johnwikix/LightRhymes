using System;
using System.Collections.Concurrent;
using System.IO;
using WinExSpectrumTest.Rendering;

namespace WinExSpectrumTest.Effects.Folia;

/// <summary>Only used while building PSOs; resource names are explicit and survive trimming.</summary>
internal static class FoliaShaderLibrary
{
    private static readonly ConcurrentDictionary<string, string> RawCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> LoadCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> BackgroundCache = new(StringComparer.Ordinal);
    private static readonly Lazy<string> InlineWeatherCache = new(static () => "#define WEATHER_INLINE 1\n" + Background("Machi"));

    internal static string Load(string name) => LoadCache.GetOrAdd(name, static n =>
    {
        if (n == "GlyphGenerator") return Read(n) + "\n" + Read("GlyphCorrection");
        if (n == "MachiResolve") return Read("MachiSky") + "\n" + Read(n);
        if (n is "Machi" or "MachiOcean" or "MachiTrace")
        {
            string sky = n == "MachiOcean" ? "" : Read("MachiSky") + "\n";
            string surface = n == "MachiTrace" ? "" : Read("MachiSeaSurface") + "\n";
            string source = Read(n);
            if (n == "Machi")
                source = source.Replace("#include \"MachiWeather.hlsl\"", Read("MachiWeather"));
            if (n != "MachiOcean")
                source = source.Replace("#include \"MachiEmission.hlsl\"", Read("MachiEmission"));
            return sky + Read("MachiOceanHorizon") + "\n" + surface + source;
        }
        return Read(n);
    });

    private static string Read(string name) => RawCache.GetOrAdd(name, static n =>
    {
        using var stream = typeof(FoliaShaderLibrary).Assembly.GetManifestResourceStream("Spectrum.Folia." + n + ".hlsl")
            ?? throw new InvalidOperationException("Missing Folia shader: " + n);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    internal static string InlineWeather => InlineWeatherCache.Value;

    internal static string Background(string name) => BackgroundCache.GetOrAdd(name, static n =>
    {
        string shared = Load("Shared"), source = Load(n);
        if (n is "Stage" or "Print" or "Sonnet" or "LyricMaterials" or "Wenflash" or "Lumiere")
            return ColorOutputShaderSource.HdrColorMath + "\n" + shared + "\n" + Read("LyricPaperWhite") + "\n" + source;
        // Latent's two source canvases stay unjittered; their final scaled composite samples once.
        if (n is "Sora" or "mesh-gradient" or "dithering" or "Machi") return shared + "\n" + source;
        // Backgrounds evaluate at the same subpixel location as geometry. Post effects must
        // preserve those samples, rather than shifting an already rasterized picture again.
        return shared + "\n#define PS UnjitteredPS\n" + source
            + "\n#undef PS\nfloat4 PS(float4 p:SV_Position,float2 uv:TEXCOORD0):SV_Target { p.xy-=Jitter.xy; return UnjitteredPS(p,uv-Jitter.xy/Screen.xy); }";
    });
}
