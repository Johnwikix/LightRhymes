using System.Collections.Generic;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using WinExSpectrumTest.Effects;
using WinExSpectrumTest.Effects.Folia;
using WinExSpectrumTest.Effects.Rayscape;
using WinExSpectrumTest.Effects.Sonic;
using WinExSpectrumTest.Model;
using WinExSpectrumTest.Service.RayscapeScenes;
using WinExSpectrumTest.Service.SonicModes;

namespace WinExSpectrumTest.ViewModel;

/// <summary>主窗口与托盘共用的场景快捷切换。</summary>
public partial class SettingViewModel
{
    private const string EffectGroup = "QuickSceneEffect";
    private const string FoliaLyricGroup = "QuickSceneFoliaLyricMode";
    private const string MachiSceneGroup = "QuickSceneMachiScene";

    private ObservableCollection<MenuModel>? _sceneMenu;
    private System.Func<IEnumerable<MenuModel>>? _sceneMenuProvider;
    private MenuModel[]? _foliaSceneMenu;
    private MenuModel[]? _machiSceneMenu;

    public string ActiveSceneName
    {
        get
        {
            string id = EffectRegistry.Resolve(_settings.VisualEffect).Id;
            string name = EffectRegistry.GetDisplayName(id);
            if (id == FoliaGpuEffect.EffectId) return name + " · " + CurrentFoliaModeName;
            if (id == RayscapeGpuEffect.EffectId) return name + " · " + CurrentMachiSceneName;
            if (id == SonicTopographyEffect.EffectId) return SonicSceneMenuTitle;
            if (id == EffectRegistry.VideoEffectId && _settings.VideoPath.Length > 0)
                return name + " · " + System.IO.Path.GetFileName(Service.WallpaperLibrary.IsProjectPath(_settings.VideoPath)
                    ? System.IO.Path.GetDirectoryName(_settings.VideoPath) : _settings.VideoPath);
            return name;
        }
    }
    internal string FoliaSceneMenuTitle => EffectRegistry.GetDisplayName(FoliaGpuEffect.EffectId) + " · " + CurrentFoliaModeName;
    internal string RayscapeSceneMenuTitle => EffectRegistry.GetDisplayName(RayscapeGpuEffect.EffectId) + " · " + CurrentMachiSceneName;
    internal string SonicSceneMenuTitle => EffectRegistry.GetDisplayName(SonicTopographyEffect.EffectId) + " · " + CurrentSonicName;
    private string CurrentFoliaModeName => ResolveEffectiveFoliaModeName(
        _settings.EffectiveFoliaSelection,
        Service.FoliaPlugins.FoliaModePluginService.Shared.Current,
        id => _strings.GetString("FoliaModeName_" + id));

    internal static string ResolveEffectiveFoliaModeName(
        Service.FoliaPlugins.FoliaPluginSelection selection,
        Service.FoliaPlugins.FoliaPluginCatalog catalog,
        System.Func<string, string> getBuiltInName)
    {
        if (selection.Plugin is { } activePlugin
            && string.Equals(selection.EffectiveId, activePlugin.Id, System.StringComparison.Ordinal))
            return activePlugin.ResolveName();

        string effective = selection.EffectiveId;
        if (FoliaSettings.TryGetBuiltIn(effective, out _))
            return getBuiltInName(effective);
        if (catalog.TryGet(effective, out var plugin) && plugin is not null)
            return plugin.ResolveName();
        return effective;
    }
    private string CurrentMachiSceneName
    {
        get
        {
            var selection = _settings.EffectiveRayscapeSelection;
            return selection.Definition?.Name ?? _strings.GetString("MachiSceneName_" + selection.EffectiveId);
        }
    }

    public ObservableCollection<MenuModel> SceneMenu => _sceneMenu ??= CreateSceneMenu();
    public System.Func<IEnumerable<MenuModel>> SceneMenuProvider => _sceneMenuProvider ??= () => SceneMenu;
    private IReadOnlyList<MenuModel> FoliaSceneMenu => _foliaSceneMenu ??= CreateFoliaSceneMenu();
    private IReadOnlyList<MenuModel> MachiSceneMenu => _machiSceneMenu ??= CreateMachiSceneMenu();

