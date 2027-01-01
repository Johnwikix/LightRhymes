using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

// Project the last published instance, never its source layer. The latter
// can be hidden, moved, or using a different timeline and parent transform.
internal sealed record WallpaperCloneRegion(WallpaperScriptPose? Parent, WallpaperJoint? Attachment, double FocalScale)
{
    internal bool TryProject(WallpaperScriptPlayer player, in WallpaperScriptFrame frame,
        in WallpaperDynamicLayer layer, out Vector2 uv)
    {
        uv = default;
        if (!frame.Inside || !layer.Visible || layer.Size.X == 0 || layer.Size.Y == 0) return false;
        var pose = layer.ResolvePose(player, frame.PoseSeconds, Parent, Attachment);
        if (!pose.Visible) return false;
        var camera = frame.View != null ? layer.Perspective ? frame.View.Override : frame.View.Scene :
            frame.CameraTrack?.Sample(frame.PoseSeconds, frame.Screen.X / Math.Max(frame.Screen.Y, 1))
            ?? WallpaperSceneCamera.Canvas((int)frame.Canvas.X, (int)frame.Canvas.Y, frame.Canvas.X,
                frame.Canvas.Y, layer.Perspective ? frame.ProjectionHeight * FocalScale : 0);
        var quad = WallpaperProjectedQuad.Create(pose.World, layer.Size.X, layer.Size.Y, layer.Anchor, camera);
        var reference = pose.Reference(frame.Canvas.Y, true)!.Value;
        var shift = frame.Camera?.Offset(reference.X, reference.Y, layer.ParallaxDepth) ?? Vector2.Zero;
        var ndc = frame.View != null ? frame.CursorClip - shift * frame.View.ClipScale :
            frame.CameraTrack != null ? frame.CursorClip :
            (frame.Cursor - new Vector2(shift.X, -shift.Y)) * 2 / frame.Canvas - Vector2.One;
        if (!quad.Valid || !quad.TryLocal(ndc, out var local) || !float.IsFinite(local.LengthSquared())) return false;
        uv = local + new Vector2(.5f);
        return Math.Abs(local.X) <= .5f && Math.Abs(local.Y) <= .5f;
    }
}

// The loader alone assigns the six v6 image words. Preserve the original two
// three-word slots for existing modules. Larger sets use consecutive lanes.
internal readonly record struct WallpaperCloneSlot(int Index, int Width, int Offset);
internal readonly record struct WallpaperCloneLayout(WallpaperCloneSlot[]? Slots)
{
    internal bool Enabled => Slots is { Length: > 0 };
}

