using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;

namespace WinExSpectrumTest.Service.RayscapeScenes;

internal sealed record RayscapeSceneDefinition(
    string Id,
    string Name,
    string DirectoryPath,
    RayscapeManifest Manifest,
    string ContentHash = "",
    string GeometryHash = "",
    byte[]? Script = null,
    string Diagnostic = "",
    bool IsQuarantined = false,
    string AssetHash = "")
{
    internal bool IsReady => Diagnostic.Length == 0 && !IsQuarantined && ContentHash.Length != 0;

    internal Stream OpenGeometry(CancellationToken token = default) => IsReady
        ? RayscapePackage.OpenGeometry(DirectoryPath, GeometryHash, token)
        : throw new InvalidOperationException(Diagnostic);
}

internal sealed class RayscapeSceneCatalog
{
    internal static readonly RayscapeSceneCatalog Empty = new([]);
    private readonly Dictionary<string, RayscapeSceneDefinition> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RayscapePackage.Stamp> _previews;
    internal IReadOnlyList<RayscapeSceneDefinition> Entries { get; }

    internal RayscapeSceneCatalog(RayscapeSceneDefinition[] entries, Dictionary<string, RayscapePackage.Stamp>? previews = null)
    {
        Entries = Array.AsReadOnly(entries);
        _previews = previews is null ? [] : new(previews, StringComparer.Ordinal);
        foreach (var entry in entries)
            if (entry.Id.Length != 0)
                _byId.TryAdd(entry.Id, entry);
    }

    internal bool HasPreview(RayscapeSceneDefinition scene) => _previews.ContainsKey(scene.DirectoryPath);

    internal bool PreviewsMatch(Dictionary<string, RayscapePackage.Stamp> previews) =>
        _previews.Count == previews.Count && _previews.All(p => previews.TryGetValue(p.Key, out var stamp) && stamp == p.Value);

    // Invalid and quarantined IDs still resolve so the requested scene can show a specific error.
    internal bool TryGet(string? id, [NotNullWhen(true)] out RayscapeSceneDefinition? definition) =>
        _byId.TryGetValue(id ?? "", out definition);
}
