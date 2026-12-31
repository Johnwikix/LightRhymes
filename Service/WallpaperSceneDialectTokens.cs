using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

// Only integral, declared switches are evaluated. Include bytes never enter
// the lexer: the loader authenticates known dependencies against the installation.
internal sealed partial class WallpaperDialectReader
{
    private readonly record struct Token(string Text, int Line, int Column);
    private readonly record struct Condition(bool Outer, bool Taken, bool Else);
    private readonly Dictionary<string, int> _options = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _defaults = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _formatInputs = new(StringComparer.Ordinal);
    private readonly Dictionary<(bool Vertex, int Line), JsonElement> _metadata = [];
    private readonly HashSet<string> _headers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float> _defines = new(StringComparer.Ordinal);
    private readonly HashSet<string> _integers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _inactive = new(StringComparer.Ordinal);
    private readonly List<Token> _tokens = [];
    private readonly string?[] _textures;
    private readonly Func<string, bool> _header;
    private readonly Func<string, JsonElement> _constant;
    private readonly int _inputMask;
    private readonly HashSet<string>? _materialSwitches;
    internal HashSet<string>? SiblingSwitches { get; init; }
    internal bool FramebufferEffect { get; init; }
    private bool _vertex, _layerBound;
    private bool _common, _blending, _blur, _perspective, _composite;
    private int _blendMode, _compositeMode, _mono;

    private int _sampleSites;
    private int _at, _depth, _fuel = 16384;

    internal WallpaperDialectReader(string?[] textures, int inputMask, Func<string, bool> header,
        Func<string, JsonElement> constant, JsonElement materialOptions, JsonElement options,
        HashSet<string>? materialSwitches = null)
    {
        Require(textures.Length <= 10 && (uint)inputMask <= 15, "texture binding layout");
        _textures = new string?[10];
        textures.CopyTo(_textures, 0);
        _inputMask = inputMask;
        _header = header;
        _constant = constant;
        _materialSwitches = materialSwitches;
        AddOptions(materialOptions);
        AddOptions(options);
    }

    private void AddOptions(JsonElement options)
    {
        if (options.ValueKind == JsonValueKind.Undefined) return;
        Require(options.ValueKind == JsonValueKind.Object, "combo object");
        foreach (var option in options.EnumerateObject())
        {
            Require(_options.Count < 64 && SwitchName(option.Name) && option.Value.ValueKind == JsonValueKind.Number &&
                option.Value.TryGetInt32(out _), "integral combo");
            if (_materialSwitches == null) _options[option.Name] = option.Value.GetInt32();
            else
            {
                string key = option.Name.ToUpperInvariant();
                Require(SwitchName(key) && _options.TryAdd(key, option.Value.GetInt32()), "ambiguous material combo");
            }
        }
    }

    private void Require(bool ok, string reason)
    {
        if (ok) return;
        Token t = _tokens.Count == 0 ? new("", 1, 1) : _tokens[Math.Min(_at, _tokens.Count - 1)];
        throw new InvalidDataException($"Dialect {(_vertex ? "vertex" : "fragment")} {t.Line}:{t.Column}: {reason}");
    }

