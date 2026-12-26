using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace WinExSpectrumTest.Effects.Folia;

internal enum MachiDxrSignal
{
    Diffuse, DiffuseSh, Specular, SpecularSh, Normal, ViewZ, Motion, DiffuseFactor, SpecularFactor, Deterministic,
    Reflection, ReflectionNormal, ReflectionZ, ReflectionMotion, Transmission, TransmissionNormal, TransmissionZ,
    TransmissionMotion, Noisy, Albedo, SpecularAlbedo, LinearNormal, Depth, SpecularDistance,
    ReconstructionDepth, ReconstructionMotion, NeonPeak, Unshadowed, Penumbra, ShadowTranslucency, FogLight, BeamFogLight, Count
}

internal static class MachiDxrShaders
{
    private static readonly Lazy<string> TraceSource = new(BuildTrace);
    private static readonly Lazy<string> InlineTraceSource = new(() => "#define MACHI_INLINE_TRACE 1\n" + Trace);
    private const string PointLights = "#define MACHI_POINT_LIGHTS 1\n";
    private static readonly Lazy<string> CommunitySource = new(() => PointLights + Trace);
    private static readonly Lazy<string> ResolveSource = new(() => ExpandSharedIncludes(FoliaShaderLibrary.Load("MachiResolve")));
    internal static string Trace => TraceSource.Value;
    internal static string CommunityTrace => CommunitySource.Value;
    internal static string InlineTrace => InlineTraceSource.Value;
    internal readonly record struct InlinePass(string Entry, string Defines = "", int Fallback = -1);
    private const string SolidRr = "#define MACHI_SOLID_RR 1\n";
    private const string Opaque = "#define MACHI_OPAQUE 1\n";
    private const string Land = "#define MACHI_LAND 1\n";
    private const string NoDisks = "#define MACHI_NO_DISKS 1\n";
    private const string RrOne = "#define MACHI_RR_ONE 1\n";
    private const string OpaqueRr = Opaque + RrOne;
    private const string NrdSr = "#define MACHI_NRD_SR_ONE 1\n";
    private const string OpaqueNrdSr = Opaque + NrdSr;
    private const string RawSr = "#define MACHI_RAW_SR_ONE 1\n";
    internal const int FogCacheSlots = 16; // Two per uint4, defined only in the stationary fog pass.
    internal static readonly InlinePass[] InlinePasses =
    [
        new("TracePrimary"), new("ShadeSolid"), new("ShadeOptical"), new("ShadeOcean"),
        new("ShadeResampled"), new("TraceFog"), new("ShadeSolidRR", SolidRr, SolidPass),
        new("ResetOpticalQueue"),
        new("ShadeSolidRR", SolidRr + Opaque + Land, SolidRrPass),
        new("ShadeOptical", OpaqueRr, OpticalPass), new("ShadeOcean", OpaqueRr, OceanPass),
        new("ShadeResampled", OpaqueNrdSr + Land, ResampledPass),
        new("ShadeOptical", OpaqueNrdSr, OpticalPass), new("ShadeOcean", OpaqueNrdSr, OceanPass),
        new("TraceFog", "#define MACHI_FOG_PANES 1\n", FogPass),
        new("ShadeSolidRR", SolidRr + NoDisks, SolidRrPass),
        new("ShadeSolidRR", SolidRr + Opaque + Land + NoDisks, LandRrPass),
        new("ShadeOptical", OpaqueRr + NoDisks, OpticalRrPass),
        new("TraceFog", "#define MACHI_FOG_PANES 1\n#define MACHI_FOG_CACHE " +
            FogCacheSlots.ToString(CultureInfo.InvariantCulture) + "u\n", PaneFogPass),
        new("ShadeSolidRR", SolidRr + Land, SolidRrPass),
        new("ShadeSolidRR", SolidRr + Land + NoDisks, SolidRrNoDisksPass),
        new("ShadeOptical", RrOne + Land, OpticalPass),
        new("ShadeOptical", RrOne + Land + NoDisks, OpticalLandAlphaRrPass),
        new("ShadeSolidRR", SolidRr + Opaque, SolidRrPass),
        new("ShadeSolidRR", SolidRr + Opaque + NoDisks, SolidRrNoDisksPass),
        new("ShadeOcean", OpaqueRr + NoDisks, OceanRrPass),
        new("ShadeResampled", NrdSr, ResampledPass),
        new("ShadeResampled", NrdSr + Land, SolidNrdSrPass),
        new("ShadeOptical", NrdSr, OpticalPass),
        new("ShadeSolid", RawSr, SolidPass),
        new("ShadeSolid", RawSr + Land, SolidRawSrPass),
        new("ShadeOptical", RawSr, OpticalPass),
        new("ShadeOcean", RawSr, OceanPass),
        new("ShadeResampled", NrdSr + NoDisks, SolidNrdSrPass),
        new("ShadeResampled", NrdSr + Land + NoDisks, LandAlphaNrdSrPass),
        new("ShadeOptical", NrdSr + NoDisks, OpticalAlphaNrdSrPass),
        new("ShadeOcean", NrdSr + NoDisks, OceanPass),
        new("ShadeSolid", RawSr + NoDisks, SolidRawSrPass),
        new("ShadeSolid", RawSr + Land + NoDisks, LandRawSrPass),
        new("ShadeOptical", RawSr + NoDisks, OpticalRawSrPass),
        new("ShadeOcean", RawSr + NoDisks, OceanRawSrPass),
        new("TraceBeamFog"),
        new("TraceBeamFog", "#define MACHI_FOG_PANES 1\n", BeamFogPass),
        new("TraceBeamFog", "#define MACHI_FOG_PANES 1\n#define MACHI_FOG_CACHE " +
            FogCacheSlots.ToString(CultureInfo.InvariantCulture) + "u\n", PaneBeamFogPass)
    ];
    internal const int FogPass = 5, PaneFogPass = 14, CachedFogPass = 18;
    internal const int BeamFogPass = 41, PaneBeamFogPass = 42, CachedBeamFogPass = 43;
    internal const int SolidPass = 1, ResampledPass = 4;
    internal const int OpticalPass = 2;
    internal const int OceanPass = 3;
    internal const int SolidRrPass = 6;
    internal const int ResetOpticalPass = 7;
    internal const int LandRrPass = 8, OpticalRrPass = 9, OceanRrPass = 10;
    private const int LandNrdSrPass = 11, OpticalNrdSrPass = 12, OceanNrdSrPass = 13;
    internal const int SolidRrNoDisksPass = 15, LandRrNoDisksPass = 16, OpticalRrNoDisksPass = 17;
    private const int LandAlphaRrPass = 19, LandAlphaRrNoDisksPass = 20;
    private const int OpticalLandAlphaRrPass = 21, OpticalLandAlphaRrNoDisksPass = 22;
    private const int SolidOpaqueRrPass = 23, SolidOpaqueRrNoDisksPass = 24, OceanRrNoDisksPass = 25;
    private const int SolidNrdSrPass = 26, LandAlphaNrdSrPass = 27, OpticalAlphaNrdSrPass = 28;
    private const int SolidRawSrPass = 29, LandRawSrPass = 30, OpticalRawSrPass = 31, OceanRawSrPass = 32;
    private const int SolidNrdNoDisks = 33, LandNrdNoDisks = 34, OpticalNrdNoDisks = 35, OceanNrdNoDisks = 36;
    private const int SolidRawNoDisks = 37, LandRawNoDisks = 38, OpticalRawNoDisks = 39, OceanRawNoDisks = 40;

