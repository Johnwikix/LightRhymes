using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

// Units are the unprojected advance and line height. Keep the text anchor
// independent of the atlas padding, including for right-aligned short rows.
internal readonly record struct WallpaperTextBlock(float Width, float Height, float X, float Y)
{
    // Advances can be fractional. Round outward after undoing the layout
    // normalization, without adding a spare row on integer roundoff.
    internal Vector2 AtlasSize(Vector2 cell)
    {
        var step = WallpaperGlyphs.AtlasAdvance(cell);
        return new(MathF.Ceiling(Width * step.X - .001f), MathF.Ceiling(Height * step.Y - .001f));
    }

    internal static WallpaperTextBlock Measure(in WallpaperTextFlow flow, Vector2 cell)
    {
        Span<char> text = stackalloc char[flow.Value.TextLength];
        flow.Value.CopyCharacters(text);
        Span<WallpaperTextFlow.Element> elements = stackalloc WallpaperTextFlow.Element[text.Length + 3];
        Span<WallpaperTextFlow.Line> lines = stackalloc WallpaperTextFlow.Line[text.Length + 1];
        int rows = flow.Arrange(text, elements, lines, out float columns);
        if (columns <= 0) columns = 1;
        float width = columns + Math.Max(0, cell.X - 1);
        float height = rows + Math.Max(0, cell.Y - 1);
        // A combining sequence may advance by only one cell but use a
        // two-cell glyph tile. Reserve both sides even while it is loading.
        for (int i = 0; i < lines[rows - 1].End; i++)
        {
            var glyph = elements[i];
            if (flow.Font != null || glyph.Tile <= WallpaperGlyphs.LiveRuns.FirstTile)
            {
                var cluster = glyph.Start < 0 ? ".".AsSpan() : text.Slice(glyph.Start, glyph.Length);
                var tile = flow.Lookup(cluster, glyph.Tile);
                if (tile.Advance > 0)
                {
                    width = Math.Max(width, columns + tile.Size.X + 2 * MathF.Abs(tile.Offset.X) - glyph.Advance);
                    height = Math.Max(height, rows + tile.Size.Y + 2 * MathF.Abs(tile.Offset.Y) - 1);
                    continue;
                }
            }
            if (glyph.Start >= 0 && (glyph.Length > 1 || text[glyph.Start] > '~'))
                width = Math.Max(width, columns + 2 * cell.X - glyph.Advance);
        }
        return new(width, height,
            flow.Left(columns) + .5f * columns, flow.Top(rows) + .5f * rows);
    }
}

internal sealed partial record WallpaperScene
{
    // Only valid for the final immutable scene used to replay admission.
    // A changed draw list (including an alias or device fallback) loses it.
    internal sealed record TextSamplePlan(WallpaperLayer[] Layers, WallpaperDynamicPlan? Templates,
        int RemainingWork, int RemainingReads)
    {
        internal int Available => Math.Min(RemainingWork, RemainingReads);
    }

    internal TextSamplePlan? TextSamples { get; init; }

    internal static bool PreciseTextBlur(WallpaperLayer layer) =>
        layer is { RasterizeText: true, ColorBlendMode: 0, Lighting: null, Skin: null, Rig: null,
            Passes: [WallpaperSequence { ProjectedReads: null, TerminalMask: false,
                Graph: { History: null, Feedback.Length: 0 },
                Operators: [WallpaperBlur { Precise: true }, WallpaperBlur { Precise: true }] }] };

    private sealed partial class Loader
    {
        private TextSamplePlan? PlanTextSamples(WallpaperLayer[] layers)
        {
            if (!Array.Exists(layers, PreciseTextBlur)) return null;
            // Recompute after the last upgrade, including every intermediate
            // target, forwarded image, sample, history and copy. Don't transfer
            // credits from graphs sharing a heap or another projected plan.
            foreach (var layer in layers)
                if (layer.Passes is [.., WallpaperSequence { ProjectedReads: not null }]) return null;
            _targets = new();
            _candidateTargets = new();
            if (!FitsWithCandidate([.. layers], null)) return null;
            // Dynamic clones have independent projected fill accounting.
            // Leave their entire per-frame mask budget free in both pools.
            int reserve = _dynamicPlan != null && Array.Exists(_dynamicPlan.Templates,
                static t => t.Opacity != null && t.Shader != null) ? TemplatePixelLimit : 0;
            if (_passPixels <= reserve || _raySamples <= reserve) return null;
            return new(layers, _dynamicPlan, _passPixels - reserve, _raySamples - reserve);
        }

