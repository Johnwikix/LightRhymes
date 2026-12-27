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

    internal static async Task<WallpaperScene> LoadAsync(string projectPath, CancellationToken token, bool allowDialect = true)
    {
        // A rebuild can land between two cache hits, during worker compilation
        // or while decoding images. Retry the whole plan once, never one pass.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            await Readers.WaitAsync(token).ConfigureAwait(false);
            int generation = WallpaperDialectCompiler.Generation;
            try
            {
                var scene = await LoadOnceAsync(projectPath, token, allowDialect).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!allowDialect || generation == WallpaperDialectCompiler.Generation)
                    return scene with { DialectGeneration = generation };
            }
            catch (WallpaperDialectCompiler.StaleGenerationException) when (allowDialect) { }
            catch (WallpaperSceneUnsupportedException) when (allowDialect && generation != WallpaperDialectCompiler.Generation)
            {
                // A scene made entirely of translated passes may have no native fallback.
            }
            finally { Readers.Release(); }
        }
        token.ThrowIfCancellationRequested();
        throw new InvalidOperationException("Wallpaper shader cache changed repeatedly while loading.");
    }

    // Called only by the renderer factory on its worker. A host created after
    // a rebuild starts at the latest generation and won't see the old event.
    internal static WallpaperScene ConsumePrepared(ref WallpaperScene? prepared, string projectPath, CancellationToken token)
    {
        var scene = Interlocked.Exchange(ref prepared, null);
        token.ThrowIfCancellationRequested();
        if (scene != null && scene.DialectGeneration == WallpaperDialectCompiler.Generation) return scene;
        return LoadAsync(projectPath, token).GetAwaiter().GetResult();
    }

    private static async Task<WallpaperScene> LoadOnceAsync(string projectPath, CancellationToken token, bool allowDialect)
    {
        // The parser needs the exact retained byte count before admitting the next
        // image. Bridge asynchronous WinRT on one dedicated loader thread only.
        var scene = await Task.Factory.StartNew(
            () => WallpaperScene.Load(projectPath, token,
                static (source, ct) => DecodeAsync(source, ct).GetAwaiter().GetResult(), allowDialect),
            token, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
        var textures = new Dictionary<WallpaperPixels, WallpaperPixels>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < scene.Layers.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var layer = scene.Layers[i];
            var pixels = await DecodeSharedAsync(layer.Pixels).ConfigureAwait(false);
            for (int j = 0; j < layer.Passes.Length; j++)
            {
                var pass = layer.Passes[j];
                if (pass is WallpaperSequence sequence)
                {
                    for (int k = 0; k < sequence.Operators.Length; k++)
                        sequence.Operators[k] = await DecodePassAsync(sequence.Operators[k]).ConfigureAwait(false);
                }
                else layer.Passes[j] = await DecodePassAsync(pass).ConfigureAwait(false);
            }
            var particle = layer.Particle;
            if (particle != null && !ReferenceEquals(particle.Pixels, pixels))
                particle = particle with { Pixels = pixels };
            scene.Layers[i] = layer with { Pixels = pixels, Particle = particle };
        }
        if (scene.EmbeddedVideo == null) scene.ValidateUploads(token);
        return scene;

        async ValueTask<WallpaperPass> DecodePassAsync(WallpaperPass pass)
        {
            if (pass is WallpaperDialect shader)
            {
                for (int slot = 0; slot < shader.Textures.Length; slot++)
                    if (shader.Textures[slot] is { Encoded: true } input)
                        shader.Textures[slot] = await DecodeSharedAsync(input).ConfigureAwait(false);
                if (shader.NativeFallback is { } fallback)
                    pass = shader with { NativeFallback = await DecodePassAsync(fallback).ConfigureAwait(false) };
            }
            if (pass is WallpaperBlend blend && (blend.Overlay?.Encoded == true || blend.Gradient?.Encoded == true))
                pass = blend with
                {
                    Overlay = blend.Overlay == null ? null : await DecodeSharedAsync(blend.Overlay).ConfigureAwait(false),
                    Gradient = blend.Gradient == null ? null : await DecodeSharedAsync(blend.Gradient).ConfigureAwait(false)
                };
            if (pass.Mask?.Encoded != true && pass.TimeOffset?.Encoded != true &&
                pass.OpacityMask?.Encoded != true) return pass;
            return pass with
            {
                Mask = pass.Mask == null ? null : await DecodeSharedAsync(pass.Mask).ConfigureAwait(false),
                TimeOffset = pass.TimeOffset == null ? null : await DecodeSharedAsync(pass.TimeOffset).ConfigureAwait(false),
                OpacityMask = pass.OpacityMask == null ? null : await DecodeSharedAsync(pass.OpacityMask).ConfigureAwait(false)
            };
        }

        async ValueTask<WallpaperPixels> DecodeSharedAsync(WallpaperPixels source)
        {
            if (!source.Encoded) return source;
            if (textures.TryGetValue(source, out var decoded)) return decoded;
            decoded = await DecodeAsync(source, token).ConfigureAwait(false);
            textures.Add(source, decoded);
            return decoded;
        }
    }

    private static async Task<WallpaperPixels> DecodeAsync(WallpaperPixels source, CancellationToken token)
    {
        using var memory = new MemoryStream(source.Data, writable: false);
        using var stream = memory.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
        // Verify the embedded image agrees with the parser's logical pixel budget
        // before letting Windows allocate its decompressed buffer.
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
