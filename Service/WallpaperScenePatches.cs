using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace WinExSpectrumTest.Service;

internal sealed record WallpaperPatch(int Left, int Top, int Right, int Bottom, int Taps)
{
    internal int Area => (Right - Left) * (Bottom - Top);
    internal long Reads => (long)Area * (Taps + 1); // Include the source side of the boxed copy.
}

internal sealed partial record WallpaperScene
{
    internal static int PatchLastRead(WallpaperPass[] passes, int first)
    {
        int next = first;
        while (next < passes.Length && passes[next].Patch != null) next++;
        if (next == passes.Length) throw new InvalidDataException("Patches require a full terminal.");
        return next - first + passes[next].Graph!.Resources[0].LastRead;
    }

    private sealed partial class Loader
    {
        private bool _deferPulses, _retryingPulses;
        private List<WallpaperObjectIr>? _pulseRetries;
        private int _maskScanBudget = LocalSampleLimit;
        private Dictionary<WallpaperPixels, WallpaperPixels>? _decodedMasks;

        private bool CanRetryPulses(WallpaperEffectIr[] effects)
        {
            if (effects.Length is < 2 or > 12 || _dynamicRequested || _sceneHasScripts || _hasMeshes ||
                _pulseRetries?.Count >= 8 || _maskScanBudget <= 0) return false;
            foreach (var effect in effects)
                if (Switchable(effect) || effect.Graph is not { History: null, Feedback.Length: 0,
                    Steps: [{ Shader: "effects/pulse" }] }) return false;
            return true;
        }

        private static bool PatchPulse(WallpaperPass pass) =>
            pass is WallpaperPulse { Mask: not null, Mode: 9, Alpha: false, Color: true, Visibility: null,
                TerminalMask: false, OpacityMask: null, Graph: { History: null, Feedback.Length: 0,
                    Steps: [{ Inputs: [{ Kind: WallpaperInputKind.Resource, Slot: 0, Resource: 0 }] }] } };

        // Replay only after established effects, including optional blurs, have
        // had their turn. Never expose a partial capture or alter a failed trial.
        private bool TryPulsePatches(List<WallpaperLayer> layers, int index)
        {
            var capture = layers[index];
            if (FitsWithCandidate(layers, null))
            {
                layers[index] = capture with { RecoveredCapture = true };
                return true;
            }
            if (capture is not { Source: WallpaperLayerSource.Compose or WallpaperLayerSource.Fullscreen,
                MaterializeSource: true, ReadBackdrop: false, ColorBlendMode: 0, ImageDepth.Enabled: false,
                Skin: null, Rig: null, Lighting: null, Quad: null, Passes.Length: >= 2 } ||
                _storageRetries != null || _textStorageRetries != null || _projectionRetries != null) return false;
            try
            {
                int w = capture.EffectWidth, h = capture.EffectHeight;
                var trial = new List<WallpaperLayer>(layers);
                var passes = ReusePulseProgram(capture.Passes) ?? (WallpaperPass[])capture.Passes.Clone();
                for (int i = 0; i < passes.Length - 1; i++)
                {
                    var shader = passes[i] as WallpaperDialect;
                    var pulse = (WallpaperPulse)(shader?.NativeFallback ?? passes[i]);
                    int taps = shader?.Samples ?? (pulse.NoiseAmount > 0 ? 3 : 2);
                    if (FindPatch(pulse.Mask!, w, h, taps, out var pixels) is not { } patch) continue;
                    pulse = pulse with { Mask = pixels };
                    if (shader == null) passes[i] = pulse with { Patch = patch };
                    else
                    {
                        shader.Textures[2] = pixels;
                        passes[i] = shader with { Patch = patch, NativeFallback = pulse };
                    }
                }
                trial[index] = capture with { Passes = passes, RecoveredCapture = true };
                if (!FitsWithCandidate(trial, null))
                {
                    // A prior wave can use the same local update. The legacy
                    // perspective marker comes only from a complete SSA match:
                    // source(uv + displacement * mask.r). Require opaque input
                    // through the preceding alpha-preserving pulse as well.
                    bool found = false;
                    for (int j = 0; j < index; j++)
                    {
                        if (TryClipWave(trial[j]) is not { } wave) continue;
                        trial[j] = wave;
                        if (!FitsWithCandidate(trial, null)) continue;
                        found = true;
                        break;
                    }
                    if (!found) return false;
                }
                for (int j = 0; j <= index; j++) layers[j] = trial[j];
                return true;
            }
            catch (Exception ex) when (IsDeclarationError(ex) || ex is COMException)
            {
                return false;
            }
        }

        // All stages must match the same recognized color-only shader.
        // Saturation preserves premultiplication through the RGBA8 chain,
        // so a zero mask also preserves the stored channels outside the box.
        private WallpaperPass[]? ReusePulseProgram(WallpaperPass[] passes)
        {
            if (_imagePrograms == null || _imagePrograms.Count == 0) return null;
            var checkpoint = TextureCheckpoint();
            try
            {
                var result = new WallpaperPass[passes.Length];
                WallpaperImageProgram? program = null;
                for (int i = 0; i < passes.Length; i++)
                {
                    var pulse = passes[i];
                    var graph = pulse.Graph!;
                    var step = graph.Steps[0];
                    bool terminal = i == passes.Length - 1;
                    if (!_upgrades.TryGetValue(graph, out var effect) ||
                        TryDialect(effect, step, native: pulse) is not
                        { NativeFallback: WallpaperPulse native, HasDynamicInputs: false,
                            Samples: 3, Instructions: [.., { Op: WallpaperOpcode.Saturate }] } shader ||
                        (!terminal && !native.SinePhase) || terminal && NativeReads(native) < shader.Samples ||
                        TextureCheckpoint() != checkpoint) return null;
                    program ??= _imagePrograms.Find(shaderProgram => shaderProgram.Matches(shader));
                    if (program == null || !program.Matches(shader)) return null;
                    result[i] = shader with { Graph = graph, Reservation = program,
                        ReplacesNativeKernel = terminal };
                }
                return result;
            }
            finally
            {
                ReleaseTextures(checkpoint);
            }
        }

