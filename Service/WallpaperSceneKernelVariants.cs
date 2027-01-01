using System;
using System.Collections.Generic;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    // Extra taps on retained intermediate draws have a fixed extent. They
    // consume device reads even when the viewport changes or a stack falls back.
    internal int KernelReads { get; init; }

    private sealed partial class Loader
    {
        private int _kernelReads;
        private bool _retryKernels;

        // Placement and script linking are complete. Never let a translation
        // change a target, a controller, or the order of a surviving stack.
        private void CompleteKernelVariants(List<WallpaperLayer> layers, bool expanded)
        {
            if (_kernelRetries == null || _compilerUnavailable) return;
            int slots = RemainingDialectSlots(layers);
            _retryingExpanded = expanded;
            _retryingPrograms = _imagePrograms != null;
            try
            {
                foreach (var layer in layers)
                {
                    if (layer is not { Source: WallpaperLayerSource.Image or WallpaperLayerSource.Fullscreen,
                        Text: null, Quad: null, ImageDepth.Enabled: false } ||
                        layer.ProjectedCapture || layer.ExpandedLayer) continue;
                    var passes = layer.Passes;
                    for (int p = 0; p < passes.Length; p++)
                    {
                        // Lighting is applied on the source read. Skinning
                        // affects only the draw submitted to the viewport.
                        if (p == 0 && layer.Lighting != null) continue;
                        if (passes[p] is not { Graph: { History: null, Feedback.Length: 0 } graph,
                            Patch: null, Visibility: null, OpacityMask: null, TerminalMask: false } pass ||
                            pass is WallpaperSequence { ProjectedReads: not null } ||
                            !_upgrades.TryGetValue(graph, out var effect)) continue;
                        var prior = layer.BasePasses;
                        int original = -1;
                        if (prior != null)
                            for (int j = 0; j < prior.Length; j++)
                                if (ReferenceEquals(prior[j], pass))
                                {
                                    original = j;
                                    break;
                                }
                        for (int i = 0; i < graph.Steps.Length; i++)
                        {
                            if (slots < (original < 0 ? 1 : 2)) break;
                            var step = graph.Steps[i];
                            if (!_kernelRetries.TryGetValue(step, out var retry) || !_variants.ContainsKey(step)) continue;
                            var sequence = pass as WallpaperSequence;
                            var native = sequence?.Operators[i] ?? pass;
                            if (!ReferenceEquals(retry.Native, native) || native is WallpaperDialect) continue;
                            int reads = WallpaperSceneCapacity.Reads(native, step);
                            if (reads <= 0) continue;
                            cancellation.ThrowIfCancellationRequested();
                            var checkpoint = TextureCheckpoint();
                            bool accepted = false;
                            try
                            {
                                var program = retry.Program;
                                if (program == null || program.Samples > reads && native is WallpaperPulse { NoiseAmount: 0 })
                                {
                                    if (_dialectAttempts <= 0 || MappedValues(step) || Animated(step.Material) ||
                                        Animated(step.Override)) continue;
                                    program = TryDialect(effect, step, native: native, foldZeroSamples: true);
                                    if (program == null || !LocalShaderInputs(program)) continue;
                                }
                                if (program.Samples > WallpaperDialectHlsl.MaxSampleCost ||
                                    program.HasDynamicInputs || program.NativeFallback == null ||
                                    program.Rotation != null || program.CropCapture || program.TerminalMask) continue;
                                bool terminal = i == graph.Steps.Length - 1 &&
                                    (p == passes.Length - 1 || original >= 0 && original == prior!.Length - 1);
                                if (terminal && (program.Samples > reads || layer.Skin != null)) continue;
                                int reserve = _kernelReads;
                                if (program.Samples > reads)
                                {
                                    if (capacity == null)
                                    {
                                        _retryKernels = true;
                                        continue;
                                    }
                                    // New optional passes already pay every tap in ExpandedReads.
                                    if (prior == null || original >= 0)
                                    {
                                        if (!graph.Resources[step.Output].TryResolve(layer.EffectWidth,
                                            layer.EffectHeight, out var spec)) continue;
                                        long delta = (long)spec.Width * spec.Height * (program.Samples - reads);
                                        if (delta > capacity.VariableReads - reserve) continue;
                                        reserve += (int)delta;
                                    }
                                }
                                if (_dialectPrograms.Count + _litPrograms.Count >= ProgramLimit &&
                                    !_dialectPrograms.Exists(code => code.AsSpan().SequenceEqual(program.Instructions)) &&
                                    !FitsImagePrograms([program])) continue;
                                program = program with { UsesNativeAllowance = true, NativeFallback = native };
                                WallpaperPass candidate;
                                if (sequence == null) candidate = program with { Graph = graph };
                                else
                                {
                                    var operations = (WallpaperPass[])sequence.Operators.Clone();
                                    operations[i] = program;
                                    if (!CompatibleLayout(graph, operations)) continue;
                                    candidate = sequence with { Operators = operations };
                                }
                                passes[p] = candidate;
                                if (original >= 0) prior![original] = candidate;
                                if (expanded && !FitsExpandedReads(layers, reserve)) continue;
                                if (CompileDialect(effect, program, step.OperationIndex) is not { } compiled) continue;
                                if (candidate is WallpaperSequence stack) stack.Operators[i] = compiled;
                                else candidate = compiled with { Graph = graph };
                                passes[p] = pass = candidate;
                                if (original >= 0) prior![original] = candidate;
                                slots -= original < 0 ? 1 : 2;
                                _kernelReads = reserve;
                                accepted = true;
                            }
                            catch (Exception error) when (IsDeclarationError(error)) { }
                            finally
                            {
                                if (!accepted)
                                {
                                    passes[p] = pass;
                                    if (original >= 0) prior![original] = pass;
                                    ReleaseTextures(checkpoint);
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                _retryingPrograms = false;
                _retryingExpanded = false;
            }
        }

        private static bool CompatibleLayout(WallpaperRenderGraph graph, WallpaperPass[] operators)
        {
            Span<bool> color = stackalloc bool[WallpaperTargetPool.Capacity + 1];
            return graph.TryDataLayout(operators, color);
        }
    }
}
