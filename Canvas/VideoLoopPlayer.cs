using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Streams;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Canvas;

/// <summary>One output surface, with two independent sources for the system's gapless playlist.</summary>
internal sealed class VideoLoopPlayer(Grid root, Action<string> reportError) : IDisposable
{
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private MediaPlayer? _player;
    private MediaPlayerElement? _element;
    private MediaPlaybackList? _playlist;
    private MediaSource? _first;
    private MediaSource? _second;
    private IRandomAccessStream? _firstStream;
    private IRandomAccessStream? _secondStream;
    private Stretch _stretch;
    private bool _active;
    private bool _disposed;

    internal async Task OpenAsync(StorageFile? file, byte[]? embedded)
    {
        if (_disposed) return;
        VideoLoopTiming timing;
        if (embedded == null)
        {
            string path = file!.Path;
            timing = await Task.Run(() => VideoLoopTiming.Read(path));
        }
        else
        {
            var opened = await Task.Run(() => VideoLoopTiming.OpenEmbeddedAsync(embedded));
            if (_disposed)
            {
                TryRelease(opened.Stream.Dispose);
                return;
            }
            timing = opened.Timing;
            _firstStream = opened.Stream;
            _secondStream = _firstStream.CloneStream();
        }
        if (_disposed) return;

        _player = new MediaPlayer();
        _player.AutoPlay = false;
        _player.CommandManager.IsEnabled = false;
        _player.SystemMediaTransportControls.IsEnabled = false;
        _player.IsMuted = true;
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
        root.Children.Add(_element);

        // 直接 IsLoopingEnabled 会在末尾重新定位。两个独立媒体项让系统在当前项播放时预取下一项。
        if (embedded != null)
        {
            _first = MediaSource.CreateFromStream(_firstStream!, "video/mp4");
            _second = MediaSource.CreateFromStream(_secondStream!, "video/mp4");
        }
        else
        {
            _first = MediaSource.CreateFromStorageFile(file!);
            _second = MediaSource.CreateFromStorageFile(file!);
        }
        _playlist = timing.CreatePlaylist(_first, _second);
        _playlist.ItemFailed += OnItemFailed;
        _player.Source = _playlist;
        if (_active) _player.Play();
    }

    internal void SetStretch(Stretch stretch)
    {
        _stretch = stretch;
        if (_element != null) _element.Stretch = stretch;
    }

    internal void SetActive(bool active)
    {
        if (_disposed || _active == active) return;
        _active = active;
        if (_player == null) return;
        try
        {
            if (active) _player.Play();
            else _player.Pause();
        }
        catch (Exception error)
        {
            AppLog.Caught(error, "Changing wallpaper playback");
            Fail();
        }
    }

    private void OnOpened(MediaPlayer sender, object args) => _dispatcher.TryEnqueue(() =>
    {
        if (_disposed || _player == null) return;
        try
        {
            if (_player.PlaybackSession.NaturalVideoWidth == 0) Fail();
        }
        catch (Exception error)
        {
            AppLog.Caught(error, "Reading wallpaper video size");
            Fail();
        }
    });

    private void OnFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args) => _dispatcher.TryEnqueue(Fail);
    private void OnItemFailed(MediaPlaybackList sender, MediaPlaybackItemFailedEventArgs args) => _dispatcher.TryEnqueue(Fail);

    private void Fail()
    {
        if (!_disposed) reportError("VideoFailed");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_playlist != null) TryRelease(() => _playlist.ItemFailed -= OnItemFailed);
        if (_player != null)
        {
            TryRelease(() => _player.MediaFailed -= OnFailed);
            TryRelease(() => _player.MediaOpened -= OnOpened);
            TryRelease(() => _element?.SetMediaPlayer(null));
            TryRelease(_player.Dispose);
        }
        if (_first != null) TryRelease(_first.Dispose);
        if (_second != null) TryRelease(_second.Dispose);
        if (_firstStream != null) TryRelease(_firstStream.Dispose);
        if (_secondStream != null) TryRelease(_secondStream.Dispose);
        if (_element != null) TryRelease(() => root.Children.Remove(_element));
        _playlist = null;
        _player = null;
        _element = null;
        _first = null;
        _second = null;
        _firstStream = null;
        _secondStream = null;
    }

    private static void TryRelease(Action action)
    {
        try { action(); }
        catch (Exception error) { AppLog.Caught(error, "Closing wallpaper player"); }
    }
}