        // Existing image stacks and their script bindings have first claim.
        // Replay the whole list in paint order because adding the local source
        // changes both scratch lifetimes and the existing draw clock.
        private void BindTextEffects(List<WallpaperLayer> layers, WallpaperObjectIr[] nodes, bool supplemental = false)
        {
            for (int index = 0; index < layers.Count; index++)
            {
                var layer = layers[index];
                if (layer.AdditionalComposition != supplemental ||
                    layer.Text is not { Opacity: null } text || layer.LocalSize is not { } size ||
                    nodes[layer.SourceIndex] is not { Effects.Length: > 0 } node) continue;
                var block = WallpaperTextBlock.Measure(text.Resolve(null), new(text.CellWidth, text.CellHeight));
                double width = Math.Ceiling(block.Width * size.Width) + 2;
                double height = Math.Ceiling(block.Height * size.Height) + 2;
                if (!(width <= 16384 && height <= 16384 && width * height <= WallpaperTargetPool.PixelLimit))
                {
                    Report(node, WallpaperSceneLimitations.Budget, "Text surface exceeds the local target limit.");
                    continue;
                }
                var original = TextureCheckpoint();
                var owner = _scriptOwner;
                bool complete = true;
                try
                {
                    _scriptOwner = node.Instance;
                    _bindingText = true;
                    foreach (var effect in node.Effects)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        bool visible = Value(Field(effect.Instance, "visible")).ValueKind != JsonValueKind.False;
                        bool toggle = Switchable(effect);
                        if (!visible && !toggle) continue;
                        if (TryAppendTextEffect(layers, index, effect, (int)width, (int)height, visible, toggle)) continue;
                        // A disabled, unavailable switch may keep its saved state.
                        // Never expose a partial stack of enabled operations.
                        if (!visible) continue;
                        complete = false;
                        break;
                    }
                }
                finally
                {
                    _scriptOwner = owner;
                    _bindingText = false;
                    if (!complete)
                    {
                        layers[index] = layer;
                        ReleaseTextures(original);
                    }
                }
            }
            // Spend only the budget left after the original stacks. A small
            // point size can still project to many pixels after parent scale,
            // zoom or a script update. Preserve the atlas detail when possible.
            for (int index = 0; index < layers.Count; index++)
            {
                var layer = layers[index];
                // Only normalized-UV operations can change raster density
                // without changing a pixel radius, aspect or resolution uniform.
                if (layer.AdditionalComposition != supplemental || !layer.RasterizeText ||
                    !Array.TrueForAll(layer.Passes, static pass =>
                    pass is WallpaperOpacity or WallpaperTint or WallpaperShake or WallpaperPulse or
                        WallpaperWaves or WallpaperFlow or WallpaperIris)) continue;
                var text = layer.Text!;
                var cell = new Vector2(text.CellWidth, text.CellHeight);
                var block = WallpaperTextBlock.Measure(text.Resolve(null), cell);
                var atlas = block.AtlasSize(cell);
                int width = Math.Max(layer.SourceWidth, (int)atlas.X + 2);
                int height = Math.Max(layer.SourceHeight, (int)atlas.Y + 2);
                if (width == layer.SourceWidth && height == layer.SourceHeight ||
                    width > 16384 || height > 16384 || (long)width * height > WallpaperTargetPool.PixelLimit) continue;
                layers[index] = layer with { SourceWidth = width, SourceHeight = height };
                if (!FitsWithCandidate(layers, null)) layers[index] = layer;
            }
        }

