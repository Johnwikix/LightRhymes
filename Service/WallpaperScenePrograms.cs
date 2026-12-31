using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        // An editor-only change is still eligible for the authored dialect.
        // It does not make a native fallback an unverified material contract.
        private enum ShaderCompatibility { Installed, EditorVariant, Variant, Incompatible }
        private readonly Dictionary<(string Scope, string Shader), ShaderCompatibility> _shaderProfiles = [];
        private readonly Dictionary<(string Scope, string Shader, bool Mask), string?> _aliases = [];
        private static readonly string[] Stages = [".vert", ".frag"];

        // Preserve the original shader and scope on the source IR. A familiar file
        // name only selects a candidate. Both stages and their includes must agree.
        private WallpaperEffectIr ResolvePrograms(WallpaperEffectIr effect)
        {
            if (effect.Graph is not { } graph || !graph.CanLower && !HasLayerInput(graph)) return effect;
            WallpaperRenderStep[]? projected = null;
            for (int i = 0; i < graph.Steps.Length; i++)
            {
                var step = graph.Steps[i];
                if (step.Kind != WallpaperOperationKind.Draw) continue;
                int separator = step.Shader.LastIndexOf('/');
                var name = step.Shader[(separator + 1)..];
                string program = "effects/" + name;
                if (step.Shader == program) continue;
                string? folder = name switch
                {
                    "blur_precise_gaussian" => "blurprecise",
                    "blur_downsample4" or "blur_gaussian" or "blur_combine" => "blur",
                    "godrays_downsample2" or "godrays_cast" or "godrays_gaussian" or "godrays_combine" => "godrays",
                    "motionblur_accumulation" or "motionblur_combine" => "motionblur",
                    "glitter_prepare" or "glitter_combine" => "glitter",
                    "tint" or "opacity" or "shake" or "waterwaves" or "waterripple" or "waterflow" or
                        "iris" or "spin" or "pulse" or "foliagesway" or "blend" or "blendgradient" => name,
                    _ => null
                };
                if (folder == null) continue;
                bool mask = ExplicitMask(step, program);
                var key = (step.Scope, step.Shader, mask);
                if (!_aliases.TryGetValue(key, out var alias))
                    _aliases[key] = alias = CheckProgram(step, program, "effects/" + folder + "/", mask) ==
                        ShaderCompatibility.Installed ? program : null;
                if (alias == null) continue;
                projected ??= (WallpaperRenderStep[])graph.Steps.Clone();
                projected[i] = step with { Shader = alias, DeclaredShader = step.Shader };
            }
            return projected == null ? effect : effect with { Graph = graph with { Steps = projected } };
        }

        private static bool ExplicitMask(WallpaperRenderStep step, string program)
        {
            var values = new EffectInputs(step);
            return program == "effects/opacity" && values.Texture(1) != null && values.Combo("MASK", 1) == 1;
        }

        private ShaderCompatibility InspectShader(WallpaperRenderStep step)
        {
            // ResolvePrograms proves the original pair of stages against a
            // canonical installed program. Reuse only that exact proof. A
            // subsequent change of scope or of the active mask invalidates it.
            if (step.DeclaredShader is { } declared)
            {
                var alias = (step.Scope, declared, ExplicitMask(step, step.Shader));
                return _aliases.TryGetValue(alias, out var verified) && verified == step.Shader
                    ? ShaderCompatibility.Installed : ShaderCompatibility.Incompatible;
            }
            var key = (step.Scope, step.Shader);
            if (_shaderProfiles.TryGetValue(key, out var result)) return result;
            return _shaderProfiles[key] = CheckProgram(step, step.Shader, step.Scope);
        }

        private ShaderCompatibility CheckProgram(WallpaperRenderStep step, string referenceName, string scope,
            bool mask = false)
        {
            var result = ShaderCompatibility.Installed;
            foreach (string suffix in Stages)
            {
                var data = assets.ReadShader("shaders/" + step.Shader + suffix, step.Scope);
                if (data == null || !Contract(data, step.Scope, suffix == ".frag"))
                    return ShaderCompatibility.Incompatible;
                byte[]? reference = assets.ReadBuiltinShader("shaders/" + referenceName + suffix, scope);
                bool labelChanged = false;
                if (reference == null || !SameSource(data, reference, out labelChanged) &&
                    !(suffix == ".frag" && SameHistorySource(referenceName, data, reference)) &&
                    !(mask && suffix == ".frag" && SameMaskedSource(data, reference)))
                    result = ShaderCompatibility.Variant;
                else if (labelChanged && result == ShaderCompatibility.Installed)
                    result = ShaderCompatibility.EditorVariant;
            }
            return result;
        }

        // The native history path validates the current and previous image
        // edges, and accepts only a binary mask with a supplied texture when
        // enabled. Its editor default therefore cannot supply a live texture.
        // Check the exact sampler roles and the rest of both stages verbatim.
        private static bool SameHistorySource(string program, ReadOnlySpan<byte> authored, ReadOnlySpan<byte> installed)
        {
            if (program is not ("effects/motionblur_accumulation" or "effects/motionblur_combine") ||
                authored.Length > 16384 || installed.Length > 16384) return false;
            bool accumulation = program == "effects/motionblur_accumulation";
            int slots = 0;
            bool condition = false;
            while (!authored.IsEmpty && !installed.IsEmpty)
            {
                var a = Line(ref authored).TrimEnd((byte)'\r');
                var b = Line(ref installed).TrimEnd((byte)'\r');
                if (accumulation && !condition && b.SequenceEqual("#if MASK"u8) &&
                    (a.SequenceEqual("#if MASK == 1"u8) || a.SequenceEqual(b)))
                {
                    condition = true;
                    continue;
                }
                if (!b.StartsWith("uniform sampler2D "u8))
                {
                    if (!a.SequenceEqual(b) || b.StartsWith("#"u8) && !b.SequenceEqual("#endif"u8)) return false;
                    continue;
                }
                int marker = b.IndexOf("; // "u8);
                if (marker < 0 || a.Length < marker + 5 || !a[..(marker + 5)].SequenceEqual(b[..(marker + 5)]))
                    return false;
                int slot = b[..marker] switch
                {
                    _ when b[..marker].SequenceEqual("uniform sampler2D g_Texture0"u8) => 0,
                    _ when accumulation && b[..marker].SequenceEqual("uniform sampler2D g_Texture1"u8) => 1,
                    _ when accumulation && b[..marker].SequenceEqual("uniform sampler2D g_Texture2"u8) => 2,
                    _ => -1
                };
                if (slot < 0 || (slots & 1 << slot) != 0) return false;
                slots |= 1 << slot;
                try
                {
                    var options = new JsonDocumentOptions { MaxDepth = 2, AllowDuplicateProperties = false };
                    var old = JsonElement.Parse(a[(marker + 5)..], options);
                    var current = JsonElement.Parse(b[(marker + 5)..], options);
                    if (old.ValueKind != JsonValueKind.Object || current.ValueKind != JsonValueKind.Object) return false;
                    if (slot == 2)
                    {
                        if (Field(current, "combo").GetString() != "MASK" ||
                            Field(current, "mode").GetString() != "opacitymask" ||
                            current.GetPropertyCount() != 4 || old.GetPropertyCount() != 6 ||
                            Field(old, "material").GetString() != "mask" ||
                            Field(old, "default").GetString() != "util/white") return false;
                    }
                    else if (current.GetPropertyCount() != 1 || Field(current, "hidden").ValueKind != JsonValueKind.True ||
                        old.GetPropertyCount() != 3 ||
                        Field(old, "material").GetString() != (slot == 0 ? "framebuffer" : "previous") ||
                        string.IsNullOrWhiteSpace(Field(old, "label").GetString())) return false;
                    foreach (var item in current.EnumerateObject())
                        if (!old.TryGetProperty(item.Name, out var value) || !JsonElement.DeepEquals(item.Value, value))
                            return false;
                }
                catch (JsonException) { return false; }
                catch (InvalidOperationException) { return false; }
            }
            return authored.IsEmpty && installed.IsEmpty && condition == accumulation && slots == (accumulation ? 7 : 1);
        }

        // A material with an explicitly bound opacity mask fixes MASK=1. Accept
        // only a direct conditional over this known switch. No macro expansion,
        // expressions, nested directives or implicit defaults are interpreted.
        private static bool SameMaskedSource(byte[] authored, byte[] installed)
        {
            if (authored.Length > 16384 || installed.Length > 16384) return false;
            var actual = Active(authored);
            var expected = Active(installed);
            return actual != null && expected != null && actual.ToString() == expected.ToString();

            static StringBuilder? Active(byte[] source)
            {
                var output = new StringBuilder();
                int state = 0;
                bool input = false, mask = false;
                foreach (var raw in Encoding.ASCII.GetString(source).Split('\n'))
                {
                    var line = raw.Trim();
                    if (line.Length == 0) continue;
                    if (line.Contains('\\') || line.Contains('?') || line.Contains("/*", StringComparison.Ordinal))
                        return null;
                    if (line.Contains('#'))
                    {
                        state = (state, line) switch
                        {
                            (0, "#if MASK") => 1,
                            (1, "#else") => 2,
                            (1 or 2, "#endif") => 0,
                            _ => -1
                        };
                        if (state < 0) return null;
                        continue;
                    }
                    if (state == 2) continue;
                    int comment = line.IndexOf("//", StringComparison.Ordinal);
                    if (comment > 0 && line[..comment].TrimEnd() is "uniform sampler2D g_Texture0;" or
                        "uniform sampler2D g_Texture1;")
                    {
                        string declaration = line[..comment].TrimEnd();
                        bool second = declaration.EndsWith("1;", StringComparison.Ordinal);
                        if (second ? mask : input) return null;
                        if (!ImageAnnotation(line[(comment + 2)..], second)) return null;
                        if (second) mask = true;
                        else input = true;
                        line = declaration;
                    }
                    output.Append(line).Append('\n');
                }
                return state == 0 && input && mask ? output : null;
            }

            // Old metadata provides editor labels and a default for the two
            // explicitly supplied slots. Neither changes the active bindings.
            static bool ImageAnnotation(string json, bool mask)
            {
                try
                {
                    var data = JsonElement.Parse(json, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
                    if (data.ValueKind != JsonValueKind.Object ||
                        (mask ? Text(data, "mode") != "opacitymask" : !Enabled(data, "hidden"))) return false;
                    foreach (var item in data.EnumerateObject())
                    {
                        bool valid = (mask, item.Name) switch
                        {
                            (_, "label") or (false, "hidden") or (true, "paintdefaultcolor" or "mode") => true,
                            (_, "material") => Text(data, "material") == (mask ? "mask" : "framebuffer"),
                            (true, "default") => Text(data, "default") == "util/white",
                            (true, "combo") => Text(data, "combo") == "MASK",
                            _ => false
                        };
                        if (!valid) return false;
                    }
                    return true;
                }
                catch (JsonException) { return false; }
            }
        }

        // Never discard source lines, directives or comments. Only a numeric
        // uniform with an unchanged, explicit binding can vary its editor label.
        private static bool SameSource(ReadOnlySpan<byte> data, ReadOnlySpan<byte> reference, out bool labelChanged)
        {
            labelChanged = false;
            if (data.SequenceEqual(reference)) return true;
            int annotations = 0;
            while (!data.IsEmpty && !reference.IsEmpty)
            {
                var a = Line(ref data);
                var b = Line(ref reference);
                if (a.SequenceEqual(b)) continue;
                int marker = a.IndexOf("// {"u8);
                if (marker < 0 || marker != b.IndexOf("// {"u8) || !a[..marker].SequenceEqual(b[..marker]) ||
                    ++annotations > 64 || a.Length > 4096 || b.Length > 4096) return false;
                try
                {
                    var options = new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false };
                    var first = JsonElement.Parse(a[(marker + 3)..], options);
                    var second = JsonElement.Parse(b[(marker + 3)..], options);
                    if (JsonElement.DeepEquals(first, second)) continue;
                    if (!OnlyLabelChanged(a[..marker], first, second)) return false;
                    labelChanged = true;
                }
                catch (JsonException) { return false; }
                // JsonElement can defer UTF-8 / surrogate validation until a
                // string is inspected. An invalid label cannot establish parity.
                catch (InvalidOperationException) { return false; }
            }
            return data.IsEmpty && reference.IsEmpty;
        }

        private static bool OnlyLabelChanged(ReadOnlySpan<byte> declaration, JsonElement a, JsonElement b)
        {
            if (!declaration.StartsWith("uniform "u8) || !declaration.EndsWith("; "u8) ||
                a.ValueKind != JsonValueKind.Object || b.ValueKind != JsonValueKind.Object ||
                a.GetPropertyCount() != b.GetPropertyCount() ||
                !a.TryGetProperty("material", out var material) || material.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(material.GetString()) ||
                !a.TryGetProperty("label", out var label) || label.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(label.GetString()) ||
                !b.TryGetProperty("label", out label) || label.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(label.GetString())) return false;
            var fields = Encoding.ASCII.GetString(declaration[..^2]).Split(' ');
            if (fields is not ["uniform", "float" or "vec2" or "vec3" or "vec4", var name] ||
                name.Length == 0 || char.IsAsciiDigit(name[0])) return false;
            foreach (char ch in name)
                if (!char.IsAsciiLetterOrDigit(ch) && ch != '_') return false;
            foreach (var field in a.EnumerateObject())
                if (!field.NameEquals("label") && (!b.TryGetProperty(field.Name, out var value) ||
                    !JsonElement.DeepEquals(field.Value, value))) return false;
            return true;
        }

        private static ReadOnlySpan<byte> Line(ref ReadOnlySpan<byte> data)
        {
            int end = data.IndexOf((byte)'\n');
            var line = end < 0 ? data : data[..end];
            data = end < 0 ? default : data[(end + 1)..];
            return line;
        }

        private bool Contract(ReadOnlySpan<byte> data, string scope, bool fragment, bool particle = false)
        {
            if (data.Contains((byte)0)) return false;
            bool main = false, sampler = !fragment, block = false;
            int includes = 0;
            while (!data.IsEmpty)
            {
                var line = Line(ref data);
                if (block)
                {
                    int end = line.IndexOf("*/"u8);
                    if (end < 0) continue;
                    block = false;
                    line = line[(end + 2)..];
                }
                int comment = line.IndexOf("//"u8);
                if (comment >= 0) line = line[..comment];
                int start = line.IndexOf("/*"u8);
                if (start >= 0)
                {
                    block = line[(start + 2)..].IndexOf("*/"u8) < 0;
                    line = line[..start];
                }
                line = line.TrimStart((byte)' ').TrimStart((byte)'\t');
                if (line.StartsWith("void main("u8) || line.StartsWith("void main ("u8) ||
                    line.IndexOf("; void main("u8) >= 0) main = true;
                if (line.StartsWith("uniform sampler2D g_Texture0;"u8)) sampler = true;
                if (line.IsEmpty || line[0] != (byte)'#') continue;
                var directive = line[1..].TrimStart((byte)' ').TrimStart((byte)'\t');
                if (!directive.StartsWith("include"u8)) continue;
                if (++includes > 8 || line.Length > 128) return false;
                string include = Encoding.ASCII.GetString(directive[7..]).Trim();
                if (include is not ("\"common.h\"" or "\"common_blending.h\"" or "\"common_blur.h\"" or
                    "\"common_composite.h\"" or "\"common_perspective.h\"") &&
                    !(particle && include == (fragment ? "\"common_fragment.h\"" : "\"common_particles.h\""))) return false;
                string name = include[1..^1];
                if (!SameHeader(name, scope)) return false;
                if (name == "common_composite.h" &&
                    (!SameHeader("common.h", scope) || !SameHeader("common_blending.h", scope))) return false;
            }
            return main && sampler && !block;
        }

        private bool SameHeader(string name, string scope)
        {
            string path = "shaders/" + name;
            var actual = assets.ReadShader(path, scope);
            var reference = assets.ReadBuiltinShader(path, "");
            return actual != null && reference != null && actual.AsSpan().SequenceEqual(reference);
        }
    }
}
