using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using WinExSpectrumTest.Model;
using WinExSpectrumTest.Service;
using WinExSpectrumTest.Service.RayscapeScenes;

namespace WinExSpectrumTest.ViewModel;

public sealed record RayscapeSceneOption(string Id, string DisplayName, string Badge)
{
    public bool HasBadge => Badge.Length > 0;
    public override string ToString() => DisplayName;
}

public sealed record RayscapeSceneIssue(string Title, string Details, IAsyncRelayCommand? RetryCommand)
{
    public bool CanRetry => RetryCommand is not null;
}

public partial class SettingViewModel
{
    private RayscapeSceneCatalog? _rayscapeCatalog;
    private RayscapeSelection? _rayscapeEditor;
    private bool _updatingRayscapePicker;

    public ObservableCollection<RayscapeSceneOption> RayscapeSceneOptions { get; } = [];
    public ObservableCollection<RayscapeSceneIssue> RayscapeSceneIssues { get; } = [];
    public ObservableCollection<CommunityPackageInfo> OtherRayscapeScenes { get; private set; } = [];
    public bool IsRayscapeCatalogEmpty => _rayscapeCatalog?.Entries.Count == 0;
    public string RayscapeCatalogStatus => _strings.GetString(
        _rayscapeCatalog == RayscapeSceneCatalog.Empty ? "CommunityScanning" : "RayscapeCommunityEmpty");
    public ObservableCollection<CommunityParameterViewModel> RayscapeParameters { get; } = [];
    public bool HasRayscapeParameters => RayscapeParameters.Count > 0;
    public bool HasRayscapeSceneIssues => RayscapeSceneIssues.Count > 0;
    public bool HasRayscapeSceneInfo => RayscapeSceneInfo.Length > 0;
    public string RayscapeSceneInfo { get; private set; } = "";
    public string RayscapeCommunityDescription { get; private set; } = "";
    internal RayscapeSceneDefinition? RayscapePreview =>
        _rayscapeCatalog != null && _rayscapeCatalog.TryGet(FoliaMachiScene, out var scene)
            && scene.IsReady && _rayscapeCatalog.HasPreview(scene) ? scene : null;

    public string FoliaMachiScene
    {
        get => _settings.FoliaMachiScene;
        set { if (!_disposed && value != null) _settings.FoliaMachiScene = value; }
    }

    public int RayscapeSceneIndex
    {
        get
        {
            for (int i = 0; i < RayscapeSceneOptions.Count; i++)
                if (RayscapeSceneOptions[i].Id == FoliaMachiScene) return i;
            return -1;
        }
    }

    internal void SelectRayscapeOption(RayscapeSceneOption option)
    {
        // SelectionChanged also fires while WinUI reconciles ItemsSource after a catalog update.
        if (!_isInitialized || _disposed || _updatingRayscapePicker || option.Id == FoliaMachiScene) return;
        if (!RayscapeSceneOptions.Contains(option) || !TrySelectRayscapeScene(option.Id))
            OnPropertyChanged(nameof(RayscapeSceneIndex));
    }

    private bool TrySelectRayscapeScene(string id)
    {
        // A flyout may still be open when a package is removed or quarantined.
        var catalog = RayscapeSceneService.Shared.Current;
        if (!AppSettings.BuiltInRayscapeScenes.Contains(id)
            && (!catalog.TryGet(id, out var scene) || !scene.IsReady)) return false;
        _settings.ResolveRayscapeSelection(catalog, id);
        return true;
    }

    private void AttachRayscapeCatalog()
    {
        RayscapeSceneService.Shared.CatalogChanged += OnRayscapeCatalogChanged;
        UpdateRayscapeEditor(RayscapeSceneService.Shared.Current);
    }

