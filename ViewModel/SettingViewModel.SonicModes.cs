using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using WinExSpectrumTest.Model;
using WinExSpectrumTest.Service;
using WinExSpectrumTest.Service.SonicModes;

namespace WinExSpectrumTest.ViewModel;

public sealed class SonicOption
{
    public required string Name { get; init; }
    internal string Id { get; init; } = "";
    internal SonicPackage? Package { get; init; }
    public string ToolTip
    {
        get
        {
            if (Package?.Manifest is not { } manifest) return Name;
            string info = $"{Name} · {manifest.Author} · v{manifest.Version}\n{Id}";
            return manifest.Description.Length == 0 ? info : $"{info}\n{manifest.Description}";
        }
    }
    public override string ToString() => Name;
}

public sealed record SonicIssue(string Title, string Details, IAsyncRelayCommand? Retry)
{
    public bool CanRetry => Retry != null;
}

public sealed class SonicPartEditor
{
    public required string Title { get; init; }
    public required string Status { get; init; }
    public required string Details { get; init; }
    public bool HasStatus => Status.Length != 0;
    public IRelayCommand? Up { get; init; }
    public IRelayCommand? Down { get; init; }
    public IRelayCommand? Remove { get; init; }
    public IRelayCommand? Reset { get; init; }
    public bool CanMoveUp => Up != null;
    public bool CanMoveDown => Down != null;
    public bool HasParameters => Parameters.Count != 0;
    public ObservableCollection<CommunityParameterViewModel> Parameters { get; } = [];
    internal SonicPackage? Package { get; init; }
}

public partial class SettingViewModel
{
    private SonicCatalog? _sonicCatalog;
    private string? _sonicScene;
    private IReadOnlyList<string>? _sonicLayers;
    private SonicSelection? _sonicSelection;
    private bool _updatingSonicChoices;
    private int _sonicEditorRevision;
    private SonicPartEditor? _sonicSceneEditor;
    private ObservableCollection<SonicPartEditor>? _sonicLayerEditors;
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

    public ObservableCollection<SonicOption> SonicSceneOptions { get; private set; } = [];
    public ObservableCollection<SonicOption> SonicLayerOptions { get; private set; } = [];
    public ObservableCollection<CommunityPackageInfo> SonicCommunityPlugins { get; private set; } = [];
    public ObservableCollection<SonicIssue> SonicIssues { get; private set; } = [];
    public bool HasSonicIssues => SonicIssues.Count > 0;
    public bool IsSonicCatalogEmpty => _sonicCatalog?.Entries.Count == 0;
    public string SonicCatalogStatus => _strings.GetString(
        _sonicCatalog == SonicCatalog.Empty ? "CommunityScanning" : "SonicCommunityEmpty");
    public SonicOption? SelectedSonicScene { get; private set; }
    public SonicPartEditor SonicSceneEditor => _sonicSceneEditor ??= BuildSonicEditor(_settings.SonicSceneId,
        _settings.EffectiveSonicSelection.Scene, -1);
    public ObservableCollection<SonicPartEditor> SonicLayerEditors => _sonicLayerEditors ??= BuildSonicLayers();
    public bool HasSonicLayers => _settings.SonicLayers.Count != 0;
    public bool UsesSonicTerrain => _settings.EffectiveSonicSelection.Scene == null;
    public bool CanAddSonicLayer => SonicLayerOptions.Count > 0 && _settings.SonicLayers.Count < AppSettings.MaxSonicLayers;
    public string SonicLayerPlaceholder => _strings.GetString(_settings.SonicLayers.Count >= AppSettings.MaxSonicLayers
        ? "SonicLayerLimit" : CanAddSonicLayer ? "SonicAddLayer" : "SonicNoLayers");
    public string SonicLayerCount => $"{_settings.SonicLayers.Count} / {AppSettings.MaxSonicLayers}";
    public string SonicSceneInfo => SonicSceneEditor.HasStatus ? SonicSceneEditor.Status : SonicSceneEditor.Details;
    public string SonicRuntimeMessage => _settings.SonicRuntimeMessage;
    public bool HasSonicRuntimeMessage => SonicRuntimeMessage.Length > 0;

    private void OnSonicRuntimeMessageChanged() => _dispatcher.TryEnqueue(() =>
    {
        if (!CanEditSonic) return;
        OnPropertyChanged(nameof(SonicRuntimeMessage));
        OnPropertyChanged(nameof(HasSonicRuntimeMessage));
    });

    private string CurrentSonicName => _settings.EffectiveSonicSelection.Scene?.Package.Manifest.Name
        ?? _strings.GetString("SonicBuiltIn");

