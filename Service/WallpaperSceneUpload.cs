using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace WinExSpectrumTest.Service;

// A single 2D subresource uploaded at offset zero. Count the whole staging buffer
// allocated by the renderer, including padding on the last row.
internal readonly record struct WallpaperUploadLayout(int RowBytes, int Rows, uint Pitch)
{
    internal const long ByteLimit = 256L * 1024 * 1024;
    internal long Bytes => (long)Pitch * Rows;

    // Repeated sprites and glyphs reuse their source descriptor. The logical
    // layer list never expands the GPU's source or intermediate texture pools.
    internal static int ImageCapacity(int layers) =>
        Math.Min(layers, WallpaperScene.SourceLimit) + WallpaperTargetPool.Capacity * 3 + 8;

    internal static WallpaperUploadLayout For(WallpaperPixels pixels)
    {
        int width = pixels.StoredWidth, height = pixels.StoredHeight;
        if (pixels.Encoded || pixels.Width is <= 0 or > 16384 || pixels.Height is <= 0 or > 16384 ||
            width <= 0 || height <= 0 || pixels.X < 0 || pixels.Y < 0 || pixels.X > pixels.Width - width ||
            pixels.Y > pixels.Height - height)
            throw new InvalidDataException("Invalid wallpaper texture extent.");

        // BC1/BC4 and BC3 use 8 and 16 bytes per 4x4 block. The footprint still uses
        // the texel dimensions, but staging pitch and row count use blocks.
        bool blocks = pixels.BlockCompressed;
        if (pixels.AlphaBlocks && (!blocks || !pixels.StraightAlpha || pixels.BlockBytes != 8 ||
            pixels.TextureFormat != 4 || (pixels.TextureFlags >> 20 & 15) != 8 || pixels.Channels != 4))
            throw new InvalidDataException("Invalid alpha block layout.");
        if (blocks && (pixels.BlockBytes is not (8 or 16) ||
            (pixels.StraightAlpha || pixels.OpaqueBlocks ? pixels.Atlas != null : pixels.Atlas == null || pixels.BlockBytes != 8) ||
            width != pixels.Width || height != pixels.Height || (width | height) % 4 != 0))
            throw new InvalidDataException("Invalid block-compressed texture extent.");
        if (!blocks && pixels.Channels is not (1 or 2 or 4))
            throw new InvalidDataException("Unsupported wallpaper texture format.");
        int rowBytes = blocks ? width / 4 * pixels.BlockBytes : width * pixels.Channels;
        int rows = blocks ? height / 4 : height;
        if (pixels.Video is { } clip)
        {
            if (clip.Width != width || clip.Height != height || width != pixels.Width || height != pixels.Height ||
                pixels.Channels != 4 || blocks || pixels.Data.Length != 0 || pixels.Atlas != null || pixels.Stream != null)
                throw new InvalidDataException("Unexpected wallpaper video layout.");
        }
        else if (pixels.Data.Length != rowBytes * rows)
            throw new InvalidDataException("Unexpected wallpaper texture length.");
        return new(rowBytes, rows, (uint)((rowBytes + 255) & ~255));
    }
}

internal sealed partial record WallpaperScene
{
    // Admission runs after decoding, cropping and graph lowering. This is the
    // first point where shared inputs have their final upload identity and size.
    internal void ValidateUploads(CancellationToken cancellation)
    {
        var seen = new HashSet<WallpaperPixels>(ReferenceEqualityComparer.Instance);
        long remaining = WallpaperUploadLayout.ByteLimit;
        int capacity = ImageCapacity;
        WallpaperStreamPlan.Budget streaming = default;
        int? sourceId;
        foreach (var layer in Layers)
        {
            cancellation.ThrowIfCancellationRequested();
            sourceId = layer.SourceId;
            Admit(layer.Pixels);
            Admit(layer.Lighting?.Mask);
            Admit(layer.Lighting?.ReflectionNormal);
            if (layer.Particle is { Refract: true } particle) Admit(particle.Normal);
            foreach (var pass in layer.Passes)
            {
                if (pass is WallpaperSequence sequence)
                {
                    foreach (var op in sequence.Operators) AdmitPass(op);
                }
                else AdmitPass(pass);
            }
        }
        if (DynamicPlan != null)
        {
            foreach (var template in DynamicPlan.Templates)
            {
                cancellation.ThrowIfCancellationRequested();
                sourceId = template.SourceId;
                Admit(template.Pixels);
                Admit(template.Opacity?.Mask);
                if (template.Shader != null) AdmitPass(template.Shader);
            }
        }

        foreach (var mesh in Meshes)
        {
            cancellation.ThrowIfCancellationRequested();
            sourceId = mesh.SourceId;
            foreach (var part in mesh.Parts)
                foreach (var pixels in part.Material.Textures) Admit(pixels);
        }
        foreach (var light in Lights)
        {
            sourceId = null;
            Admit(light.Cookie);
        }

        void AdmitPass(WallpaperPass pass)
        {
            Admit(pass.Mask);
            Admit(pass.TimeOffset);
            Admit(pass.OpacityMask);
            if (pass is WallpaperDialect shader)
            {
                foreach (var texture in shader.Textures) Admit(texture);
                if (shader.NativeFallback is { } fallback) AdmitPass(fallback);
            }
            if (pass is WallpaperBlend blend)
            {
                Admit(blend.Overlay);
                Admit(blend.Gradient);
            }
        }

        void Admit(WallpaperPixels? pixels)
        {
            if (pixels == null || !seen.Add(pixels)) return;
            remaining -= WallpaperUploadLayout.For(pixels).Bytes;
            if (pixels.GlyphCoverage && NeedsWideGlyphs) remaining -= WallpaperGlyphs.StagingBytes;
            if (remaining < 0) throw UploadLimit(sourceId, "Texture uploads exceed 256 MiB after row alignment.");
            if (seen.Count > capacity) throw UploadLimit(sourceId, "Texture descriptor limit exceeded.");
            if (pixels.Stream == null) return;
            if (!streaming.TryReserve(pixels.Stream))
                throw UploadLimit(sourceId, "Combined atlas staging or bandwidth budget exceeded.");
        }
    }

    // A clone may bind a source, an opacity mask and three private shader textures.
    internal int ImageCapacity => WallpaperUploadLayout.ImageCapacity(Layers.Length) +
        5 * (DynamicPlan?.Templates.Length ?? 0) + (Meshes.Length != 0 || Array.Exists(Lights, static l => l.Cookie != null) ||
            Array.Exists(Layers, static layer => layer.Lighting is { Mask: not null } or { ReflectionNormal: not null })
            ? WallpaperMesh.MaxTextures : 0);

    private WallpaperSceneUnsupportedException UploadLimit(int? sourceId, string reason)
    {
        // Keep the cause of rejection even if earlier diagnostics filled the list.
        int kept = Math.Min(WallpaperSceneUnsupportedException.DiagnosticLimit - 1, Diagnostics.Length);
        var diagnostics = new WallpaperDiagnostic[kept + 1];
        Diagnostics.AsSpan(0, kept).CopyTo(diagnostics);
        diagnostics[kept] = new(-1, -1, "", WallpaperSceneLimitations.Budget, reason, -1,
            sourceId, WallpaperDiagnosticStage.Lowering);
        return new(diagnostics, OmittedDiagnostics + Diagnostics.Length - kept, reason);
    }
}
