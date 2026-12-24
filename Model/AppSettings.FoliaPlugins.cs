using System;
using System.Collections.Generic;
using System.Threading;
using WinExSpectrumTest.Service.FoliaPlugins;

namespace WinExSpectrumTest.Model;

public partial class AppSettings
{
    private readonly object _pluginParamGate = new();
    private Dictionary<string, FoliaPluginSavedParameters> _foliaPluginSavedParameters = new(StringComparer.Ordinal);
    private FoliaPluginSelection _effectiveFoliaSelection = FoliaPluginSelection.Resolve(FoliaSettings.DefaultLyricMode, FoliaPluginCatalog.Empty, 1);
    private FoliaPluginParameterSnapshot _activeFoliaPluginParameters = FoliaPluginParameterSnapshot.Empty;
    private long _foliaPluginPrepareRevision;
    private long _foliaPluginFrameRevision;
    private long _foliaPluginActivationId = 1;
    private long _foliaPluginRuntimeFaultActivationId;
    private string? _foliaPluginRuntimeFault;
    private bool _foliaPluginRuntimeFaultQuarantined;

    /// <summary>Requested lyric mode id (always persisted verbatim; never overwritten by fallback).</summary>
    internal string RequestedFoliaLyricMode => _foliaLyricMode;

    /// <summary>Current resolved selection for rendering (built-in or community or fallback).</summary>
    internal FoliaPluginSelection EffectiveFoliaSelection => Volatile.Read(ref _effectiveFoliaSelection);

    /// <summary>Immutable copy-on-write parameter snapshot read lock-free by the render thread.</summary>
    internal FoliaPluginParameterSnapshot ActiveFoliaPluginParameters => Volatile.Read(ref _activeFoliaPluginParameters);

    internal long FoliaPluginPrepareRevision => Interlocked.Read(ref _foliaPluginPrepareRevision);
    internal long FoliaPluginFrameRevision => Interlocked.Read(ref _foliaPluginFrameRevision);
    internal long FoliaPluginActivationId => Interlocked.Read(ref _foliaPluginActivationId);

    internal void BumpFoliaPluginPrepareRevision()
    {
        var active = Volatile.Read(ref _effectiveFoliaSelection).Plugin;
        RebuildActiveParameterSnapshot(active, bumpPrepare: true);
        Changed?.Invoke(nameof(ActiveFoliaPluginParameters));
    }

    internal void SetFoliaLyricModeAndResolve(string? value, FoliaPluginCatalog catalog, bool forceNewActivation = false)
    {
        string normalized = FoliaSettings.NormalizeLyricMode(value);
        bool changed = !string.Equals(_foliaLyricMode, normalized, StringComparison.Ordinal);
        if (changed)
        {
            _foliaLyricMode = normalized;
            _foliaPluginRuntimeFaultActivationId = 0;
            _foliaPluginRuntimeFault = null;
            _foliaPluginRuntimeFaultQuarantined = false;
        }
        ResolveFoliaSelection(catalog, forceNewActivation || changed);
        if (changed) Changed?.Invoke(nameof(FoliaLyricMode));
    }

