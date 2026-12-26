using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using WinExSpectrumTest.Model;
using WinExSpectrumTest.Service.FoliaPlugins;

namespace WinExSpectrumTest.ViewModel;

public sealed record FoliaModeOptionItem(
    string Id,
    string DisplayName,
    bool IsCommunity,
    FoliaPluginSelectionStatus Status,
    string StatusBadge,
    bool IsSelectable)
{
    public bool HasBadge => StatusBadge.Length > 0;
    public override string ToString() => DisplayName;
}

public partial class SettingViewModel
{
    private long _foliaOptionsCatalogVersion = -1;
    private string? _foliaOptionsRequestedId;
    private DispatcherQueueTimer? _foliaPrepareDebounceTimer;
    private readonly ObservableCollection<FoliaPluginParameterViewModel> _foliaPluginParameterItems = [];
    private string? _foliaParamsLoadedKey;

    internal long FoliaOptionsCatalogVersion => _foliaOptionsCatalogVersion;
    public ObservableCollection<FoliaModeOptionItem> FoliaModeOptions { get; private set; } = [];
    public ObservableCollection<FoliaPluginParameterViewModel> FoliaPluginParameterItems => _foliaPluginParameterItems;
    public ObservableCollection<CommunityPackageInfo> OtherFoliaModes { get; private set; } = [];
    public ObservableCollection<CommunityPackageIssue> FoliaIssues { get; private set; } = [];
    public CommunityPackageInfo? FoliaPluginInfo { get; private set; }
    public bool HasFoliaPluginInfo => FoliaPluginInfo != null;
    public bool HasFoliaIssues => FoliaIssues.Count > 0
        || (ShowFoliaPluginDiagnostic && FoliaPluginDiagnosticSeverity != InfoBarSeverity.Informational);
    public string FoliaCatalogStatus { get; private set; } = "";
    public bool ShowFoliaCatalogStatus => FoliaCatalogStatus.Length > 0 && !ShowFoliaPluginDiagnostic;

    public int SelectedFoliaModeIndex
    {
        get
        {
            int index = FindOptionIndex(_settings.RequestedFoliaLyricMode);
            return index >= 0 ? index : Math.Max(0, FindOptionIndex(FoliaSettings.DefaultLyricMode));
        }
    }

    public bool IsCommunityFoliaMode => FoliaSettings.IsValidCommunityId(_settings.RequestedFoliaLyricMode);
    public bool HasFoliaPluginParameters => _foliaPluginParameterItems.Count > 0;
    public bool ShowFoliaPluginDiagnostic => IsCommunityFoliaMode && _settings.EffectiveFoliaSelection.Status is not (FoliaPluginSelectionStatus.BuiltIn or FoliaPluginSelectionStatus.Active);
    public bool CanUnquarantineFoliaPlugin => IsCommunityFoliaMode
        && _settings.EffectiveFoliaSelection.Status == FoliaPluginSelectionStatus.Quarantined
        && _settings.EffectiveFoliaSelection.Plugin is not null;

    public InfoBarSeverity FoliaPluginDiagnosticSeverity => _settings.EffectiveFoliaSelection.Status switch
    {
        FoliaPluginSelectionStatus.Discovering or FoliaPluginSelectionStatus.Preparing => InfoBarSeverity.Informational,
        FoliaPluginSelectionStatus.Missing => InfoBarSeverity.Warning,
        _ => InfoBarSeverity.Error
    };

    public string FoliaPluginDiagnosticTitle => _settings.EffectiveFoliaSelection.Status switch
    {
        FoliaPluginSelectionStatus.Discovering => _strings.GetString("FoliaPluginStatusDiscovering"),
        FoliaPluginSelectionStatus.Preparing => _strings.GetString("FoliaPluginStatusPreparing"),
        FoliaPluginSelectionStatus.Missing => _strings.GetString("FoliaPluginStatusMissing"),
        FoliaPluginSelectionStatus.Incompatible => _strings.GetString("FoliaPluginStatusIncompatible"),
        FoliaPluginSelectionStatus.Quarantined => _strings.GetString("FoliaPluginStatusQuarantined"),
        FoliaPluginSelectionStatus.Failed => _strings.GetString("FoliaPluginStatusFailed"),
        _ => _strings.GetString("FoliaPluginStatusInvalid")
    };

