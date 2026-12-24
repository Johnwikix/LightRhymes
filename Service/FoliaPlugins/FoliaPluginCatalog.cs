using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using WinExSpectrumTest.Model;

namespace WinExSpectrumTest.Service.FoliaPlugins;

internal enum FoliaPluginBackgroundMode
{
    Shared,
    Replace,
    Overlay
}

internal enum FoliaPluginTextureColorSpace
{
    Srgb,
    Linear
}

internal enum FoliaPluginTextureFilter
{
    Linear,
    Point
}

internal enum FoliaPluginTextureAddress
{
    Clamp,
    Wrap
}

internal enum FoliaPluginStatus
{
    Ready,
    Invalid,
    Incompatible,
    Quarantined,
    DuplicateId,
    MissingEntry
}

public enum FoliaPluginSelectionStatus
{
    BuiltIn,
    Discovering,
    Preparing,
    Active,
    Missing,
    Invalid,
    Incompatible,
    Quarantined,
    Failed
}

internal sealed record FoliaPluginDiagnostic(
    string Code,
    string File,
    int Line,
    int Column,
    string Message);

/// <summary>Ref-counted straight-alpha RGBA8 pixels decoded on the scanner background worker.</summary>
internal sealed class FoliaPluginDecodedTexture : IDisposable
{
    internal string CacheKey { get; }
    internal int Width { get; }
    internal int Height { get; }
    internal byte[] Pixels { get; }
    internal int ByteSize => Pixels.Length;
    private int _refCount = 1;

    internal FoliaPluginDecodedTexture(string cacheKey, int width, int height, byte[] pixels)
    {
        CacheKey = cacheKey;
        Width = width;
        Height = height;
        Pixels = pixels;
    }

    internal FoliaPluginDecodedTexture Retain()
    {
        Interlocked.Increment(ref _refCount);
        return this;
    }

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _refCount) == 0)
        {
            // Managed byte[] is released once all active leases and LRU cache release it.
        }
    }

    internal bool IsUnreferenced => Volatile.Read(ref _refCount) <= 0;
}

internal sealed record FoliaPluginTextureBinding(
    int Slot,
    string RelativePath,
    FoliaPluginTextureColorSpace ColorSpace,
    FoliaPluginTextureFilter Filter,
    FoliaPluginTextureAddress Address,
    byte[] RawBytes,
    string RawHash,
    FoliaPluginDecodedTexture? Decoded,
    int Width = 0,
    int Height = 0);

internal sealed record FoliaPluginShaderSource(
    string EntryRelativePath,
    string EntrySource,
    IReadOnlyDictionary<string, string> IncludedSources,
    string SourceCompileHash,
    string? PrecompiledRelativePath,
    byte[]? PrecompiledBytes,
    string? PrecompiledHash);

internal sealed record FoliaPluginDefinition(
    string Id,
    string Version,
    string DirectoryPath,
    string FolderName,
    string ContentHash,
    long Revision,
    IReadOnlyDictionary<string, string> Names,
    IReadOnlyDictionary<string, string>? Descriptions,
    string? Author,
    string? License,
    string EntryRelativePath,
    byte[] ScriptBytes,
    FoliaPluginCapabilities Capabilities,
    FoliaPluginBackgroundMode BackgroundMode,
    float DefaultBloomStrength,
    IReadOnlyList<FoliaPluginTextureBinding> Textures,
    IReadOnlyList<FoliaPluginParameterDefinition> Parameters,
    FoliaPluginShaderSource? BackgroundShader,
    FoliaPluginShaderSource? PostShader,
    FoliaPluginStatus Status,
    IReadOnlyList<FoliaPluginDiagnostic> Diagnostics)
{
    internal string ResolveName(string? preferredLanguage = null) =>
        FoliaPluginLocalization.Resolve(Names, preferredLanguage) ?? Id;

    internal string? ResolveDescription(string? preferredLanguage = null) =>
        Descriptions is null ? null : FoliaPluginLocalization.Resolve(Descriptions, preferredLanguage);

    internal bool IsRunnable => Status == FoliaPluginStatus.Ready;

    internal uint BuildCapabilityFlags()
    {
        uint flags = 0;
        if (Capabilities.NeedsAudio) flags |= Effects.Folia.Scripting.FoliaScriptConstants.CapAudio;
        if (Capabilities.NeedsArtwork) flags |= Effects.Folia.Scripting.FoliaScriptConstants.CapArtwork;
        if (Capabilities.NeedsPalette) flags |= Effects.Folia.Scripting.FoliaScriptConstants.CapPalette;
        if (Capabilities.NeedsItalicGlyphs) flags |= Effects.Folia.Scripting.FoliaScriptConstants.CapItalicGlyphs;
        if (Capabilities.UsesSharedBackground) flags |= Effects.Folia.Scripting.FoliaScriptConstants.CapSharedBg;
        if (Capabilities.UsesBottomSubtitle) flags |= Effects.Folia.Scripting.FoliaScriptConstants.CapSubtitle;
        if (Capabilities.UsesLineHandoff) flags |= Effects.Folia.Scripting.FoliaScriptConstants.CapLineHandoff;
        if (Capabilities.UsesBloom) flags |= Effects.Folia.Scripting.FoliaScriptConstants.CapBloom;
        return flags;
    }
}