internal readonly record struct VideoLoopTiming(TimeSpan Start, TimeSpan Duration)
{
    internal MediaPlaybackList CreatePlaylist(MediaSource first, MediaSource second)
    {
        var list = new MediaPlaybackList
        {
            AutoRepeatEnabled = true,
            MaxPlayedItemsToKeepOpen = 2,
            MaxPrefetchTime = TimeSpan.FromSeconds(2)
        };
        list.Items.Add(CreateItem(first));
        list.Items.Add(CreateItem(second));
        return list;
    }

    private MediaPlaybackItem CreateItem(MediaSource source) => Duration > TimeSpan.Zero
        ? new MediaPlaybackItem(source, Start, Duration)
        : new MediaPlaybackItem(source);

    internal static async Task<(VideoLoopTiming Timing, IRandomAccessStream Stream)> OpenEmbeddedAsync(byte[] embedded)
    {
        var movie = Find(embedded, "moov"u8);
        var timing = movie.Length is > 0 and <= 4 * 1024 * 1024 - 8 ? ReadTiming(movie) : default;
        // Media Foundation reopens playlist items after the first pair. Use a cloneable
        // native stream with independent cursors over a single in-memory MP4.
        var stream = new InMemoryRandomAccessStream();
        try
        {
            if (await stream.WriteAsync(embedded.AsBuffer()) != embedded.Length) throw new EndOfStreamException();
            stream.Seek(0);
            return (timing, stream);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    // Windows 的 MP4 解码器可能在每轮开头为 B 帧重排保留一段无画面的时间。
    // 只处理能由单个编辑项、首个合成时间戳和未裁剪的等间距样本表交叉确认的延迟。
    internal static VideoLoopTiming Read(string path)
    {
        if (!path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) return default;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            Span<byte> header = stackalloc byte[8];
            for (int i = 0; i < 64 && stream.Position <= stream.Length - 8; i++)
            {
                stream.ReadExactly(header);
                int size = ReadInt(header);
                if (size < 8 || size - 8 > stream.Length - stream.Position) break;
                if (header[4..].SequenceEqual("moov"u8))
                {
                    if (size > 4 * 1024 * 1024) break;
                    var movie = GC.AllocateUninitializedArray<byte>(size - 8);
                    stream.ReadExactly(movie);
                    return ReadTiming(movie);
                }
                stream.Position += size - 8;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 可选元数据不可读时沿用系统默认时间线，文件错误由媒体播放器报告。
        }
        return default;
    }

    private static VideoLoopTiming ReadTiming(ReadOnlySpan<byte> movie)
    {
        var movieHeader = Find(movie, "mvhd"u8);
        var track = Find(movie, "trak"u8, videoOnly: true);
        var trackHeader = Find(track, "tkhd"u8);
        var media = Find(track, "mdia"u8);
        var header = Find(media, "mdhd"u8);
        var edits = Find(Find(track, "edts"u8), "elst"u8);
        var table = Find(Find(media, "minf"u8), "stbl"u8);
        var format = Find(table, "stsd"u8);
        var times = Find(table, "stts"u8);
        var offsets = Find(table, "ctts"u8);
        if (trackHeader.Length < 24 || trackHeader[0] != 0 ||
            !Find(movie, "mvex"u8).IsEmpty || format.Length < 16 || ReadInt(format[4..]) != 1 ||
            !format[12..16].SequenceEqual("avc1"u8) ||
            movieHeader.Length < 20 || movieHeader[0] != 0 || header.Length < 20 || header[0] != 0 ||
            edits.Length != 20 || ReadInt(edits) != 0 || ReadInt(edits[4..]) != 1 || ReadInt(edits[16..]) != 65536 ||
            times.Length != 16 || ReadInt(times) != 0 || ReadInt(times[4..]) != 1 ||
            offsets.Length < 24 || ReadInt(offsets) != 0 || ReadInt(offsets[4..]) * 8L != offsets.Length - 8)
            return default;

        int movieScale = ReadInt(movieHeader[12..]);
        int scale = ReadInt(header[12..]);
        int duration = ReadInt(header[16..]);
        int samples = ReadInt(times[8..]);
        int step = ReadInt(times[12..]);
        int delay = ReadInt(offsets[12..]);
        int editDuration = ReadInt(edits[8..]);
        if (movieScale <= 0 || scale <= 0 || samples <= 2 || step <= 0 || samples * (long)step != duration ||
            delay <= 0 || delay > scale / 4 || delay > 2L * step || delay % step != 0 ||
            ReadInt(edits[12..]) != delay || editDuration <= 0 || editDuration != ReadInt(trackHeader[20..]) ||
            editDuration > ReadInt(movieHeader[16..]) ||
            Math.Abs(editDuration * (long)scale - duration * (long)movieScale) >= scale)
            return default;

        long count = 0;
        for (int i = 8; i < offsets.Length; i += 8)
        {
            int run = ReadInt(offsets[i..]);
            int offset = ReadInt(offsets[(i + 4)..]);
            if (run < 1 || offset < 0 || offset % step != 0 || count + run > samples ||
                count * step + offset < delay || (count + run) * step + offset > (long)duration + delay)
                return default;
            count += run;
        }
        if (count != samples) return default;
        // 静音壁纸按视频轨的完整时长循环，避免等待比画面更长的音频尾段。
        return new(TimeSpan.FromTicks(delay * TimeSpan.TicksPerSecond / scale),
            TimeSpan.FromTicks(duration * TimeSpan.TicksPerSecond / scale));
    }

    // 只接受单一、完整且大小明确的 box。多个视频轨、分片或不认识的结构使用播放器默认起点。
    private static ReadOnlySpan<byte> Find(ReadOnlySpan<byte> data, ReadOnlySpan<byte> type, bool videoOnly = false)
    {
        ReadOnlySpan<byte> found = default;
        for (int i = 0; i < 256 && data.Length >= 8; i++)
        {
            int length = ReadInt(data);
            if (length < 8 || length > data.Length) return default;
            var payload = data[8..length];
            if (data[4..8].SequenceEqual(type) && (!videoOnly || IsVideo(payload)))
            {
                if (!found.IsEmpty) return default;
                found = payload;
            }
            data = data[length..];
        }
        return data.IsEmpty ? found : default;
    }

    private static bool IsVideo(ReadOnlySpan<byte> track)
    {
        var handler = Find(Find(track, "mdia"u8), "hdlr"u8);
        return handler.Length >= 12 && handler[8..12].SequenceEqual("vide"u8);
    }

    private static int ReadInt(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadInt32BigEndian(data);
}