    public string FoliaPluginDiagnosticMessage
    {
        get
        {
            var sel = _settings.EffectiveFoliaSelection;
            if (!string.IsNullOrEmpty(sel.Diagnostic)) return sel.Diagnostic;
            return sel.Status == FoliaPluginSelectionStatus.Missing ? sel.RequestedId : "";
        }
    }

    private void AttachFoliaCatalog()
    {
        FoliaModePluginService.Shared.CatalogChanged += OnFoliaPluginCatalogChanged;
        RebuildFoliaModeOptions(FoliaModePluginService.Shared.Current);
    }

    internal void FlushPendingFoliaEdits()
    {
        if (_disposed) return;
        if (_foliaPrepareDebounceTimer is { IsRunning: true } timer)
        {
            timer.Stop();
            if (_settings.EffectiveFoliaSelection.Plugin is not null)
                _settings.BumpFoliaPluginPrepareRevision();
        }
        if (_settingsSaveTimer.IsRunning)
        {
            _settingsSaveTimer.Stop();
            _ = PersistSettingsAsync();
        }
    }

    private void DetachFoliaPluginSubscription()
    {
        FoliaModePluginService.Shared.CatalogChanged -= OnFoliaPluginCatalogChanged;
        if (_foliaPrepareDebounceTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= OnFoliaPrepareDebounceTick;
            _foliaPrepareDebounceTimer = null;
        }
    }

    private void OnFoliaPluginCatalogChanged(FoliaPluginCatalog catalog)
    {
        if (_disposed) return;
        if (!_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(() => OnFoliaPluginCatalogChanged(catalog));
            return;
        }
        if (App.IsExiting || !ReferenceEquals(catalog, FoliaModePluginService.Shared.Current)) return;
        // The window manager resolves the selection before the editor receives this snapshot.
        RebuildFoliaModeOptions(catalog);
        RefreshFoliaPluginParameters();
        RebuildFoliaSceneMenuForCatalog();
        NotifyFoliaPluginState();
        NotifySceneSelection();
    }

    private int FindOptionIndex(string id)
    {
        for (int i = 0; i < FoliaModeOptions.Count; i++)
            if (string.Equals(FoliaModeOptions[i].Id, id, StringComparison.Ordinal))
                return i;
        return -1;
    }

