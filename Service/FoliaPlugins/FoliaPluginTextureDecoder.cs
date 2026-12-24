using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace WinExSpectrumTest.Service.FoliaPlugins;

/// <summary>Decodes static plugin textures off the UI thread into straight-alpha RGBA8 with a bounded LRU cache.</summary>
internal sealed class FoliaPluginTextureDecoder
{
    internal const int MaxDimension = 2048;
    internal const long MaxCacheBytes = 128L * 1024 * 1024;
    internal const long MaxPerPluginDecodedBytes = 64L * 1024 * 1024;

    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> _lru = new();
    private long _totalBytes;

    private sealed record CacheEntry(string Key, FoliaPluginDecodedTexture Texture);

    internal async Task<FoliaPluginDecodedTexture?> DecodeAsync(
        string cacheKey,
        byte[] rawBytes,
        CancellationToken token)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(cacheKey, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Texture.Retain();
            }
        }

        token.ThrowIfCancellationRequested();
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(rawBytes);
            await writer.StoreAsync().AsTask(token).ConfigureAwait(false);
            await writer.FlushAsync().AsTask(token).ConfigureAwait(false);
            writer.DetachStream();
        }
        stream.Seek(0);

        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
        if (decoder.FrameCount > 1)
            throw new InvalidDataException("Animated or multi-frame textures are not supported.");

        uint width = decoder.PixelWidth;
        uint height = decoder.PixelHeight;
        if (width == 0 || height == 0 || width > MaxDimension || height > MaxDimension)
            throw new InvalidDataException($"Texture dimensions {width}x{height} exceed limit ({MaxDimension}x{MaxDimension}).");

        // Decode as straight-alpha RGBA8 so HLSL/D3D12 SRV sampling never double-premultiplies alpha.
        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Rgba8,
            BitmapAlphaMode.Straight,
            new BitmapTransform(),
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask(token).ConfigureAwait(false);

        byte[] pixels = pixelData.DetachPixelData();
        long expected = (long)width * height * 4;
        if (pixels.Length != expected)
            throw new InvalidDataException("Decoded texture byte length mismatch.");

        var texture = new FoliaPluginDecodedTexture(cacheKey, (int)width, (int)height, pixels);
        lock (_gate)
        {
            if (_entries.TryGetValue(cacheKey, out var existing))
            {
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                return existing.Value.Texture.Retain();
            }
            var node = _lru.AddFirst(new CacheEntry(cacheKey, texture));
            _entries[cacheKey] = node;
            _totalBytes += texture.ByteSize;
            EvictIfNeededLocked();
            return texture.Retain();
        }
    }

    private void EvictIfNeededLocked()
    {
        var current = _lru.Last;
        while (_totalBytes > MaxCacheBytes && current != null)
        {
            var prev = current.Previous;
            // Evict the cache's reference only; active definitions/scenes keep their own managed reference alive until released.
            _lru.Remove(current);
            _entries.Remove(current.Value.Key);
            _totalBytes -= current.Value.Texture.ByteSize;
            current.Value.Texture.Dispose();
            current = prev;
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            foreach (var entry in _lru)
                entry.Texture.Dispose();
            _lru.Clear();
            _entries.Clear();
            _totalBytes = 0;
        }
    }
}