    [RelayCommand]
    private void PrepareSceneMenu()
    {
        string active = EffectRegistry.Resolve(_settings.VisualEffect).Id;
        string lyricMode = _settings.EffectiveFoliaSelection.EffectiveId;
        string machiScene = _settings.EffectiveRayscapeSelection.EffectiveId;
        foreach (var item in SceneMenu)
        {
            if (item.Tag is FoliaGpuEffect.EffectId && item.Children is { } foliaChildren)
            {
                UpdateFoliaMenuChecks(foliaChildren, lyricMode);
            }
            else if (item.Tag is SonicTopographyEffect.EffectId && item.Children is { } sonicChildren)
            {
                string scene = _settings.EffectiveSonicSelection.Scene?.Package.Manifest.Id ?? "";
                foreach (var child in sonicChildren) child.IsChecked = child.Tag as string == scene;
            }
            else if (item.Tag is RayscapeGpuEffect.EffectId && item.Children is { } rayscapeChildren)
            {
                item.IsEnabled = MachiAvailable;
                foreach (var child in rayscapeChildren)
                    if (child.Tag is string scene)
                        child.IsChecked = scene == machiScene;
            }
            else if (item.Tag is string id)
            {
                item.IsChecked = id == active;
            }
        }
    }

    internal static void UpdateFoliaMenuChecks(IReadOnlyList<MenuModel> items, string effectiveId)
    {
        foreach (var child in items)
            if (child.Tag is string mode)
                child.IsChecked = string.Equals(mode, effectiveId, System.StringComparison.Ordinal);
    }

    private void NotifySceneSelection()
    {
        OnPropertyChanged(nameof(ActiveSceneName));
        OnPropertyChanged(nameof(FoliaSceneMenuTitle));
        OnPropertyChanged(nameof(RayscapeSceneMenuTitle));
        OnPropertyChanged(nameof(SonicSceneMenuTitle));
    }

    [RelayCommand]
    private void SelectEffect(string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        VisualEffect = id;
    }

    /// <summary>选择歌词模式即进入辞曲新境；重复点击当前模式也可单独进入该效果。</summary>
    [RelayCommand]
    private void SelectFoliaLyricMode(string? mode)
    {
        if (string.IsNullOrEmpty(mode)) return;
        FoliaLyricMode = mode;
        VisualEffect = FoliaGpuEffect.EffectId;
    }

    /// <summary>选择光追场景即进入光迹万象；重复点击当前场景也可单独进入该效果。</summary>
    [RelayCommand]
    private void SelectFoliaMachiScene(string? scene)
    {
        if (_disposed || App.IsExiting || string.IsNullOrEmpty(scene) || !MachiAvailable
            || !TrySelectRayscapeScene(scene)) return;
        VisualEffect = RayscapeGpuEffect.EffectId;
    }

    [RelayCommand]
    private void NextSubMode() => SwitchSubMode(1);

    [RelayCommand]
    private void PreviousSubMode() => SwitchSubMode(-1);

    private void RebuildFoliaSceneMenuForCatalog()
    {
        if (_sceneMenu is null)
        {
            _foliaSceneMenu = null;
            OnPropertyChanged(nameof(FoliaSceneMenuTitle));
            FoliaSceneMenuRebuilt?.Invoke();
            return;
        }
        _foliaSceneMenu = CreateFoliaSceneMenu();
        foreach (var item in _sceneMenu)
        {
            if (item.Tag is FoliaGpuEffect.EffectId)
            {
                item.Children = _foliaSceneMenu;
                break;
            }
        }
        OnPropertyChanged(nameof(FoliaSceneMenuTitle));
        OnPropertyChanged(nameof(SceneMenu));
        FoliaSceneMenuRebuilt?.Invoke();
    }

    internal event System.Action? FoliaSceneMenuRebuilt;

    private void RebuildRayscapeMenu()
    {
        _machiSceneMenu = null;
        if (_sceneMenu is null) return;
        foreach (var item in _sceneMenu)
        {
            if (item.Tag is not RayscapeGpuEffect.EffectId) continue;
            item.Children = MachiSceneMenu;
            break;
        }
        OnPropertyChanged(nameof(SceneMenu));
        RayscapeMenuRebuilt?.Invoke();
    }

    internal event System.Action? RayscapeMenuRebuilt;

    internal event System.Action? SonicMenuRebuilt;

