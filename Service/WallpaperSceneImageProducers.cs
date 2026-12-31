using System;
using System.Collections.Generic;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        // An independent, hidden image can be evaluated inside its reader's
        // local graph. It must not observe the screen, other layers or events.
        // The export is in texture space, before the canvas transform.
        private WallpaperObjectIr? LocalProducer(WallpaperEffectIr effect)
        {
            if (effect.Graph is not { CanLower: false } graph || !IsBackdropInput(graph, out int id) ||
                effect.SourceId is not int owner || owner == id ||
                _objects.GetValueOrDefault(owner) is not { } reader ||
                Field(reader.Instance, "dependencies") is not { ValueKind: JsonValueKind.Array } dependencies ||
                dependencies.GetArrayLength() > 32 || _parentIds.Contains(id) ||
                _objects.GetValueOrDefault(id) is not { ParentId: null, Effects.Length: > 0 and <= 8,
                    Model: { Source: WallpaperLayerSource.Image, Texture: not null, TextureBinding: null,
                        Issue: WallpaperSceneLimitations.None, ImageProgram: null, Lighting: false,
                        ImageDepth.Enabled: false, Graph: not null } } source ||
                source.Index >= reader.Index || Field(source.Instance, "visible").ValueKind != JsonValueKind.False ||
                Field(source.Instance, "alpha").ValueKind is not (JsonValueKind.Number or JsonValueKind.Undefined) ||
                Field(source.Instance, "color").ValueKind is not (JsonValueKind.String or JsonValueKind.Undefined) ||
                Number(Field(source.Instance, "alpha"), 1) != 1 ||
                Number(Field(source.Instance, "brightness"), 1) != 1 ||
                Number(Field(source.Instance, "colorBlendMode")) != 0 ||
                NeedsWriteSlot(source.Instance, Field(source.Instance, "color"), WallpaperField.Color) ||
                NeedsWriteSlot(source.Instance, Field(source.Instance, "alpha"), WallpaperField.Alpha)) return null;
            bool found = false;
            foreach (var entry in dependencies.EnumerateArray())
                if (entry.ValueKind == JsonValueKind.Number && entry.TryGetInt32(out int key) && key == id) found = true;
            if (!found) return null;
            foreach (var field in source.Instance.EnumerateObject())
                if (!Empty(Field(field.Value, "script")) || !Empty(Field(field.Value, "animation"))) return null;
            foreach (var stage in source.Effects)
            {
                if (Switchable(stage)) return null;
                if (Value(Field(stage.Instance, "visible")).ValueKind == JsonValueKind.False) continue;
                if (stage.Graph is not { CanLower: true, History: null, Feedback.Length: 0, Swaps.Length: 0,
                    Steps: [{ Kind: WallpaperOperationKind.Draw,
                        Inputs: [{ Slot: 0, Kind: WallpaperInputKind.Resource, Resource: 0 }] }] }) return null;
            }
            return source;
        }

        private WallpaperSequence? PlanLinkedImage(WallpaperEffectIr effect)
        {
            if (LocalProducer(effect) is not { } source) return null;
            var size = Vector(source.Instance, "size");
            var pixels = MaterialTexture(source.Model!.Texture!);
            if (pixels is not { Width: >= 4 and <= 4096, Height: >= 4 and <= 4096,
                Atlas: null, Stream: null, Video: null, Channels: 4, StraightAlpha: false,
                BlockCompressed: false } || size.X != pixels.Width || size.Y != pixels.Height) return null;

            var reader = _scriptOwner;
            var steps = new List<WallpaperRenderStep>();
            var operators = new List<WallpaperPass>();
            try
            {
                _scriptOwner = source.Instance;
                foreach (var stage in source.Effects)
                {
                    if (Value(Field(stage.Instance, "visible")).ValueKind == JsonValueKind.False) continue;
                    var item = ResolvePrograms(stage);
                    var step = item.Graph!.Steps[0];
                    if (!SupportedState(step.Material) || !SupportedState(step.Override) ||
                        Animated(step.Material) || Animated(step.Override) ||
                        TryDialect(item, step) is not { Samples: 1, TextureMask: 1, HasDynamicInputs: false,
                            Rotation: null, LitInput: false, RepeatSource: false, Bands: null } filter ||
                        !Array.TrueForAll(filter.Instructions, static op => op.Op is <= WallpaperOpcode.Sign or
                            WallpaperOpcode.Rotate2 or >= WallpaperOpcode.AddConstant and <= WallpaperOpcode.DotConstant))
                        return null;
                    int input = steps.Count;
                    if (input == 0)
                    {
                        // Slot 0 stays live for the reader. Only the producer's
                        // first draw samples the independent asset, in slot 1.
                        var code = (WallpaperInstruction[])filter.Instructions.Clone();
                        foreach (ref var op in code.AsSpan())
                            if (op.Op is WallpaperOpcode.Sample or WallpaperOpcode.Resolution)
                                op = op with { Index = 1 };
                        filter = filter with { Instructions = code, TextureMask = 3, Textures = [null, pixels, null, null] };
                    }
                    operators.Add(filter);
                    steps.Add(step with { Inputs = [new(0, input)], Output = input + 1 });
                }
            }
            finally { _scriptOwner = reader; }
            int last = steps.Count;
            if (last == 0) return null;
            var declared = effect.Graph!;
            var terminal = declared.Steps[0] with { Inputs = [new(0, 0), new(1, last)], Output = last + 1 };
            if (!SupportedState(terminal.Material) || !SupportedState(terminal.Override)) return null;
            steps.Add(terminal);
            var resources = new WallpaperRenderResource[last + 2];
            resources[0] = declared.Resources[0] with { LastRead = last };
            for (int i = 1; i <= last; i++)
                resources[i] = new("local", i, 1, "rgba8888", i, pixels.Width, pixels.Height);
            resources[^1] = declared.Resources[^1] with { LastRead = last };
            var graph = new WallpaperRenderGraph([.. steps], resources);
            if (TryDialect(effect with { Graph = graph }, terminal) is not { HasDynamicInputs: false } blend)
                return null;
            operators.Add(blend);
            if (Vector(source.Instance, "color", 1) != (1, 1, 1))
                Report(effect, WallpaperSceneLimitations.Material,
                    "Linked image evaluated in local texture space without its canvas tint.");
            return new([.. operators]) { Graph = graph, Consumer = declared };
        }
    }
}
