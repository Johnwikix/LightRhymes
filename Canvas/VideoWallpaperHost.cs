using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Canvas;

/// <summary>Owns one local video. A pending file open can outlive this selection.</summary>
internal sealed class VideoWallpaperHost(Action<string> reportError) : IDisposable
{
    private VideoLoopPlayer? _player;
    private Stretch _stretch;
    private bool _active;
    private bool _disposed;

    internal Grid Root { get; } = new()
    {
        Background = new SolidColorBrush(Colors.Black),
        IsHitTestVisible = false
    };

    internal void SetFit(bool fit)
    {
        _stretch = fit ? Stretch.Uniform : Stretch.UniformToFill;
        _player?.SetStretch(_stretch);
    }

    internal async Task OpenAsync(string path, byte[]? embedded = null)
    {
        try
        {
            if (!WallpaperLibrary.IsSourcePath(path) || WallpaperLibrary.IsProjectPath(path) != (embedded != null))
            {
                Fail("VideoInvalidProject");
                return;
            }
            var file = embedded == null ? await StorageFile.GetFileFromPathAsync(path) : null;
            if (_disposed) return;
            _player = new VideoLoopPlayer(Root, Fail);
            _player.SetStretch(_stretch);
            await _player.OpenAsync(file, embedded);
            if (!_disposed) _player.SetActive(_active);
        }
        catch (Exception error)
        {
            if (_disposed) return;
            AppLog.Caught(error, "Opening wallpaper media");
            Fail(error is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException
                ? "VideoMissing" : "VideoFailed");
        }
    }

    internal void SetActive(bool active)
    {
        if (_disposed || _active == active) return;
        _active = active;
        _player?.SetActive(active);
    }

    private void Fail(string key)
    {
        if (_disposed) return;
        Dispose();
        reportError(key);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _player?.Dispose(); }
        catch (Exception error) { AppLog.Caught(error, "Closing wallpaper media"); }
        _player = null;
        try { Root.Children.Clear(); }
        catch (Exception error) { AppLog.Caught(error, "Clearing wallpaper media"); }
    }
}
