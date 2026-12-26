using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;

namespace WinExSpectrumTest.Service;

/// <summary>Completes native image decoding before handing a scene to the D3D12 worker.</summary>
internal static class WallpaperBitmapDecoder
{
    // Multiple monitors can restore large scenes simultaneously at startup.
    private static readonly SemaphoreSlim Readers = new(1, 1);

    internal static async Task<WallpaperScene> LoadAsync(string projectPath, CancellationToken token)
    {
        await Readers.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var scene = await Task.Run(() => WallpaperScene.Load(projectPath, token), token).ConfigureAwait(false);
            var textures = new Dictionary<WallpaperPixels, WallpaperPixels>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < scene.Layers.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var layer = scene.Layers[i];
                var pixels = await DecodeSharedAsync(layer.Pixels).ConfigureAwait(false);
                for (int j = 0; j < layer.Passes.Length; j++)
                {
                    var pass = layer.Passes[j];
                    layer.Passes[j] = pass with
                    {
                        Mask = pass.Mask == null ? null : await DecodeSharedAsync(pass.Mask).ConfigureAwait(false),
                        TimeOffset = pass.TimeOffset == null ? null : await DecodeSharedAsync(pass.TimeOffset).ConfigureAwait(false),
                        OpacityMask = pass.OpacityMask == null ? null : await DecodeSharedAsync(pass.OpacityMask).ConfigureAwait(false)
                    };
                }
                var particle = layer.Particle;
                if (particle != null && !ReferenceEquals(particle.Pixels, pixels))
                    particle = particle with { Pixels = pixels };
                scene.Layers[i] = layer with { Pixels = pixels, Particle = particle };
            }
            return scene.WithDecodedPixels(token);

            async ValueTask<WallpaperPixels> DecodeSharedAsync(WallpaperPixels source)
            {
                if (!source.Encoded) return source;
                if (textures.TryGetValue(source, out var decoded)) return decoded;
                decoded = await DecodeAsync(source, token).ConfigureAwait(false);
                textures.Add(source, decoded);
                return decoded;
            }
        }
        finally { Readers.Release(); }
    }

    private static async Task<WallpaperPixels> DecodeAsync(WallpaperPixels source, CancellationToken token)
    {
        using var memory = new MemoryStream(source.Data, writable: false);
        using var stream = memory.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
        // The parser reserved the scene's pixel budget using the TEX header. Verify the
        // embedded image agrees before letting Windows allocate its decompressed buffer.
        if (decoder.FrameCount != 1 || decoder.PixelWidth != source.Width || decoder.PixelHeight != source.Height
            || decoder.PixelWidth is 0 or > 16384 || decoder.PixelHeight is 0 or > 16384)
            throw new InvalidDataException("Wallpaper texture dimensions do not match its image.");
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage)
            .AsTask(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        byte[] data = pixels.DetachPixelData();
        if (data.Length != (long)source.Width * source.Height * 4) throw new InvalidDataException();
        return source with { Data = data, Encoded = false };
    }
}