        private WallpaperLayer? TryClipWave(WallpaperLayer layer)
        {
            if (layer is not { Source: WallpaperLayerSource.Image, Rig: null, Skin: null, Lighting: null,
                Quad: null, Text: null, Particle: null, ImageDepth.Enabled: false, Scripts.Length: 0,
                Pixels: { Encoded: false, Channels: 4, BlockCompressed: false, Atlas: null, Video: null,
                    Stream: null, MipSource: null } image,
                Passes: [WallpaperDialect { NativeFallback: WallpaperPulse { SinePhase: true, Alpha: false },
                    Visibility: null, HasDynamicInputs: false, Graph.Steps.Length: 1 },
                    WallpaperDialect { NativeFallback: WallpaperWaves { LegacyPerspective: not null, Mask: { } mask } native,
                        HasDynamicInputs: false, Visibility: null, TerminalMask: false, Patch: null, Samples: 2,
                        Graph: { History: null, Feedback.Length: 0, Steps: [{ Inputs:
                            [{ Kind: WallpaperInputKind.Resource, Slot: 0, Resource: 0 }] }] } } shader, _, _, ..] } ||
                image.StoredWidth != image.Width || image.StoredHeight != image.Height || NativeReads(native) != 2 ||
                !ReferenceEquals(shader.Textures[1], mask) || layer.Passes[2].Patch != null ||
                image.Data.Length != (long)image.Width * image.Height * 4 ||
                !SpendScan(image.Width, image.Height)) return null;
            for (int i = 3; i < image.Data.Length; i += 4)
            {
                if ((i & 0x3FFFF) == 3) cancellation.ThrowIfCancellationRequested();
                if (image.Data[i] != 255) return null;
            }
            if (FindPatch(mask, image.Width, image.Height, shader.Samples, out var pixels) is not { } patch)
                return null;
            var textures = (WallpaperPixels?[])shader.Textures.Clone();
            textures[1] = pixels;
            var ops = (WallpaperPass[])layer.Passes.Clone();
            ops[1] = shader with { Patch = patch, Textures = textures, NativeFallback = native with { Mask = pixels } };
            return layer with { Passes = ops };
        }

        private bool SpendScan(int width, int height)
        {
            cancellation.ThrowIfCancellationRequested();
            long area = (long)width * height;
            if (area > _maskScanBudget) return false;
            _maskScanBudget -= (int)area;
            return true;
        }

        private WallpaperPatch? FindPatch(WallpaperPixels mask, int width, int height, int taps,
            out WallpaperPixels pixels)
        {
            pixels = mask;
            if (mask is not { Channels: 1 or 4, BlockCompressed: false, Atlas: null, Video: null, Stream: null,
                    MipSource: null, StraightAlpha: false, Media: WallpaperMediaSlot.None } ||
                mask.Width != mask.StoredWidth || mask.Height != mask.StoredHeight ||
                width > 4096 || height > 4096 || !SpendScan(mask.Width, mask.Height)) return null;
            if (mask.Encoded && decode != null)
            {
                _decodedMasks ??= new(ReferenceEqualityComparer.Instance);
                if (!_decodedMasks.TryGetValue(mask, out var decoded))
                {
                    decoded = decode(mask, cancellation);
                    _decodedMasks.Add(mask, decoded);
                }
                pixels = decoded;
            }
            int w = mask.Width, h = mask.Height;
            int stride = pixels.Channels;
            if (pixels.Encoded || stride != mask.Channels || pixels.Data.Length != (long)w * h * stride) return null;
            int left = w, right = 0, top = h, bottom = 0;
            for (int y = 0; y < h; y++)
            {
                cancellation.ThrowIfCancellationRequested();
                for (int x = 0, offset = y * w * stride + (stride == 4 ? 2 : 0); x < w; x++, offset += stride)
                {
                    if (pixels.Data[offset] == 0) continue;
                    left = Math.Min(x, left);
                    right = Math.Max(x + 1, right);
                    top = Math.Min(y, top);
                    bottom = y + 1;
                }
            }
            // A nonzero border can also affect the opposite edge under wrap.
            if (bottom == 0 || left == 0 || top == 0 || right == w || bottom == h) return null;
            // The linear footprint extends half a mask texel beyond each
            // nonzero texel. Round out, then include a guard pixel for UV error.
            int Start(int x, int size, int extent) => Math.Max(0, (2 * x - 1) * extent / (2 * size) - 1);
            var region = new WallpaperPatch(Start(left, w, width), Start(top, h, height),
                width - Start(w - right, w, width), height - Start(h - bottom, h, height), taps);
            return region.Area * 2 < width * height ? region : null;
        }
    }
}

