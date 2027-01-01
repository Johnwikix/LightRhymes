using System;
using WinExSpectrumTest.Effects.Folia;
using WinExSpectrumTest.Effects.Sonic;
using WinExSpectrumTest.Effects.Wallpapers;
namespace WinExSpectrumTest.Rendering;

/// <summary>All built-in HLSL entry points; used by both formal precompilation and manual cache rebuilds.</summary>
internal static class ShaderCatalog
{
    internal static void ForEach(Action<string, string, string> compile)
    {
        void Pair(string source, string vs, params string[] entries)
        {
            compile(source, vs, "vs_5_0");
            foreach (string entry in entries) compile(source, entry, "ps_5_0");
        }
        Pair(ColorOutputShaderSource.Source, "VS", "Encode", "PrepareAA", "EncodePrepared", "CompositeGenerationOverlay");
        compile(ColorOutputShaderSource.Fxaa(), "EncodeAA", "ps_5_0");
        Pair(SmaaShaderSource.Load(), "VS", "Edges", "Weights", "Blend");
        Pair(WallpaperShaderSource.Code, "LayerVS", "TextCoveragePS", "DirectLayerPS", "DirectEffectPS", "LayerPS", "EffectPS",
            "RayPS", "FilterPS", "PairedGaussianPS", "CapturePS", "CaptureBlendPS", "BloomPS", "ChannelShiftPS", "TextShadowPS", "AxisFilterPS");
        compile(WallpaperShaderSource.LitImage, "LitLayerPS", "ps_5_0");
        compile(WallpaperShaderSource.LitImage, "ReflectionMipPS", "ps_5_0");
        compile(WallpaperShaderSource.Canvas, "CanvasLayerPS", "ps_5_0");
        compile(WallpaperShaderSource.Canvas, "CanvasDirectLayerPS", "ps_5_0");
        compile(WallpaperShaderSource.CanvasLit, "CanvasLitLayerPS", "ps_5_0");
        compile(WallpaperShaderSource.Canvas, "CanvasParticlePS", "ps_5_0");
        compile(WallpaperShaderSource.Canvas, "CanvasRefractPS", "ps_5_0");
        compile(WallpaperShaderSource.Canvas, "CanvasDistanceSpritePS", "ps_5_0");
        compile(ShaderCompiler.DialectIdentity(Service.WallpaperDialectStage.CanvasImage),
            "CanvasDialectPS", ShaderCompiler.DialectProfile);
        compile(ShaderCompiler.DialectSource([new(Service.WallpaperOpcode.CapturedColor)], 0, 1, 4),
            ShaderCompiler.DialectEntry, ShaderCompiler.DialectProfile);
        compile(ShaderCompiler.DialectSource([new(Service.WallpaperOpcode.ImageCase, Index: 2),
            new(Service.WallpaperOpcode.UV), new(Service.WallpaperOpcode.Sample, 0),
            new(Service.WallpaperOpcode.ImageCase, Index: 1), new(Service.WallpaperOpcode.Constant)],
            Service.WallpaperDialectHlsl.MaxConstants, 1, 1), ShaderCompiler.DialectEntry, ShaderCompiler.DialectProfile);
        Pair(WallpaperShaderSource.Code, "ParticleVS", "ParticlePS", "RefractPS", "DistanceSpritePS");
        Pair(WallpaperShaderSource.Code, "RopeVS", "RopePS");
        Pair(WallpaperMeshShaderSource.Code, "MeshVS", "MeshPS");
        Pair(WallpaperMeshShaderSource.Volume, "VolumeVS", "VolumeBlurPS", "VolumeCombinePS");
        compile(WallpaperMeshShaderSource.Volume, "VolumePS", "ps_5_1");
        Pair(WallpaperMeshShaderSource.Caster, "CasterVS", "CasterPS", "TranslucentCasterPS");
        compile(WallpaperMeshShaderSource.ShadowCode, "MeshPS", "ps_5_0");
        compile(WallpaperMeshShaderSource.ShadowCanvasCode, "CanvasMeshPS", "ps_5_0");
        foreach (bool shadows in new[] { false, true })
        {
            compile(WallpaperMeshShaderSource.Surface(false, shadows, true), "MeshPS", "ps_5_1");
            compile(WallpaperMeshShaderSource.Surface(true, shadows, true), "CanvasMeshPS", "ps_5_1");
        }
        compile(WallpaperMeshShaderSource.BillboardQuery, "BillboardQueryVS", "vs_5_0");
        compile(WallpaperMeshShaderSource.CanvasCode, "CanvasMeshPS", "ps_5_0");
        compile(WallpaperMeshShaderSource.Guard, "MeshGuard", "gs_6_0");
        compile(WallpaperMeshShaderSource.VertexIdentity(), "MeshVS", "vs_6_0");
        compile(WallpaperMeshShaderSource.PixelIdentity(), "MeshPS", "ps_6_0");
        compile(ShaderCompiler.CanvasMeshIdentity(), "CanvasMeshPS", "ps_6_0");
        compile(WallpaperShaderSource.SkinVertex, "SkinVS", "vs_5_0");
        compile(WallpaperShaderSource.SkinVertex, "SkinVS", "vs_6_0");
        compile(ShaderCompiler.DialectVertex, "DialectVS", "vs_6_0");
        compile(ShaderCompiler.DialectIdentity(), ShaderCompiler.DialectEntry, ShaderCompiler.DialectProfile);
        compile(ShaderCompiler.DialectIdentity(Service.WallpaperDialectStage.LitImage),
            ShaderCompiler.DialectEntry, ShaderCompiler.DialectProfile);
        Pair(SonicTerrainSource.Code, "TerrainVS", "TerrainPS", "TerrainTemporalPS");
        Pair(SonicTerrainSource.Code, "ParticleVS", "ParticlePS");
        Pair(FoliaShaderLibrary.Background("Stage"), "Fullscreen", "PS", "CopyPS", "TemporalPS", "VignettePS", "LatentCompositePS", "BackgroundSnapshotPS", "BackgroundBlendPS");
        Pair(FoliaShaderLibrary.Background("Stage"), "SpriteVS", "SpritePS", "InkFieldPS", "WindowMaskPS");
        Pair(FoliaShaderLibrary.Background("Stage"), "WenflashSpriteVS", "WenflashSpritePS");
        Pair(FoliaShaderLibrary.Background("Stage"), "WenflashSpriteVS", "WenflashMaskedSpritePS");
        Pair(FoliaShaderLibrary.Background("Stage"), "LyricCoverageVS", "LyricCoveragePS");
        Pair(FoliaShaderLibrary.Background("Stage"), "LumiereSpriteCoverageVS", "LumiereSpriteCoveragePS");
        Pair(FoliaShaderLibrary.Background("Lumiere"), "Fullscreen", "LumiereFieldCoveragePS");
        Pair(FoliaShaderLibrary.Background("Stage"), "WenflashGlowVS", "WenflashGlowPS");
        compile(FoliaShaderLibrary.Background("Stage"), "MachiPanelVS", "vs_5_0");
        compile(FoliaShaderLibrary.Background("Stage"), "MachiPanelPS", "ps_5_0");
        Pair(FoliaShaderLibrary.Background("Machi"), "Fullscreen", "AtmospherePS", "LensPS", "MachiSdrOutputPS");
        Pair(FoliaShaderLibrary.Background("Machi"), "BowSprayVS", "WeatherPS");
        compile(FoliaShaderLibrary.Background("Machi"), "WeatherVS", "vs_6_3");
        compile(FoliaShaderLibrary.Background("Machi"), "WeatherPS", "ps_6_3");
        compile(FoliaShaderLibrary.InlineWeather, "WeatherVS", "vs_6_5");
        compile(FoliaShaderLibrary.InlineWeather, "WeatherPS", "ps_6_5");
        Pair(FoliaShaderLibrary.Background("Machi"), "SteamVS", "SteamPS");
        Pair(FoliaShaderLibrary.Background("Machi"), "TidegateLyricsVS", "TidegateLyricsPS");
        compile(FoliaShaderLibrary.Load("MachiOcean"), "Displace", "cs_6_0");
        Pair(FoliaShaderLibrary.Background("Stage"), "ClockworkVS", "ClockworkPS");
        Pair(FoliaShaderLibrary.Background("LyricMaterials"), "Fullscreen", "HanabiSkyPS", "InkDevelopPS", "NebbiaFogPS", "NebbiaPS");
        Pair(FoliaShaderLibrary.Background("Wenflash"), "Fullscreen", "WenflashPrintPS");
        compile(MachiDxrShaders.Trace, "", "lib_6_3");
        compile(MachiDxrShaders.CommunityTrace, "", "lib_6_3");
        for (int i = 0; i < MachiDxrShaders.InlinePasses.Length; i++)
        {
            compile(MachiDxrShaders.InlineSource(i), MachiDxrShaders.InlinePasses[i].Entry, "cs_6_5");
            compile(MachiDxrShaders.InlineSource(i, community: true), MachiDxrShaders.InlinePasses[i].Entry, "cs_6_5");
        }
        foreach (bool community in new[] { false, true })
        {
            string update = MachiDxrShaders.SharcUpdateSource(community);
            compile(update, "UpdateSharc", "cs_6_6");
            if (!community)
            {
                compile(update, "ClearSharc", "cs_6_6");
                compile(update, "ResolveSharc", "cs_6_6");
            }
            for (int i = 0; i < MachiDxrShaders.InlinePasses.Length; i++)
                if (MachiDxrShaders.QueriesSharc(i))
                    compile(MachiDxrShaders.InlineSource(i, community, sharc: true), MachiDxrShaders.InlinePasses[i].Entry, "cs_6_6");
        }
        string resolve = MachiDxrShaders.Resolve;
        compile(resolve, "Resolve", "cs_6_0");
        compile(resolve, "ResolveRaw", "cs_6_0");
        compile(resolve, "ResolveScale", "cs_6_0");
        compile(resolve, "BuildReflectionSky", "cs_6_0");
        compile(resolve, "FilterReflectionSky", "cs_6_0");
        foreach (string name in new[] { "mesh-gradient", "dithering", "image-dithering", "fluted-glass", "paper-texture", "halftone-dots", "lens-distortion", "Lumiere", "Print", "Sonnet" })
            Pair(FoliaShaderLibrary.Background(name), "Fullscreen", "PS");
        Pair(FoliaShaderLibrary.Background("Sora"), "VS", "PS");
        compile(FoliaShaderLibrary.Load("PluginFullscreen"), "VS", "vs_5_0");
        Pair(FoliaShaderLibrary.Load("Bloom"), "VS", "Down", "Up", "Combine", "CombineLinear");
        foreach (string entry in new[] { "GenerateMtsdf", "CorrectMtsdf", "ShadowHorizontal", "ShadowVertical" })
            compile(FoliaShaderLibrary.Load("GlyphGenerator"), entry, "cs_5_0");
    }
}