    internal FoliaPluginSelection ResolveFoliaSelection(FoliaPluginCatalog catalog, bool bumpActivation = false)
    {
        var previous = Volatile.Read(ref _effectiveFoliaSelection);
        bool needsNewActivation = bumpActivation
            || !string.Equals(previous.RequestedId, _foliaLyricMode, StringComparison.Ordinal);

        if (!needsNewActivation && catalog.TryGet(_foliaLyricMode, out var candidate))
        {
            if (previous.Plugin is null && candidate?.IsRunnable == true)
                needsNewActivation = true;
            else if (previous.Plugin is not null && candidate is not null
                && !string.Equals(previous.Plugin.ContentHash, candidate.ContentHash, StringComparison.Ordinal))
                needsNewActivation = true;
            else if (previous.Status != FoliaPluginSelectionStatus.Active && candidate?.IsRunnable == true)
                needsNewActivation = true;
        }

        long activationId = needsNewActivation
            ? Interlocked.Increment(ref _foliaPluginActivationId)
            : previous.ActivationId;

        var resolved = FoliaPluginSelection.Resolve(_foliaLyricMode, catalog, activationId);

        if (!needsNewActivation && _foliaPluginRuntimeFault is { } fault && _foliaPluginRuntimeFaultActivationId == activationId)
        {
            resolved = resolved with
            {
                EffectiveId = FoliaSettings.DefaultLyricMode,
                ModeId = FoliaModeId.Wenflash,
                Status = _foliaPluginRuntimeFaultQuarantined ? FoliaPluginSelectionStatus.Quarantined : FoliaPluginSelectionStatus.Failed,
                Diagnostic = fault
            };
        }
        else if (needsNewActivation)
        {
            _foliaPluginRuntimeFaultActivationId = 0;
            _foliaPluginRuntimeFault = null;
            _foliaPluginRuntimeFaultQuarantined = false;
        }

        Volatile.Write(ref _effectiveFoliaSelection, resolved);
        RebuildActiveParameterSnapshot(resolved.Plugin, bumpPrepare: false);

        if (previous.EffectiveId != resolved.EffectiveId
            || previous.Status != resolved.Status
            || previous.ActivationId != resolved.ActivationId
            || previous.Plugin?.ContentHash != resolved.Plugin?.ContentHash
            || previous.Diagnostic != resolved.Diagnostic)
        {
            Changed?.Invoke(nameof(EffectiveFoliaSelection));
        }
        return resolved;
    }

    internal void ReportFoliaPluginRuntimeFault(long activationId, string diagnostic, bool quarantined)
    {
        var current = Volatile.Read(ref _effectiveFoliaSelection);
        if (current.ActivationId != activationId || FoliaSettings.IsBuiltIn(current.RequestedId))
            return;

        _foliaPluginRuntimeFaultActivationId = activationId;
        _foliaPluginRuntimeFault = diagnostic;
        _foliaPluginRuntimeFaultQuarantined = quarantined;

        var fallback = current with
        {
            EffectiveId = FoliaSettings.DefaultLyricMode,
            ModeId = FoliaModeId.Wenflash,
            Status = quarantined ? FoliaPluginSelectionStatus.Quarantined : FoliaPluginSelectionStatus.Failed,
            Diagnostic = diagnostic
        };
        Volatile.Write(ref _effectiveFoliaSelection, fallback);
        Changed?.Invoke(nameof(EffectiveFoliaSelection));
    }

    internal void SetFoliaPluginParameter(
        FoliaPluginDefinition plugin,
        string key,
        FoliaPluginSavedValue value,
        FoliaPluginParameterAffects affects)
    {
        lock (_pluginParamGate)
        {
            if (!_foliaPluginSavedParameters.TryGetValue(plugin.Id, out var group))
            {
                if (_foliaPluginSavedParameters.Count >= FoliaPluginSavedParameters.MaxGroupsPerWindow)
                    return;
                group = new FoliaPluginSavedParameters { SchemaVersion = 1 };
                _foliaPluginSavedParameters[plugin.Id] = group;
            }
            if (!group.Values.ContainsKey(key) && group.Values.Count >= FoliaPluginSavedParameters.MaxKeysPerGroup)
                return;
            group.Values[key] = value;
        }
        RebuildActiveParameterSnapshot(plugin, bumpPrepare: affects == FoliaPluginParameterAffects.Prepare);
        Changed?.Invoke(nameof(ActiveFoliaPluginParameters));
    }

    internal void ResetFoliaPluginParameters(FoliaPluginDefinition plugin)
    {
        lock (_pluginParamGate)
        {
            _foliaPluginSavedParameters.Remove(plugin.Id);
        }
        bool anyPrepare = false;
        for (int i = 0; i < plugin.Parameters.Count; i++)
            if (plugin.Parameters[i].Affects == FoliaPluginParameterAffects.Prepare) { anyPrepare = true; break; }
        RebuildActiveParameterSnapshot(plugin, bumpPrepare: anyPrepare);
        Changed?.Invoke(nameof(ActiveFoliaPluginParameters));
    }

    internal FoliaPluginSavedParameters? GetSavedFoliaPluginParametersFor(string pluginId)
    {
        lock (_pluginParamGate)
            return _foliaPluginSavedParameters.TryGetValue(pluginId, out var group) ? group.Clone() : null;
    }