    private void RebuildSonicMenu()
    {
        if (_sceneMenu == null) return;
        foreach (var item in _sceneMenu)
        {
            if (item.Tag is not SonicTopographyEffect.EffectId) continue;
            item.Children = CreateSonicSceneMenu();
            break;
        }
        OnPropertyChanged(nameof(SceneMenu));
        SonicMenuRebuilt?.Invoke();
    }

    private IEnumerable<SonicPackage> RunnableSonicScenes(SonicCatalog catalog)
    {
        foreach (var entry in catalog.Entries)
            if (catalog.TryGetReady(entry.Id, out var package) && package?.Manifest.Kind == "scene"
                && (entry.Id == _settings.SonicSceneId || !_settings.IsSonicRequested(entry.Id)))
                yield return package;
    }

    private List<MenuModel> CreateSonicSceneMenu()
    {
        var items = new List<MenuModel>();
        AddChoice("", _strings.GetString("SonicBuiltIn"), null);
        foreach (var package in RunnableSonicScenes(SonicModeService.Shared.Current))
            AddChoice(package.Manifest.Id, package.Manifest.Name, package);
        return items;

        void AddChoice(string id, string title, SonicPackage? package)
        {
            items.Add(new MenuModel
            {
                Title = title,
                Tag = id,
                GroupName = "QuickSceneSonic",
                IsChecked = id == (_settings.EffectiveSonicSelection.Scene?.Package.Manifest.Id ?? ""),
                AutomationId = "SwitchEffect_" + SonicTopographyEffect.EffectId + "_" + (id == "" ? "terrain" : id),
                Command = new RelayCommand(() =>
                {
                    if (!CanEditSonic) return;
                    var catalog = SonicModeService.Shared.Current;
                    if (package != null && (!catalog.TryGetReady(id, out var ready) || !ReferenceEquals(package, ready))) return;
                    if (_settings.SelectSonicScene(id, catalog)) VisualEffect = SonicTopographyEffect.EffectId;
                })
            });
        }
    }

    private List<string> GetRunnableFoliaModes()
    {
        var list = new List<string>(FoliaSettings.LyricModes.Length + 8);
        foreach (var mode in FoliaSettings.BuiltInModes) list.Add(mode.Id);
        foreach (var plugin in Service.FoliaPlugins.FoliaModePluginService.Shared.Current.AllPlugins)
            if (plugin.IsRunnable) list.Add(plugin.Id);
        return list;
    }

