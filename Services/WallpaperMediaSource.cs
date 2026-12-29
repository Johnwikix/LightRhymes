using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage.Streams;
using WinExSpectrumTest.Effects.Folia;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Services;

// The shared SMTC watcher supplies all data. A scene cannot select a source,
// request additional metadata, open artwork or access the player's identity.
internal sealed class WallpaperMediaSource
{
    private readonly object _gate = new();
    private MediaInfoService.TrackSnapshot? _track;
    private MediaPlaybackClock _clock = MediaPlaybackClock.Empty;
    private int _readers, _artReaders, _pixelReaders;
    private volatile WallpaperMediaFrame? _plain, _art;
    private volatile WallpaperArtwork? _artwork;
    private IRandomAccessStreamReference? _thumbnail;
    private long _generation;
    private int _revision;
    private CancellationTokenSource? _request;
    private Task? _cancel;
    private Task? _decode;
    private bool _stopped;

    internal sealed class Subscription(WallpaperMediaSource owner, bool thumbnail, bool pixels = false)
    {
        private volatile bool _active;

        internal WallpaperMediaFrame? Read() => !_active ? null : thumbnail ? owner._art : owner._plain;
        internal WallpaperArtwork? ReadArtwork() => _active && thumbnail && pixels ? owner._artwork : null;

        internal void SetActive(bool active)
        {
            lock (owner._gate)
            {
                if (_active == active || owner._stopped) return;
                if (!active) _active = false;
                owner._readers += active ? 1 : -1;
                if (thumbnail) owner._artReaders += active ? 1 : -1;
                bool wasRequested = owner._pixelReaders != 0;
                if (thumbnail && pixels) owner._pixelReaders += active ? 1 : -1;
                owner.RefreshLocked(!wasRequested && owner._pixelReaders != 0);
                _active = active;
            }
        }
    }

    internal void Publish(MediaInfoService.TrackSnapshot track, MediaPlaybackClock clock)
    {
        lock (_gate)
        {
            if (_stopped) return;
            _track = track;
            _clock = clock;
            if (_readers != 0) RefreshLocked();
        }
    }

    private void RefreshLocked(bool requestPixels = false)
    {
        var track = _readers == 0 ? null : _track;
        int state = _clock == MediaPlaybackClock.Empty || _clock.Stopped ? 0 : _clock.Playing ? 1 : 2;
        _plain = track == null ? null : new(Text(track.Title), Text(track.Artist), Text(track.Album),
            state, _clock.Position, _clock.Duration) { Timestamp = _clock.Timestamp, Rate = _clock.Rate };
        var thumbnail = _artReaders != 0 ? track?.Thumbnail : null;
        if (_pixelReaders == 0) _artwork = null;
        if (!ReferenceEquals(thumbnail, _thumbnail) || requestPixels && thumbnail != null)
        {
            _artwork = thumbnail != null && _pixelReaders > 0 ? WallpaperArtwork.Pending : null;
            _thumbnail = thumbnail;
            ++_generation;
            // WinRT cancellation callbacks must never run under a publisher lock
            // or block a window that is being suspended. The decoder drains them.
            _cancel ??= _request?.CancelAsync();
            _art = null;
            if (thumbnail != null) _decode ??= Task.Run(DecodeAsync);
        }
        _art = _artReaders == 0 ? null : _art is { ThumbnailRevision: not 0 } previous && _plain != null
            ? _plain with { Palette = previous.Palette, ThumbnailRevision = previous.ThumbnailRevision }
            : _plain;
    }

    // SMTC text fields can contain a file path or URI instead of a song name.
    private static string Text(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var text = value.AsSpan().Trim();
        if (text[0] is '/' or '\\' || text.Contains(@"\\", StringComparison.Ordinal) ||
            text.Contains(":\\", StringComparison.Ordinal) || text.Contains(":/", StringComparison.Ordinal) ||
            text.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return "";
        return value;
    }

    // One bounded decoder for all windows. Coalesce replacements while the old
    // stream is winding down, including an A -> B -> A switch to the same handle.
    private async Task DecodeAsync()
    {
        while (true)
        {
            IRandomAccessStreamReference thumbnail;
            long generation;
            bool pixels;
            using var request = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            lock (_gate)
            {
                if (_thumbnail == null)
                {
                    _decode = null;
                    return;
                }
                thumbnail = _thumbnail;
                generation = _generation;
                pixels = _pixelReaders > 0;
                _request = request;
            }
            WallpaperMediaPalette? palette = null;
            WallpaperArtwork? artwork = null;
            try
            {
                var cover = await FoliaPlaybackService.DecodeCoverAsync(thumbnail, request.Token).ConfigureAwait(false);
                var colors = FoliaCoverPalette.Extract(cover.Bytes, cover.Width, cover.Height, request.Token);
                if (colors.Length != 0) palette = Colors(colors);
                if (pixels && cover.Bytes.Length != 0)
                    artwork = WallpaperArtwork.FromCover(cover.Bytes, cover.Width, cover.Height, request.Token);
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception ex) { AppLog.Caught(ex, "Scene media colors"); }
            Task? cancel;
            lock (_gate)
            {
                _request = null;
                cancel = _cancel;
                _cancel = null;
                if (generation == _generation)
                {
                    _artwork = _pixelReaders > 0 && !request.IsCancellationRequested ? artwork : null;
                    if (_plain != null)
                    {
                        _revision = _revision == int.MaxValue ? 1 : _revision + 1;
                        _art = _plain with { ThumbnailRevision = _revision,
                            Palette = request.IsCancellationRequested ? null : palette };
                    }
                    _decode = null;
                    return;
                }
            }
            if (cancel != null)
            {
                try { await cancel.ConfigureAwait(false); }
                catch (Exception ex) { AppLog.Caught(ex, "Cancel scene media colors"); }
            }
        }
    }

    private static WallpaperMediaPalette Colors(ReadOnlySpan<Vector3> colors)
    {
        var primary = colors[0];
        var secondary = colors.Length > 1 ? colors[1] : primary;
        var tertiary = colors.Length > 2 ? colors[2] : secondary;
        var contrast = Vector3.Dot(primary, new(.2126f, .7152f, .0722f)) > .46f ? Vector3.Zero : Vector3.One;
        return new(primary, secondary, tertiary, Vector3.Lerp(primary, contrast, .85f), contrast);
    }

    internal Task StopAsync()
    {
        lock (_gate)
        {
            _stopped = true;
            _track = null;
            _clock = MediaPlaybackClock.Empty;
            RefreshLocked();
            return _decode ?? Task.CompletedTask;
        }
    }
}
