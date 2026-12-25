using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using WinExSpectrumTest.Model;
using WinExSpectrumTest.Service;
using WinExSpectrumTest.Service.SonicModes;

namespace WinExSpectrumTest.ViewModel;

public sealed class SonicPartEditor
{
    public required string Title { get; init; }
    public required string Status { get; init; }
    public bool HasStatus => Status.Length != 0;
    public IRelayCommand? Up { get; init; }
    public IRelayCommand? Down { get; init; }
    public IRelayCommand? Remove { get; init; }
    public IRelayCommand? Reset { get; init; }
    public bool IsLayer => Remove != null;
    public bool CanMoveUp => Up != null;
    public bool CanMoveDown => Down != null;
    public bool HasParameters => Parameters.Count != 0;
    public ObservableCollection<CommunityParameterViewModel> Parameters { get; } = [];
    internal SonicPackage? Package { get; init; }
}

public sealed class SonicPackageRow
{
    public required string Title { get; init; }
    public required string Details { get; init; }
    public required string Diagnostic { get; init; }
    public bool HasDiagnostic => Diagnostic.Length > 0;
    public bool CanTrust { get; init; }
    public IAsyncRelayCommand? Revoke { get; init; }
    public IAsyncRelayCommand? Retry { get; init; }
    public IRelayCommand? SelectScene { get; init; }
    public IRelayCommand? AddLayer { get; init; }
    public bool CanRevoke => Revoke != null;
    public bool CanRetry => Retry != null;
    public bool CanSelect => SelectScene != null;
    public bool CanAdd => AddLayer != null;
    internal SonicPackage? Package { get; init; }
}

public partial class SettingViewModel
{
    private SonicCatalog? _sonicCatalog;
    private string? _sonicScene;
    private IReadOnlyList<string>? _sonicLayers;
    private SonicSelection? _sonicSelection;
    private ObservableCollection<SonicPartEditor>? _sonicParts;
    private ObservableCollection<SonicPackageRow>? _sonicPackages;
    private bool CanEditSonic => _isInitialized && !_disposed && _owner.WindowsManager.IsOpen(_owner);
    private string _sonicNotice = "";
    public string SonicNotice => _sonicNotice;
    public bool HasSonicNotice
    {
        get => _sonicNotice.Length > 0;
        set { if (!value) SetSonicNotice(""); }
    }

    private void SetSonicNotice(string message)
    {
        if (SetProperty(ref _sonicNotice, message, nameof(SonicNotice)))
            OnPropertyChanged(nameof(HasSonicNotice));
    }

    public ObservableCollection<SonicPartEditor> SonicParts => _sonicParts ??= BuildSonicParts();
    public ObservableCollection<SonicPackageRow> SonicPackages => _sonicPackages ??= BuildSonicPackages();
    public bool CanUseBuiltIn => _settings.SonicSceneId.Length != 0;
    public bool UsesSonicTerrain => _settings.EffectiveSonicSelection.Scene == null;
    private string CurrentSonicName => _settings.EffectiveSonicSelection.Scene?.Package.Manifest.Name
        ?? _strings.GetString("SonicBuiltIn");

    public string SonicModeSummary
    {
        get
        {
            string summary = $"{CurrentSonicName} · {_strings.GetString("SonicLayers")} {_settings.SonicLayers.Count}/{AppSettings.MaxSonicLayers}";
            return HasSonicFallback ? summary + "\n" + _strings.GetString("SonicPartial") : summary;
        }
    }

    private static bool LacksDepth(SonicSelection selection, SonicPart layer) =>
        selection.Scene is { } scene && !Array.Exists(scene.Package.Manifest.Passes, p => p.DepthWrite)
        && Array.Exists(layer.Package.Manifest.Passes, p => p.Depth || p.DepthTest);

    private bool HasSonicFallback
    {
        get
        {
            var selection = _settings.EffectiveSonicSelection;
            if ((CanUseBuiltIn && selection.Scene == null) || _settings.SonicLayers.Count != selection.Layers.Length)
                return true;
            foreach (var layer in selection.Layers)
                if (LacksDepth(selection, layer)) return true;
            return false;
        }
    }

