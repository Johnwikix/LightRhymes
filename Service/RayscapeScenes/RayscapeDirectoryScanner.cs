using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using WinExSpectrumTest.Service.FoliaPlugins;
using static WinExSpectrumTest.Service.RayscapeScenes.RayscapePackage;

namespace WinExSpectrumTest.Service.RayscapeScenes;

/// <summary>Used only on the catalog worker. Cache raw packages separately from duplicate and quarantine status.</summary>
internal sealed class RayscapeDirectoryScanner
{
    private const int MaxPackages = 128;
    private sealed record CachedPackage(Stamp? Manifest, Stamp? Geometry, Stamp? Script, RayscapeSceneDefinition Scene);
    private readonly Dictionary<string, CachedPackage> _cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Stamp> _previews = new(StringComparer.Ordinal);
    private bool _previewChanged;
    private RayscapeSceneDefinition[] _discovered = [];
    internal bool HasSharingErrors { get; private set; }

    internal void Scan(string root, HashSet<string>? changedFiles, CancellationToken token)
    {
        HasSharingErrors = false;
        _previewChanged = false;
        _previews.Clear();
        var directories = Directory.EnumerateDirectories(root)
            .Where(static d => !Path.GetFileName(d).StartsWith('.'))
            .Take(MaxPackages + 1).ToArray();
        if (directories.Length > MaxPackages)
            throw new InvalidDataException($"The scene directory contains more than {MaxPackages} packages.");
        Array.Sort(directories, StringComparer.Ordinal);
        var results = new RayscapeSceneDefinition[directories.Length];
        for (int i = 0; i < directories.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            results[i] = ReadPackage(directories[i], changedFiles, token);
        }
        foreach (string path in _cache.Keys)
            if (Array.BinarySearch(directories, path, StringComparer.Ordinal) < 0)
                _cache.Remove(path);
        _discovered = results;
    }

    internal void DirectoryError(string root, Exception error)
    {
        // File events may have been lost while the root was unavailable or over the package limit.
        _cache.Clear();
        _previews.Clear();
        _discovered = [new("", Path.GetFileName(root), root, new(), Diagnostic: error.Message)];
    }

    // A retry must retire the old runtime even when no render frame observed the brief fallback.
    internal void Invalidate(RayscapeSceneDefinition scene) => _cache.Remove(scene.DirectoryPath);

    private RayscapeSceneDefinition ReadPackage(string directory, HashSet<string>? changedFiles, CancellationToken token)
    {
        RayscapeManifest? manifest = null;
        try
        {
            CheckDirectory(directory);
            var manifestStamp = Inspect(directory, Manifest);
            _cache.TryGetValue(directory, out var cached);
            bool dirty = changedFiles is null || changedFiles.Contains(directory);
            bool manifestChanged = dirty || changedFiles!.Contains(Path.Combine(directory, Manifest))
                || cached?.Manifest != manifestStamp;
            byte[]? bytes = null;
            if (manifestChanged)
            {
                bytes = ReadManifest(directory);
                manifest = RayscapeManifestReader.Read(bytes);
                RayscapeManifestReader.Validate(manifest);
            }
            else
                manifest = cached!.Scene.Manifest;

            var geometryStamp = Inspect(directory, Geometry);
            var scriptStamp = Inspect(directory, Script);
            if (Inspect(directory, Preview) is { } previewStamp)
            {
                _previews[directory] = previewStamp;
                // An editor can preserve both file size and timestamps. Notify the preview
                // consumer without reading the image or invalidating the render definition.
                if (changedFiles?.Contains(Path.Combine(directory, Preview)) == true)
                    _previewChanged = true;
            }
            bool geometryChanged = dirty || changedFiles!.Contains(Path.Combine(directory, Geometry))
                || cached?.Geometry != geometryStamp;
            bool scriptChanged = dirty || changedFiles!.Contains(Path.Combine(directory, Script))
                || cached?.Script != scriptStamp;
            if (!manifestChanged && !geometryChanged && !scriptChanged)
                return cached!.Scene;

            byte[]? script = scriptStamp.HasValue ? ReadScript(directory) : null;
            string geometryHash = geometryChanged ? HashGeometry(directory, token) : cached!.Scene.GeometryHash;
            if (bytes is null)
            {
                bytes = ReadManifest(directory);
                manifest = RayscapeManifestReader.Read(bytes);
                RayscapeManifestReader.Validate(manifest);
            }
            if (manifestStamp != Inspect(directory, Manifest) || geometryStamp != Inspect(directory, Geometry)
                || scriptStamp != Inspect(directory, Script))
                throw new IOException("Scene was updated during discovery.");

            string hash = HashContent(bytes, geometryHash, script, out string assetHash);
            var scene = hash == cached?.Scene.ContentHash ? cached.Scene
                : new RayscapeSceneDefinition(manifest.Id, manifest.Name, directory, manifest, hash, geometryHash,
                    script, AssetHash: assetHash);
            _cache[directory] = new(manifestStamp, geometryStamp, scriptStamp, scene);
            return scene;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or JsonException or ArgumentException)
        {
            HasSharingErrors |= ex is IOException and not FileNotFoundException;
            _cache.Remove(directory);
            string id = manifest is not null && RayscapeManifestReader.ValidId(manifest.Id) ? manifest.Id : "";
            string message = ex is JsonException ? $"manifest.json — {ex.Message}" : ex.Message;
            return new(id, Path.GetFileName(directory), directory, new(), Diagnostic: message);
        }
    }

    internal RayscapeSceneCatalog Resolve(FoliaPluginQuarantineStore store, RayscapeSceneCatalog previous)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var scene in _discovered)
            if (scene.Id.Length > 0 && !seen.Add(scene.Id))
                duplicates.Add(scene.Id);

        var entries = new RayscapeSceneDefinition[_discovered.Length];
        bool changed = _previewChanged || previous.Entries.Count != entries.Length || previous == RayscapeSceneCatalog.Empty
            || !previous.PreviewsMatch(_previews);
        _previewChanged = false;
        for (int i = 0; i < entries.Length; i++)
        {
            var scene = _discovered[i];
            if (duplicates.Contains(scene.Id))
                scene = scene with { Diagnostic = $"Duplicate scene id '{scene.Id}'." };
            else if (scene.IsReady && store.IsQuarantined(scene.Id, scene.ContentHash, out var failure))
                scene = scene with { IsQuarantined = true, Diagnostic = failure?.Reason ?? "Scene quarantined." };

            if (i < previous.Entries.Count && SameEntry(previous.Entries[i], scene))
                entries[i] = previous.Entries[i];
            else
            {
                entries[i] = scene;
                changed = true;
            }
        }
        return changed ? new(entries, _previews) : previous;
    }

    private static bool SameEntry(RayscapeSceneDefinition a, RayscapeSceneDefinition b) =>
        ReferenceEquals(a, b) || (a.DirectoryPath == b.DirectoryPath && a.Id == b.Id && a.ContentHash == b.ContentHash
            && a.Diagnostic == b.Diagnostic && a.IsQuarantined == b.IsQuarantined);
}