    internal static (int Solid, int Optical, int Ocean) NrdSrPasses(bool land, bool hasAlpha, bool noDisks, bool resample)
    {
        // ShadeResampled needs an allocated reservoir. Optical and ocean
        // kernels never read it, including after a low-memory fallback.
        int solid = SolidPass;
        if (resample)
        {
            if (noDisks) solid = land ? LandNrdNoDisks : SolidNrdNoDisks;
            else if (land) solid = hasAlpha ? LandAlphaNrdSrPass : LandNrdSrPass;
            else solid = SolidNrdSrPass;
        }
        if (noDisks) return (solid, OpticalNrdNoDisks, OceanNrdNoDisks);
        return hasAlpha ? (solid, OpticalAlphaNrdSrPass, OceanPass) : (solid, OpticalNrdSrPass, OceanNrdSrPass);
    }

    internal static (int Solid, int Optical, int Ocean) RawSrPasses(bool land, bool noDisks) =>
        noDisks ? (land ? LandRawNoDisks : SolidRawNoDisks, OpticalRawNoDisks, OceanRawNoDisks)
                : (land ? LandRawSrPass : SolidRawSrPass, OpticalRawSrPass, OceanRawSrPass);

    // Alpha-tested lyrics can be visible to indirect rays even when excluded
    // from the camera mask. Only the ocean code is redundant on those streets.
    internal static (int Solid, int Optical, int Ocean) RayReconstructionPasses(bool land, bool hasAlpha, bool noDisks)
    {
        if (hasAlpha)
        {
            if (!land)
                return (noDisks ? SolidRrNoDisksPass : SolidRrPass, OpticalPass, OceanPass);
            return noDisks
                ? (LandAlphaRrNoDisksPass, OpticalLandAlphaRrNoDisksPass, OceanPass)
                : (LandAlphaRrPass, OpticalLandAlphaRrPass, OceanPass);
        }

        return noDisks
            ? (land ? LandRrNoDisksPass : SolidOpaqueRrNoDisksPass, OpticalRrNoDisksPass, OceanRrNoDisksPass)
            : (land ? LandRrPass : SolidOpaqueRrPass, OpticalRrPass, OceanRrPass);
    }

    // Only solid shading reads the grid. Keep the original SM 6.5 path for devices without native 16-bit types.
    internal static bool QueriesSharc(int index) => InlinePasses[index].Entry is "ShadeSolid" or "ShadeSolidRR" or "ShadeResampled";
    private static readonly Lazy<string> SharcTrace = new(BuildSharcTrace);
    private static readonly Lazy<string> SharcUpdates = new(() => "#define SHARC_UPDATE 1\n" +
        SharcTrace.Value + "\n" + FoliaShaderLibrary.Load("MachiSharcUpdate"));

