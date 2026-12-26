using System;
using System.Collections.Generic;
using System.Threading;
using WinExSpectrumTest.Service;
using WinExSpectrumTest.Service.SonicModes;

namespace WinExSpectrumTest.Model;

public partial class AppSettings
{
    internal const int MaxSonicLayers = 4;
    private const int MaxSonicParameters = 16;
    private const int MaxSonicGroups = 256;
    private readonly Dictionary<string, Dictionary<string, float>> _sonicValues = new(StringComparer.Ordinal);
    private string[] _sonicLayers = [];
    private SonicSelection _sonicSelection = SonicSelection.BuiltIn;
    private sealed record SonicFailure(SonicSelection Selection, string Message);
    private SonicFailure? _sonicFailure;

    // One render worker per window publishes size/device failures independently of the shared catalog.
    internal event Action? SonicRuntimeMessageChanged;
    internal string SonicRuntimeMessage => Volatile.Read(ref _sonicFailure) is { } failure
        && EffectiveSonicSelection.SameRenderVersions(failure.Selection) ? failure.Message : "";

    internal void SetSonicRuntimeMessage(SonicSelection? selection, string message)
    {
        if (message.Length > 1024) message = message[..1024];
        var next = selection == null ? null : new SonicFailure(selection, message);
        if (Interlocked.Exchange(ref _sonicFailure, next) == next) return;
        try { SonicRuntimeMessageChanged?.Invoke(); }
        catch (Exception ex) { AppLog.Caught(ex, "Publishing Sonic runtime error"); }
    }

    // Only the UI edits requests after startup. Renderers read a single immutable snapshot.
    internal string SonicSceneId { get; private set; } = "";
    internal IReadOnlyList<string> SonicLayers => _sonicLayers;
    internal SonicSelection EffectiveSonicSelection => Volatile.Read(ref _sonicSelection);

    internal void ResolveSonicSelection(SonicCatalog catalog)
    {
        var previous = EffectiveSonicSelection;
        var scene = ResolveSonicPart(catalog, SonicSceneId, "scene", previous.Scene);
        int count = 0;
        SonicPart[]? changed = null;
        foreach (var id in _sonicLayers)
        {
            var prior = count < previous.Layers.Length ? previous.Layers[count] : null;
            if (ResolveSonicPart(catalog, id, "layer", prior) is not { } part) continue;
            if (changed is null && !ReferenceEquals(part, prior))
            {
                changed = new SonicPart[_sonicLayers.Length];
                Array.Copy(previous.Layers, changed, count);
            }
            if (changed != null) changed[count] = part;
            count++;
        }
        if (changed is null && count == previous.Layers.Length && ReferenceEquals(scene, previous.Scene)) return;
        var layers = changed ?? previous.Layers;
        if (count != layers.Length) Array.Resize(ref layers, count);
        var next = scene is null && count == 0 ? SonicSelection.BuiltIn : new SonicSelection(scene, layers);
        Volatile.Write(ref _sonicSelection, next);
        Changed?.Invoke(nameof(EffectiveSonicSelection));
    }

    private SonicPart? ResolveSonicPart(SonicCatalog catalog, string id, string kind, SonicPart? prior)
    {
        if (id.Length == 0 || !catalog.TryGetReady(id, out var package)
            || package?.Manifest.Kind != kind) return null;

        // The catalog preserves package identity on rescan and replaces it on explicit retry.
        var parameters = package.Manifest.Parameters;
        _sonicValues.TryGetValue(id, out var saved);
        float[]? values = ReferenceEquals(prior?.Package, package) ? null : new float[parameters.Length];
        for (int i = 0; i < parameters.Length; i++)
        {
            var p = parameters[i];
            float value = saved != null && saved.TryGetValue(p.Id, out var v) ? Math.Clamp(v, p.Min, p.Max) : p.Default;
            if (values == null && prior!.Values[i] != value) values = (float[])prior.Values.Clone();
            if (values != null) values[i] = value;
        }
        return values == null ? prior : new SonicPart(package, values);
    }

    internal bool SelectSonicScene(string id, SonicCatalog catalog)
    {
        if (id.Length != 0 && (Array.IndexOf(_sonicLayers, id) >= 0
            || !catalog.TryGetReady(id, out var scene) || scene?.Manifest.Kind != "scene")) return false;
        if (SonicSceneId == id) return true;
        SonicSceneId = id;
        ResolveSonicSelection(catalog);
        Changed?.Invoke(nameof(SonicSceneId));
        return true;
    }

    internal void AddSonicLayer(SonicPackage package)
    {
        string id = package.Manifest.Id;
        var catalog = SonicModeService.Shared.Current;
        if (_sonicLayers.Length >= MaxSonicLayers || IsSonicRequested(id) || package.Manifest.Kind != "layer"
            || !catalog.TryGetReady(id, out var current) || !ReferenceEquals(current, package)) return;
        _sonicLayers = [.. _sonicLayers, id];
        ResolveSonicSelection(catalog);
        Changed?.Invoke(nameof(SonicLayers));
    }

    internal void EditSonicLayer(string id, int index, int direction)
    {
        if ((uint)index >= _sonicLayers.Length || _sonicLayers[index] != id) return;
        var layers = new List<string>(_sonicLayers);
        if (direction == 0) layers.RemoveAt(index);
        else
        {
            int other = index + direction;
            if (direction is not (-1 or 1) || (uint)other >= layers.Count) return;
            (layers[index], layers[other]) = (layers[other], layers[index]);
        }
        _sonicLayers = layers.ToArray();
        ResolveSonicSelection(SonicModeService.Shared.Current);
        Changed?.Invoke(nameof(SonicLayers));
    }

