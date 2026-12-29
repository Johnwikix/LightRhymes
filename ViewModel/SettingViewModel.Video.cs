using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WinExSpectrumTest.Effects;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.ViewModel;

public sealed class WallpaperItem : ObservableObject
{
    private string _detail;
    internal WallpaperProject Project { get; }
    internal WallpaperItem(WallpaperProject project, string label)
    {
        Project = project;
        _detail = label;
    }

    public string Title => Project.Title;
    public string Detail { get => _detail; internal set => SetProperty(ref _detail, value); }
    public string Location => Project.Directory;
    public bool Available => Project.MediaPath != null;
}

public partial class SettingViewModel
{
    private CancellationTokenSource? _wallpaperScan;
    private WallpaperItem[] _allWallpapers = [];
    private WallpaperItem[] _visibleWallpapers = [];
    private string _wallpaperStatus = "";
    private string _wallpaperRoots = "";
    private string _wallpaperQuery = "";
    private int _wallpaperFilter;

    public string VideoSourceLabel => _settings.VideoPath.Length == 0
        ? _strings.GetString("VideoChooseHint") : _settings.VideoPath;
    public bool VideoFit { get => _settings.VideoFit; set => _settings.VideoFit = value; }
    public bool HasSceneSound => _settings.VideoResult is { HasSceneSound: true, Error: null } result &&
        result.Path == _settings.VideoPath;
    public bool SceneSoundEnabled { get => _settings.SceneSoundEnabled; set => _settings.SceneSoundEnabled = value; }
    public double SceneSoundVolume
    {
        get => _settings.SceneSoundVolume;
        set
        {
            if (_isInitialized && double.IsFinite(value)) _settings.SceneSoundVolume = (int)Math.Clamp(Math.Round(value), 0, 100);
        }
    }
    public string SceneSoundVolumeLabel => $"{_settings.SceneSoundVolume}%";
    public string VideoNotice => _settings.VideoResult?.Error is { } key ? _strings.GetString(key)
        : _settings.VideoResult is { Limited: true } ? _strings.GetString("VideoSceneLimited") : "";
    public bool HasVideoNotice => _settings.VideoResult is { Error: not null } or { Limited: true };
    public string VideoWallpaperAction(bool attached) =>
        _strings.GetString(attached ? "WindowManagementUseWidget" : "WindowManagementUseWallpaper");

    public string WallpaperStatus { get => _wallpaperStatus; private set => SetProperty(ref _wallpaperStatus, value); }
    public string WallpaperRoots { get => _wallpaperRoots; private set => SetProperty(ref _wallpaperRoots, value); }
    public WallpaperItem[] VisibleWallpapers { get => _visibleWallpapers; private set => SetProperty(ref _visibleWallpapers, value); }
    public bool NoWallpaperMatches => _allWallpapers.Length > 0 && VisibleWallpapers.Length == 0;
    public string WallpaperQuery
    {
        get => _wallpaperQuery;
        set { if (SetProperty(ref _wallpaperQuery, value)) FilterWallpapers(); }
    }
    public int WallpaperFilter
    {
        get => _wallpaperFilter;
        set { if (value >= 0 && SetProperty(ref _wallpaperFilter, value)) FilterWallpapers(); }
    }

    internal void SelectVideo(string path)
    {
        if (_disposed || App.IsExiting || !_owner.WindowsManager.IsOpen(_owner)) return;
        _settings.SelectVideo(path);
        VisualEffect = EffectRegistry.VideoEffectId;
    }

    private void FilterWallpapers()
    {
        string query = WallpaperQuery.Trim();
        var visible = new List<WallpaperItem>();
        foreach (var item in _allWallpapers)
        {
            if (WallpaperFilter == 1 && item.Project.Kind != WallpaperKind.Video) continue;
            if (WallpaperFilter == 2 && item.Project.Kind != WallpaperKind.Scene) continue;
            if (WallpaperFilter == 3 && item.Available) continue;
            if (!item.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                && !Path.GetFileName(item.Location).Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            visible.Add(item);
        }
        VisibleWallpapers = [.. visible];
        OnPropertyChanged(nameof(NoWallpaperMatches));
    }

    internal void CancelWallpaperScan()
    {
        _wallpaperScan?.Cancel();
        _wallpaperScan = null;
    }

    // Update only the current project after a real load. Results for earlier selections live
    // on their existing cards until a rescan, when their files may have changed.
    private void UpdateSceneLabel()
    {
        if (_settings.VideoResult is not { } result || result.Path != _settings.VideoPath
            || !WallpaperLibrary.IsProjectPath(result.Path)) return;
        string key = result.Error switch
        {
            "VideoSceneUnsupported" => "VideoSceneUnsupportedLabel",
            not null => "VideoSceneFailedLabel",
            _ => result.Limited ? "VideoScenePartialLabel" : "VideoSceneLoadedLabel"
        };
        foreach (var item in _allWallpapers)
        {
            if (!result.Path.Equals(item.Project.MediaPath, StringComparison.OrdinalIgnoreCase)) continue;
            item.Detail = _strings.GetString(key);
            break;
        }
    }

    [RelayCommand]
    internal async Task RefreshWallpapersAsync()
    {
        if (_disposed) return;
        CancelWallpaperScan();
        using var scan = new CancellationTokenSource();
        _wallpaperScan = scan;
        WallpaperStatus = _strings.GetString("VideoScanning");
        try
        {
            var catalog = await Task.Run(() => WallpaperLibrary.Scan(scan.Token), scan.Token);
            if (_disposed || scan.IsCancellationRequested) return;
            int videos = 0, scenes = 0;
            var items = new List<WallpaperItem>(catalog.Projects.Length);
            foreach (var project in catalog.Projects)
            {
                string label;
                if (project.MediaPath == null) label = _strings.GetString("VideoUnavailable");
                else if (project.Kind == WallpaperKind.Video)
                {
                    videos++;
                    label = _strings.GetString("VideoOriginal") + " · " + Path.GetExtension(project.MediaPath)[1..].ToUpperInvariant();
                }
                else
                {
                    scenes++;
                    label = _strings.GetString("VideoScene");
                }
                items.Add(new(project, label));
            }
            _allWallpapers = [.. items];
            UpdateSceneLabel();
            WallpaperRoots = string.Join(Environment.NewLine, catalog.Roots);
            WallpaperStatus = catalog.Roots.Length == 0 ? _strings.GetString("VideoNoSteam")
                : string.Format(_strings.GetString("VideoScanSummary"), videos, scenes,
                    items.Count - videos - scenes, catalog.Unreadable);
            FilterWallpapers();
        }
        catch (OperationCanceledException) when (scan.IsCancellationRequested) { }
        catch (Exception error)
        {
            AppLog.Caught(error, "Scanning Wallpaper Engine library");
            if (!_disposed && !scan.IsCancellationRequested) WallpaperStatus = _strings.GetString("VideoScanFailed");
        }
        finally
        {
            if (_wallpaperScan == scan) _wallpaperScan = null;
        }
    }
}
