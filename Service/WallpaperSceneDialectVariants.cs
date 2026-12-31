using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;
using Inst = WinExSpectrumTest.Service.WallpaperInstruction;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperDialectReader
{
    // Build only the other expression tree. It cannot acquire assets, install
    // bindings or introduce headers the selected variant has not validated.
    internal int BlendMode => _blendMode;

    internal WallpaperDialect Alternate(string option, int value, byte[] vertex, byte[] fragment, WallpaperPixels? layer,
        WallpaperPixels? existingMap = null, int mapSlot = 1)
    {
        var reader = new WallpaperDialectReader(_textures, _inputMask,
            name => _headers.Contains("\"" + name + "\""), _constant, default, default)
        {
            IsScriptTarget = IsScriptTarget,
            ProjectProperties = ProjectProperties,
            MediaInputs = MediaInputs,
            AllowCompactBlend = AllowCompactBlend
        };
        foreach (var pair in _options) reader._options.Add(pair.Key, pair.Value);
        reader._options[option] = value;
        // Only the expression is compared. The alternate's texture table
        // is discarded, and Merge requires every texture read to be shared.
        var key = _textures[mapSlot] ?? _defaultsBySlot[mapSlot];
        return reader.Parse(vertex, fragment, path => path == key && existingMap != null
            ? existingMap : throw new InvalidDataException(), layer);
    }
}

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private readonly Dictionary<(string Scope, string Shader), int> _variantFlags = [];
        private readonly List<VariantPair> _sharedPrograms = [];
        private int _savedPrograms;
        private int _sharedAdditivePrograms;
        private int _captureRequests;
        private bool _usesAdditive;

        private void RegisterShaderVariants(WallpaperObjectIr node)
        {
            if (node.Model is { Source: not WallpaperLayerSource.Image, Texture: null } && node.Effects.Length != 0)
                _captureRequests++;
            foreach (var effect in node.Effects)
            {
                if (effect.Graph is not { Steps: [var step], History: null, Feedback.Length: 0 } ||
                    Value(Field(effect.Instance, "visible")).ValueKind == JsonValueKind.False) continue;
                var key = (step.Scope, step.Shader);
                _usesAdditive |= Number(ComboValue(step.Material, step.Override, "BLENDMODE")) == 31;
                // Two bits per switch record observed off/on declarations.
                int flags = _variantFlags.GetValueOrDefault(key);
                _variantFlags[key] = flags | Flags("WRITEALPHA") | Flags("ANTIALIAS") << 2;

                int Flags(string name)
                {
                    var field = ComboValue(step.Material, step.Override, name);
                    if (field.ValueKind == JsonValueKind.Undefined) return 1;
                    return field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out int value) &&
                        value is 0 or 1 ? 1 << value : 0;
                }
            }
        }

        // Only the instruction stream is shared. Each invocation keeps its
        // original uniform slots, timelines, textures and script instance.
        private sealed record VariantPair(Inst[] Off, Inst[] On, Inst[] Code, int Selector, int Mask)
        {
            internal bool Additive { get; init; }
            private int _compiled;

            internal bool Record(WallpaperDialect shader)
            {
                if (_compiled == 3 || !ReferenceEquals(shader.Instructions, Code)) return false;
                _compiled |= shader.Constants[Selector].X == 1 ? 2 : 1;
                return _compiled == 3;
            }

            internal WallpaperDialect? Apply(WallpaperDialect shader)
            {
                if (shader.Constants.Length > Selector || shader.TextureMask != Mask) return null;
                bool enabled = On.AsSpan().SequenceEqual(shader.Instructions);
                if (!enabled && !Off.AsSpan().SequenceEqual(shader.Instructions)) return null;
                var values = new Vector4[Selector + 1];
                shader.Constants.CopyTo(values);
                values[Selector].X = enabled ? 1 : 0;
                return shader with { Instructions = Code, Constants = values };
            }
        }

        private WallpaperDialect ShareVariant(WallpaperRenderStep step, WallpaperDialectReader reader,
            byte[] vertex, byte[] fragment, WallpaperDialect shader)
        {
            if (shader.Bands != null || Array.Exists(shader.Instructions,
                static instruction => instruction.Op is Op.KernelOffset or Op.TableOffset)) return shader;
            // Different authored packs may apply a saturated or unclamped
            // addition to exactly the same time-dependent image and masks.
            // Only try this when the scene can exceed the copy budget.
            bool additive = _captureRequests > SnapshotLimit && _usesAdditive && reader.BlendMode is 9 or 31 &&
                shader.Audio.Length == 0 && shader.TextureMask == 7 && shader.Samples == 3 &&
                shader.Textures[1] != null && shader.Textures[2] != null &&
                Array.Exists(shader.Instructions, static op => op.Op == Op.Time);
            if (!additive && shader.Audio.Length == 0 && step.LayerTexture == null) return shader;
            foreach (var pair in _sharedPrograms)
                if (pair.Apply(shader) is { } shared) return shared;
            int flags = _variantFlags.GetValueOrDefault((step.Scope, step.DeclaredShader ?? step.Shader));
            string? name = additive ? "BLENDMODE" : (flags & 3) == 3 ? "WRITEALPHA" : (flags >> 2) == 3 ? "ANTIALIAS" : null;
            int bytes = vertex.Length + fragment.Length;
            if (name == null || _dialectAttempts < 1 || _dialectBytes < bytes ||
                _sharedPrograms.Count >= WallpaperDialectHlsl.MaxPrograms) return shader;
            cancellation.ThrowIfCancellationRequested();
            _dialectAttempts--;
            _dialectBytes -= bytes;
            try
            {
                int enabled = additive ? (reader.BlendMode == 31 ? 1 : 0) : new EffectInputs(step).Combo(name);
                if (enabled is not (0 or 1)) return shader;
                int other = additive ? (enabled == 1 ? 9 : 31) : 1 - enabled;
                bool overlayMap = reader.MediaInputs?[1] != null && shader.TextureMask == 7 &&
                    shader.Textures[2] != null;
                int slot = overlayMap ? 2 : 1;
                var alternate = reader.Alternate(name, other, vertex, fragment, step.LayerTexture,
                    additive || overlayMap ? shader.Textures[slot] : null, slot);
                var pair = enabled == 1 ? Merge(alternate, shader) : Merge(shader, alternate);
                if (pair == null) return shader;
                if (additive) pair = pair with { Additive = true };
                _sharedPrograms.Add(pair);
                return pair.Apply(shader)!;
            }
            catch (Exception e) when (IsDeclarationError(e))
            {
                // Only the active variant is required to be valid.
                return shader;
            }
        }

        // Intern identical SSA expressions in dependency order. Reject any
        // extra sampling, derivative, loop or projection. The uniform select
        // preserves both outputs exactly, even for a discontinuous alpha edge.
        private static VariantPair? Merge(WallpaperDialect off, WallpaperDialect on)
        {
            int selector = Math.Max(off.Constants.Length, on.Constants.Length);
            bool timed = Array.Exists(off.Instructions, static op => op.Op == Op.Time) &&
                Array.Exists(on.Instructions, static op => op.Op == Op.Time);
            if (selector >= WallpaperDialectHlsl.MaxConstants || off.TextureMask != on.TextureMask ||
                off.Samples != on.Samples || !off.Audio.AsSpan().SequenceEqual(on.Audio)) return null;
            var code = new List<Inst>();
            var ids = new Dictionary<Inst, int>();
            int a = Append(off.Instructions);
            int b = Append(on.Instructions);
            if (a < 0 || b < 0 || a == b || code.Count + 5 > WallpaperDialectHlsl.MaxInstructions ||
                code.Count > Math.Min(off.Instructions.Length, on.Instructions.Length) + 24) return null;
            int start = code.Count;
            code.Add(new(Op.Constant, Index: selector));
            code.Add(new(Op.Swizzle, start, Index: 0x100));
            code.Add(new(Op.Literal));
            code.Add(new(Op.Greater, start + 1, start + 2));
            code.Add(new(Op.Select, start + 3, b, a));
            Inst[] merged = [.. code];
            if (WallpaperDialectHlsl.SampleCost(merged) != off.Samples) return null;
            return new(off.Instructions, on.Instructions, merged, selector, off.TextureMask);

            int Append(Inst[] instructions)
            {
                Span<int> remap = stackalloc int[instructions.Length];
                for (int i = 0; i < instructions.Length; i++)
                {
                    var op = instructions[i];
                    // Do not acquire new time, pointer or camera dependencies
                    // for the inactive path. Only identical audio layouts qualify.
                    if (!timed && op.Op == Op.Time || op.Op is >= Op.FrameTime and <= Op.ProjectLayer or >= Op.Parallax ||
                        op.Value == 0 && float.IsNegative(op.Value)) return -1;
                    op = op with
                    {
                        A = op.A < 0 ? -1 : remap[op.A], B = op.B < 0 ? -1 : remap[op.B],
                        C = op.C < 0 ? -1 : remap[op.C], D = op.D < 0 ? -1 : remap[op.D]
                    };
                    if (!ids.TryGetValue(op, out int id))
                    {
                        id = code.Count;
                        ids.Add(op, id);
                        code.Add(op);
                    }
                    remap[i] = id;
                }
                return remap[^1];
            }
        }
    }
}