    internal bool IsSonicRequested(string id) => id == SonicSceneId || Array.IndexOf(_sonicLayers, id) >= 0;

    internal void SetSonicParameter(SonicPackage package, int index, float value)
    {
        var manifest = package.Manifest;
        var catalog = SonicModeService.Shared.Current;
        if (!IsSonicRequested(manifest.Id) || !catalog.TryGetReady(manifest.Id, out var current)
            || !ReferenceEquals(current, package) || !float.IsFinite(value)
            || (uint)index >= manifest.Parameters.Length) return;
        var p = manifest.Parameters[index];
        value = Math.Clamp(value, p.Min, p.Max);
        lock (_sonicValues)
        {
            if (!_sonicValues.TryGetValue(manifest.Id, out var group))
            {
                if (value == p.Default) return;
                MakeRoomForSonicGroup();
                _sonicValues[manifest.Id] = group = new(StringComparer.Ordinal);
            }
            if (group.Count == MaxSonicParameters && !group.ContainsKey(p.Id))
                foreach (var key in group.Keys)
                    if (!Array.Exists(manifest.Parameters, parameter => parameter.Id == key))
                        group.Remove(key);
            if (value == p.Default) group.Remove(p.Id);
            else group[p.Id] = value;
            if (group.Count == 0) _sonicValues.Remove(manifest.Id);
        }
        ResolveSonicSelection(catalog);
        Changed?.Invoke(nameof(SaveSetting.SonicParameters));
    }

    internal void ResetSonicParameters(SonicPackage package)
    {
        string id = package.Manifest.Id;
        var catalog = SonicModeService.Shared.Current;
        if (!IsSonicRequested(id) || !catalog.TryGetReady(id, out var current) || !ReferenceEquals(current, package)) return;
        lock (_sonicValues)
            if (!_sonicValues.Remove(id)) return;
        ResolveSonicSelection(catalog);
        Changed?.Invoke(nameof(SaveSetting.SonicParameters));
    }

    private void MakeRoomForSonicGroup()
    {
        if (_sonicValues.Count < MaxSonicGroups) return;
        var catalog = SonicModeService.Shared.Current;
        foreach (string id in _sonicValues.Keys)
            if (!IsSonicRequested(id) && !catalog.TryGet(id, out _))
            {
                _sonicValues.Remove(id);
                return;
            }
    }

    internal Dictionary<string, Dictionary<string, float>>? GetSavedSonicParameters(bool requestedOnly = false)
    {
        lock (_sonicValues)
        {
            Dictionary<string, Dictionary<string, float>>? copy = null;
            foreach (var (id, group) in _sonicValues)
                if (!requestedOnly || IsSonicRequested(id))
                    (copy ??= new(StringComparer.Ordinal))[id] = new(group, StringComparer.Ordinal);
            return copy;
        }
    }

    internal static bool ValidSonicPreset(SaveSetting saved)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(saved.SonicSceneId))
        {
            if (!SonicManifestReader.ValidId(saved.SonicSceneId)) return false;
            ids.Add(saved.SonicSceneId);
        }
        if (saved.SonicLayers is { } layers)
        {
            if (layers.Length > MaxSonicLayers) return false;
            foreach (string id in layers)
                if (!SonicManifestReader.ValidId(id) || !ids.Add(id)) return false;
        }
        if (saved.SonicParameters is null) return true;
        foreach (var (id, group) in saved.SonicParameters)
        {
            if (!ids.Contains(id) || group is null || group.Count > MaxSonicParameters) return false;
            foreach (var (name, value) in group)
                if (!SonicManifestReader.ValidParameterId(name) || !float.IsFinite(value)) return false;
        }
        return true;
    }

    internal void ApplySonicSettings(SaveSetting saved, bool merge)
    {
        string id = saved.SonicSceneId ?? "";
        SonicSceneId = SonicManifestReader.ValidId(id) ? id : "";
        var layers = new List<string>(MaxSonicLayers);
        foreach (string layer in saved.SonicLayers ?? [])
        {
            if (SonicManifestReader.ValidId(layer) && layer != SonicSceneId && !layers.Contains(layer)) layers.Add(layer);
            if (layers.Count == MaxSonicLayers) break;
        }
        _sonicLayers = layers.ToArray();
        lock (_sonicValues)
        {
            if (merge)
            {
                _sonicValues.Remove(SonicSceneId);
                foreach (var layer in _sonicLayers) _sonicValues.Remove(layer);
            }
            else _sonicValues.Clear();
            if (saved.SonicParameters != null)
                foreach (var (key, source) in saved.SonicParameters)
                {
                    if (!merge && _sonicValues.Count >= MaxSonicGroups) break;
                    if ((merge && !IsSonicRequested(key)) || !SonicManifestReader.ValidId(key) || source is null) continue;
                    var group = new Dictionary<string, float>(StringComparer.Ordinal);
                    foreach (var (name, value) in source)
                    {
                        if (group.Count == MaxSonicParameters) break;
                        if (SonicManifestReader.ValidParameterId(name) && float.IsFinite(value)) group[name] = value;
                    }
                    if (group.Count == 0) continue;
                    MakeRoomForSonicGroup();
                    _sonicValues[key] = group;
                }
        }
        ResolveSonicSelection(SonicModeService.Shared.Current);
        // Requests can change even when all affected packages are missing.
        Changed?.Invoke(nameof(SonicLayers));
    }
}