    private void RebuildFoliaModeOptions(FoliaPluginCatalog catalog)
    {
        string requested = _settings.RequestedFoliaLyricMode;
        if (_foliaOptionsCatalogVersion == catalog.Version && _foliaOptionsRequestedId == requested) return;
        var options = new ObservableCollection<FoliaModeOptionItem>();

        foreach (var builtIn in FoliaSettings.BuiltInModes)
        {
            options.Add(new FoliaModeOptionItem(
                builtIn.Id,
                _strings.GetString("FoliaModeName_" + builtIn.Id),
                IsCommunity: false,
                FoliaPluginSelectionStatus.BuiltIn,
                "",
                IsSelectable: true));
        }

        string communityBadge = _strings.GetString("FoliaPluginBadgeCommunity");
        string quarantinedBadge = _strings.GetString("FoliaPluginBadgeQuarantined");
        string invalidBadge = _strings.GetString("FoliaPluginBadgeInvalid");
        string incompatibleBadge = _strings.GetString("FoliaPluginBadgeIncompatible");
        var others = new ObservableCollection<CommunityPackageInfo>();
        var issues = new ObservableCollection<CommunityPackageIssue>();
        foreach (var diagnostic in catalog.GlobalDiagnostics)
            issues.Add(new(diagnostic.File, diagnostic.Message));

        catalog.TryGet(requested, out var selected);
        FoliaPluginInfo = null;

        foreach (var plugin in catalog.AllPlugins)
        {
            var (status, badge, selectable) = plugin.Status switch
            {
                FoliaPluginStatus.Ready => (FoliaPluginSelectionStatus.Active, communityBadge, true),
                FoliaPluginStatus.Quarantined => (FoliaPluginSelectionStatus.Quarantined, quarantinedBadge, false),
                FoliaPluginStatus.Incompatible => (FoliaPluginSelectionStatus.Incompatible, incompatibleBadge, false),
                _ => (FoliaPluginSelectionStatus.Invalid, invalidBadge, false)
            };
            string name = plugin.ResolveName();
            options.Add(new FoliaModeOptionItem(
                plugin.Id,
                name,
                IsCommunity: true,
                status,
                badge,
                selectable));

            // Only the resolved folder owns the editor. A duplicate ID still needs its own diagnostic.
            if (plugin.IsRunnable || ReferenceEquals(plugin, selected))
            {
                string details = CommunityPackageInfo.FormatDetails(plugin.Author, plugin.Version, plugin.Id);
                if (ReferenceEquals(plugin, selected)) FoliaPluginInfo = new(name, details);
                else others.Add(new(name, details));
            }
            else
            {
                var diagnostic = plugin.Diagnostics.Count == 0 ? null : plugin.Diagnostics[^1];
                string details = diagnostic == null ? plugin.Id : $"{diagnostic.File} · {diagnostic.Message}";
                issues.Add(new($"{plugin.FolderName} · {badge}", details,
                    plugin.Status == FoliaPluginStatus.Quarantined
                        ? new AsyncRelayCommand(() => RetryFoliaPackageAsync(plugin)) : null));
            }
        }

        // Keep an unresolved requested community id visible in the picker so fallback never hides user intent.
        if (FoliaSettings.IsValidCommunityId(requested) && selected is null)
        {
            string missingBadge = catalog.InitialScanCompleted
                ? _strings.GetString("FoliaPluginBadgeMissing")
                : _strings.GetString("FoliaPluginStatusDiscovering");
            options.Add(new FoliaModeOptionItem(
                requested,
                requested,
                IsCommunity: true,
                catalog.InitialScanCompleted ? FoliaPluginSelectionStatus.Missing : FoliaPluginSelectionStatus.Discovering,
                missingBadge,
                IsSelectable: true));
        }

        _foliaOptionsCatalogVersion = catalog.Version;
        _foliaOptionsRequestedId = requested;
        FoliaModeOptions = options;
        OtherFoliaModes = others;
        FoliaIssues = issues;
        FoliaCatalogStatus = !catalog.InitialScanCompleted ? _strings.GetString("CommunityScanning")
            : catalog.AllPlugins.Count == 0 && issues.Count == 0 ? _strings.GetString("FoliaCommunityEmpty") : "";
        OnPropertyChanged(nameof(FoliaModeOptions));
        OnPropertyChanged(nameof(OtherFoliaModes));
        OnPropertyChanged(nameof(FoliaIssues));
        OnPropertyChanged(nameof(FoliaPluginInfo));
        OnPropertyChanged(nameof(HasFoliaPluginInfo));
        OnPropertyChanged(nameof(FoliaCatalogStatus));
        OnPropertyChanged(nameof(ShowFoliaCatalogStatus));
        OnPropertyChanged(nameof(HasFoliaIssues));
        OnPropertyChanged(nameof(SelectedFoliaModeIndex));
    }

    internal bool TrySelectFoliaMode(string? id, long expectedCatalogVersion = -1)
    {
        if (!_isInitialized || _disposed || string.IsNullOrEmpty(id)) return false;
        if (expectedCatalogVersion >= 0 && expectedCatalogVersion != _foliaOptionsCatalogVersion) return false;
        if (FoliaSettings.TryGetBuiltIn(id, out _))
        {
            _settings.SetFoliaLyricModeAndResolve(id, FoliaModePluginService.Shared.Current, forceNewActivation: false);
            return true;
        }
        if (FoliaSettings.IsValidCommunityId(id))
        {
            _settings.SetFoliaLyricModeAndResolve(id, FoliaModePluginService.Shared.Current, forceNewActivation: false);
            return true;
        }
        return false;
    }

    private void RefreshFoliaPluginParameters()
    {
        var plugin = IsCommunityFoliaMode ? _settings.EffectiveFoliaSelection.Plugin : null;
        string? newKey = plugin is null ? null : $"{plugin.Id}@{plugin.ContentHash}";
        var saved = plugin is null ? null : _settings.GetSavedFoliaPluginParametersFor(plugin.Id);

        if (string.Equals(_foliaParamsLoadedKey, newKey, StringComparison.Ordinal) && plugin is not null)
        {
            for (int i = 0; i < _foliaPluginParameterItems.Count; i++)
            {
                var vm = _foliaPluginParameterItems[i];
                var val = saved != null && saved.Values.TryGetValue(vm.Key, out var sv) ? sv : vm.Definition.DefaultValue;
                vm.SyncFromValue(FoliaPluginParameterSnapshot.CoerceValue(vm.Definition, val));
            }
            return;
        }

        _foliaParamsLoadedKey = newKey;
        _foliaPluginParameterItems.Clear();
        if (plugin is not null)
        {
            for (int i = 0; i < plugin.Parameters.Count; i++)
            {
                var def = plugin.Parameters[i];
                var val = saved != null && saved.Values.TryGetValue(def.Key, out var sv) ? sv : def.DefaultValue;
                val = FoliaPluginParameterSnapshot.CoerceValue(def, val);
                _foliaPluginParameterItems.Add(FoliaPluginParameterViewModel.Create(plugin, def, val, OnPluginParameterCommitted));
            }
        }
        OnPropertyChanged(nameof(HasFoliaPluginParameters));
    }

