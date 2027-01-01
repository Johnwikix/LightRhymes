using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Numerics;
using WinExSpectrumTest.Service;
using WinExSpectrumTest.Services;
using Channels = WinExSpectrumTest.Service.WallpaperScriptCapabilities;

namespace WinExSpectrumTest.Canvas;

public sealed partial class CanvasPanel
{
    private WallpaperMediaSource.Subscription? _sceneMedia;
    private WallpaperScriptInputs? _sceneInputs;
    private WallpaperScriptInputs.Binding? _recipient;
    private Channels _enabledChannels;
    private bool _inputsActive;
    private WallpaperSoundState? _embeddedSounds;
    private readonly WallpaperAudioOutput _sceneAudio = new(static error => AppLog.Caught(error, "Scene audio output"));
    private WallpaperScriptButtons? _sceneButtons;
    private bool _buttonsActive;
    private uint? _pressedPointer;

    private WallpaperScriptInputs BindSceneInputs()
    {
        var queue = DispatcherQueue;
        WallpaperScriptInputs? source = null;
        Microsoft.UI.Dispatching.DispatcherQueueHandler apply = () =>
        {
            source!.Acknowledge();
            if (_disposed || _sceneInputs != source || _sceneLifetime?.IsCancellationRequested != false) return;
            RefreshSceneInputs();
        };
        source = new(_ => queue.TryEnqueue(apply));
        return _sceneInputs = source;
    }

    private void ReleaseSceneInputs()
    {
        SetSceneInputsActive(false);
        _sceneInputs = null;
    }

    private void SetSceneInputsActive(bool active)
    {
        _inputsActive = active;
        RefreshSceneInputs();
    }

    private void RefreshSceneInputs()
    {
        var recipient = _inputsActive && CanRender && _sceneLifetime?.IsCancellationRequested == false
            ? _sceneInputs?.Current : null;
        if (recipient != null && _settings.VideoResult is { Error: null, EmbeddedVideo: false } result &&
            result.Path == _settings.VideoPath && result.Limited != recipient.Limited)
            _settings.VideoResult = result with { Limited = recipient.Limited };
        // Output is an explicit per-window choice. It never grants a script
        // access to WASAPI loopback or any of the private input channels.
        _sceneAudio.Set(_settings.SceneSoundEnabled && CanRender && _settings.VideoResult is { Error: null }
            ? _embeddedSounds ?? recipient?.Sound : null, _settings.SceneSoundVolume);
        var channels = recipient?.Requested ?? Channels.None;
        // Use only routed events on our render surface. A locked widget and a
        // click-through desktop must never sample clicks intended for other apps.
        if (_settings.IsLocked || _settings.WallpaperEnabled) channels &= ~Channels.Button;
        if (recipient == _recipient && channels == _enabledChannels) return;

        _recipient?.Grant(null);
        // A new grant must never inherit queued edges or a held button from
        // the previous one, even if both grants allow the same input.
        SetSceneButtons(false);
        _sceneButtons = null;
        if ((channels & Channels.Button) != 0)
        {
            _sceneButtons = new();
            SetSceneButtons(true);
        }

        const Channels media = Channels.Media | Channels.Thumbnail;
        if ((channels & media) != (_enabledChannels & media) || recipient?.MediaTexture != _recipient?.MediaTexture)
        {
            _sceneMedia?.SetActive(false);
            _sceneMedia = (channels & Channels.Media) != 0
                ? new(App.MediaInfoService.Wallpaper, (channels & Channels.Thumbnail) != 0,
                    recipient?.MediaTexture == true) : null;
            _sceneMedia?.SetActive(true);
        }
        _recipient = recipient;
        _enabledChannels = channels;
        bool audio = (channels & Channels.Audio) != 0;
        if (_sceneUsesAudio != audio)
        {
            _sceneUsesAudio = audio;
            UpdateCaptureActivity();
        }
        if (_captureLease == null) channels &= ~Channels.Audio;
        recipient?.Grant(new(channels, _sceneMedia == null ? null : _sceneMedia.Read, _sceneButtons,
            _sceneMedia == null || !recipient.MediaTexture ? null : _sceneMedia.ReadArtwork));
    }

    private void SetSceneButtons(bool buttons)
    {
        if (_buttonsActive == buttons) return;
        _buttonsActive = buttons;
        _sceneButtons?.SetActive(buttons);
        if (buttons)
        {
            RenderHost.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            RenderHost.PointerPressed += SceneButtonChanged;
            RenderHost.PointerReleased += SceneButtonChanged;
            RenderHost.PointerCanceled += CancelSceneButton;
            RenderHost.PointerExited += CancelSceneButton;
            RenderHost.PointerCaptureLost += CancelSceneButton;
        }
        else
        {
            RenderHost.PointerPressed -= SceneButtonChanged;
            RenderHost.PointerReleased -= SceneButtonChanged;
            RenderHost.PointerCanceled -= CancelSceneButton;
            RenderHost.PointerExited -= CancelSceneButton;
            RenderHost.PointerCaptureLost -= CancelSceneButton;
            RenderHost.Background = null;
            _pressedPointer = null;
        }
    }

    private void SceneButtonChanged(object sender, PointerRoutedEventArgs args)
    {
        if (!_buttonsActive || args.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        var point = args.GetCurrentPoint(RenderHost);
        bool down = point.Properties.IsLeftButtonPressed;
        if (down ? _pressedPointer != null || point.Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed
            : _pressedPointer != point.PointerId) return;
        double x = point.Position.X / RenderHost.ActualWidth;
        double y = point.Position.Y / RenderHost.ActualHeight;
        if (!(x is >= 0 and <= 1 && y is >= 0 and <= 1))
        {
            CancelSceneButton(sender, args);
            return;
        }
        _pressedPointer = down ? point.PointerId : null;
        _sceneButtons?.Publish(down, new((float)x, (float)y));
    }

    private void CancelSceneButton(object sender, PointerRoutedEventArgs args)
    {
        if (_pressedPointer != args.Pointer.PointerId) return;
        CancelScenePress();
    }

    internal void CancelScenePress()
    {
        if (_pressedPointer == null) return;
        _pressedPointer = null;
        _sceneButtons?.Publish(false, new Vector2(float.NaN));
    }
}