    internal static string ResolveNextModeId(IReadOnlyList<string> runnableModes, string effectiveId, int direction)
    {
        int step = direction < 0 ? -1 : 1;
        int index = -1;
        for (int i = 0; i < runnableModes.Count; i++)
        {
            if (string.Equals(runnableModes[i], effectiveId, System.StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }
        if (index < 0) index = 0;
        return runnableModes[(index + step + runnableModes.Count) % runnableModes.Count];
    }

    private void SwitchSubMode(int direction)
    {
        if (_disposed) return;
        switch (EffectRegistry.Resolve(_settings.VisualEffect).Id)
        {
            case SonicTopographyEffect.EffectId:
            {
                if (!CanEditSonic) return;
                var catalog = SonicModeService.Shared.Current;
                var ids = new List<string> { "" };
                foreach (var package in RunnableSonicScenes(catalog)) ids.Add(package.Manifest.Id);
                // A missing request should survive cycling while no alternate scene is installed.
                if (ids.Count > 1)
                    _settings.SelectSonicScene(ResolveNextModeId(ids, _settings.SonicSceneId, direction), catalog);
                break;
            }
            case FoliaGpuEffect.EffectId:
            {
                var modes = GetRunnableFoliaModes();
                if (modes.Count == 0) return;
                FoliaLyricMode = ResolveNextModeId(modes, _settings.EffectiveFoliaSelection.EffectiveId, direction);
                break;
            }
            case RayscapeGpuEffect.EffectId:
            {
                if (!MachiAvailable) return;
                // The watcher can publish before the UI has processed its catalog notification.
                var catalog = RayscapeSceneService.Shared.Current;
                var scenes = new List<string>(RunnableRayscapeIds(catalog));
                string current = AppSettings.EffectiveRayscapeId(catalog, _settings.FoliaMachiScene, out _);
                _settings.ResolveRayscapeSelection(catalog, ResolveNextModeId(scenes, current, direction));
                break;
            }
        }
    }

    private ObservableCollection<MenuModel> CreateSceneMenu()
    {
        string active = EffectRegistry.Resolve(_settings.VisualEffect).Id;
        var menu = new ObservableCollection<MenuModel>();
        foreach (var (id, name) in EffectRegistry.GetCatalog())
        {
            if (id == FoliaGpuEffect.EffectId)
            {
                menu.Add(new MenuModel
                {
                    Title = name,
                    Tag = id,
                    IconGlyph = GetEffectIconGlyph(id),
                    Children = FoliaSceneMenu,
                    AutomationId = "SwitchEffect_" + id
                });
            }
            else if (id == SonicTopographyEffect.EffectId)
            {
                menu.Add(new MenuModel
                {
                    Title = name,
                    Tag = id,
                    IconGlyph = GetEffectIconGlyph(id),
                    Children = CreateSonicSceneMenu(),
                    AutomationId = "SwitchEffect_" + id
                });
            }
            else if (id == RayscapeGpuEffect.EffectId)
            {
                menu.Add(new MenuModel
                {
                    Title = name,
                    Tag = id,
                    IconGlyph = GetEffectIconGlyph(id),
                    IsEnabled = MachiAvailable,
                    Children = MachiSceneMenu,
                    AutomationId = "SwitchEffect_" + id
                });
            }
            else
            {
                menu.Add(new MenuModel
                {
                    Title = name,
                    Tag = id,
                    IconGlyph = GetEffectIconGlyph(id),
                    GroupName = EffectGroup,
                    IsChecked = id == active,
                    AutomationId = "SwitchEffect_" + id,
                    Command = SelectEffectCommand
                });
            }
        }
        return menu;
    }

    private MenuModel[] CreateFoliaSceneMenu()
    {
        string lyricMode = _settings.EffectiveFoliaSelection.EffectiveId;
        var items = new List<MenuModel>(FoliaSettings.LyricModes.Length + 8);
        for (int i = 0; i < FoliaSettings.LyricModes.Length; i++)
        {
            string mode = FoliaSettings.LyricModes[i];
            items.Add(new MenuModel
            {
                Title = _strings.GetString("FoliaModeName_" + mode),
                Tag = mode,
                GroupName = FoliaLyricGroup,
                IsChecked = mode == lyricMode,
                AutomationId = "SwitchEffect_" + FoliaGpuEffect.EffectId + "_" + mode,
                Command = SelectFoliaLyricModeCommand
            });
        }
        foreach (var plugin in Service.FoliaPlugins.FoliaModePluginService.Shared.Current.AllPlugins)
        {
            items.Add(new MenuModel
            {
                Title = plugin.ResolveName(),
                Tag = plugin.Id,
                GroupName = FoliaLyricGroup,
                IsChecked = plugin.Id == lyricMode,
                IsEnabled = plugin.IsRunnable,
                AutomationId = "SwitchEffect_" + FoliaGpuEffect.EffectId + "_" + plugin.Id,
                Command = SelectFoliaLyricModeCommand
            });
        }
        return items.ToArray();
    }

    private MenuModel[] CreateMachiSceneMenu()
    {
        var catalog = RayscapeSceneService.Shared.Current;
        var items = new List<MenuModel>();
        foreach (string scene in RunnableRayscapeIds(catalog))
        {
            items.Add(new MenuModel
            {
                Title = RayscapeName(scene, catalog),
                Tag = scene,
                GroupName = MachiSceneGroup,
                IsChecked = scene == _settings.EffectiveRayscapeSelection.EffectiveId,
                AutomationId = "SwitchEffect_" + RayscapeGpuEffect.EffectId + "_" + scene,
                Command = SelectFoliaMachiSceneCommand
            });
        }
        return items.ToArray();
    }

    private static string GetEffectIconGlyph(string id) => id switch
    {
        AuroraRingEffect.EffectId => "\uEA3A",
        SonicTopographyEffect.EffectId => "\uE9D2",
        FoliaGpuEffect.EffectId => "\uE71D",
        RayscapeGpuEffect.EffectId => "\uE706",
        EffectRegistry.VideoEffectId => "\uE714",
        _ => "\uE71D"
    };
}