    private static JsonElement Annotation(string json)
    {
        var options = new JsonDocumentOptions { MaxDepth = 6, AllowDuplicateProperties = false, AllowTrailingCommas = true };
        try { return JsonElement.Parse(json, options); }
        catch (JsonException) when (json.Contains("\"group\"", StringComparison.Ordinal))
        {
            // Some editor exports repeat the same UI group label. Do not
            // tolerate ambiguity in material or binding metadata, even nested.
            var relaxed = options;
            relaxed.AllowDuplicateProperties = true;
            var meta = JsonElement.Parse(json, relaxed);
            if (meta.ValueKind != JsonValueKind.Object) throw;
            var names = new HashSet<string>(StringComparer.Ordinal);
            string? group = null;
            foreach (var property in meta.EnumerateObject())
            {
                if (!names.Add(property.Name) && !(property.NameEquals("group") && group != null &&
                    property.Value.ValueKind == JsonValueKind.String && property.Value.ValueEquals(group))) throw;
                if (property.NameEquals("group") && property.Value.ValueKind == JsonValueKind.String)
                    group = property.Value.GetString();
                if (property.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                    _ = JsonElement.Parse(property.Value.GetRawText(), options);
            }
            return meta;
        }
    }

    private void Annotate(string comment, int line, string code)
    {
        bool combo = comment.StartsWith("[COMBO]", StringComparison.Ordinal);
        bool off = comment.StartsWith("[COMBO_OFF]", StringComparison.Ordinal) ||
            comment.StartsWith("DISABLE // [COMBO]", StringComparison.Ordinal);
        combo |= off;
        if (!combo && !code.StartsWith("uniform ", StringComparison.Ordinal)) return;
        int start = comment.IndexOf('{');
        if (start < 0) return;
        Require(comment.Length <= 4096 && _metadata.Count < 192, "annotation budget");
        var json = comment[start..];
        JsonElement meta;
        try { meta = Annotation(json); }
        catch (JsonException) when (combo && !off && string.IsNullOrWhiteSpace(code))
        {
            // A standalone editor switch uses "material" only for its UI label.
            // Recover a missing closing quote at exactly one unambiguous field
            // boundary. Never repair uniform bindings or the switch itself.
            const string prefix = "{\"material\":\"";
            int end = json.IndexOf(",\"combo\":\"", StringComparison.Ordinal);
            if (!json.StartsWith(prefix, StringComparison.Ordinal) || end <= prefix.Length ||
                json.AsSpan(prefix.Length, end - prefix.Length).ContainsAny("\"\\,:{}[]")) throw;
            meta = JsonElement.Parse(json.Insert(end, "\""), new JsonDocumentOptions
            {
                MaxDepth = 6, AllowDuplicateProperties = false
            });
            if (!meta.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                !type.ValueEquals("options") || !meta.TryGetProperty("default", out var selected) ||
                selected.ValueKind != JsonValueKind.Number || !selected.TryGetInt32(out int setting) ||
                setting is not (0 or 1)) throw;
            if (meta.TryGetProperty("require", out var prerequisite))
            {
                if (meta.GetPropertyCount() != 5 || prerequisite.ValueKind != JsonValueKind.Object ||
                    prerequisite.GetPropertyCount() != 1) throw;
                foreach (var pair in prerequisite.EnumerateObject())
                    if (!_switches.Contains(pair.Name) || pair.Value.ValueKind != JsonValueKind.Number ||
                        !pair.Value.TryGetInt32(out int flag) || flag is not (0 or 1)) throw;
            }
            else if (meta.GetPropertyCount() != 4) throw;
        }
        Require(meta.ValueKind == JsonValueKind.Object, "annotation");
        _metadata.Add((_vertex, line), meta);
        if (!_mesh && !combo && meta.TryGetProperty("formatcombo", out var format) &&
            format.ValueKind == JsonValueKind.True)
        {
            var declaration = code.Split([' ', '\t', ';'], StringSplitOptions.RemoveEmptyEntries);
            if (declaration is ["uniform", "sampler2D", var symbol] && TextureSlot(symbol, "", out int index) &&
                (_inputMask & (1 << index)) == 0 && MediaInputs?[index] == null && !(index == 1 && _layerBound) &&
                (_textures[index] ?? Label(meta, "default")) is { } source)
            {
                string option = "TEX" + index + "FORMAT";
                Require(_formatInputs.TryAdd(option, source) || _formatInputs[option] == source,
                    "conflicting format input");
            }
        }
        if (!meta.TryGetProperty("combo", out var key)) return;
        Require(key.ValueKind == JsonValueKind.String, "combo name");
        string name = key.GetString()!;
        Require(SwitchName(name), "reserved or invalid combo name");
        _switches.Add(name);
        if (off)
        {
            // Editor-disabled declarations do not introduce an active define.
            _inactive.Add(name);
            return;
        }
        int value;
        if (combo)
        {
            if (!meta.TryGetProperty("default", out var fallback)) value = 0;
            else
            {
                Require(fallback.ValueKind == JsonValueKind.Number && fallback.TryGetInt32(out _), "combo default");
                value = fallback.GetInt32();
            }
        }
        else
        {
            var parts = code.Split([' ', '\t', ';'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3 || parts[1] != "sampler2D" || !TextureSlot(parts[2], "", out int slot)) return;
            value = (_inputMask & (1 << slot)) != 0 || MediaInputs?[slot] != null || _textures[slot] != null ||
                slot == 1 && _layerBound ? 1 : 0;
            if (_options.TryGetValue(name, out int flag))
                Require(flag is 0 or 1 && (flag == 0 || value == 1), "texture switch requires an input");
            // A matched editor prerequisite (e.g. enabling a paintable mask)
            // is distinct from the sampler combo. It never supplies a texture.
            if (AllowSamplerRequirements && meta.TryGetProperty("require", out var requirements) &&
                requirements.ValueKind == JsonValueKind.Object)
                foreach (var item in requirements.EnumerateObject())
                    if (item.Value.ValueKind == JsonValueKind.Number && item.Value.TryGetInt32(out int required) &&
                        required is 0 or 1 && _options.TryGetValue(item.Name, out int actual) && required == actual)
                        _switches.Add(item.Name);
        }
        Require(!_defaults.TryGetValue(name, out int previous) || previous == value, "conflicting combo defaults");
        _defaults[name] = value;
    }

    private string[] Lines(byte[] data, bool vertex)
    {
        _vertex = vertex;
        Require(data.Length is > 0 and <= 65536, "source byte budget");
        string source = new UTF8Encoding(false, true).GetString(data).TrimStart('\uFEFF');
        Require(!source.Contains('\0') && !source.Contains("??", StringComparison.Ordinal),
            "unsupported source escape");
        string[] lines = source.ReplaceLineEndings("\n").Split('\n');
        Require(lines.Length <= 2048, "line budget");
        bool block = false;
        for (int n = 0; n < lines.Length; n++)
        {
            string s = lines[n];
            // Line splicing precedes comment removal. Never accept a possible
            // splice, even in a comment. Metadata may contain JSON escapes.
            Require(!s.AsSpan().TrimEnd().EndsWith("\\"), "unsupported line splice");
            var clean = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                if (block)
                {
                    if (s.AsSpan(i).StartsWith("*/", StringComparison.Ordinal)) { block = false; i++; clean.Append(' '); }
                }
                else if (s.AsSpan(i).StartsWith("/*", StringComparison.Ordinal)) { block = true; i++; clean.Append(' '); }
                else if (s.AsSpan(i).StartsWith("//", StringComparison.Ordinal))
                {
                    Annotate(s[(i + 2)..].Trim(), n + 1, clean.ToString().Trim());
                    break;
                }
                else
                {
                    Require(s[i] != '\\', "unsupported source escape");
                    clean.Append(s[i]);
                }
            }
            lines[n] = clean.ToString();
        }
        Require(!block, "open comment");
        return lines;
    }

    private void Lex(string[] lines, bool vertex)
    {
        _vertex = vertex;
        _at = 0;
        _tokens.Clear();
        _defines.Clear();
        _macros.Clear();
        _expansionFuel = 16384;
        List<Token> row = [];
        _sampleSites = 0;
        _integers.Clear();
        _defines.Add("HLSL", 1);
        _defines.Add("HLSL_SM40", 1);
        _integers.Add("HLSL");
        _integers.Add("HLSL_SM40");
        _common = _blending = _blur = _perspective = _composite = false;
        _meshHeader = false;
        Stack<Condition> frames = new();
        bool active = true;
        for (int n = 0; n < lines.Length; n++)
        {
            string line = lines[n];
            string s = line.Trim();
            if (s.StartsWith('#'))
            {
                _at = _tokens.Count;
                _tokens.Add(new("#", n + 1, 1));
                var parts = s[1..].Trim().Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
                string arg = parts.Length == 2 ? parts[1].Trim() : "";
                switch (parts.Length == 0 ? "" : parts[0])
                {
                    case "if":
                    case "ifdef":
                    case "ifndef":
                        Require(frames.Count < 12, "preprocessor depth");
                        bool truth = active && (parts[0] == "if" ? EquivalentDefinitions(lines, n, arg) || Test(arg) :
                            (parts[0] == "ifdef") == Defined(arg));
                        frames.Push(new(active, truth, false));
                        active = truth;
                        break;
                    case "elif":
                    case "else":
                        Require(frames.Count > 0 && !frames.Peek().Else, "conditional branch");
                        var frame = frames.Pop();
                        bool last = parts[0] == "else";
                        Require(!last || arg == "", "trailing else tokens");
                        active = frame.Outer && !frame.Taken && (last || Test(arg));
                        frames.Push(frame with { Taken = active || frame.Taken, Else = last });
                        break;
                    case "endif":
                        Require(frames.Count > 0 && arg == "", "unmatched endif");
                        active = frames.Pop().Outer;
                        break;
                    case "include" when active:
                        Require(arg is "\"common.h\"" or "\"common_blending.h\"" or "\"common_blur.h\"" or "\"common_pbr.h\"" or
                            "\"common_perspective.h\"" or "\"common_composite.h\"" ||
                            arg == (_vertex ? "\"common_vertex.h\"" : "\"common_fragment.h\""),
                            "include is not a built-in");
                        Require(!_headers.Add(arg) || _header(arg[1..^1]), "include override or missing dependency");
                        _common |= arg is "\"common.h\"" or "\"common_composite.h\"";
                        // The installed PBR header includes common.h. Neither
                        // file is parsed as source. Active PBR calls still
                        // require their own typed implementation.
                        if (arg == "\"common_pbr.h\"")
                        {
                            Require(!_headers.Add("\"common.h\"") || _header("common.h"), "common header override");
                            _common = true;
                        }
                        _meshHeader |= arg is "\"common_fragment.h\"" or "\"common_vertex.h\"";
                        if (arg == "\"common_composite.h\"")
                        {
                            Require(!_composite, "duplicate composite header");
                            _compositeMode = HeaderSwitch("COMPOSITE");
                            _mono = HeaderSwitch("COMPOSITEMONO");
                            Require(_compositeMode is >= 0 and <= 3 && _mono is 0 or 1, "composite mode");
                            _composite = true;
                        }
                        if (arg is "\"common_blending.h\"" or "\"common_composite.h\"")
                        {
                            int mode = HeaderSwitch("BLENDMODE");
                            Require(!_blending || _blendMode == mode, "conflicting blend headers");
                            _blendMode = mode;
                            _blending = true;
                        }
                        _blur |= arg == "\"common_blur.h\"";
                        _perspective |= arg == "\"common_perspective.h\"";
                        break;
                    case "define" when active:
                        var def = arg.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                        // A single alias of an immutable integer combo has the
                        // same stage-local value in expressions and conditions.
                        // Never expand arbitrary text or follow another alias.
                        if (def.Length == 2 && (_options.TryGetValue(def[1], out int value) ||
                            _defaults.TryGetValue(def[1], out value)))
                        {
                            Require(value is >= -16777216 and <= 16777216, "combo alias range");
                            _switches.Add(def[1]);
                            def[1] = value.ToString(CultureInfo.InvariantCulture);
                        }
                        if (def.Length != 2 || !SwitchName(def[0]) ||
                            !float.TryParse(def[1].EndsWith('f') ? def[1].AsSpan(0, def[1].Length - 1) : def[1].AsSpan(),
                                NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                        {
                            DefineExpression(arg, n + 1);
                            break;
                        }
                        Require(_defines.Count < 32 && !_options.ContainsKey(def[0]) && !_macros.ContainsKey(def[0]) &&
                            !_defaults.ContainsKey(def[0]) && Math.Abs(v) <= 1e10f && _defines.TryAdd(def[0], v),
                            "numeric definition");
                        // The expression parser uses the per-stage definition table.
                        // Never retroactively bind or shadow an earlier identifier.
                        foreach (var token in _tokens)
                            Require(token.Text != def[0], "definition follows identifier use");
                        if (def[1].AsSpan().TrimStart('-').TrimStart('+').IndexOfAnyExceptInRange('0','9') < 0)
                        {
                            Require(!AmbiguousInteger(def[1]) &&
                                int.TryParse(def[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) &&
                                number is >= -16777216 and <= 16777216, "integer definition range");
                            _integers.Add(def[0]);
                        }
                        break;
                    default: Require(!active, "unsupported directive"); break;
                }
                _tokens.RemoveAt(_at);
                continue;
            }
            if (!active) continue;
            row.Clear();
            _at = _tokens.Count;
            Tokenize(line, n + 1, row, 4096);
            Expand(row, 0);
        }
        Require(frames.Count == 0, "unterminated conditional");
        _tokens.Add(new("", lines.Length, 1));
        _at = 0;

        // Built-ins specialize at the include site. A macro the expression
        // lexer expands at use sites is not an absent (zero) header switch.
        int HeaderSwitch(string name)
        {
            _switches.Add(name);
            Require(!_macros.ContainsKey(name), "unsupported header switch expression");
            if (!_defines.TryGetValue(name, out float literal))
                return _options.TryGetValue(name, out int mode) ? mode : _defaults.GetValueOrDefault(name);
            Require(_integers.Contains(name), "header switch definition");
            return (int)literal;
        }
    }

    private void Tokenize(string line, int number, List<Token> target, int limit)
    {
        int i = 0;
        while (i < line.Length)
        {
            int begin = i;
            char ch = line[i++];
            if (ch is ' ' or '\t') continue;
            if (char.IsAsciiLetter(ch) || ch == '_')
                while (i < line.Length && (char.IsAsciiLetterOrDigit(line[i]) || line[i] == '_')) i++;
            else if (char.IsAsciiDigit(ch) || ch == '.' && i < line.Length && char.IsAsciiDigit(line[i]))
            {
                while (i < line.Length && char.IsAsciiDigit(line[i])) i++;
                if (ch != '.' && i < line.Length && line[i] == '.')
                {
                    i++;
                    while (i < line.Length && char.IsAsciiDigit(line[i])) i++;
                }
                if (i < line.Length && line[i] is 'e' or 'E')
                {
                    i++;
                    if (i < line.Length && line[i] is '-' or '+') i++;
                    while (i < line.Length && char.IsAsciiDigit(line[i])) i++;
                }
                if (i < line.Length && line[i] == 'f') i++;
                Require(!AmbiguousInteger(line.AsSpan(begin, i - begin)), "ambiguous integer radix");
            }
            else if (i < line.Length && line[begin..(i + 1)] is "==" or "!=" or "<=" or ">=" or
                "+=" or "-=" or "*=" or "/=" or "&&" or "||" or "++" or "--") i++;
            else Require("+-*/%<>=!(){}[];,.?:".Contains(ch), "unsupported character");
            Require(i - begin <= 96 && target.Count < limit, "token budget");
            string token = line[begin..i];
            target.Add(new(token, number, begin + 1));
        }
    }

    private static bool AmbiguousInteger(ReadOnlySpan<char> value)
    {
        if (value.Length > 0 && value[0] is '-' or '+') value = value[1..];
        return value.Length > 1 && value[0] == '0' && value.IndexOfAnyExceptInRange('0', '9') < 0;
    }

    private static bool SwitchName(string name)
    {
        if (name.Length is 0 or > 96 || name is "HLSL" or "HLSL_SM40" or "HLSL_SM30" or "GLSL" ||
            char.IsAsciiDigit(name[0])) return false;
        foreach (char c in name)
            if (c != '_' && !char.IsAsciiLetterOrDigit(c)) return false;
        return true;
    }

    // The HLSL preprocessor distinguishes a missing definition from an
    // explicit zero. Do not silently choose a path for unknown host switches.
    private bool KnownAbsent(string name) => name is "HLSL_SM30" or "GLSL" or "VERTICAL" || _inactive.Contains(name) ||
        _materialSwitches is { Count: <= 64 } && _materialSwitches.Contains(name) ||
        (SiblingSwitches?.Contains(name) == true && SwitchName(name) || name == "DIRECTDRAW" && FramebufferEffect) &&
        !_defines.ContainsKey(name) && !_macros.ContainsKey(name);

    private bool Defined(string name)
    {
        _switches.Add(name);
        bool known = _options.ContainsKey(name) || _defaults.ContainsKey(name) || _defines.ContainsKey(name) || _macros.ContainsKey(name);
        Require(known || KnownAbsent(name), "unknown backend condition");
        return known;
    }

    private bool Test(string text, int depth = 0)
    {
        Require(depth < 10 && text.Length is > 0 and <= 256, "condition budget");
        foreach (string op in new[] { "||", "&&", "==", "!=", ">=", "<=", ">", "<" })
        {
            int level = 0, i = -1;
            for (int pos = 0; pos < text.Length; pos++)
            {
                if (text[pos] == '(') level++;
                if (text[pos] == ')') level--;
                Require(level >= 0, "unbalanced condition");
                if (level == 0 && text.AsSpan(pos).StartsWith(op, StringComparison.Ordinal)) { i = pos; break; }
            }
            Require(level == 0, "unbalanced condition");
            if (i < 0) continue;
            var l = text[..i].Trim();
            var r = text[(i + op.Length)..].Trim();
            if (op == "&&") return Test(l, depth + 1) & Test(r, depth + 1);
            if (op == "||") return Test(l, depth + 1) | Test(r, depth + 1);
            int a = Switch(l), b = Switch(r);
            return op switch { "==" => a == b, "!=" => a != b, ">=" => a >= b, "<=" => a <= b, ">" => a > b, _ => a < b };
        }
        if (text.StartsWith('(') && text.EndsWith(')')) return Test(text[1..^1].Trim(), depth + 1);
        if (text.StartsWith('!')) return !Test(text[1..].Trim(), depth + 1);
        if (text.StartsWith("defined(", StringComparison.Ordinal) && text.EndsWith(')'))
            return Defined(text[8..^1].Trim());
        if (text.StartsWith("defined ", StringComparison.Ordinal)) return Defined(text[8..].Trim());
        return Switch(text) != 0;

        int Switch(string s)
        {
            if (s.StartsWith('(') && s.EndsWith(')')) s = s[1..^1].Trim();
            _switches.Add(s);
            Require(!AmbiguousInteger(s), "ambiguous integer radix");
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ||
                _options.TryGetValue(s, out n) || _defaults.TryGetValue(s, out n)) return n;
            if (_defines.TryGetValue(s, out float v) && v == (int)v) return (int)v;
            if (_formatInputs.Count != 0)
            {
                if (s == "FORMAT_RG88") return 8;
                if (s == "FORMAT_R8") return 9;
                if (_formatInputs.TryGetValue(s, out string? path))
                {
                    var pixels = _texture!(path);
                    return pixels.Channels switch { 1 => 9, 2 => 8, _ => pixels.TextureFormat };
                }
            }
            if (KnownAbsent(s)) return 0;
            // An option exported with editor capitalization can guard an
            // uppercase switch. Only a unique, untouched zero declaration
            // agrees with the absent HLSL symbol in both interpretations.
            if (SwitchName(s) && s == s.ToUpperInvariant() && !_macros.ContainsKey(s))
            {
                bool zero = false;
                foreach (var pair in _defaults)
                {
                    if (!StringComparer.OrdinalIgnoreCase.Equals(s, pair.Key)) continue;
                    Require(!zero && pair.Value == 0 && !_options.ContainsKey(pair.Key), "ambiguous switch case");
                    zero = true;
                }
                if (zero) return 0;
            }
            Require(false, "undeclared switch");
            return 0;
        }
    }
}