internal readonly record struct WallpaperCloneValues(Vector3 First, Vector3 Second, int Mask)
{
    internal float Lane(int index) => index < 3 ? First[index] : Second[index - 3];
}

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private Dictionary<int, string>? _cloneFactories;

        // The dynamic snapshot already transports these standard properties.
        // Reject a partially projected layer before replacing any ES module.
        private bool PrepareCloneLayer(JsonElement layer, out int[]? indices)
        {
            indices = null;
            List<(int Index, string? Factory)>? slots = null;
            foreach (var field in layer.EnumerateObject())
            {
                var source = Field(field.Value, "script");
                bool animated = !Empty(Field(field.Value, "animation"));
                if (!animated && Empty(source)) continue;
                if (field.Name is not ("origin" or "angles" or "scale" or "alpha" or "color" or "visible"))
                    return false;
                int id = -1;
                foreach (var (program, info) in _declarations)
                {
                    if (program.Index < 0 || !info.Owner.Equals(layer) || !info.Property.Equals(field.Value) ||
                        info.Key != field.Name || animated && info.Tracks == null) continue;
                    id = program.Index;
                    break;
                }
                if (id < 0) return false;
                string? factory = null;
                if (!Empty(source) && (source.ValueKind != JsonValueKind.String ||
                    source.GetString() is not { Length: > 0 and <= 16384 } text ||
                    (factory = new CloneModule(text).Build()) == null)) return false;
                (slots ??= []).Add((id, factory));
                if (slots.Count > 6) return false;
            }
            if (slots == null) return true;
            slots.Sort(static (a, b) => a.Index.CompareTo(b.Index));
            indices = new int[slots.Count];
            for (int i = 0; i < slots.Count; i++)
            {
                var (id, factory) = slots[i];
                indices[i] = id;
                if (factory != null) (_cloneFactories ??= [])[id] = factory;
            }
            return true;
        }

        private WallpaperCloneLayout PrepareCloneMaterial(WallpaperDialect shader, JsonElement layer, JsonElement effect)
        {
            var scripts = new SortedDictionary<int, (int Width, string? Factory)>();
            int lanes = 0;
            foreach (var binding in shader.Bindings)
            {
                if (binding.Script is not { } script) continue;
                int id = script.Index;
                if (id < 0 || binding.Width is < 1 or > 3 || binding.Width != script.Initial.Size ||
                    _declarations[script] is not { Boolean: false, MeshPart: < 0 } info ||
                    !info.Owner.Equals(layer) || !info.Effect.Equals(effect) ||
                    !Empty(Field(info.Property, "animation")) && info.Tracks == null)
                    return default;
                if (scripts.ContainsKey(id)) continue;
                lanes += binding.Width;
                if (lanes > 6) return default;
                string? factory = null;
                var source = Field(info.Property, "script");
                if (!Empty(source))
                {
                    if (source.ValueKind != JsonValueKind.String ||
                        source.GetString() is not { Length: > 0 and <= 16384 } text ||
                        (factory = new CloneModule(text).Build()) == null) return default;
                }
                else if (info.Tracks == null) return default;
                scripts.Add(id, (binding.Width, factory));
            }
            if (scripts.Count == 0) return default;
            var slots = new WallpaperCloneSlot[scripts.Count];
            int index = 0, offset = 0;
            // Commit only after every declaration has been admitted.
            foreach (var (id, script) in scripts)
            {
                if (script.Factory != null) (_cloneFactories ??= [])[id] = script.Factory;
                slots[index++] = new(id, script.Width, offset);
                offset += scripts.Count <= 2 ? 3 : script.Width;
            }
            return new(slots);
        }

        // Only rewrite module declarations. Keep the body, including template
        // substitutions, in its original line positions for QuickJS diagnostics.
        private sealed class CloneModule(string source)
        {
            private readonly StringBuilder _body = new(source);
            private readonly StringBuilder _imports = new();
            private readonly Dictionary<string, string> _exports = new(StringComparer.Ordinal);
            private int _at, _start;
            private char Peek => _at < source.Length ? source[_at] : '\0';

            internal string? Build()
            {
                if (!Scan('\0', 0) || _exports.Count == 0) return null;
                _imports.Append("export default __cloneScope=>{const {thisLayer,thisObject,thisProperty,createScriptProperties}=__cloneScope;")
                    .Append(_body).Append('\n');
                // Resolve alias targets while the worker still has the
                // module's exception boundary. Getters preserve live bindings.
                foreach (var local in _exports.Values)
                    _imports.Append(";void ").Append(local);
                _imports.Append(";return {");
                foreach (var (name, local) in _exports)
                    _imports.Append("get ").Append(name).Append("(){return ").Append(local).Append(";},");
                return _imports.Append("};};").ToString();
            }

            private bool Export(string local, string name) =>
                _exports.Count < 24 && name is not ("__proto__" or "default") &&
                _exports.TryAdd(name, local);

            private bool Scan(char close, int depth)
            {
                if (depth > 48) return false;
                bool operand = false, exportedVariable = false;
                string previous = "";
                while (Token() is { } token)
                {
                    if (token.Length == 0) return close == '\0';
                    char c = token[0];
                    if (c is ')' or ']' or '}') return c == close;
                    if (token is "await" or "arguments" or "__cloneScope" or "\\" ||
                        token == "return" && depth == 0) return false;
                    if (token is "import" or "export")
                    {
                        if (depth != 0 || previous == "." || !Declaration(token, _start, out exportedVariable)) return false;
                        operand = false;
                    }
                    else if (c is '(' or '[' or '{')
                    {
                        if (!Scan(c == '(' ? ')' : c == '[' ? ']' : '}', depth + 1)) return false;
                        operand = c == '[' || c == '(' && previous is not ("if" or "while" or "for" or "with" or "catch" or "switch");
                    }
                    else if (c is '\'' or '"' or '\u0060')
                    {
                        if (!Quoted(c, depth)) return false;
                        operand = true;
                    }
                    else
                    {
                        // Only commas at module scope continue a declaration.
                        if (exportedVariable && c == ',')
                        {
                            if (Token() is not { } name || !Identifier(name) || !Export(name, name) ||
                                Token() != "=") return false;
                            operand = false;
                            previous = "=";
                            continue;
                        }
                        if (c == ';') exportedVariable = false;
                        if (c == '/' && !operand)
                        {
                            if (!Pattern()) return false;
                            operand = true;
                            previous = "/";
                            continue;
                        }
                        operand = Word(c) && token is not ("case" or "return" or "throw" or "delete" or "typeof" or
                            "void" or "new" or "in" or "instanceof" or "yield" or "of" or "else" or "do" or "default" or
                            "break" or "continue" or "debugger");
                    }
                    previous = token;
                }
                return false;
            }

            private bool Declaration(string kind, int start, out bool variable)
            {
                variable = false;
                int end = _at;
                var token = Token();
                if (kind == "import")
                {
                    _imports.Append("import ");
                    if (token == "*")
                    {
                        if (Token() != "as" || Token() is not { } name || !Identifier(name)) return false;
                        _imports.Append("* as ").Append(name);
                    }
                    else if (token != "{" || !Names(import: true)) return false;
                    if (Token() != "from" || Token() is not ("'" or "\"")) return false;
                    char quote = source[_start];
                    if (!Quoted(quote, 0)) return false;
                    string library = source[(_start + 1)..(_at - 1)];
                    if (library is not ("WEMath" or "WEColor" or "WEVector")) return false;
                    _imports.Append(" from '").Append(library).Append("';");
                    end = _at;
                }
                else if (token == "{")
                {
                    if (!Names(import: false)) return false;
                    end = _at;
                }
                else if (token is "function" or "let" or "const" or "var")
                {
                    if (Token() is not { } name || !Identifier(name) || !Export(name, name)) return false;
                    variable = token != "function";
                    if (variable && Token() != "=") return false;
                }
                else return false;
                if (end == _at)
                {
                    // Exclude re-exports and import attributes.
                    var next = Token();
                    if (next == null || next is "from" or "with" or "assert" ||
                        next is not ("" or ";") && !source.AsSpan(end, _start - end).ContainsAny("\r\n\u2028\u2029"))
                        return false;
                    _at = end;
                }
                for (int i = start; i < end; i++)
                    if (!char.IsWhiteSpace(_body[i])) _body[i] = ' ';
                return true;
            }

            private bool Names(bool import)
            {
                if (import) _imports.Append('{');
                int count = 0;
                while (true)
                {
                    string? token = Token();
                    if (token == "}") break;
                    if (token == null || !Identifier(token) || ++count > 64) return false;
                    string name = token;
                    var separator = Token();
                    if (separator == "as")
                    {
                        if (Token() is not { } alias || !Identifier(alias)) return false;
                        name = alias;
                        separator = Token();
                    }
                    if (import) _imports.Append(token).Append(" as ").Append(name).Append(',');
                    else if (!Export(token, name)) return false;
                    if (separator == "}") break;
                    if (separator != ",") return false;
                }
                if (import) _imports.Append('}');
                return true;
            }

            private static bool Word(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';
            private static bool Identifier(string token) => token.Length > 0 && Word(token[0]) &&
                !char.IsDigit(token[0]) && token is not ("__cloneScope" or "arguments" or "await");

            // Keep literal text opaque, including escaped slashes, character
            // classes and braces that look like an export declaration.
            private bool Pattern()
            {
                bool inClass = false;
                while (_at < source.Length)
                {
                    char c = source[_at++];
                    if (c is '\r' or '\n' or '\u2028' or '\u2029') return false;
                    if (c == '\\') _at++;
                    else if (c == '[') inClass = true;
                    else if (c == ']') inClass = false;
                    else if (c == '/' && !inClass)
                    {
                        while (char.IsAsciiLetter(Peek)) _at++;
                        return true;
                    }
                }
                return false;
            }

            private bool Quoted(char quote, int depth)
            {
                while (_at < source.Length)
                {
                    char c = source[_at++];
                    if (c == quote) return true;
                    if (c == '\\') _at++;
                    else if (quote == '\u0060' && c == '$' && Peek == '{')
                    {
                        _at++;
                        if (!Scan('}', depth + 1)) return false;
                    }
                }
                return false;
            }

            private string? Token()
            {
                while (_at < source.Length)
                {
                    _start = _at;
                    char c = source[_at++];
                    if (char.IsWhiteSpace(c) || c == '\ufeff') continue;
                    if (c == '/' && Peek == '/')
                    {
                        while (_at < source.Length && Peek is not ('\n' or '\r' or '\u2028' or '\u2029')) _at++;
                        continue;
                    }
                    if (c == '/' && Peek == '*')
                    {
                        int end = source.IndexOf("*/", _at + 1, StringComparison.Ordinal);
                        if (end < 0) return null;
                        _at = end + 2;
                        continue;
                    }
                    if (Word(c)) while (Word(Peek)) _at++;
                    return source[_start.._at];
                }
                _start = _at;
                return "";
            }
        }
    }
}
