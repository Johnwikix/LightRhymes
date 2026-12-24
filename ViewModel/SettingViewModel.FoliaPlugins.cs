using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.ApplicationModel.Resources;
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
    private bool _foliaPluginEventsAttached;
    private DispatcherQueueTimer? _foliaPrepareDebounceTimer;
    private readonly ObservableCollection<FoliaModeOptionItem> _foliaModeOptions = [];
    private readonly ObservableCollection<FoliaPluginParameterViewModel> _foliaPluginParameterItems = [];
    private string? _foliaParamsLoadedKey;

    internal long FoliaOptionsCatalogVersion => _foliaOptionsCatalogVersion;
    public ObservableCollection<FoliaModeOptionItem> FoliaModeOptions
    {
        get
        {
            EnsureFoliaPluginSubscription();
            if (_foliaModeOptions.Count == 0)
                RebuildFoliaModeOptions(FoliaModePluginService.Shared.Current);
            return _foliaModeOptions;
        }
    }

    public ObservableCollection<FoliaPluginParameterViewModel> FoliaPluginParameterItems => _foliaPluginParameterItems;

    public int SelectedFoliaModeIndex
    {
        get
        {
            EnsureFoliaPluginSubscription();
            if (_foliaModeOptions.Count == 0)
                RebuildFoliaModeOptions(FoliaModePluginService.Shared.Current);
            string requested = _settings.RequestedFoliaLyricMode;
            for (int i = 0; i < _foliaModeOptions.Count; i++)
                if (string.Equals(_foliaModeOptions[i].Id, requested, StringComparison.Ordinal))
                    return i;
            return Math.Max(0, FindOptionIndex(FoliaSettings.DefaultLyricMode));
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

    public string FoliaPluginDiagnosticTitle
    {
        get
        {
            var resources = new ResourceLoader();
            return _settings.EffectiveFoliaSelection.Status switch
            {
                FoliaPluginSelectionStatus.Discovering => resources.GetString("FoliaPluginStatusDiscovering"),
                FoliaPluginSelectionStatus.Preparing => resources.GetString("FoliaPluginStatusPreparing"),
                FoliaPluginSelectionStatus.Missing => resources.GetString("FoliaPluginStatusMissing"),
                FoliaPluginSelectionStatus.Incompatible => resources.GetString("FoliaPluginStatusIncompatible"),
                FoliaPluginSelectionStatus.Quarantined => resources.GetString("FoliaPluginStatusQuarantined"),
                FoliaPluginSelectionStatus.Failed => resources.GetString("FoliaPluginStatusFailed"),
                _ => resources.GetString("FoliaPluginStatusInvalid")
            };
        }
    }

    public string FoliaPluginDiagnosticMessage
    {
        get
        {
            var sel = _settings.EffectiveFoliaSelection;
            if (!string.IsNullOrEmpty(sel.Diagnostic)) return sel.Diagnostic;
            return sel.Status == FoliaPluginSelectionStatus.Missing ? sel.RequestedId : "";
        }
    }

    public string FoliaPluginMetaText
    {
        get
        {
            if (!IsCommunityFoliaMode) return "";
            var plugin = _settings.EffectiveFoliaSelection.Plugin;
            if (plugin is null) return _settings.RequestedFoliaLyricMode;
            string author = string.IsNullOrWhiteSpace(plugin.Author) ? "" : $" · {plugin.Author}";
            return $"{plugin.Id} v{plugin.Version}{author}";
        }
    }

    private void EnsureFoliaPluginSubscription()
    {
        if (_foliaPluginEventsAttached || _disposed) return;
        _foliaPluginEventsAttached = true;
        FoliaModePluginService.Shared.CatalogChanged += OnFoliaPluginCatalogChanged;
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
        if (!_foliaPluginEventsAttached) return;
        _foliaPluginEventsAttached = false;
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
        _settings.ResolveFoliaSelection(catalog);
        RebuildFoliaModeOptions(catalog);
        RefreshFoliaPluginParameters();
        RebuildFoliaSceneMenuForCatalog();
        NotifyFoliaPluginState();
        NotifySceneSelection();
    }

    private int FindOptionIndex(string id)
    {
        for (int i = 0; i < _foliaModeOptions.Count; i++)
            if (string.Equals(_foliaModeOptions[i].Id, id, StringComparison.Ordinal))
                return i;
        return -1;
    }

    private void RebuildFoliaModeOptions(FoliaPluginCatalog catalog)
    {
        var resources = new ResourceLoader();
        _foliaOptionsCatalogVersion = catalog.Version;
        _foliaModeOptions.Clear();

        foreach (var builtIn in FoliaSettings.BuiltInModes)
        {
            _foliaModeOptions.Add(new FoliaModeOptionItem(
                builtIn.Id,
                resources.GetString("FoliaModeName_" + builtIn.Id),
                IsCommunity: false,
                FoliaPluginSelectionStatus.BuiltIn,
                "",
                IsSelectable: true));
        }

        string communityBadge = resources.GetString("FoliaPluginBadgeCommunity");
        string quarantinedBadge = resources.GetString("FoliaPluginBadgeQuarantined");
        string invalidBadge = resources.GetString("FoliaPluginBadgeInvalid");
        string incompatibleBadge = resources.GetString("FoliaPluginBadgeIncompatible");

        foreach (var plugin in catalog.AllPlugins)
        {
            var (status, badge, selectable) = plugin.Status switch
            {
                FoliaPluginStatus.Ready => (FoliaPluginSelectionStatus.Active, communityBadge, true),
                FoliaPluginStatus.Quarantined => (FoliaPluginSelectionStatus.Quarantined, quarantinedBadge, false),
                FoliaPluginStatus.Incompatible => (FoliaPluginSelectionStatus.Incompatible, incompatibleBadge, false),
                _ => (FoliaPluginSelectionStatus.Invalid, invalidBadge, false)
            };
            _foliaModeOptions.Add(new FoliaModeOptionItem(
                plugin.Id,
                plugin.ResolveName(),
                IsCommunity: true,
                status,
                badge,
                selectable));
        }

        // Keep an unresolved requested community id visible in the picker so fallback never hides user intent.
        string requested = _settings.RequestedFoliaLyricMode;
        if (FoliaSettings.IsValidCommunityId(requested) && FindOptionIndex(requested) < 0)
        {
            string missingBadge = catalog.InitialScanCompleted
                ? resources.GetString("FoliaPluginBadgeMissing")
                : resources.GetString("FoliaPluginStatusDiscovering");
            _foliaModeOptions.Add(new FoliaModeOptionItem(
                requested,
                requested,
                IsCommunity: true,
                catalog.InitialScanCompleted ? FoliaPluginSelectionStatus.Missing : FoliaPluginSelectionStatus.Discovering,
                missingBadge,
                IsSelectable: true));
        }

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
        OnPropertyChanged(nameof(FoliaPluginMetaText));
        OnPropertyChanged(nameof(SelectedFoliaModeIndex));
        RetryFoliaPluginCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void OpenFoliaPluginFolder() => FoliaModePluginService.Shared.OpenPluginDirectory();

    [RelayCommand]
    private async Task RefreshFoliaPluginsAsync()
    {
        await FoliaModePluginService.Shared.RefreshAsync();
        if (_disposed) return;
        if (_dispatcher.HasThreadAccess)
            OnFoliaPluginCatalogChanged(FoliaModePluginService.Shared.Current);
        else
            _dispatcher.TryEnqueue(() => OnFoliaPluginCatalogChanged(FoliaModePluginService.Shared.Current));
    }

    [RelayCommand(CanExecute = nameof(CanUnquarantineFoliaPlugin))]
    private async Task RetryFoliaPluginAsync()
    {
        var plugin = _settings.EffectiveFoliaSelection.Plugin;
        if (plugin is null) return;
        await FoliaModePluginService.Shared.RetryAsync(plugin.Id, plugin.ContentHash);
        if (_disposed) return;
        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed) return;
            _settings.ResolveFoliaSelection(FoliaModePluginService.Shared.Current, bumpActivation: true);
            NotifyFoliaPluginState();
        });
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