    private void OnPluginParameterCommitted(
        FoliaPluginDefinition plugin,
        FoliaPluginParameterDefinition def,
        FoliaPluginSavedValue value)
    {
        if (!_isInitialized || _disposed) return;
        if (def.Affects == FoliaPluginParameterAffects.Prepare)
        {
            _settings.SetFoliaPluginParameter(plugin, def.Key, value, FoliaPluginParameterAffects.Frame);
            ScheduleFoliaPrepareDebounce(plugin);
        }
        else
        {
            _settings.SetFoliaPluginParameter(plugin, def.Key, value, FoliaPluginParameterAffects.Frame);
        }
        _settingsSaveTimer.Stop();
        _settingsSaveTimer.Interval = TimeSpan.FromMilliseconds(300);
        _settingsSaveTimer.Start();
    }

    private void ScheduleFoliaPrepareDebounce(FoliaPluginDefinition plugin)
    {
        if (_foliaPrepareDebounceTimer is null)
        {
            _foliaPrepareDebounceTimer = _dispatcher.CreateTimer();
            _foliaPrepareDebounceTimer.Interval = TimeSpan.FromMilliseconds(150);
            _foliaPrepareDebounceTimer.IsRepeating = false;
            _foliaPrepareDebounceTimer.Tick += OnFoliaPrepareDebounceTick;
        }
        _foliaPrepareDebounceTimer.Stop();
        _foliaPrepareDebounceTimer.Start();
    }

    private void OnFoliaPrepareDebounceTick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed) return;
        if (_settings.EffectiveFoliaSelection.Plugin is not null)
            _settings.BumpFoliaPluginPrepareRevision();
        OnPropertyChanged(nameof(ActiveFoliaPluginParametersMarker));
    }

    public long ActiveFoliaPluginParametersMarker => _settings.FoliaPluginPrepareRevision;

    private void NotifyFoliaPluginState()
    {
        OnPropertyChanged(nameof(IsCommunityFoliaMode));
        OnPropertyChanged(nameof(HasFoliaPluginParameters));
        OnPropertyChanged(nameof(ShowFoliaPluginDiagnostic));
        OnPropertyChanged(nameof(CanUnquarantineFoliaPlugin));
        OnPropertyChanged(nameof(FoliaPluginDiagnosticSeverity));
        OnPropertyChanged(nameof(FoliaPluginDiagnosticTitle));
        OnPropertyChanged(nameof(FoliaPluginDiagnosticMessage));
        OnPropertyChanged(nameof(HasFoliaIssues));
        OnPropertyChanged(nameof(ShowFoliaCatalogStatus));
        OnPropertyChanged(nameof(SelectedFoliaModeIndex));
        RetryFoliaPluginCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void OpenFoliaPluginFolder() => FoliaModePluginService.Shared.OpenPluginDirectory();

    [RelayCommand]
    private Task RefreshFoliaPluginsAsync() => FoliaModePluginService.Shared.RefreshAsync();

    [RelayCommand(CanExecute = nameof(CanUnquarantineFoliaPlugin))]
    private Task RetryFoliaPluginAsync() => CanUnquarantineFoliaPlugin
        ? RetryFoliaPackageAsync(_settings.EffectiveFoliaSelection.Plugin!) : Task.CompletedTask;

    private Task RetryFoliaPackageAsync(FoliaPluginDefinition plugin)
    {
        if (_disposed || App.IsExiting) return Task.CompletedTask;
        var service = FoliaModePluginService.Shared;
        if (!service.Current.TryGet(plugin.Id, out var current) || !ReferenceEquals(current, plugin))
            return Task.CompletedTask;
        return service.RetryAsync(plugin.Id, plugin.ContentHash);
    }

    [RelayCommand]
    private void ResetFoliaPluginParameters()
    {
        if (_settings.EffectiveFoliaSelection.Plugin is not { } plugin) return;
        _settings.ResetFoliaPluginParameters(plugin);
        RefreshFoliaPluginParameters();
        _settingsSaveTimer.Stop();
        _settingsSaveTimer.Start();
    }
}
