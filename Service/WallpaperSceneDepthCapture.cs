using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;
using Inst = WinExSpectrumTest.Service.WallpaperInstruction;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    // This only classifies the cost of an already compiled pair. Both stages
    // still execute their original code. PrepareFilter verifies that the
    // projected prefix charge equals the local extent times seven.
    internal static bool IsFixedGaussian(WallpaperPass pass)
    {
        if (pass is not WallpaperSequence
            {
                ProjectedReads: > 0 and < LocalSampleLimit, Visibility: null, Mask: null,
                OpacityMask: null, TerminalMask: false, TimeOffset: null, Patch: null,
                Operators: [WallpaperDialect horizontal, WallpaperDialect vertical],
                Graph: { CanLower: true, History: null, Feedback.Length: 0, Swaps.Length: 0,
                    Resources.Length: 3, Steps: [
                        { Kind: WallpaperOperationKind.Draw, LayerTexture: null, Output: 1,
                            Inputs: [{ Kind: WallpaperInputKind.Resource, Slot: 0, Resource: 0 }] },
                        { Kind: WallpaperOperationKind.Draw, LayerTexture: null, Output: 2,
                            Inputs: [{ Kind: WallpaperInputKind.Resource, Slot: 0, Resource: 1 },
                                     { Kind: WallpaperInputKind.Resource, Slot: 1, Resource: 0 }] }
                    ] } graph
            } pair || pair.ProjectedReads % 7 != 0) return false;
        foreach (var target in graph.Resources)
            if (target is not { FullColorHistory: true, LastRead: 1, Unique: false,
                    Clear: null, CurrentImageSeed: false }) return false;
        return FixedAxis(horizontal, false) && FixedAxis(vertical, true);
    }

    private static bool FixedAxis(WallpaperDialect shader, bool vertical)
    {
        if (shader is not { Instructions.Length: 47, Samples: 7, Program: not null,
                NativeFallback: null, LitInput: false, RepeatSource: false, CropCapture: false,
                Visibility: null, TerminalMask: false, Mask: null, OpacityMask: null,
                Patch: null, TimeOffset: null, Textures: [null, null, null, null],
                Constants: [var scale], Bindings: [] or [{ Slot: 0, Width: 2 }],
                Audio.Length: 0, Bands: null } ||
            shader.TextureMask != (vertical ? 3 : 1) ||
            !float.IsFinite(scale.X) || !float.IsFinite(scale.Y)) return false;

        // Only the step size can vary. Validate the full SSA, including
        // accumulation order and the unused original-color input on axis Y.
        Span<Inst> expected = stackalloc Inst[47];
        expected[0] = new(Op.UV);
        expected[1] = new(Op.Literal);
        expected[2] = new(Op.Swizzle, 0, Index: 256);
        expected[3] = new(Op.Swizzle, 0, Index: 257);
        expected[4] = new(Op.Constant);
        expected[5] = new(Op.Swizzle, 4, Index: vertical ? 257 : 256);
        expected[6] = new(Op.Resolution);
        expected[7] = new(Op.Swizzle, 6, Index: vertical ? 259 : 258);
        expected[8] = new(Op.Divide, 5, 7);
        expected[9] = vertical ? new(Op.Construct, 2, 3, 1, 8) : new(Op.Construct, 2, 3, 8, 1);
        expected[10] = new(Op.Swizzle, 9, Index: 526);
        expected[11] = new(Op.Sample, 0);
        expected[12] = new(Op.Literal, Value: .19764066f);
        expected[13] = new(Op.Multiply, 11, 12);
        ReadOnlySpan<float> offsets = [1.4092f, 3.2979348f, 5.2062902f];
        ReadOnlySpan<float> weights = [.29598552f, .09353336f, .011660806f];
        for (int i = 0; i < offsets.Length; i++)
        {
            int n = 14 + i * 11;
            expected[n] = new(Op.Literal, Value: offsets[i]);
            expected[n + 1] = new(Op.Multiply, 10, n);
            expected[n + 2] = new(Op.Add, 0, n + 1);
            expected[n + 3] = new(Op.Sample, n + 2);
            expected[n + 4] = new(Op.Literal, Value: weights[i]);
            expected[n + 5] = new(Op.Multiply, n + 3, n + 4);
            expected[n + 6] = new(Op.Add, n - 1, n + 5);
            expected[n + 7] = new(Op.Subtract, 0, n + 1);
            expected[n + 8] = new(Op.Sample, n + 7);
            expected[n + 9] = new(Op.Multiply, n + 8, n + 4);
            expected[n + 10] = new(Op.Add, n + 6, n + 9);
        }
        return MemoryMarshal.AsBytes(expected).SequenceEqual(MemoryMarshal.AsBytes(shader.Instructions.AsSpan()));
    }

    private sealed partial class Loader
    {
        private bool _deferDepth, _retryingDepth;
        private List<WallpaperObjectIr>? _depthRetries;

        private bool CanRetryDepth(WallpaperPass pass, WallpaperEffectIr[] effects) =>
            !_retryingPrograms && _imagePrograms != null && !_dynamicRequested &&
            _depthRetries?.Count is not >= WallpaperDialectHlsl.MaxPrograms &&
            effects is [_, { Graph: { CanLower: true, History: null, Feedback.Length: 0,
                Steps: [{ Shader: "effects/blur_precise_gaussian" }, { Shader: "effects/blur_precise_gaussian" }] } } blur] &&
            !Switchable(blur) && Value(Field(blur.Instance, "visible")).ValueKind != JsonValueKind.False &&
            ZeroHeight(pass) != null;

        private static WallpaperDialect? ZeroHeight(WallpaperPass pass)
        {
            if (!CanProjectCapture(pass) || pass is not WallpaperDialect
                { TextureMask: 3, HasProgram: false, Textures: [null, { Channels: 4, Encoded: false, Atlas: null,
                    Stream: null, Video: null, BlockCompressed: false, MipSource: null, Media: WallpaperMediaSlot.None,
                    Width: > 0 and <= 256, Height: > 0 and <= 256 } map, null, null] } depth ||
                map.StoredWidth != map.Width || map.StoredHeight != map.Height ||
                map.Data.Length != map.Width * map.Height * 4 ||
                MemoryMarshal.Cast<byte, uint>(map.Data.AsSpan()).ContainsAnyExcept(0xff000000u) ||
                WallpaperDialectHlsl.InterpolatedDepthSteps(depth.Instructions) == 0) return null;
            return depth;
        }

        private static WallpaperPass? DepthCapturePass(WallpaperPass pass, int index, int width, int height)
        {
            if (index == 0)
            {
                if (ZeroHeight(pass) is not { } depth ||
                    WallpaperDialectHlsl.ZeroDepth(depth.Instructions) is not { } code) return null;
                return depth with { Instructions = code, Samples = 1 };
            }
            // Only the second blur axis is a terminal. The entire first axis
            // must fit alongside it in the viewport budget, at its local size.
            if (index != 1 || pass is not WallpaperSequence
                { Visibility: null, Graph: { History: null, Feedback.Length: 0, Steps: [var first, _] } graph,
                  Operators: [WallpaperDialect { NativeFallback: null, Samples: > 0 } horizontal,
                              WallpaperDialect { NativeFallback: null, Samples: > 0 }] } sequence ||
                !graph.Resources[first.Output].TryResolve(width, height, out var target) ||
                target != new WallpaperTargetSpec(width, height)) return null;
            long reads = (long)width * height * horizontal.Samples;
            return reads < LocalSampleLimit ? sequence with { ProjectedReads = (int)reads } : null;
        }

        private bool TryDepthCapture(List<WallpaperLayer> layers, int index)
        {
            if (layers[index] is not { ProjectedCapture: true, MaterializeSource: true, ReadBackdrop: false,
                ColorBlendMode: 0, Skin: null, Lighting: null, ImageDepth.Enabled: false,
                Passes: [WallpaperDialect, WallpaperSequence { ProjectedReads: > 0 }] } capture ||
                _storageRetries != null || _projectionRetries != null) return false;
            var trial = new List<WallpaperLayer>(layers);
            trial[index] = capture with { RecoveredCapture = true };
            if (!FitsWithCandidate(trial, null) || !KeepTextSlots(trial))
            {
                bool accepted = false;
                for (int i = 0; i < index; i++)
                {
                    if (ClipConsecutiveWaves(trial[i]) is not { } clipped) continue;
                    trial[i] = clipped;
                    if (!FitsWithCandidate(trial, null) || !KeepTextSlots(trial)) continue;
                    accepted = true;
                    break;
                }
                if (!accepted) return false;
            }
            for (int i = 0; i <= index; i++) layers[i] = trial[i];
            return true;
        }

        // Alias admission follows script binding. Price pending labels now
        // on a private copy so a new full-size capture cannot evict one.
        private bool KeepTextSlots(List<WallpaperLayer> layers)
        {
            if (_textStorageRetries == null) return !layers.Exists(PreciseTextBlur);
            var trial = new List<WallpaperLayer>(layers);
            foreach (var (effect, pass, width, height) in _textStorageRetries)
            {
                int index = trial.FindIndex(layer => layer.SourceIndex == effect.LayerIndex && layer.Text != null);
                if (index < 0 || trial[index].Passes.Length != 0) return false;
                trial[index] = trial[index] with { Passes = [pass], SourceWidth = width, SourceHeight = height };
                if (!CanShareTargets(trial[index])) return false;
            }
            var committed = (_targets, _candidateTargets);
            try
            {
                _targets = new(packing: true);
                _candidateTargets = new(packing: true);
                return FitsWithCandidate(trial, null, packing: true) && _targets.Pack() != null;
            }
            finally
            {
                (_targets, _candidateTargets) = committed;
                FitsWithCandidate(layers, null);
            }
        }

        // A zero mask samples the local image at its own texel centers. Only
        // clip a second verified wave. Lighting belongs to the initial image
        // sample, which always remains full size and never gets a patch.
        private WallpaperLayer? ClipConsecutiveWaves(WallpaperLayer layer)
        {
            if (layer is not { Source: WallpaperLayerSource.Image, Rig: null, Skin: null, Quad: null,
                Text: null, Particle: null, ImageDepth.Enabled: false, Passes.Length: >= 3,
                Pixels: { Channels: 4, Encoded: false, BlockCompressed: false, Atlas: null,
                    Video: null, Stream: null, MipSource: null, Media: WallpaperMediaSlot.None } image } ||
                image.Width != image.StoredWidth || image.Height != image.StoredHeight ||
                image.Data.Length != (long)image.Width * image.Height * 4 ||
                !SpendScan(image.Width, image.Height)) return null;
            for (int i = 3; i < image.Data.Length; i += 4)
            {
                if (i % 65536 == 3) cancellation.ThrowIfCancellationRequested();
                if (image.Data[i] != 255) return null;
            }
            WallpaperPass[]? patched = null;
            bool previousWave = false;
            for (int i = 0; i < layer.Passes.Length - 1; i++)
            {
                var pass = layer.Passes[i];
                if (pass is not { Visibility: null, Patch: null, TerminalMask: false, OpacityMask: null,
                    Graph: { History: null, Feedback.Length: 0,
                        Steps: [{ Inputs: [{ Kind: WallpaperInputKind.Resource, Slot: 0, Resource: 0 }] }] } }) break;
                if (pass is WallpaperDialect { HasDynamicInputs: false, Samples: 2,
                    NativeFallback: WallpaperWaves { LegacyPerspective: not null, Mask: { } mask } } wave &&
                    ReferenceEquals(mask, wave.Textures[1]))
                {
                    if (previousWave && !wave.LitInput && mask is { Channels: 1, Encoded: false } &&
                        FindPatch(mask, image.Width, image.Height, wave.Samples, out _) is { } patch)
                    {
                        patched ??= (WallpaperPass[])layer.Passes.Clone();
                        patched[i] = wave with { Patch = patch };
                    }
                    previousWave = true;
                    continue;
                }
                previousWave = false;
                if (pass is not WallpaperShake && !MixesSourceSamples(pass)) break;
            }
            return patched == null ? null : layer with { Passes = patched };
        }

        private static bool MixesSourceSamples(WallpaperPass pass)
        {
            if (pass is not WallpaperDialect { NativeFallback: WallpaperFlow, HasDynamicInputs: false } flow)
                return false;
            var code = flow.Instructions;
            Span<bool> fromSource = stackalloc bool[code.Length];
            for (int i = 0; i < code.Length; i++)
            {
                var op = code[i];
                fromSource[i] = op is { Op: WallpaperOpcode.Sample, Index: 0 } ||
                    op.Op == WallpaperOpcode.Mix && fromSource[op.A] && fromSource[op.B];
            }
            return fromSource[^1];
        }
    }
}