internal sealed class FoliaPluginCatalog
{
    internal static readonly FoliaPluginCatalog Empty = new(0, false, false, [], new Dictionary<string, FoliaPluginDefinition>(StringComparer.Ordinal), []);

    internal long Version { get; }
    internal bool InitialScanCompleted { get; }
    internal bool DirectoryUnavailable { get; }
    internal IReadOnlyList<FoliaPluginDefinition> AllPlugins { get; }
    internal IReadOnlyDictionary<string, FoliaPluginDefinition> ById { get; }
    internal IReadOnlyList<FoliaPluginDiagnostic> GlobalDiagnostics { get; }

    internal FoliaPluginCatalog(
        long version,
        bool initialScanCompleted,
        bool directoryUnavailable,
        IReadOnlyList<FoliaPluginDefinition> allPlugins,
        IReadOnlyDictionary<string, FoliaPluginDefinition> byId,
        IReadOnlyList<FoliaPluginDiagnostic> globalDiagnostics)
    {
        Version = version;
        InitialScanCompleted = initialScanCompleted;
        DirectoryUnavailable = directoryUnavailable;
        AllPlugins = allPlugins;
        ById = byId;
        GlobalDiagnostics = globalDiagnostics;
    }

    internal bool TryGet(string? id, out FoliaPluginDefinition? plugin)
    {
        if (!string.IsNullOrEmpty(id) && ById.TryGetValue(id, out var found))
        {
            plugin = found;
            return true;
        }
        plugin = null;
        return false;
    }
}

internal static class FoliaPluginLocalization
{
    internal static string? Resolve(IReadOnlyDictionary<string, string>? map, string? preferredLanguage = null)
    {
        if (map is null || map.Count == 0) return null;
        string? lang = preferredLanguage ?? App.PreferredLanguage;
        if (!string.IsNullOrWhiteSpace(lang))
        {
            if (map.TryGetValue(lang, out var exact) && !string.IsNullOrWhiteSpace(exact))
                return exact;
            int dash = lang.IndexOf('-');
            if (dash > 0)
            {
                string baseLang = lang[..dash];
                if (map.TryGetValue(baseLang, out var baseMatch) && !string.IsNullOrWhiteSpace(baseMatch))
                    return baseMatch;
                foreach (var pair in map)
                {
                    if (pair.Key.StartsWith(baseLang + "-", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(pair.Value))
                        return pair.Value;
                }
            }
        }
        if (map.TryGetValue("default", out var def) && !string.IsNullOrWhiteSpace(def))
            return def;
        if (map.TryGetValue("en-us", out var enUs) && !string.IsNullOrWhiteSpace(enUs))
            return enUs;
        if (map.TryGetValue("en", out var en) && !string.IsNullOrWhiteSpace(en))
            return en;
        foreach (var pair in map)
            if (!string.IsNullOrWhiteSpace(pair.Value)) return pair.Value;
        return null;
    }
}