    internal Dictionary<string, FoliaPluginSavedParameters>? GetSavedFoliaPluginParametersCopy(string? onlyPluginId = null)
    {
        lock (_pluginParamGate)
        {
            if (_foliaPluginSavedParameters.Count == 0) return null;
            if (onlyPluginId != null)
            {
                if (!_foliaPluginSavedParameters.TryGetValue(onlyPluginId, out var single) || single.Values.Count == 0)
                    return null;
                return new Dictionary<string, FoliaPluginSavedParameters>(StringComparer.Ordinal)
                {
                    [onlyPluginId] = single.Clone()
                };
            }
            var copy = new Dictionary<string, FoliaPluginSavedParameters>(_foliaPluginSavedParameters.Count, StringComparer.Ordinal);
            foreach (var pair in _foliaPluginSavedParameters)
            {
                if (pair.Value.Values.Count == 0) continue;
                copy[pair.Key] = pair.Value.Clone();
            }
            return copy.Count == 0 ? null : copy;
        }
    }

    internal void ApplySavedFoliaPluginParameters(Dictionary<string, FoliaPluginSavedParameters>? saved, bool mergeSingleGroup = false)
    {
        lock (_pluginParamGate)
        {
            if (!mergeSingleGroup)
                _foliaPluginSavedParameters = SanitizePluginParameterDictionary(saved);
            else if (saved != null)
            {
                foreach (var pair in SanitizePluginParameterDictionary(saved))
                {
                    if (!_foliaPluginSavedParameters.ContainsKey(pair.Key)
                        && _foliaPluginSavedParameters.Count >= FoliaPluginSavedParameters.MaxGroupsPerWindow)
                        break;
                    _foliaPluginSavedParameters[pair.Key] = pair.Value;
                }
            }
        }
        var active = Volatile.Read(ref _effectiveFoliaSelection).Plugin;
        RebuildActiveParameterSnapshot(active, bumpPrepare: active != null);
    }

    private void RebuildActiveParameterSnapshot(FoliaPluginDefinition? plugin, bool bumpPrepare)
    {
        if (plugin is null || plugin.Parameters.Count == 0)
        {
            Volatile.Write(ref _activeFoliaPluginParameters, FoliaPluginParameterSnapshot.Empty);
            if (bumpPrepare) Interlocked.Increment(ref _foliaPluginPrepareRevision);
            Interlocked.Increment(ref _foliaPluginFrameRevision);
            return;
        }
        FoliaPluginSavedParameters? saved;
        lock (_pluginParamGate)
            saved = _foliaPluginSavedParameters.TryGetValue(plugin.Id, out var g) ? g.Clone() : null;
        long rev = bumpPrepare
            ? Interlocked.Increment(ref _foliaPluginPrepareRevision)
            : Interlocked.Increment(ref _foliaPluginFrameRevision);
        Volatile.Write(ref _activeFoliaPluginParameters,
            FoliaPluginParameterSnapshot.Build(plugin.Id, rev, plugin.Parameters, saved));
    }

    internal static Dictionary<string, FoliaPluginSavedParameters> SanitizePluginParameterDictionary(
        Dictionary<string, FoliaPluginSavedParameters>? input)
    {
        var result = new Dictionary<string, FoliaPluginSavedParameters>(StringComparer.Ordinal);
        if (input is null || input.Count == 0) return result;
        foreach (var pair in input)
        {
            if (result.Count >= FoliaPluginSavedParameters.MaxGroupsPerWindow) break;
            if (!FoliaSettings.IsValidCommunityId(pair.Key) || pair.Value?.Values is null) continue;
            var group = new FoliaPluginSavedParameters { SchemaVersion = pair.Value.SchemaVersion == 0 ? 1 : pair.Value.SchemaVersion };
            foreach (var kv in pair.Value.Values)
            {
                if (group.Values.Count >= FoliaPluginSavedParameters.MaxKeysPerGroup) break;
                if (string.IsNullOrEmpty(kv.Key) || kv.Key.Length > 48) continue;
                if (kv.Value.Kind == FoliaPluginSavedValueKind.Number && !double.IsFinite(kv.Value.NumberValue)) continue;
                if (kv.Value.Kind == FoliaPluginSavedValueKind.String && kv.Value.StringValue?.Length > 64) continue;
                group.Values[kv.Key] = kv.Value;
            }
            if (group.Values.Count > 0)
                result[pair.Key] = group;
        }
        return result;
    }
}
