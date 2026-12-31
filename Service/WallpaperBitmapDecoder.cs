using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;

namespace WinExSpectrumTest.Service;

/// <summary>Completes native image decoding before handing a scene to the D3D12 worker.</summary>
internal static class WallpaperBitmapDecoder
{
    // Multiple monitors can restore large scenes simultaneously at startup.
    private static readonly SemaphoreSlim Readers = new(1, 1);

    internal static async Task<WallpaperScene> LoadAsync(string projectPath, CancellationToken token, bool allowDialect = true,
        WallpaperPropertySource? properties = null)
    {
        var scene = await LoadCandidateAsync(projectPath, token, allowDialect, properties).ConfigureAwait(false);
        ActivateProperties(scene, token);
        return scene;
    }

    // A candidate must never take over the active renderer's property stream
    // until the caller has accepted its resource and input requirements.
    internal static async Task<WallpaperScene> LoadCandidateAsync(string projectPath, CancellationToken token,
        bool allowDialect, WallpaperPropertySource? properties, bool shareImagePrograms = true,
        WallpaperSceneCapacity? capacity = null)
    {
        // A rebuild can land between two cache hits, during worker compilation
        // or while decoding images. Retry the whole plan once, never one pass.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            await Readers.WaitAsync(token).ConfigureAwait(false);
            int generation = WallpaperDialectCompiler.Generation;
            try
            {
                var scene = await LoadOnceAsync(projectPath, token, allowDialect, properties, shareImagePrograms,
                    capacity).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!allowDialect || generation == WallpaperDialectCompiler.Generation)
                {
                    return scene with { DialectGeneration = generation };
                }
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
    internal static WallpaperScene ConsumePrepared(ref WallpaperScene? prepared, string projectPath, CancellationToken token,
        WallpaperPropertySource? properties = null)
    {
        var scene = Interlocked.Exchange(ref prepared, null);
        token.ThrowIfCancellationRequested();
        if (scene != null && scene.DialectGeneration == WallpaperDialectCompiler.Generation) return scene;
        return LoadCandidateAsync(projectPath, token, true, properties).GetAwaiter().GetResult();
    }

    internal static void ActivateProperties(WallpaperScene scene, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (scene.PropertyPlan is { } plan && !plan.Source.Attach(plan, token))
            throw new InvalidDataException("Scene properties changed during loading.");
    }

    internal static bool CompatiblePlan(WallpaperScene source, WallpaperScene candidate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (source.Ir is not { } original || candidate.Ir is not { } current ||
            candidate.EmbeddedVideo != null || candidate.NeedsScriptAudio != source.NeedsScriptAudio ||
            candidate.NeedsScriptMedia != source.NeedsScriptMedia ||
            candidate.NeedsScriptThumbnail != source.NeedsScriptThumbnail ||
            candidate.NeedsMediaTexture != source.NeedsMediaTexture ||
            candidate.NeedsScriptInput != source.NeedsScriptInput ||
            candidate.Width != source.Width || candidate.Height != source.Height ||
            original.Entry != current.Entry || original.ContainerVersion != current.ContainerVersion ||
            !SameDeclaration(original.Declaration, current.Declaration) ||
            !SameDeclaration(original.Properties, current.Properties) ||
            candidate.DialectGeneration != source.DialectGeneration ||
            candidate.DialectGeneration != WallpaperDialectCompiler.Generation) return false;
        token.ThrowIfCancellationRequested();
        return source.PropertyPlan?.Source == candidate.PropertyPlan?.Source;
    }

    internal static bool TryAdoptNativePlan(WallpaperScene source, WallpaperScene candidate, CancellationToken token)
    {
        if (!CompatiblePlan(source, candidate, token)) return false;
        if (source.PropertyPlan is not { } prior) return candidate.PropertyPlan == null;
        return candidate.PropertyPlan is { } plan && prior.Source.Attach(plan, token, prior);
    }

    private static bool SameDeclaration(JsonElement first, JsonElement second) =>
        first.ValueKind == JsonValueKind.Undefined || second.ValueKind == JsonValueKind.Undefined
            ? first.ValueKind == second.ValueKind
            : JsonElement.DeepEquals(first, second);

    private static async Task<WallpaperScene> LoadOnceAsync(string projectPath, CancellationToken token, bool allowDialect,
        WallpaperPropertySource? properties, bool shareImagePrograms, WallpaperSceneCapacity? capacity)
    {
        // The parser needs the exact retained byte count before admitting the next
        // image. Bridge asynchronous WinRT on one dedicated loader thread only.
        var scene = await Task.Factory.StartNew(
            () => WallpaperScene.Load(projectPath, token,
                static (source, ct) => DecodeAsync(source, ct).GetAwaiter().GetResult(), allowDialect, properties,
                shareImagePrograms, capacity),
            token, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
        var textures = new Dictionary<WallpaperPixels, WallpaperPixels>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < scene.Layers.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var layer = scene.Layers[i];
            var pixels = await DecodeSharedAsync(layer.Pixels).ConfigureAwait(false);
            int retained = 0;
            for (int j = 0; j < layer.Passes.Length; j++)
            {
                var pass = layer.Passes[j];
                if (scene.TargetPlan?.Added(pass) != true)
                    layer.Passes[j] = await DecodeEffectAsync(pass).ConfigureAwait(false);
                if (layer.BasePasses is { } original && retained < original.Length &&
                    ReferenceEquals(original[retained], pass))
                    original[retained++] = layer.Passes[j];
            }
            if (layer.BasePasses != null && retained != layer.BasePasses.Length)
                throw new InvalidDataException("Invalid optional pass order.");
            var particle = layer.Particle;
            if (particle != null && !ReferenceEquals(particle.Pixels, pixels))
                particle = particle with { Pixels = pixels };
            scene.Layers[i] = layer with { Pixels = pixels, Particle = particle };
        }
        if (scene.DynamicPlan is { } plan)
        {
            for (int i = 0; i < plan.Templates.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var template = plan.Templates[i];
                plan.Templates[i] = template with
                {
                    Pixels = await DecodeSharedAsync(template.Pixels).ConfigureAwait(false),
                    Shader = template.Shader == null ? null :
                        (WallpaperDialect)await DecodePassAsync(template.Shader).ConfigureAwait(false),
                    Opacity = template.Opacity == null ? null :
                        (WallpaperOpacity)await DecodePassAsync(template.Opacity).ConfigureAwait(false)
                };
            }
        }
        // Decode additions last. A bad optional mask or excessive aligned
        // upload footprint cannot invalidate the original decoded graph.
        if (scene.TargetPlan is { } targets)
        {
            try
            {
                foreach (var layer in scene.Layers)
                {
                    token.ThrowIfCancellationRequested();
                    for (int j = 0; j < layer.Passes.Length; j++)
                    {
                        var pass = layer.Passes[j];
                        if (!targets.Added(pass)) continue;
                        var decoded = await DecodeEffectAsync(pass).ConfigureAwait(false);
                        layer.Passes[j] = decoded;
                        // A late alias can be part of the preserved stack too.
                        // Both draws must use the same decoded inputs and keep
                        // the identity used to price their common local work.
                        if (layer.BasePasses is { } original && !ReferenceEquals(pass, decoded))
                            for (int k = 0; k < original.Length; k++)
                                if (ReferenceEquals(original[k], pass)) original[k] = decoded;
                    }
                }
                scene.ValidateUploads(token);
                return scene;
            }
            catch (Exception error) when (!scene.Expanded && error is (InvalidDataException or IOException or ArgumentException or
                NotSupportedException or System.Runtime.InteropServices.COMException))
            {
                scene = scene.WithoutTargetAliases();
            }
        }
        if (scene.EmbeddedVideo == null) scene.ValidateUploads(token);
        return scene;

        async ValueTask<WallpaperPass> DecodeEffectAsync(WallpaperPass pass)
        {
            if (pass is not WallpaperSequence sequence) return await DecodePassAsync(pass).ConfigureAwait(false);
            for (int k = 0; k < sequence.Operators.Length; k++)
                sequence.Operators[k] = await DecodePassAsync(sequence.Operators[k]).ConfigureAwait(false);
            return pass;
        }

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

    internal static async Task<WallpaperPixels> DecodeAsync(WallpaperPixels source, CancellationToken token,
        (int Width, int Height)? downscale = null)
    {
        using var memory = new MemoryStream(source.Data, writable: false);
        using var stream = memory.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
        // Verify the embedded image agrees with the parser's logical pixel budget
        // before letting Windows allocate its decompressed buffer.
        if (decoder.FrameCount != 1 || decoder.PixelWidth != source.Width || decoder.PixelHeight != source.Height
            || decoder.PixelWidth is 0 or > 16384 || decoder.PixelHeight is 0 or > 16384)
            throw new InvalidDataException("Wallpaper texture dimensions do not match its image.");
        var transform = new BitmapTransform();
        if (downscale is { } target)
        {
            if (target.Width <= 0 || target.Height <= 0 || target.Width > source.Width || target.Height > source.Height)
                throw new InvalidDataException();
            transform.ScaledWidth = (uint)target.Width;
            transform.ScaledHeight = (uint)target.Height;
            transform.InterpolationMode = BitmapInterpolationMode.Fant;
            source = source with
            {
                Width = target.Width, Height = target.Height,
                StoredWidth = target.Width, StoredHeight = target.Height
            };
        }
        var alpha = source.StraightAlpha ? BitmapAlphaMode.Straight : BitmapAlphaMode.Premultiplied;
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, alpha,
            transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage)
            .AsTask(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        byte[] data = pixels.DetachPixelData();
        if (data.Length != (long)source.Width * source.Height * 4) throw new InvalidDataException();
        return source with { Data = data, Encoded = false };
    }
}
