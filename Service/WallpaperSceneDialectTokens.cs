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
    private bool _vertex, _layerBound;
    private bool _common, _blending, _blur, _perspective;
    private int _blendMode;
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
        bool off = comment.StartsWith("[COMBO_OFF]", StringComparison.Ordinal);
        combo |= off;
        if (!combo && !code.StartsWith("uniform ", StringComparison.Ordinal)) return;
        int start = comment.IndexOf('{');
        if (start < 0) return;
        Require(comment.Length <= 4096 && _metadata.Count < 192, "annotation budget");
        var meta = Annotation(comment[start..]);
        Require(meta.ValueKind == JsonValueKind.Object, "annotation");
        _metadata.Add((_vertex, line), meta);
        if (!_mesh && !combo && meta.TryGetProperty("formatcombo", out var format) &&
            format.ValueKind == JsonValueKind.True)
        {
            var declaration = code.Split([' ', '\t', ';'], StringSplitOptions.RemoveEmptyEntries);
            if (declaration is ["uniform", "sampler2D", var symbol] && TextureSlot(symbol, "", out int index) &&
                (_inputMask & (1 << index)) == 0 && !(index == 1 && _layerBound) &&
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
            value = (_inputMask & (1 << slot)) != 0 || _textures[slot] != null ||
                slot == 1 && _layerBound ? 1 : 0;
            if (_options.TryGetValue(name, out int flag))
                Require(flag is 0 or 1 && (flag == 0 || value == 1), "texture switch requires an input");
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
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var products = new Dictionary<string, string[]>(StringComparer.Ordinal);
        _integers.Clear();
        _defines.Add("HLSL", 1);
        _defines.Add("HLSL_SM40", 1);
        _integers.Add("HLSL");
        _integers.Add("HLSL_SM40");
        _common = _blending = _blur = _perspective = false;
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
                        bool truth = active && (parts[0] == "if" ? Test(arg) :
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
                        Require(arg is "\"common.h\"" or "\"common_blending.h\"" or "\"common_blur.h\"" or
                            "\"common_perspective.h\"" or "\"common_composite.h\"" ||
                            arg == (_vertex ? "\"common_vertex.h\"" : "\"common_fragment.h\""),
                            "include is not a built-in");
                        Require(!_headers.Add(arg) || _header(arg[1..^1]), "include override or missing dependency");
                        _common |= arg == "\"common.h\"";
                        _meshHeader |= arg is "\"common_fragment.h\"" or "\"common_vertex.h\"";
                        if (arg == "\"common_blending.h\"")
                        {
                            // The helper is specialized when its header is included.
                            // A later macro or a call-site argument cannot change it.
                            int mode = 0;
                            if (_defines.TryGetValue("BLENDMODE", out float literal))
                            {
                                Require(_integers.Contains("BLENDMODE"), "blend mode definition");
                                mode = (int)literal;
                            }
                            else if (!_options.TryGetValue("BLENDMODE", out mode))
                                _defaults.TryGetValue("BLENDMODE", out mode);
                            Require(!_blending || _blendMode == mode, "conflicting blend headers");
                            _blendMode = mode;
                            _blending = true;
                            _switches.Add("BLENDMODE");
                        }
                        _blur |= arg == "\"common_blur.h\"";
                        _perspective |= arg == "\"common_perspective.h\"";
                        break;
                    case "define" when active:
                        var def = arg.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                        if (def.Length >= 2 && arg.AsSpan().IndexOfAny('*', '/') >= 0)
                        {
                            // Products of numeric literals and trusted header
                            // constants only. Preserve textual precedence at the
                            // use site instead of evaluating an implicit group.
                            Require(SwitchName(def[0]) && products.Count < 12 && !_options.ContainsKey(def[0]) &&
                                !_defaults.ContainsKey(def[0]) && !_defines.ContainsKey(def[0]) &&
                                !aliases.ContainsKey(def[0]) && !aliases.ContainsValue(def[0]) &&
                                !products.ContainsKey(def[0]), "ambiguous product macro");
                            products.Add(def[0], Product(arg.AsSpan(def[0].Length)));
                            break;
                        }
                        // Only object-like, terminal aliases. Replace one lexical
                        // token at a time, never expand text or nested macros.
                        if (def.Length == 2 && SwitchName(def[0]) &&
                            (def[0] == "fract" && def[1] == "frac" || IsSpectrumName(def[1])))
                        {
                            Require(aliases.Count < 12 && !products.ContainsKey(def[0]) &&
                                !products.ContainsKey(def[1]) && !_options.ContainsKey(def[0]) &&
                                !_defaults.ContainsKey(def[0]) && !_defines.ContainsKey(def[0]) &&
                                !aliases.ContainsKey(def[1]) && !_defines.ContainsKey(def[1]) &&
                                !aliases.ContainsValue(def[0]) && def[0] != def[1] &&
                                aliases.TryAdd(def[0], def[1]), "ambiguous definition");
                            break;
                        }
                        Require(def.Length == 2 && SwitchName(def[0]) && _defines.Count < 32 && !_options.ContainsKey(def[0]) &&
                            !products.ContainsKey(def[0]) && !aliases.ContainsKey(def[0]) && !aliases.ContainsValue(def[0]) &&
                            !_defaults.ContainsKey(def[0]) && float.TryParse(def[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
                            && Math.Abs(v) <= 1e10f && _defines.TryAdd(def[0], v), "only numeric definitions");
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
            int i = 0;
            while (i < line.Length)
            {
                int begin = i;
                char ch = line[i++];
                if (ch is ' ' or '\t') continue;
                _at = _tokens.Count;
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
                Require(i - begin <= 96 && _tokens.Count < 4096, "token budget");
                string token = line[begin..i];
                if (products.TryGetValue(token, out var expansion))
                {
                    Require(_tokens.Count + expansion.Length <= 4096, "expanded token budget");
                    foreach (string term in expansion) _tokens.Add(new(term, n + 1, begin + 1));
                }
                else _tokens.Add(new(aliases.GetValueOrDefault(token, token), n + 1, begin + 1));
            }
        }
        Require(frames.Count == 0, "unterminated conditional");
        _tokens.Add(new("", lines.Length, 1));
        _at = 0;
    }

    private string[] Product(ReadOnlySpan<char> source)
    {
        List<string> terms = [];
        while (true)
        {
            int next = source.IndexOfAny('*', '/');
            var part = (next < 0 ? source : source[..next]).Trim();
            Require(terms.Count < 9 && part.Length is > 0 and <= 32 &&
                (_common && part is "M_PI" or "M_PI_HALF" or "M_PI_2" ||
                 !AmbiguousInteger(part) && part[0] is not ('+' or '-') &&
                 float.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) && Math.Abs(f) <= 1e10f),
                 "unsupported product term");
            terms.Add(part.ToString());
            if (next < 0) return [.. terms];
            terms.Add(source[next].ToString());
            source = source[(next + 1)..];
        }
    }

    private static bool AmbiguousInteger(ReadOnlySpan<char> value)
    {
        if (value.Length > 0 && value[0] is '-' or '+') value = value[1..];
        return value.Length > 1 && value[0] == '0' && value.IndexOfAnyExceptInRange('0', '9') < 0;
    }

    private static bool SwitchName(string name)
    {
        if (name.Length is 0 or > 96 || name is "HLSL" or "HLSL_SM40" or "HLSL_SM30" ||
            char.IsAsciiDigit(name[0])) return false;
        foreach (char c in name)
            if (c != '_' && !char.IsAsciiLetterOrDigit(c)) return false;
        return true;
    }

    // The HLSL preprocessor distinguishes a missing definition from an
    // explicit zero. Do not silently choose a path for unknown host switches.
    private bool KnownAbsent(string name) => name is "HLSL_SM30" or "VERTICAL" || _inactive.Contains(name) ||
        _materialSwitches is { Count: <= 64 } && _materialSwitches.Contains(name);

    private bool Defined(string name)
    {
        _switches.Add(name);
        bool known = _options.ContainsKey(name) || _defaults.ContainsKey(name) || _defines.ContainsKey(name);
        Require(known || KnownAbsent(name), "unknown backend condition");
        return known;
    }

    private bool Test(string text, int depth = 0)
    {
        Require(depth < 10 && text.Length is > 0 and <= 256, "condition budget");
        foreach (string op in new[] { "||", "&&", "==", "!=", ">=", "<=", ">", "<" })
        {
            int i = text.IndexOf(op, StringComparison.Ordinal);
            if (i < 0) continue;
            var l = text[..i].Trim();
            var r = text[(i + op.Length)..].Trim();
            if (op == "&&") return Test(l, depth + 1) & Test(r, depth + 1);
            if (op == "||") return Test(l, depth + 1) | Test(r, depth + 1);
            int a = Switch(l), b = Switch(r);
            return op switch { "==" => a == b, "!=" => a != b, ">=" => a >= b, "<=" => a <= b, ">" => a > b, _ => a < b };
        }
        if (text.StartsWith('!')) return !Test(text[1..].Trim(), depth + 1);
        if (text.StartsWith("defined(", StringComparison.Ordinal) && text.EndsWith(')'))
            return Defined(text[8..^1].Trim());
        if (text.StartsWith("defined ", StringComparison.Ordinal)) return Defined(text[8..].Trim());
        return Switch(text) != 0;

        int Switch(string s)
        {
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
            Require(false, "undeclared switch");
            return 0;
        }
    }
}