    private static string BuildSharcTrace()
    {
        string sdk = Resource("SHaRC", "SharcCommon");
        foreach (string header in new[] { "HashGridTypes", "HashGridCommon", "SharcTypes" })
            sdk = sdk.Replace($"#include \"{header}.h\"", Resource("SHaRC", header));
        string cache = FoliaShaderLibrary.Load("MachiSharc").Replace("#include \"SharcCommon.h\"", sdk);
        return InlineTrace.Replace("#include \"MachiSharc.hlsl\"", cache);
    }

    private const string SharcDefine = "#define MACHI_SHARC 1\n";
    internal static string SharcUpdateSource(bool community) =>
        SharcDefine + (community ? PointLights : "") + SharcUpdates.Value;

    internal static string InlineSource(int index, bool community = false, bool sharc = false)
    {
        var pass = InlinePasses[index];
        if (sharc && QueriesSharc(index))
            return SharcDefine + "#define SHARC_UPDATE 0\n" + (community ? PointLights : "") + pass.Defines + SharcTrace.Value;
        // Community packages have no displaced ocean or moving headlight beams.
        // Keep those unused fallback slots and the queue reset shared.
        return community && pass.Entry is not ("ShadeOcean" or "TraceBeamFog" or "ResetOpticalQueue")
            ? PointLights + pass.Defines + InlineTrace
            : pass.Defines + InlineTrace;
    }
    internal static int FallbackPass(int index)
    {
        int fallback = InlinePasses[index].Fallback;
        return fallback >= 0 ? fallback : index;
    }
    internal static string Resolve => ResolveSource.Value;

    internal static int SignalComponents(MachiDxrSignal signal) => signal switch
    {
        MachiDxrSignal.ViewZ or MachiDxrSignal.ReflectionZ or MachiDxrSignal.TransmissionZ or
        MachiDxrSignal.Depth or MachiDxrSignal.SpecularDistance or MachiDxrSignal.ReconstructionDepth or MachiDxrSignal.Penumbra => 1,
        MachiDxrSignal.Motion or MachiDxrSignal.ReflectionMotion or MachiDxrSignal.TransmissionMotion or
        MachiDxrSignal.ReconstructionMotion or MachiDxrSignal.NeonPeak => 2,
        _ => 4
    };

    private static string BuildTrace()
    {
        string source = FoliaShaderLibrary.Load("MachiTrace");
        ValidateTraceBindings(source);
        string microfacet = Resource("RTXPT", "Microfacet").Replace("#include \"BxDFConfig.hlsli\"", Resource("RTXPT", "BxDFConfig"));
        return ExpandSharedIncludes(source)
            .Replace("#include \"MachiMaterials.hlsl\"", FoliaShaderLibrary.Load("MachiMaterials"))
            .Replace("#include \"MachiRestir.hlsl\"", FoliaShaderLibrary.Load("MachiRestir"))
            .Replace("#include \"MachiFog.hlsl\"", FoliaShaderLibrary.Load("MachiFog"))
            .Replace("#include \"Microfacet.hlsli\"", microfacet)
            .Replace("#include \"NoiseAndSequences.hlsli\"", Resource("RTXPT", "NoiseAndSequences"));
    }

    // The same contract runs during formal precompilation and source fallback.
    private static void ValidateTraceBindings(string source)
    {
        Span<bool> seen = stackalloc bool[(int)MachiDxrSignal.Count];
        seen.Clear();
        foreach (Match declaration in Regex.Matches(source,
            @"RWTexture2D<float(?<components>[234]?)>\s+(?<name>\w+)\s*:\s*register\(u(?<slot>\d+)\)\s*;",
            RegexOptions.CultureInvariant))
        {
            int slot = int.Parse(declaration.Groups["slot"].Value, CultureInfo.InvariantCulture);
            string name = declaration.Groups["name"].Value;
            string componentText = declaration.Groups["components"].Value;
            int components = componentText.Length == 0 ? 1 : componentText[0] - '0';
            var signal = (MachiDxrSignal)slot;
            if ((uint)slot >= (uint)seen.Length || seen[slot] || Enum.GetName(signal) != name || SignalComponents(signal) != components)
                throw new InvalidDataException($"Machi signal {name} does not match u{slot} with {components} components.");
            seen[slot] = true;
        }
        if (seen.Contains(false)) throw new InvalidDataException("Machi trace is missing a signal binding.");
    }

    private static string ExpandSharedIncludes(string source)
    {
        string nrd = Resource("NRD", "NRD").Replace("#include \"NRDConfig.hlsli\"", Resource("NRD", "NRDConfig"));
        return source.Replace("#include \"NRD.hlsli\"", nrd)
            .Replace("#include \"MachiDxrCamera.hlsl\"", FoliaShaderLibrary.Load("MachiDxrCamera"));
    }

    private static string Resource(string library, string name)
    {
        using var stream = typeof(MachiDxrShaders).Assembly.GetManifestResourceStream($"Spectrum.{library}.{name}.hlsli")
            ?? throw new InvalidDataException($"Missing {library} shader {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
