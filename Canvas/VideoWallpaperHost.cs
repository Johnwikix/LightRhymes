using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Canvas;

/// <summary>One local source per host. All state, including late media notifications, is handled on the UI thread.</summary>
internal sealed class VideoWallpaperHost : IDisposable
{
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private readonly Action<string> _reportError;
    private MediaPlayer? _player;
    private MediaSource? _source;
    private MediaPlayerElement? _element;
    private Image? _image;
    private BitmapImage? _bitmap;
    private Stretch _stretch;
    private bool _active;
    private bool _disposed;

    internal Grid Root { get; } = new()
    {
        Background = new SolidColorBrush(Colors.Black),
        IsHitTestVisible = false
    };

    internal VideoWallpaperHost(Action<string> reportError) => _reportError = reportError;

    internal void SetFit(bool fit)
    {
        _stretch = fit ? Stretch.Uniform : Stretch.UniformToFill;
        if (_element != null) _element.Stretch = _stretch;
        if (_image != null) _image.Stretch = _stretch;
    }

    internal async Task OpenAsync(string path)
    {
        try
        {
            if (!WallpaperLibrary.IsLocalPath(path)) throw new FileNotFoundException();
            var file = await StorageFile.GetFileFromPathAsync(path);
            if (_disposed) return;
            if (WallpaperLibrary.IsImage(path))
            {
                using var stream = await file.OpenReadAsync();
                if (_disposed) return;
                var bitmap = new BitmapImage { AutoPlay = false };
                await bitmap.SetSourceAsync(stream);
                if (_disposed) return;
                _bitmap = bitmap;
                _image = new Image { Source = bitmap, Stretch = _stretch };
                Root.Children.Add(_image);
            }
            else
            {
                _player = new MediaPlayer();
                _player.AutoPlay = false;
                _player.CommandManager.IsEnabled = false;
                _player.SystemMediaTransportControls.IsEnabled = false;
                _player.IsMuted = true;
                _player.IsLoopingEnabled = true;
                _player.MediaFailed += OnFailed;
                _player.MediaOpened += OnOpened;
                _element = new MediaPlayerElement
                {
                    AutoPlay = false,
                    AreTransportControlsEnabled = false,
                    IsTabStop = false,
                    Stretch = _stretch
                };
                _element.SetMediaPlayer(_player);
                Root.Children.Add(_element);
                _source = MediaSource.CreateFromStorageFile(file);
                _player.Source = _source;
            }
            ApplyPlayback();
        }
        catch (Exception error)
        {
            if (_disposed) return;
            AppLog.Caught(error, "Opening wallpaper media");
            Fail(error is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException
                ? "VideoMissing" : "VideoFailed");
        }
    }

    private void OnFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args) =>
        _dispatcher.TryEnqueue(() => Fail("VideoFailed"));

    private void OnOpened(MediaPlayer sender, object args) => _dispatcher.TryEnqueue(() =>
    {
        if (_disposed || _player == null) return;
        try
        {
            if (_player.PlaybackSession.NaturalVideoWidth == 0) Fail("VideoFailed");
        }
        catch (Exception error)
        {
            AppLog.Caught(error, "Reading wallpaper video size");
            Fail("VideoFailed");
        }
    });

    internal void SetActive(bool active)
    {
        if (_disposed || _active == active) return;
        _active = active;
        ApplyPlayback();
    }

    private void ApplyPlayback()
    {
        try
        {
            if (_active) _player?.Play();
            else _player?.Pause();
            if (_bitmap is { IsAnimatedBitmap: true } animated)
            {
                if (_active) animated.Play();
                else animated.Stop();
            }
        }
        catch (Exception error)
        {
            AppLog.Caught(error, "Changing wallpaper playback");
            Fail("VideoFailed");
        }
    }

    private void Fail(string key)
    {
        if (_disposed) return;
        Dispose();
        _reportError(key);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_player is { } player)
        {
            TryRelease(() => player.MediaFailed -= OnFailed);
            TryRelease(() => player.MediaOpened -= OnOpened);
            TryRelease(() => _element?.SetMediaPlayer(null));
            TryRelease(player.Dispose);
            _player = null;
        }
        if (_source != null) TryRelease(_source.Dispose);
        if (_bitmap != null) TryRelease(_bitmap.Stop);
        TryRelease(Root.Children.Clear);
        _element = null;
        _source = null;
        _bitmap = null;
        _image = null;
    }

    private static void TryRelease(Action release)
    {
        try { release(); }
        catch (Exception error) { AppLog.Caught(error, "Closing wallpaper media"); }
    }
}