        // Reserve up to one atlas row of columns and two lines for a live
        // caption. This is optional headroom after all regular admissions,
        // never a string limit. Wider/taller content is checked per frame.
        private void ReserveDynamicText(List<WallpaperLayer> layers)
        {
            bool replay = false;
            for (int index = 0; index < layers.Count; index++)
            {
                var layer = layers[index];
                if (layer.Text is not { Script: not null } text || layer.Passes is not [var pass] ||
                    pass.Graph is not { History: null, Feedback.Length: 0 } graph ||
                    !Array.TrueForAll(graph.Resources, static r => r.FullColorHistory)) continue;
                // The matched channel program uses normalized coordinates only.
                // For precise blur the sampling offsets retain logical texel units.
                if (pass is not WallpaperSequence { Operators:
                        [WallpaperBlur { Precise: true }, WallpaperBlur { Precise: true }] } &&
                    WallpaperChannelShift.Match(pass) == null) continue;
                int rows = text.Limits.Rows == 1 ? 1 : 2;
                var block = new WallpaperTextBlock(WallpaperText.Columns + text.CellWidth - 1,
                    rows + text.CellHeight - 1, 0, 0);
                var atlas = block.AtlasSize(new(text.CellWidth, text.CellHeight));
                int width = Capacity(layer.SourceWidth, atlas.X);
                int height = Capacity(layer.SourceHeight, atlas.Y);
                if (width == layer.SourceWidth && height == layer.SourceHeight ||
                    width > 16384 || height > 16384 || (long)width * height > WallpaperTargetPool.PixelLimit) continue;
                cancellation.ThrowIfCancellationRequested();
                if (!replay)
                {
                    // RetryStorage may have left a packing pool behind after
                    // rejecting its last candidate. Here all targets are committed.
                    _targets = new();
                    _candidateTargets = new();
                    replay = true;
                }
                layers[index] = layer with { Text = text with { RasterSize = (width, height) } };
                if (!FitsWithCandidate(layers, null) || !FitsTemplateScratch()) layers[index] = layer;
            }

            // Keep the UV extent of the original one-texel border on each side.
            static int Capacity(int logical, float inner) =>
                Math.Max(logical, (int)Math.Ceiling(inner * (double)logical / (logical - 2)));
        }

        // BuildTemplateShader rents after the final static draw. Include all
        // potential masked template targets, even if a shader may fail later.
        private bool FitsTemplateScratch()
        {
            if (_dynamicPlan == null) return true;
            int write = WallpaperTargetPool.Capacity - _remainingPasses;
            foreach (var template in _dynamicPlan.Templates)
            {
                if (template.Shader == null || template.Opacity == null) continue;
                var image = template.Pixels;
                int width = image.Atlas?.Width ?? image.Width;
                int height = image.Atlas?.Height ?? image.Height;
                if (width == 1 && height == 1)
                {
                    width = Math.Max(1, (int)template.Size.X);
                    height = Math.Max(1, (int)template.Size.Y);
                }
                if (_targets.Rent(new(width, height), write, write + 1) < 0) return false;
                write += 2;
            }
            return true;
        }

