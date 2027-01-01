using System;
using System.Collections.Generic;
using System.Text;

namespace WinExSpectrumTest.Service;

// Cold-path reservation hints. Only QuickJS evaluates code. The worker reports
// the actual live exports and subscriptions independently of these hints.
internal readonly record struct WallpaperScriptHints(string Code, WallpaperScriptCapabilities Inputs, bool Clock)
{
    internal bool CursorEvents { get; init; }
    internal const int MaximumLiteralGlyphs = 64;
    internal string? LiteralGlyphs { get; init; }
    internal List<string>? LiteralText { get; init; }
    internal List<string>? LatinText { get; init; }

    internal static WallpaperScriptHints Read(string source)
    {
        if (source.Length is 0 or > 262144) return new("", 0, false);
        var lexer = new Lexer(source);
        lexer.Scan(0);
        return new(lexer.Code.ToString(), lexer.Inputs, lexer.Clock)
        {
            CursorEvents = lexer.CursorEvents, LiteralGlyphs = lexer.LiteralGlyphs?.ToString(),
            LiteralText = lexer.LiteralText, LatinText = lexer.LatinText
        };
    }

    private ref struct Lexer(string text)
    {
        internal readonly StringBuilder Code = new(text.Length);
        internal WallpaperScriptCapabilities Inputs;
        internal bool Clock, CursorEvents;
        internal StringBuilder? LiteralGlyphs;
        internal List<string>? LiteralText, LatinText;
        private int _literalLength, _latinLength;
        private HashSet<Rune>? _literalScalars;
        private int _at, _export, _animate;
        private Dictionary<string, string>? _memberNames;
        private bool _canStartPattern = true;
        private WallpaperScriptCapabilities _exported;

        private static bool Word(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';
        private static bool Newline(char c) => c is '\n' or '\r' or '\u2028' or '\u2029';
        private char Peek => _at < text.Length ? text[_at] : '\0';

        private bool After(string prefix)
        {
            int start = Code.Length - prefix.Length;
            if (start < 0 || start > 0 && Word(Code[start - 1])) return false;
            for (int i = 0; i < prefix.Length; i++)
                if (Code[start + i] != prefix[i]) return false;
            return true;
        }

        internal void Scan(int depth)
        {
            int braces = 0;
            while (_at < text.Length)
            {
                char c = text[_at++];
                if (char.IsWhiteSpace(c)) continue;
                if (c == '/' && Peek == '/')
                {
                    while (_at < text.Length && !Newline(text[_at])) _at++;
                    continue;
                }
                if (c == '/' && Peek == '*')
                {
                    int end = text.IndexOf("*/", _at + 1, StringComparison.Ordinal);
                    _at = end < 0 ? text.Length : end + 2;
                    continue;
                }
                if (c is '\'' or '"' or '\u0060' || c == '/' && _canStartPattern)
                {
                    Quoted(c, depth);
                    _canStartPattern = false;
                    continue;
                }
                if (Word(c))
                {
                    int start = _at - 1;
                    while (_at < text.Length && Word(Peek)) _at++;
                    Identifier(text.AsSpan(start, _at - start));
                    continue;
                }
                if (c == '?' && Peek == '.') continue;
                if (c == '{') braces++;
                if (c == '}' && --braces < 0 && depth != 0) return;
                if (_export == 1 && c == '{') _export = 3;
                else if (_export == 3 && c is ',' or '}')
                {
                    Inputs |= _exported;
                    CursorEvents |= (_exported & WallpaperScriptCapabilities.Cursor) != 0;
                    _exported = 0;
                    if (c == '}') _export = 0;
                }
                else if (_export != 3 && c != '*') _export = 0;
                Code.Append(c);
                _canStartPattern = c is not (')' or ']' or '}' or '.');
            }
        }

        private void Quoted(char quote, int depth)
        {
            int start = _at;
            bool pattern = quote == '/', group = false, template = false;
            while (_at < text.Length)
            {
                char c = text[_at++];
                if (c == '\\' && _at < text.Length) { _at++; continue; }
                if (pattern)
                {
                    if (Newline(c)) break;
                    if (c is '[' or ']') group = c == '[';
                }
                if (quote == '\u0060' && c == '$' && Peek == '{')
                {
                    if (depth >= 24) { _at = text.Length; return; }
                    CollectGlyphs(text.AsSpan(start, _at - start - 1));
                    _at++;
                    template = true;
                    Code.Append('(');
                    _canStartPattern = true;
                    Scan(depth + 1);
                    start = _at;
                    Code.Append(')');
                    continue;
                }
                if (c != quote || group) continue;
                if (!pattern && !template) Literal(text.AsSpan(start, _at - start - 1));
                else
                {
                    if (template) CollectGlyphs(text.AsSpan(start, _at - start - 1));
                    Code.Append("''");
                }
                return;
            }
        }

        private void CollectGlyphs(ReadOnlySpan<char> value)
        {
            if (value.Length is 0 or > WallpaperScript.Value.WireLimit * 6) return;
            if (!value.Contains('\\'))
            {
                CollectText(value);
                return;
            }
            // Decode only bounded hints. Never pass a decoded identifier,
            // file name or expression back to the script scanner.
            Span<char> decoded = stackalloc char[WallpaperScript.Value.WireLimit];
            int n = 0;
            for (int i = 0; i < value.Length; i++)
            {
                if (n == decoded.Length) return;
                char c = value[i];
                if (c == '\\')
                {
                    if (++i == value.Length) return;
                    c = value[i];
                    if (c is 'u' or 'x')
                    {
                        int digits = c == 'u' ? 4 : 2;
                        bool braces = c == 'u' && i + 1 < value.Length && value[i + 1] == '{';
                        if (braces)
                        {
                            i++;
                            digits = value[(i + 1)..].IndexOf('}');
                            if (digits is < 1 or > 6) return;
                        }
                        if (value.Length - i - 1 < digits || !int.TryParse(value.Slice(i + 1, digits),
                            System.Globalization.NumberStyles.AllowHexSpecifier, null, out int scalar)) return;
                        i += digits;
                        if (braces)
                        {
                            i++;
                            if (!Rune.TryCreate(scalar, out var rune) ||
                                !rune.TryEncodeToUtf16(decoded[n..], out int written)) return;
                            n += written;
                            continue;
                        }
                        c = (char)scalar;
                    }
                    else if (c == 'n') c = '\n';
                    else if (c == 'r') c = '\r';
                    else if (c == 't') c = '\t';
                    else if (c is not ('\\' or '\'' or '"' or '/' or '\u0060' or '$')) return;
                }
                decoded[n++] = c;
            }
            for (int i = 0; i < n; i++)
            {
                if (!char.IsSurrogate(decoded[i])) continue;
                if (i + 1 >= n || !char.IsSurrogatePair(decoded[i], decoded[i + 1])) return;
                i++;
            }
            CollectText(decoded[..n]);
        }

        private void CollectText(scoped ReadOnlySpan<char> value)
        {
            if (value.Length is 0 or > WallpaperScript.Value.WireLimit) return;
            // Latin pairs can need kerning or ligatures. Keep a separate
            // low priority list so they cannot displace complex scripts.
            if (!value.ContainsAnyInRange('\u0080', '\uffff'))
            {
                if (_latinLength + value.Length > 512 || LatinText?.Count >= 32) return;
                for (int i = 1; i < value.Length; i++)
                {
                    if (!char.IsAsciiLetter(value[i - 1]) || !char.IsAsciiLetter(value[i])) continue;
                    (LatinText ??= []).Add(value.ToString());
                    _latinLength += value.Length;
                    break;
                }
                return;
            }
            // Preserve order and duplicates within a literal for contextual
            // shaping. Never evaluate expressions or concatenate fragments.
            if (_literalLength + value.Length <= 512 && LiteralText?.Count is not >= 16)
            {
                (LiteralText ??= []).Add(value.ToString());
                _literalLength += value.Length;
            }
            if (_literalScalars?.Count >= MaximumLiteralGlyphs) return;
            Span<char> buffer = stackalloc char[2];
            foreach (Rune rune in value.EnumerateRunes())
            {
                if (rune.IsAscii || !(Rune.IsLetterOrDigit(rune) || Rune.IsPunctuation(rune) || Rune.IsSymbol(rune)) ||
                    !(_literalScalars ??= []).Add(rune)) continue;
                (LiteralGlyphs ??= new(MaximumLiteralGlyphs)).Append(buffer[..rune.EncodeToUtf16(buffer)]);
                if (_literalScalars.Count >= MaximumLiteralGlyphs) break;
            }
        }

        private void Literal(ReadOnlySpan<char> value)
        {
            CollectGlyphs(value);
            // Keep literal target names and resource declarations, without
            // interpreting arbitrary strings as property access or callbacks.
            if (IsMemberName(value))
            {
                if (Member(value)) return;
                RememberMember(value);
            }
            if (_export == 3) _exported = Callback(value);
            if (After(".on(") && value is "click")
                Inputs |= WallpaperScriptCapabilities.Button | WallpaperScriptCapabilities.Cursor;
            bool resource = value.Length <= 256 && (value.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("particles/", StringComparison.OrdinalIgnoreCase)) &&
                value.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
            Code.Append('\'');
            bool tweenKey = _animate > 0 && Code.Length - _animate <= 512 && Code[Code.Length - 2] == ',' &&
                value.Length is > 0 and <= 128;
            if (tweenKey)
            {
                _animate = 0;
                foreach (char c in value)
                    if (!Word(c)) { tweenKey = false; break; }
            }
            if (resource || AfterLiteralTarget() || tweenKey) Code.Append(value);
            Code.Append('\'');
        }

        private static bool IsMemberName(ReadOnlySpan<char> value)
        {
            if (value.Length is 0 or > 128 || !char.IsAsciiLetter(value[0]) && value[0] is not ('_' or '$'))
                return false;
            foreach (char c in value)
                if (!Word(c)) return false;
            return true;
        }

        // Normalize only reservation hints. Leave the original source, scopes
        // and computed property semantics entirely to the isolated interpreter.
        private bool Member(ReadOnlySpan<char> key)
        {
            int n = Code.Length;
            if (n < 2 || Code[n - 1] != '[' ||
                !Word(Code[n - 2]) && Code[n - 2] is not (')' or ']' or '.')) return false;
            int end = _at;
            while (end < text.Length && char.IsWhiteSpace(text[end])) end++;
            if (end == text.Length || text[end] != ']') return false;
            _at = end + 1;
            if (Code[n - 2] == '.') Code.Length--;
            else Code[n - 1] = '.';
            Identifier(key);
            return true;
        }

        private void RememberMember(ReadOnlySpan<char> key)
        {
            int stop = Code.Length - 1;
            if (stop < 7 || Code[stop] != '=' || _memberNames?.Count >= 32) return;
            int start = stop;
            while (start > 0 && stop - start < 64 && Word(Code[start - 1])) start--;
            if (start == stop || start < 6 || Code.ToString(start - 6, 6) != "const ") return;
            int end = _at;
            while (end < text.Length && char.IsWhiteSpace(text[end])) end++;
            if (end < text.Length && text[end] is not (';' or ',' or '}')) return;
            string variable = Code.ToString(start, stop - start);
            // A shadowed name cannot be tied to a single member statically.
            _memberNames ??= new(StringComparer.Ordinal);
            if (!_memberNames.TryAdd(variable, key.ToString())) _memberNames[variable] = "";
        }

        private bool AfterLiteralTarget() =>
            After("getLayer('") || After("getSprite('") || After("getLayerByID('") || After("getEffect('") || After("setMaterialProperty('") ||
            After("getAnimation('") || After("__workshopId='");

        private void Identifier(ReadOnlySpan<char> word)
        {
            if (_memberNames != null && word.Length <= 64 && Code.Length > 0 && Code[Code.Length - 1] == '[' &&
                _memberNames.TryGetValue(word.ToString(), out string? member) && member.Length != 0 && Member(member))
                return;
            if (word is "animate" && After("engine.")) _animate = Code.Length;
            if (word is "Date" || word is "timeOfDay" && After("engine.")) Clock = true;
            if (word is "registerAudioBuffers" && After("engine.")) Inputs |= WallpaperScriptCapabilities.Audio;
            if (word is "cursorWorldPosition" or "cursorScreenPosition" && After("input."))
                Inputs |= WallpaperScriptCapabilities.Cursor;
            if (word is "cursorLeftDown" && After("input."))
                Inputs |= WallpaperScriptCapabilities.Button | WallpaperScriptCapabilities.Cursor;
            if (_export == 3) _exported = Callback(word);
            else if (word is "export") _export = 1;
            else if (_export == 1 && word is "async" or "default") { }
            else if (_export == 1 && word is "function" or "const" or "let" or "var") _export = 2;
            else
            {
                if (_export == 2)
                {
                    var events = Callback(word);
                    Inputs |= events;
                    CursorEvents |= (events & WallpaperScriptCapabilities.Cursor) != 0;
                }
                _export = 0;
            }
            if (Code.Length > 0 && Word(Code[Code.Length - 1])) Code.Append(' ');
            Code.Append(word);
            _canStartPattern = word is "return" or "throw" or "case" or "typeof" or "void" or "yield" or "await";
        }

        private static WallpaperScriptCapabilities Callback(ReadOnlySpan<char> word) => word switch
        {
            "mediaThumbnailChanged" => WallpaperScriptCapabilities.Media | WallpaperScriptCapabilities.Thumbnail,
            "mediaStatusChanged" or "mediaPropertiesChanged" or "mediaPlaybackChanged" or "mediaTimelineChanged" =>
                WallpaperScriptCapabilities.Media,
            "cursorClick" or "cursorDown" or "cursorUp" =>
                WallpaperScriptCapabilities.Button | WallpaperScriptCapabilities.Cursor,
            "cursorEnter" or "cursorLeave" or "cursorMove" => WallpaperScriptCapabilities.Cursor,
            _ => 0
        };
    }
}

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private readonly Dictionary<string, WallpaperScriptHints> _hints = new(StringComparer.Ordinal);
        private int _remainingHints = 1024 * 1024;

        private WallpaperScriptHints Hints(string source)
        {
            if (_hints.TryGetValue(source, out var result)) return result;
            if (source.Length > _remainingHints || _hints.Count >= 2048)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                return new("", 0, false);
            }
            _remainingHints -= source.Length;
            return _hints[source] = WallpaperScriptHints.Read(source);
        }
    }
}
