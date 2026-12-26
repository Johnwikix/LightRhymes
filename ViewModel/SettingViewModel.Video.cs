using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WinExSpectrumTest.Effects;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.ViewModel;

public sealed class WallpaperItem
{
    internal WallpaperProject Project { get; }
    internal WallpaperItem(WallpaperProject project, string label)
    {
        Project = project;
        Detail = label;
    }

    public string Title => Project.Title;
    public string Detail { get; }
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
    public string VideoError => _settings.VideoError is { } key ? _strings.GetString(key) : "";
    public bool HasVideoError => _settings.VideoError != null;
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
            if (WallpaperFilter == 1 && (!item.Available || item.Project.Kind != WallpaperKind.Video)) continue;
            if (WallpaperFilter == 2 && (!item.Available || item.Project.Kind == WallpaperKind.Video)) continue;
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
            int videos = 0, previews = 0;
            var items = new List<WallpaperItem>(catalog.Projects.Length);
            foreach (var project in catalog.Projects)
            {
                string key = project.Kind switch
                {
                    WallpaperKind.Application => "VideoAppUnsupported",
                    WallpaperKind.Unknown => "VideoUnknown",
                    _ when project.MediaPath == null => "VideoUnavailable",
                    WallpaperKind.Video => "VideoOriginal",
                    WallpaperKind.Web => "VideoWebPreview",
                    WallpaperKind.Preset => "VideoPresetPreview",
                    _ => "VideoScenePreview"
                };
                string label = _strings.GetString(key);
                if (project.MediaPath is { } path)
                {
                    if (project.Kind == WallpaperKind.Video) videos++;
                    else previews++;
                    label += " · " + Path.GetExtension(path)[1..].ToUpperInvariant();
                }
                items.Add(new(project, label));
            }
            _allWallpapers = [.. items];
            WallpaperRoots = string.Join(Environment.NewLine, catalog.Roots);
            WallpaperStatus = catalog.Roots.Length == 0 ? _strings.GetString("VideoNoSteam")
                : string.Format(_strings.GetString("VideoScanSummary"), videos, previews,
                    items.Count - videos - previews, catalog.Unreadable);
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