    private void OnRayscapeCatalogChanged(RayscapeSceneCatalog catalog)
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed || App.IsExiting || !ReferenceEquals(catalog, RayscapeSceneService.Shared.Current)) return;
            // The window manager resolves all windows, including those whose settings page has never been opened.
            UpdateRayscapeEditor(catalog);
        });
    }

    private void UpdateRayscapeEditor(RayscapeSceneCatalog catalog)
    {
        var selection = _settings.EffectiveRayscapeSelection;
        var previous = _rayscapeEditor;
        bool catalogChanged = !ReferenceEquals(_rayscapeCatalog, catalog);
        bool definitionChanged = !ReferenceEquals(previous?.Definition, selection.Definition);
        bool sceneChanged = definitionChanged || previous?.RequestedId != selection.RequestedId;
        _rayscapeCatalog = catalog;
        _rayscapeEditor = selection;
        if (sceneChanged) BuildRayscapeParameters(selection);
        else if (!ReferenceEquals(previous, selection))
            for (int i = 0; i < RayscapeParameters.Count; i++)
                RayscapeParameters[i].Sync(selection.Parameters[i]);
        if (!catalogChanged && !sceneChanged) return;

        if (catalogChanged)
        {
            BuildRayscapeIssues(catalog);
            OnPropertyChanged(nameof(IsRayscapeCatalogEmpty));
            OnPropertyChanged(nameof(RayscapeCatalogStatus));
            RebuildRayscapeMenu();
        }

        if (catalogChanged || definitionChanged)
        {
            // The selected community scene already has its own preview and parameter editor.
            var others = new ObservableCollection<CommunityPackageInfo>();
            foreach (var entry in catalog.Entries)
                if (entry.IsReady && entry.Id != selection.Definition?.Id)
                    others.Add(new(entry.Name, $"{entry.Manifest.Author} · v{entry.Manifest.Version} · {entry.Id}"));
            OtherRayscapeScenes = others;
            OnPropertyChanged(nameof(OtherRayscapeScenes));
        }

        _updatingRayscapePicker = true;
        try
        {
            if (catalogChanged || RayscapeSceneIndex < 0 || previous?.RequestedId != previous?.EffectiveId)
                BuildRayscapeOptions(catalog, selection);
            OnPropertyChanged(nameof(RayscapeSceneIndex));
        }
        finally { _updatingRayscapePicker = false; }

        if (selection.Definition is { } scene)
            RayscapeSceneInfo = $"{scene.Name} · {scene.Manifest.Author} · v{scene.Manifest.Version}\n{scene.Id}";
        else
            RayscapeSceneInfo = "";
        RayscapeCommunityDescription = selection.RequestedId != selection.EffectiveId
            ? string.Format(_strings.GetString("RayscapeFallback"), selection.RequestedId, CurrentMachiSceneName)
            : _strings.GetString("RayscapeInstallHint");
        OnPropertyChanged(nameof(RayscapeCommunityDescription));
        OnPropertyChanged(nameof(RayscapeSceneInfo));
        OnPropertyChanged(nameof(HasRayscapeSceneInfo));
        OnPropertyChanged(nameof(RayscapePreview));
        if (sceneChanged) NotifySceneSelection();
    }

    private static IEnumerable<string> RunnableRayscapeIds(RayscapeSceneCatalog catalog)
    {
        foreach (string id in AppSettings.BuiltInRayscapeScenes) yield return id;
        foreach (var scene in catalog.Entries)
            if (scene.IsReady) yield return scene.Id;
    }

    private string RayscapeName(string id, RayscapeSceneCatalog catalog) =>
        catalog.TryGet(id, out var scene) ? scene.Name : _strings.GetString("MachiSceneName_" + id);

    private void BuildRayscapeOptions(RayscapeSceneCatalog catalog, RayscapeSelection selection)
    {
        RayscapeSceneOptions.Clear();
        string badge = _strings.GetString("FoliaPluginBadgeCommunity");
        foreach (string id in RunnableRayscapeIds(catalog))
            RayscapeSceneOptions.Add(new(id, RayscapeName(id, catalog), catalog.TryGet(id, out _) ? badge : ""));

        if (selection.RequestedId == selection.EffectiveId) return;
        string requested = selection.RequestedId;
        catalog.TryGet(requested, out var unavailable);
        string status = catalog == RayscapeSceneCatalog.Empty ? "CommunityScanning"
            : unavailable is null ? "FoliaPluginBadgeMissing"
            : unavailable.IsQuarantined ? "FoliaPluginBadgeQuarantined" : "FoliaPluginBadgeInvalid";
        RayscapeSceneOptions.Add(new(requested, unavailable?.Name ?? requested, _strings.GetString(status)));
    }

    private void BuildRayscapeIssues(RayscapeSceneCatalog catalog)
    {
        RayscapeSceneIssues.Clear();
        foreach (var scene in catalog.Entries)
        {
            if (scene.IsReady) continue;
            string badge = _strings.GetString(scene.IsQuarantined ? "FoliaPluginBadgeQuarantined" : "FoliaPluginBadgeInvalid");
            string title = $"{Path.GetFileName(scene.DirectoryPath)} · {badge}";
            string details = scene.Diagnostic == "PreviousSessionCrash"
                ? _strings.GetString("RayscapePreviousCrash") : scene.Diagnostic;
            RayscapeSceneIssues.Add(new(title, details, scene.IsQuarantined
                ? new AsyncRelayCommand(() => RunRayscapeCommandAsync(scene)) : null));
        }
        OnPropertyChanged(nameof(HasRayscapeSceneIssues));
    }

    private void BuildRayscapeParameters(RayscapeSelection selection)
    {
        RayscapeParameters.Clear();
        if (selection.Definition is { } scene)
        {
            for (int i = 0; i < scene.Manifest.Parameters.Length; i++)
            {
                int index = i;
                var p = scene.Manifest.Parameters[i];
                RayscapeParameters.Add(new(p.Label, p.Min, p.Max, p.Step, selection.Parameters[i], (editor, value) =>
                {
                    // A delayed NumberBox commit may outlive a switch away and back to the same definition.
                    if (!_disposed && _isInitialized && index < RayscapeParameters.Count
                        && ReferenceEquals(RayscapeParameters[index], editor))
                        _settings.SetRayscapeParameter(scene, index, value);
                }));
            }
        }
        OnPropertyChanged(nameof(HasRayscapeParameters));
    }

    [RelayCommand]
    private void ResetRayscapeParameters()
    {
        if (!_disposed && HasRayscapeParameters) _settings.ResetRayscapeParameters();
    }

    [RelayCommand]
    private void OpenRayscapeDirectory()
    {
        if (!_disposed) RayscapeSceneService.Shared.OpenDirectory();
    }

    [RelayCommand]
    private Task RefreshRayscapeScenesAsync() => RunRayscapeCommandAsync(null);

    private async Task RunRayscapeCommandAsync(RayscapeSceneDefinition? retry)
    {
        if (_disposed || App.IsExiting) return;
        try
        {
            var service = RayscapeSceneService.Shared;
            if (retry is null) await service.RefreshAsync();
            else await service.RetryAsync(retry.Id, retry.ContentHash);
        }
        catch (OperationCanceledException) when (_disposed || App.IsExiting) { }
        catch (Exception ex)
        {
            AppLog.Caught(ex, "Refreshing community scenes");
            if (!_disposed && !App.IsExiting) ShowSettingsError("RayscapeRefreshError");
        }
    }
}