    private bool HasSonicFallback
    {
        get
        {
            var selection = _settings.EffectiveSonicSelection;
            if ((_settings.SonicSceneId.Length != 0 && selection.Scene == null) || _settings.SonicLayers.Count != selection.Layers.Length)
                return true;
            return selection.RenderLayers.Length != selection.Layers.Length;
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

        if (catalogChanged) UpdateSonicCommunity(catalog);
        if (catalogChanged || requestedChanged)
        {
            UpdateSonicChoices(catalog);
            RebuildSonicMenu();
        }
        if (rebuild)
        {
            _sonicEditorRevision++;
            _sonicSceneEditor = null;
            _sonicLayerEditors = null;
            OnPropertyChanged(nameof(SonicSceneEditor));
            OnPropertyChanged(nameof(SonicSceneInfo));
            OnPropertyChanged(nameof(SonicLayerEditors));
            OnPropertyChanged(nameof(HasSonicLayers));
            OnPropertyChanged(nameof(UsesSonicTerrain));
            OnPropertyChanged(nameof(SonicRuntimeMessage));
            OnPropertyChanged(nameof(HasSonicRuntimeMessage));
            NotifySceneSelection();
        }
        else if (changed)
        {
            // Updating a bound value must not replace the focused NumberBox or the dragged slider.
            if (_sonicSceneEditor != null && selection.Scene != null) SyncValues(_sonicSceneEditor, selection.Scene);
            if (_sonicLayerEditors == null) return;
            foreach (var editor in _sonicLayerEditors)
                if (editor.Package != null && FindSonicLayer(selection, editor.Package.Manifest.Id) is { } part)
                    SyncValues(editor, part);
        }

        static void SyncValues(SonicPartEditor editor, SonicPart part)
        {
            for (int i = 0; i < part.Values.Length; i++) editor.Parameters[i].Sync(part.Values[i]);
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

    private void UpdateSonicCommunity(SonicCatalog catalog)
    {
        var plugins = new ObservableCollection<CommunityPackageInfo>();
        var issues = new ObservableCollection<SonicIssue>();
        foreach (var entry in catalog.Entries)
        {
            // Only the pickers can offer a previous working version when the installed one fails.
            if (entry.Ready && entry.Package is { } installed)
            {
                var manifest = installed.Manifest;
                string kind = _strings.GetString(manifest.Kind == "scene" ? "SonicScene" : "SonicLayer");
                plugins.Add(new(manifest.Name, $"{kind} · {manifest.Author} · v{manifest.Version} · {entry.Id}"));
            }
            if (entry.Diagnostic.Length != 0)
            {
                var retry = entry.Quarantined && entry.Package is { } failed
                    ? new AsyncRelayCommand(() => RunSonicActionAsync(s => s.RetryAsync(failed), failed.Manifest.Id))
                    : null;
                // A display name alone cannot distinguish which installed plugin a retry would run.
                string details = entry.Package is { } invalid
                    ? $"{entry.Id} · v{invalid.Manifest.Version}\n{entry.Diagnostic}"
                    : entry.Diagnostic;
                if (!entry.Ready && entry.Fallback != null)
                    details = $"{_strings.GetString("SonicFallbackAvailable")}\n{details}";
                issues.Add(new(entry.Name, details, retry));
            }
        }
        SonicCommunityPlugins = plugins;
        SonicIssues = issues;
        OnPropertyChanged(nameof(SonicCommunityPlugins));
        OnPropertyChanged(nameof(SonicIssues));
        OnPropertyChanged(nameof(HasSonicIssues));
        OnPropertyChanged(nameof(IsSonicCatalogEmpty));
        OnPropertyChanged(nameof(SonicCatalogStatus));
    }

    private void UpdateSonicChoices(SonicCatalog catalog)
    {
        var scenes = new ObservableCollection<SonicOption> { new() { Name = _strings.GetString("SonicBuiltIn") } };
        var layers = new ObservableCollection<SonicOption>();
        string requested = _settings.SonicSceneId;
        SonicOption? selected = requested.Length == 0 ? scenes[0] : null;
        foreach (var entry in catalog.Entries)
        {
            if (!catalog.TryGetReady(entry.Id, out var package)) continue;
            var option = new SonicOption { Name = package.Manifest.Name, Id = entry.Id, Package = package };
            if (package.Manifest.Kind == "scene")
            {
                if (requested == entry.Id) selected = option;
                else if (_settings.IsSonicRequested(entry.Id)) continue;
                scenes.Add(option);
            }
            else if (!_settings.IsSonicRequested(entry.Id)) layers.Add(option);
        }
        // A missing requested scene must stay distinct from a deliberate choice of the default.
        if (selected == null)
        {
            selected = new() { Id = requested, Name = catalog.TryGet(requested, out var entry) ? entry.Name : requested };
            scenes.Add(selected);
        }

        _updatingSonicChoices = true;
        try
        {
            // Do not reset an open picker when a different plugin or only a diagnostic changes.
            bool scenesChanged = !SameOptions(SonicSceneOptions, scenes);
            bool layersChanged = !SameOptions(SonicLayerOptions, layers);
            if (scenesChanged) SonicSceneOptions = scenes;
            else selected = SonicSceneOptions[scenes.IndexOf(selected)];
            if (layersChanged) SonicLayerOptions = layers;
            bool selectionChanged = !ReferenceEquals(SelectedSonicScene, selected);
            SelectedSonicScene = selected;
            if (scenesChanged) OnPropertyChanged(nameof(SonicSceneOptions));
            if (selectionChanged) OnPropertyChanged(nameof(SelectedSonicScene));
            if (layersChanged) OnPropertyChanged(nameof(SonicLayerOptions));
            OnPropertyChanged(nameof(SonicLayerPlaceholder));
            OnPropertyChanged(nameof(CanAddSonicLayer));
            OnPropertyChanged(nameof(SonicLayerCount));
        }
        finally { _updatingSonicChoices = false; }

        static bool SameOptions(ObservableCollection<SonicOption> old, ObservableCollection<SonicOption> next)
        {
            if (old.Count != next.Count) return false;
            for (int i = 0; i < old.Count; i++)
                if (old[i].Id != next[i].Id || old[i].Name != next[i].Name
                    || !ReferenceEquals(old[i].Package, next[i].Package)) return false;
            return true;
        }
    }

    internal void SelectSonicOption(SonicOption option)
    {
        if (!CanEditSonic || _updatingSonicChoices || option.Id == _settings.SonicSceneId) return;
        var catalog = SonicModeService.Shared.Current;
        if ((option.Id.Length != 0 && (option.Package == null || !catalog.IsCurrent(option.Package)))
            || !_settings.SelectSonicScene(option.Id, catalog))
        {
            OnPropertyChanged(nameof(SelectedSonicScene));
            SetSonicNotice(_strings.GetString("SonicVersionChanged"));
        }
        else SetSonicNotice("");
    }

    internal void AddSonicOption(SonicOption option)
    {
        if (!CanEditSonic || _updatingSonicChoices || option.Package is not { } package
            || _settings.IsSonicRequested(option.Id)) return;
        if (_settings.SonicLayers.Count >= AppSettings.MaxSonicLayers)
        {
            SetSonicNotice(SonicLayerPlaceholder);
            return;
        }
        _settings.AddSonicLayer(package);
        SetSonicNotice(_settings.IsSonicRequested(option.Id) ? "" : _strings.GetString("SonicVersionChanged"));
    }

    private ObservableCollection<SonicPartEditor> BuildSonicLayers()
    {
        var selection = _settings.EffectiveSonicSelection;
        var editors = new ObservableCollection<SonicPartEditor>();
        for (int i = 0; i < _settings.SonicLayers.Count; i++)
        {
            string id = _settings.SonicLayers[i];
            editors.Add(BuildSonicEditor(id, FindSonicLayer(selection, id), i));
        }
        return editors;
    }

    private SonicPartEditor BuildSonicEditor(string id, SonicPart? part, int index)
    {
        bool layer = index >= 0;
        var manifest = part?.Package.Manifest;
        string name = manifest?.Name ?? id;
        string status = part == null && id.Length != 0
            ? _strings.GetString(layer ? "SonicLayerSkipped" : "SonicTerrainFallback")
            : layer && part != null && _settings.EffectiveSonicSelection.SkipsLayer(part) ? _strings.GetString("SonicNoDepth") : "";
        int revision = _sonicEditorRevision;
        bool IsCurrent() => CanEditSonic && revision == _sonicEditorRevision;
        IRelayCommand Move(int direction) => new RelayCommand(() =>
        {
            if (IsCurrent()) _settings.EditSonicLayer(id, index, direction);
        });
        var editor = new SonicPartEditor
        {
            Package = part?.Package,
            Title = layer ? $"{index + 1} · {name}" : name,
            Details = manifest == null ? id : $"{manifest.Author} · v{manifest.Version}",
            Status = status,
            Up = index > 0 ? Move(-1) : null,
            Down = layer && index + 1 < _settings.SonicLayers.Count ? Move(1) : null,
            Remove = layer ? Move(0) : null,
            Reset = part == null ? null : new RelayCommand(() =>
            {
                if (IsCurrent()) _settings.ResetSonicParameters(part.Package);
            })
        };
        if (part == null) return editor;
        for (int i = 0; i < part.Values.Length; i++)
        {
            int slot = i;
            var p = part.Package.Manifest.Parameters[i];
            editor.Parameters.Add(new(p.Label, p.Min, p.Max, p.Step, part.Values[i], (_, value) =>
            {
                if (IsCurrent()) _settings.SetSonicParameter(part.Package, slot, value);
            }));
        }
        return editor;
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