        private bool TryAppendTextEffect(List<WallpaperLayer> layers, int index, WallpaperEffectIr effect,
            int width, int height, bool visible, bool toggle)
        {
            var original = layers[index];
            var checkpoint = TextureCheckpoint();
            int operation = -1;
            bool retained = false;
            try
            {
                effect = ResolvePrograms(effect);
                if (effect.Graph is not { CanLower: true, History: null, Feedback.Length: 0 } graph ||
                    HasLayerInput(graph) || ReadPass(effect, ref operation, planOnly: true) is not { } pass)
                {
                    Report(effect, WallpaperSceneLimitations.Effect, "Unsupported text effect or external input.", operation);
                    return false;
                }
                var visibility = toggle ? BindEffectVisibility(effect, visible) : null;
                if (toggle && visibility == null) return false;
                pass = pass with { Graph = graph, Visibility = visibility };
                WallpaperPass[] passes = [.. original.Passes, pass];
                layers[index] = original with { Passes = passes, SourceWidth = width, SourceHeight = height };
                bool fits = FitsWithCandidate(layers, null);
                // A pure texture read on the final planar quad contributes
                // geometry only. Fold it into a single direct alpha-preserving
                // color pass on the padded text surface. Inside the covered
                // quad frac(uv) == uv. Avoid folding masks, offsets, and
                // screen-dependent effects or sharing their visibility.
                if (!fits && original.Text is { FoldedRotation: null } text &&
                    original.Passes is [.., WallpaperDialect { TerminalMask: false, TextureMask: 1,
                        Samples: 1, Visibility: null } previous] && PreservesInputAlpha(previous) &&
                    !Array.Exists(previous.Instructions, static op => op.Op is WallpaperOpcode.ProjectLayer
                        or WallpaperOpcode.ProjectedXY or WallpaperOpcode.Ddx or WallpaperOpcode.Ddy) &&
                    pass is WallpaperDialect { Rotation: { } rotation, TextureMask: 1, Samples: 1,
                        TerminalMask: false, HasDynamicInputs: false, NativeFallback: null,
                        Instructions: [{ Op: WallpaperOpcode.UV }, { Op: WallpaperOpcode.Sample, A: 0, Index: 0 }]
                            or [{ Op: WallpaperOpcode.UV }, { Op: WallpaperOpcode.Frac, A: 0 },
                                { Op: WallpaperOpcode.Sample, A: 1, Index: 0 }] })
                {
                    layers[index] = original with
                    {
                        Text = text with { FoldedRotation = rotation, RotationVisibility = visibility }
                    };
                    // Restore replay counters and resource lifetimes after
                    // the rejected extra target, before the next candidate.
                    retained = FitsWithCandidate(layers, null);
                    return retained;
                }
                if (!fits && _programBudgetHit && WallpaperAxisFilter.Match(pass) is { } convolution)
                {
                    pass = convolution;
                    passes[^1] = convolution;
                    fits = FitsWithCandidate(layers, null);
                }
                if (!fits && _programBudgetHit && passes.Length == 1 && !original.ImageDepth.Enabled &&
                    Field(_scriptOwner, "effects").GetArrayLength() == 1 &&
                    WallpaperTextShadow.Match(pass) is { } shadow)
                {
                    pass = shadow;
                    passes[0] = shadow;
                    fits = FitsWithCandidate(layers, null);
                }
                if (!fits && passes.Length == 2 && WallpaperChannelShift.Match(passes[0]) is { } channels)
                {
                    passes[0] = channels;
                    fits = FitsWithCandidate(layers, null);
                }
                if (!fits)
                {
                    if (_candidateTargets.StorageRejected && passes.Length == 1 &&
                        Field(_scriptOwner, "effects").GetArrayLength() == 1 &&
                        pass is WallpaperDialect { Bindings.Length: 0, Audio.Length: 0, Visibility: null,
                            NativeFallback: null, TextureMask: 1, Graph.Steps.Length: 1 } shader &&
                        !Array.Exists(shader.Textures, static image => image != null) &&
                        ReuseTextProgram(layers, shader) is { } retry)
                    {
                        (_textStorageRetries ??= []).Add((effect, retry, width, height));
                        return false;
                    }
                    Report(effect, WallpaperSceneLimitations.Budget, _programBudgetHit
                        ? "Text effect exceeds the distinct shader limit."
                        : "Text effect exceeds the draw, target or sample limit.");
                    return false;
                }
                var operators = pass is WallpaperSequence sequence ? sequence.Operators : [pass];
                if (!CompileOperators(effect, operators, ref operation)) return false;
                if (operators.Length == 1) passes[^1] = operators[0];
                retained = true;
                return true;
            }
            catch (Exception e) when (IsDeclarationError(e))
            {
                Report(effect, FailureKind(e), "Invalid text effect or texture.", operation);
                return false;
            }
            finally
            {
                if (!retained)
                {
                    layers[index] = original;
                    ReleaseTextures(checkpoint);
                }
            }
        }

        // A late retry runs after script linking. It cannot introduce new
        // bindings, textures, compiler jobs, or a dependency on another layer.
        private List<(WallpaperEffectIr Effect, WallpaperDialect Pass, int Width, int Height)>? _textStorageRetries;

        private static WallpaperDialect? ReuseTextProgram(List<WallpaperLayer> layers, WallpaperDialect candidate)
        {
            foreach (var layer in layers)
            {
                if (!layer.RasterizeText) continue;
                foreach (var pass in layer.Passes)
                    if (pass is WallpaperDialect { HasProgram: true } known &&
                        candidate.TextureMask == known.TextureMask && candidate.Samples == known.Samples &&
                        candidate.Constants.Length == known.Constants.Length &&
                        candidate.Instructions.AsSpan().SequenceEqual(known.Instructions))
                        return candidate with
                        {
                            Program = known.Program, Reservation = known.Reservation,
                            Graph = candidate.Graph! with { }
                        };
            }
            return null;
        }
    }
}
