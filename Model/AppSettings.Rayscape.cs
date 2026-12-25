using System;
using System.Collections.Generic;
using System.Threading;
using WinExSpectrumTest.Service.RayscapeScenes;

namespace WinExSpectrumTest.Model;

// Published as one snapshot. Render threads never inspect the mutable settings dictionaries.
internal sealed record RayscapeSelection(string RequestedId, string EffectiveId, RayscapeSceneDefinition? Definition,
    float[] Parameters)
{
    internal static readonly RayscapeSelection Automatic = new("auto", "auto", null, []);
}

public partial class AppSettings
{
    // Keep room for all 128 installed packages and previously removed scenes.
    private const int MaxRayscapeGroups = 256;
    private readonly Dictionary<string, Dictionary<string, float>> _rayscapeValues = new(StringComparer.Ordinal);
    private RayscapeSelection _rayscapeSelection = RayscapeSelection.Automatic;
    internal RayscapeSelection EffectiveRayscapeSelection => Volatile.Read(ref _rayscapeSelection);

    public string FoliaMachiScene
    {
        get => EffectiveRayscapeSelection.RequestedId;
        set => ResolveRayscapeSelection(RayscapeSceneService.Shared.Current, value ?? "auto");
    }

    internal void ResolveRayscapeSelection(RayscapeSceneCatalog catalog, string? requested = null)
    {
        var previous = EffectiveRayscapeSelection;
        string id = requested ?? previous.RequestedId;
        RayscapeSceneDefinition? scene = null;
        if (RayscapeManifestReader.ValidId(id))
        {
            if (catalog.TryGet(id, out var candidate) && candidate.IsReady)
                scene = candidate;
        }
        else if (id is not ("konbini" or "station" or "kowloon" or "cruise" or "cyberpunk"))
            id = "auto";

        string effective = scene == null && id.StartsWith("community.", StringComparison.Ordinal) ? "konbini" : id;
        float[] values = [];
        if (scene != null)
        {
            var parameters = scene.Manifest.Parameters;
            values = new float[parameters.Length];
            lock (_rayscapeValues)
            {
                _rayscapeValues.TryGetValue(id, out var saved);
                for (int i = 0; i < parameters.Length; i++)
                {
                    var p = parameters[i];
                    values[i] = saved != null && saved.TryGetValue(p.Id, out float value)
                        ? Math.Clamp(value, p.Min, p.Max) : p.Default;
                }
            }
        }
        if (previous.RequestedId == id && ReferenceEquals(previous.Definition, scene)
            && previous.Parameters.AsSpan().SequenceEqual(values)) return;
        Volatile.Write(ref _rayscapeSelection, new(id, effective, scene, values));
        if (previous.RequestedId != id) Changed?.Invoke(nameof(FoliaMachiScene));
        Changed?.Invoke(nameof(EffectiveRayscapeSelection));
    }

    internal void SetRayscapeParameter(RayscapeSceneDefinition scene, int index, float value)
    {
        var selection = EffectiveRayscapeSelection;
        if (!ReferenceEquals(selection.Definition, scene) || !float.IsFinite(value)
            || (uint)index >= scene.Manifest.Parameters.Length) return;
        var p = scene.Manifest.Parameters[index];
        value = Math.Clamp(value, p.Min, p.Max);
        if (selection.Parameters[index] == value) return;
        lock (_rayscapeValues)
        {
            if (!_rayscapeValues.TryGetValue(scene.Id, out var group))
            {
                MakeRoomForRayscapeGroup();
                _rayscapeValues[scene.Id] = group = new(StringComparer.Ordinal);
            }
            // Drop obsolete keys only when editing a revised schema.
            if (group.Count >= 16 && !group.ContainsKey(p.Id))
                foreach (var key in group.Keys)
                    if (!Array.Exists(scene.Manifest.Parameters, parameter => parameter.Id == key))
                        group.Remove(key);
            if (value == p.Default) group.Remove(p.Id);
            else group[p.Id] = value;
            if (group.Count == 0) _rayscapeValues.Remove(scene.Id);
        }
        ResolveRayscapeSelection(RayscapeSceneService.Shared.Current);
    }

    private void MakeRoomForRayscapeGroup()
    {
        if (_rayscapeValues.Count < MaxRayscapeGroups) return;
        var catalog = RayscapeSceneService.Shared.Current;
        foreach (var id in _rayscapeValues.Keys)
            if (!catalog.TryGet(id, out _))
            {
                _rayscapeValues.Remove(id);
                return;
            }
    }

    internal void ResetRayscapeParameters()
    {
        lock (_rayscapeValues) _rayscapeValues.Remove(FoliaMachiScene);
        ResolveRayscapeSelection(RayscapeSceneService.Shared.Current);
    }

    internal Dictionary<string, Dictionary<string, float>>? GetSavedRayscapeParameters(string? onlyScene = null)
    {
        lock (_rayscapeValues)
        {
            if (_rayscapeValues.Count == 0) return null;
            var copy = new Dictionary<string, Dictionary<string, float>>(StringComparer.Ordinal);
            foreach (var (id, group) in _rayscapeValues)
                if (onlyScene == null || onlyScene == id) copy[id] = new(group, StringComparer.Ordinal);
            return copy.Count == 0 ? null : copy;
        }
    }

    internal void ApplyRayscapeSettings(SaveSetting saved, bool merge)
    {
        lock (_rayscapeValues)
        {
            if (!merge) _rayscapeValues.Clear();
            else if (saved.FoliaMachiScene != null) _rayscapeValues.Remove(saved.FoliaMachiScene);
            if (saved.RayscapeParameters != null)
                foreach (var (id, values) in saved.RayscapeParameters)
                {
                    if (!merge && _rayscapeValues.Count >= MaxRayscapeGroups) break;
                    if (merge && id != saved.FoliaMachiScene || !RayscapeManifestReader.ValidId(id) || values == null) continue;
                    var group = new Dictionary<string, float>(StringComparer.Ordinal);
                    foreach (var (name, value) in values)
                    {
                        if (group.Count >= 16) break;
                        if (name.Length is > 0 and <= 48 && float.IsFinite(value)) group[name] = value;
                    }
                    if (group.Count == 0) continue;
                    MakeRoomForRayscapeGroup();
                    _rayscapeValues[id] = group;
                }
        }
        FoliaMachiScene = saved.FoliaMachiScene ?? "auto";
    }
}