    private void OnSonicCatalogChanged(SonicCatalog catalog)
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (CanEditSonic && ReferenceEquals(catalog, SonicModeService.Shared.Current)) UpdateSonicEditor();
        });
    }

    private void UpdateSonicEditor()
    {
        var catalog = SonicModeService.Shared.Current;
        var selection = _settings.EffectiveSonicSelection;
        bool catalogChanged = !ReferenceEquals(_sonicCatalog, catalog);
        bool requestedChanged = _sonicScene != _settings.SonicSceneId || !ReferenceEquals(_sonicLayers, _settings.SonicLayers);
        bool changed = !ReferenceEquals(_sonicSelection, selection);
        if (!catalogChanged && !requestedChanged && !changed) return;
        bool rebuild = requestedChanged || !SameSonicPackages(_sonicSelection, selection);
        _sonicCatalog = catalog;
        _sonicSelection = selection;
        _sonicScene = _settings.SonicSceneId;
        _sonicLayers = _settings.SonicLayers;

        if (catalogChanged || requestedChanged)
        {
            _sonicPackages = null;
            OnPropertyChanged(nameof(SonicPackages));
            RebuildSonicMenu();
        }
        if (rebuild)
        {
            _sonicParts = null;
            OnPropertyChanged(nameof(SonicParts));
            OnPropertyChanged(nameof(CanUseBuiltIn));
            OnPropertyChanged(nameof(UsesSonicTerrain));
            OnPropertyChanged(nameof(SonicModeSummary));
            NotifySceneSelection();
        }
        else if (changed && _sonicParts != null)
        {
            // Updating a bound value must not replace the focused NumberBox or the dragged slider.
            foreach (var editor in _sonicParts)
            {
                if (editor.Package == null) continue;
                var part = editor.IsLayer ? FindSonicLayer(selection, editor.Package.Manifest.Id) : selection.Scene;
                if (part == null) continue;
                for (int i = 0; i < part.Values.Length; i++) editor.Parameters[i].Sync(part.Values[i]);
            }
        }
    }

    private static bool SameSonicPackages(SonicSelection? prior, SonicSelection next)
    {
        if (prior == null || !ReferenceEquals(prior.Scene?.Package, next.Scene?.Package)
            || prior.Layers.Length != next.Layers.Length) return false;
        for (int i = 0; i < prior.Layers.Length; i++)
            if (!ReferenceEquals(prior.Layers[i].Package, next.Layers[i].Package)) return false;
        return true;
    }

    private static SonicPart? FindSonicLayer(SonicSelection selection, string id)
    {
        foreach (var layer in selection.Layers)
            if (layer.Package.Manifest.Id == id) return layer;
        return null;
    }

    private ObservableCollection<SonicPartEditor> BuildSonicParts()
    {
        var selection = _settings.EffectiveSonicSelection;
        var parts = new ObservableCollection<SonicPartEditor>();
        AddPart(_settings.SonicSceneId, selection.Scene, -1);
        for (int i = 0; i < _settings.SonicLayers.Count; i++)
        {
            string id = _settings.SonicLayers[i];
            AddPart(id, FindSonicLayer(selection, id), i);
        }
        return parts;

        void AddPart(string id, SonicPart? part, int index)
        {
            bool layer = index >= 0;
            string label = layer ? $"{_strings.GetString("SonicLayer")} {index + 1}" : _strings.GetString("SonicScene");
            string name = part?.Package.Manifest.Name ?? (id.Length == 0 ? CurrentSonicName : id);
            string status = part == null && id.Length != 0
                ? _strings.GetString(layer ? "SonicLayerSkipped" : "SonicTerrainFallback")
                : layer && part != null && LacksDepth(selection, part) ? _strings.GetString("SonicNoDepth") : "";
            bool IsCurrent() => CanEditSonic && ReferenceEquals(_sonicParts, parts);
            IRelayCommand Move(int direction) => new RelayCommand(() =>
            {
                if (IsCurrent()) _settings.EditSonicLayer(id, index, direction);
            });
            var editor = new SonicPartEditor
            {
                Package = part?.Package,
                Title = $"{label} · {name}",
                Status = status,
                Up = index > 0 ? Move(-1) : null,
                Down = layer && index + 1 < _settings.SonicLayers.Count ? Move(1) : null,
                Remove = layer ? Move(0) : null,
                Reset = part == null ? null : new RelayCommand(() =>
                {
                    if (IsCurrent()) _settings.ResetSonicParameters(part.Package);
                })
            };
            parts.Add(editor);
            if (part == null) return;
            for (int i = 0; i < part.Values.Length; i++)
            {
                int slot = i;
                var p = part.Package.Manifest.Parameters[i];
                editor.Parameters.Add(new(p.Label, p.Min, p.Max, p.Step, part.Values[i], (_, value) =>
                {
                    if (IsCurrent()) _settings.SetSonicParameter(part.Package, slot, value);
                }));
            }
        }
    }

    private ObservableCollection<SonicPackageRow> BuildSonicPackages()
    {
        var rows = new ObservableCollection<SonicPackageRow>();
        var catalog = SonicModeService.Shared.Current;
        var shown = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in catalog.Entries)
        {
            AddRow(entry, entry.Package, false);
            if (entry.Fallback is { } fallback) AddRow(entry, fallback, true);
        }
        foreach (var previous in catalog.RetainedVersions)
            if (!shown.Contains(previous.Hash) && catalog.TryGet(previous.Manifest.Id, out var entry))
                AddRow(entry, previous, true, retained: true);
        return rows;

        void AddRow(SonicEntry entry, SonicPackage? package, bool fallback, bool retained = false)
        {
            if (package != null) shown.Add(package.Hash);
            bool trusted = fallback || entry.Trusted;
            bool available = !retained && (fallback ? !entry.Ready : entry.Ready);
            bool selected = _settings.IsSonicRequested(entry.Id);
            string status = _strings.GetString(fallback ? "SonicPrevious" : package == null ? "FoliaPluginBadgeInvalid"
                : entry.Quarantined ? "FoliaPluginBadgeQuarantined" : trusted ? "SonicTrusted" : "SonicPending");
            string title = entry.Name;
            string details = entry.DirectoryPath;
            if (package is { Manifest: var m })
            {
                title = $"{_strings.GetString(m.Kind == "scene" ? "SonicScene" : "SonicLayer")} · {m.Name} · {m.Author} · v{m.Version}";
                details = $"{entry.Id}\nSHA-256  {package.Hash}";
                if (m.Description.Length != 0) details += "\n" + m.Description;
            }
            rows.Add(new()
            {
                Package = package,
                Title = $"{title} · {status}",
                Details = details,
                Diagnostic = fallback ? "" : entry.Diagnostic,
                CanTrust = package != null && !trusted,
                Revoke = package == null || !trusted ? null : new AsyncRelayCommand(() =>
                    RunSonicActionAsync(service => service.TrustAsync(entry.Id, package.Hash, false), entry.Id)),
                Retry = package == null || fallback || !entry.Quarantined || !trusted ? null : new AsyncRelayCommand(() =>
                    RunSonicActionAsync(service => service.RetryAsync(entry.Id, package.Hash), entry.Id)),
                SelectScene = available && !selected && package?.Manifest.Kind == "scene" ? new RelayCommand(() =>
                {
                    var current = SonicModeService.Shared.Current;
                    if (CanEditSonic && current.TryGetReady(entry.Id, out var candidate) && ReferenceEquals(candidate, package))
                        _settings.SelectSonicScene(entry.Id, current);
                }) : null,
                AddLayer = available && !selected && package?.Manifest.Kind == "layer"
                    && _settings.SonicLayers.Count < AppSettings.MaxSonicLayers ? new RelayCommand(() =>
                {
                    if (CanEditSonic) _settings.AddSonicLayer(package);
                }) : null
            });
        }
    }

    internal Task TrustSonicAsync(SonicPackageRow row)
    {
        if (!row.CanTrust || row.Package is not { } package) return Task.CompletedTask;
        return RunSonicActionAsync(service => service.TrustAsync(package.Manifest.Id, package.Hash, true), package.Manifest.Id);
    }

    [RelayCommand]
    private void UseSonicTerrain()
    {
        if (CanEditSonic) _settings.SelectSonicScene("", SonicModeService.Shared.Current);
    }

    [RelayCommand]
    private Task RefreshSonicModesAsync() => RunSonicActionAsync(async service =>
    {
        await service.RefreshAsync();
        return true;
    });

    [RelayCommand]
    private Task OpenSonicDirectoryAsync() => RunSonicActionAsync(service =>
    {
        service.OpenDirectory();
        return Task.FromResult(true);
    });

    private async Task RunSonicActionAsync(Func<SonicModeService, Task<bool>> action, string? packageId = null)
    {
        if (!CanEditSonic) return;
        // General settings save notifications must not clear a pending package warning.
        SetSonicNotice("");
        try
        {
            if (!await action(SonicModeService.Shared) && CanEditSonic)
                SetSonicNotice($"{packageId} · {_strings.GetString("SonicVersionChanged")}");
        }
        catch (OperationCanceledException) when (_disposed || App.IsExiting) { }
        catch (Exception ex)
        {
            AppLog.Caught(ex, "Updating community Sonic packages");
            if (CanEditSonic) SetSonicNotice(_strings.GetString("SonicActionFailed"));
        }
    }
}
