using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private readonly HashSet<(string? Name, int Index, WallpaperField Field)> _references = [];
        private readonly HashSet<JsonElement> _alphaTargets = [];
        private readonly HashSet<JsonElement> _clickTargets = [];
        private readonly HashSet<string> _clickNames = new(StringComparer.Ordinal);
        private readonly HashSet<(JsonElement Owner, WallpaperField Field)> _trackTargets = [];
        private static readonly WallpaperField[] TargetFields =
            [WallpaperField.Visible, WallpaperField.Alpha, WallpaperField.Origin,
             WallpaperField.Scale, WallpaperField.Angles, WallpaperField.Color];
        private readonly HashSet<JsonElement> _effectTargets = [];
        private readonly HashSet<(string? Name, int Index, string? Effect, int Slot)> _effectReferences = [];

        // animate(target, 'property', ...) is a write even when the scene has
        // no explicit assignment to the animated property. Reserve the same
        // render slots as for ordinary assignments, without executing JS.
        private void InspectTweenWrites(JsonElement owner, ReadOnlySpan<char> source, bool thisObjectIsLayer)
        {
            const string call = "engine.animate(";
            bool materials = source.Contains("getMaterial(", StringComparison.Ordinal);
            while (source.IndexOf(call, StringComparison.Ordinal) is int pos && pos >= 0)
            {
                source = source[(pos + call.Length)..];
                var arguments = source[..Math.Min(648, source.Length)];
                int comma = arguments.IndexOf(',');
                if (comma is <= 0 or > 512 || !arguments[comma..].StartsWith(",'")) continue;
                var target = arguments[..comma];
                var literal = arguments[(comma + 2)..];
                int end = literal.IndexOf('\'');
                if (end is <= 0 or > 128) continue;
                var key = literal[..end];
                if (target is not "thisObject" || thisObjectIsLayer)
                {
                    if (key is "pointsize") _writesPointSize = true;
                    if (key is "maxwidth") _writesMaxWidth = true;
                }
                if ((materials || target is "thisObject" && !thisObjectIsLayer) && _materialWrites.Count < 256)
                    _materialWrites.Add(key.ToString());
                if (Empty(owner) || target is not "thisLayer" && !(thisObjectIsLayer && target is "thisObject")) continue;
                foreach (var field in LayerFields)
                {
                    if (!key.SequenceEqual(FieldName(field))) continue;
                    _writes.Add((owner, field));
                    _trackTargets.Add((owner, field));
                    if (field == WallpaperField.Alpha) _alphaTargets.Add(owner);
                    break;
                }
            }
        }

        private void InspectLayerTween(ReadOnlySpan<char> suffix, string? name, int index)
        {
            if (!suffix.StartsWith(",'") || _references.Count >= 512) return;
            int end = suffix[2..Math.Min(131, suffix.Length)].IndexOf('\'');
            if (end < 1) return;
            foreach (var field in LayerFields)
                if (suffix.Slice(2, end).SequenceEqual(FieldName(field)))
                    _references.Add((name, index, field));
        }

        // Static hints only reserve otherwise omitted draw slots. Named layers
        // and numeric IDs are resolved after the original order is registered.
        private void InspectTargets(JsonElement owner, ReadOnlySpan<char> source, bool thisObjectIsLayer)
        {
            const string animate = "engine.animate(";
            bool sprites = source.Contains("thisScene.getSprite(", StringComparison.Ordinal);
            bool tweens = source.Contains(animate, StringComparison.Ordinal);
            bool instance = source.Contains(".instance", StringComparison.Ordinal) ||
                Text(owner, "particle").Length != 0 && source.Contains("thisObject", StringComparison.Ordinal);
            if (!instance && !tweens && !sprites && !source.Contains('=')) return;
            int instanceKeys = 0;
            if (instance)
            {
                // Scan a module's key hints only once. A computed selector is
                // conservative, but a named target cannot inflate every pool.
                bool all = source.Contains("enumerateLayers", StringComparison.Ordinal) ||
                    source.Contains("getChildren", StringComparison.Ordinal);
                bool self = !Empty(owner) && Text(owner, "particle").Length != 0;
                for (int i = 0; i < ParticleKeys.Length; i++)
                {
                    string key = ParticleKeys[i];
                    if (!source.Contains(key, StringComparison.Ordinal)) continue;
                    instanceKeys |= 1 << i;
                    if (all || self) _instanceFields.Add((all ? default : owner, key));
                }
            }
            bool effects = source.Contains("getEffect", StringComparison.Ordinal) &&
                source.Contains("visible", StringComparison.Ordinal);
            if (!Empty(owner))
            {
                if (WritesLayerArrayScale(source))
                {
                    _trackTargets.Add((owner, WallpaperField.Scale));
                    _writes.Add((owner, WallpaperField.Scale));
                }
                foreach (var field in TargetFields)
                {
                    string key = FieldName(field);
                    if (!Writes(source, "thisLayer", key) && !(thisObjectIsLayer && Writes(source, "thisObject", key)))
                        continue;
                    _trackTargets.Add((owner, field));
                    if (field == WallpaperField.Visible) _visibilityTargets.Add(owner);
                    if (field == WallpaperField.Alpha) _alphaTargets.Add(owner);
                }
                if (effects) InspectEffects(source, "thisLayer", owner);
            }
            var rest = source;
            int aliases = 0;
            while (_references.Count < 512)
            {
                int start = rest.IndexOf(sprites ? ".get" : ".getLayer", StringComparison.Ordinal);
                if (start < 0) return;
                var prefix = rest[..start].TrimEnd();
                rest = rest[(start + ".get".Length)..];
                bool sprite = sprites && rest.StartsWith("Sprite(") && prefix.EndsWith("thisScene");
                if (!sprite && !rest.StartsWith("Layer", StringComparison.Ordinal)) continue;
                rest = rest[(sprite ? "Sprite".Length : "Layer".Length)..];
                bool byId = rest.StartsWith("ByID", StringComparison.Ordinal);
                rest = (byId ? rest[4..] : rest).TrimStart();
                if (rest.IsEmpty || rest[0] != '(') continue;
                rest = rest[1..].TrimStart();
                if (rest.IsEmpty) break;
                string? name = null;
                int index = byId ? IdOnly : -1;
                if (rest[0] is '"' or '\'')
                {
                    char quote = rest[0];
                    rest = rest[1..];
                    int end = rest[..Math.Min(rest.Length, 257)].IndexOf(quote);
                    if (end <= 0 || rest[..end].ContainsAny('\\', '\r', '\n')) continue;
                    name = rest[..end].ToString();
                    rest = rest[(end + 1)..].TrimStart();
                }
                else
                {
                    if (byId || sprite) continue;
                    int length = 0;
                    while (length < rest.Length && char.IsAsciiDigit(rest[length])) length++;
                    if (instanceKeys != 0 && length == 0)
                        for (int i = 0; i < ParticleKeys.Length; i++)
                            if ((instanceKeys & 1 << i) != 0) _instanceFields.Add((default, ParticleKeys[i]));
                    if (length is 0 or > 5 || !int.TryParse(rest[..length], NumberStyles.None,
                        CultureInfo.InvariantCulture, out index)) continue;
                    rest = rest[length..].TrimStart();
                }
                if (rest.IsEmpty || rest[0] != ')') continue;
                rest = rest[1..].TrimStart();
                // A controller may subscribe to a sprite on another layer.
                // Only explicit names can reserve an extra input region.
                if (sprite && name != null && _clickNames.Count < 128) _clickNames.Add(name);
                if (instanceKeys != 0)
                    for (int i = 0; i < ParticleKeys.Length && _instanceReferences.Count < 512; i++)
                        if ((instanceKeys & 1 << i) != 0) _instanceReferences.Add((name, index, ParticleKeys[i]));
                // A common pattern is "let target = thisScene.getLayer(...)".
                // Bound the extra scans of the module to avoid quadratic work.
                ReadOnlySpan<char> alias = default;
                if (aliases < 16 && prefix.EndsWith("thisScene", StringComparison.Ordinal))
                {
                    var head = prefix[..^"thisScene".Length].TrimEnd();
                    if (head.EndsWith("=") && !head.EndsWith("=="))
                    {
                        head = head[..^1].TrimEnd();
                        int pos = head.Length;
                        while (pos > 0 && IsIdentifier(head[pos - 1])) pos--;
                        alias = head[pos..];
                        aliases++;
                    }
                }
                foreach (var field in TargetFields)
                {
                    if (_references.Count >= 512) break;
                    string key = FieldName(field);
                    if (Assignment(rest, key) || !alias.IsEmpty && Writes(rest, alias, key))
                        _references.Add((name, index, field));
                }
                if (tweens && prefix.EndsWith("engine.animate(thisScene"))
                    InspectLayerTween(rest, name, index);
                if (tweens && !alias.IsEmpty)
                {
                    var uses = rest;
                    while (uses.IndexOf(animate, StringComparison.Ordinal) is int call && call >= 0)
                    {
                        uses = uses[(call + animate.Length)..];
                        if (uses.StartsWith(alias)) InspectLayerTween(uses[alias.Length..], name, index);
                    }
                }
                if (effects)
                {
                    if (rest.StartsWith(".getEffect")) InspectEffects(rest, default, default, name, index);
                    if (!alias.IsEmpty) InspectEffects(rest, alias, default, name, index);
                }
            }
        }

        // Reserve a switch only on the referenced layer. A variable selector
        // can address any effect on it. Static selectors retain the original
        // index even when earlier draws were folded or unsupported.
        private void InspectEffects(ReadOnlySpan<char> source, ReadOnlySpan<char> owner,
            JsonElement layer, string? name = null, int index = -1)
        {
            while (_effectReferences.Count < 512)
            {
                if (!owner.IsEmpty)
                {
                    int start = source.IndexOf(owner, StringComparison.Ordinal);
                    if (start < 0) return;
                    bool whole = start == 0 || !IsIdentifier(source[start - 1]);
                    source = source[(start + owner.Length)..].TrimStart();
                    if (!whole || !source.StartsWith(".getEffect(")) continue;
                }
                else if (!source.StartsWith(".getEffect(")) return;
                source = source[".getEffect(".Length..].TrimStart();
                int end = source[..Math.Min(260, source.Length)].IndexOf(')');
                string? effect = null;
                int slot = -1;
                if (end > 0)
                {
                    var value = source[..end].Trim();
                    if (value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0])
                        effect = value[1..^1].ToString();
                    else if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int id))
                        slot = id;
                    source = source[(end + 1)..];
                }
                if (!Empty(layer)) TargetEffect(layer, effect, slot);
                else _effectReferences.Add((name, index, effect, slot));
                if (owner.IsEmpty) return;
            }
        }

        private void TargetEffect(JsonElement owner, string? name, int index)
        {
            var list = Field(owner, "effects");
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 512) return;
            if (name == null && index >= 0)
            {
                if (index < list.GetArrayLength()) _effectTargets.Add(list[index]);
                return;
            }
            JsonElement fallback = default;
            foreach (var candidate in list.EnumerateArray())
            {
                if (name == null) _effectTargets.Add(candidate);
                else if (Text(candidate, "name") == name)
                {
                    _effectTargets.Add(candidate);
                    return;
                }
                else if (Empty(fallback) && WallpaperScriptLayers.Id(candidate)?.ToString(CultureInfo.InvariantCulture) == name)
                    fallback = candidate;
            }
            if (!Empty(fallback)) _effectTargets.Add(fallback);
        }

        private static bool IsIdentifier(char c) => char.IsAsciiLetterOrDigit(c) || c is '$' or '_';

        // A zero-sized first sprite may be updated alongside its clones. The
        // callbacks can be declared in either order. Only connect a local
        // indexed read to a push on the same array, never a scene-wide write.
        private static bool WritesLayerArrayScale(ReadOnlySpan<char> source)
        {
            const string push = ".push(thisLayer)";
            if (!source.Contains(push, StringComparison.Ordinal)) return false;
            // Hints.Code removed comments and ordinary strings. Mask the
            // remaining quoted names and asset paths before matching aliases.
            if (source.Contains('\''))
            {
                var code = source.ToArray();
                bool quoted = false;
                foreach (ref char c in code.AsSpan())
                {
                    if (c == '\'') quoted = !quoted;
                    else if (quoted) c = ' ';
                }
                if (quoted) return false;
                source = code;
            }
            var rest = source;
            int scans = 16;
            while (scans-- > 0 && rest.IndexOf(push, StringComparison.Ordinal) is int pos && pos >= 0)
            {
                int start = pos;
                while (start > 0 && IsIdentifier(rest[start - 1])) start--;
                var array = rest[start..pos];
                bool member = start > 0 && rest[start - 1] == '.';
                rest = rest[(pos + push.Length)..];
                if (member || array.Length is 0 or > 64) continue;
                var reads = source;
                while (reads.IndexOf('=') is int equals && equals >= 0)
                {
                    var left = reads[..equals];
                    reads = reads[(equals + 1)..];
                    if (!reads.StartsWith(array) || reads.Length <= array.Length || reads[array.Length] != '[') continue;
                    int end = array.Length + 1;
                    while (end < reads.Length && IsIdentifier(reads[end])) end++;
                    var index = reads[(array.Length + 1)..end];
                    if (index.IsEmpty || char.IsAsciiDigit(index[0]) && index is not "0" ||
                        !reads[end..].StartsWith("];")) continue;
                    int name = left.Length;
                    while (name > 0 && IsIdentifier(left[name - 1])) name--;
                    var alias = left[name..];
                    var prefix = left[..name];
                    if (alias.Length is 0 or > 64 || !(prefix.EndsWith("let ") || prefix.EndsWith("var ") ||
                        prefix.EndsWith("const "))) continue;
                    if (--scans < 0) return false;
                    if (WritesAliasScale(reads[(end + 2)..], alias)) return true;
                }
            }
            return false;
        }

        private static bool WritesAliasScale(ReadOnlySpan<char> body, ReadOnlySpan<char> alias)
        {
            int depth = 0;
            for (int i = 0; i < body.Length; i++)
            {
                if (body[i] == '{') depth++;
                if (body[i] == '}' && --depth < 0) break;
                if (depth != 0 || i > 0 && (IsIdentifier(body[i - 1]) || body[i - 1] == '.') ||
                    !body[i..].StartsWith(alias)) continue;
                var tail = body[(i + alias.Length)..];
                if (tail.StartsWith("=") && !tail.StartsWith("==")) break;
                if (Assignment(tail, "scale")) return true;
            }
            return false;
        }

        private static bool Writes(ReadOnlySpan<char> source, ReadOnlySpan<char> target, string key)
        {
            while (source.IndexOf(target, StringComparison.Ordinal) is int i && i >= 0)
            {
                bool whole = i == 0 || !IsIdentifier(source[i - 1]);
                source = source[(i + target.Length)..];
                if (whole && Assignment(source, key)) return true;
            }
            return false;
        }

        private static bool Assignment(ReadOnlySpan<char> source, string key)
        {
            source = source.TrimStart();
            if (source.IsEmpty || source[0] != '.') return false;
            source = source[1..].TrimStart();
            if (!source.StartsWith(key, StringComparison.Ordinal)) return false;
            source = source[key.Length..].TrimStart();
            return source.StartsWith("=") && !source.StartsWith("==") ||
                source.Length > 1 && source[1] == '=' && source[0] is '+' or '-' or '*' or '/';
        }

        // getLayerByID('7') must not bind a different layer named "7".
        private const int IdOnly = -2;

        // Most script writes must reserve every material with a matching key.
        // A single, non-escaping module variable can instead identify the one
        // named layer whose effects may receive the write.
        private Dictionary<string, JsonElement>? _materialOwners;

        private bool WritesMaterial(WallpaperEffectIr effect, string key)
        {
            if (!WritesMaterial(key)) return false;
            if (_materialOwners == null || effect.LayerIndex < 0) return true;
            string name = key.StartsWith(EditorLabel, StringComparison.Ordinal) ? key[EditorLabel.Length..] : key;
            return !_materialOwners.TryGetValue(name, out var owner) ||
                _namedLayers.At(effect.LayerIndex).Equals(owner);
        }

        private void ResolveMaterialOwners()
        {
            if (_dynamicRequested || _hasMaterialScripts || _materialWrites.Count is 0 or > 16 ||
                _hints.Count > 128 || (_limitations & WallpaperSceneLimitations.Budget) != 0) return;
            // A computed member, tween or setter can address a second material
            // without a second literal assignment. Never narrow those scenes.
            foreach (var (raw, hint) in _hints)
            {
                string code = hint.Code;
                if (code.Length == 0 || raw.Length > 32768 || raw.AsSpan().ContainsAny('\\', '`') ||
                    code.Contains("setMaterialProperty") || code.Contains("engine.animate") ||
                    code.Contains(".name") || code.Contains("eval") || code.Contains("Reflect") ||
                    code.Contains("Object.assign") || code.Contains("Object.define") ||
                    code.Contains("import") || code.Contains("Function(") ||
                    raw.Contains('[') && (code.Contains("getMaterial") || code.Contains("thisObject") ||
                        code.Contains("thisScene") || code.Contains("getEffect") || code.Contains("]="))) return;
            }
            foreach (string key in _materialWrites)
            {
                if (key.StartsWith(EditorLabel, StringComparison.Ordinal) || _materialWrites.Contains(EditorLabel + key))
                    continue;
                string? writer = null;
                foreach (var hint in _hints.Values)
                {
                    if (!hint.Code.Contains(key, StringComparison.Ordinal)) continue;
                    if (writer != null) { writer = null; break; }
                    writer = hint.Code;
                }
                if (writer == null || MaterialLayerName(writer, key) is not string name ||
                    !_namedLayers.TryGetValue(name, out var owner) || Empty(owner) ||
                    WallpaperScriptLayers.Id(owner) is not int id || !_namedLayers.ById(id).Equals(owner)) continue;
                (_materialOwners ??= new(StringComparer.Ordinal)).Add(key, owner);
            }
        }

        // Accept only "m.key = ...", "m = layer.getEffect('...').getMaterial()"
        // and "layer = thisScene.getLayer('...')". Both aliases must be declared
        // once at module scope. No reassignment, shadow, or escaping reference.
        private static string? MaterialLayerName(ReadOnlySpan<char> code, string key)
        {
            int at = code.IndexOf(key, StringComparison.Ordinal);
            if (at < 2 || code[at - 1] != '.' || code.LastIndexOf(key, StringComparison.Ordinal) != at ||
                !code[(at + key.Length)..].StartsWith("=")) return null;
            int start = at - 1;
            while (start > 0 && IsIdentifier(code[start - 1])) start--;
            if (start == 0 || code[start - 1] is not (';' or '{')) return null;
            var material = code[start..(at - 1)];
            var lookup = AssignmentOf(code, material, "." + key + "=");
            int dot = lookup.IndexOf(".getEffect('");
            if (dot <= 0 || !lookup.EndsWith("').getMaterial()") ||
                lookup.Length <= dot + ".getEffect('').getMaterial()".Length ||
                lookup[(dot + ".getEffect('".Length)..^"').getMaterial()".Length].Contains('\'')) return null;
            var layer = lookup[..dot];
            var source = AssignmentOf(code, layer, ".getEffect('");
            const string prefix = "thisScene.getLayer('";
            if (!source.StartsWith(prefix) || !source.EndsWith("')") || source.Length <= prefix.Length + 2)
                return null;
            var name = source[prefix.Length..^2];
            if (name.Contains('\'')) return null;
            foreach (var part in code.Split("thisScene"))
                if (part.Start.Value != 0 && !code[part].StartsWith(".getLayer('")) return null;
            return name.ToString();

            static ReadOnlySpan<char> AssignmentOf(ReadOnlySpan<char> text, ReadOnlySpan<char> alias, string use)
            {
                if (alias.Length is 0 or > 64) return default;
                foreach (char c in alias)
                    if (!IsIdentifier(c)) return default;
                bool declared = false;
                ReadOnlySpan<char> result = default;
                int offset = 0;
                while (text[offset..].IndexOf(alias, StringComparison.Ordinal) is int next && next >= 0)
                {
                    int pos = offset + next;
                    offset = pos + alias.Length;
                    var before = text[..pos];
                    var after = text[offset..];
                    if (!declared && before.EndsWith("var ") && !before.Contains('{') && after.StartsWith(";"))
                        declared = true;
                    else if (!declared || before[^1] is not (';' or '{' or '=')) return default;
                    else if (after.StartsWith("=") && result.IsEmpty && before[^1] != '=' &&
                        after.IndexOf(';') is int end && end > 1) result = after[1..end];
                    else if (!after.StartsWith(use)) return default;
                }
                return result;
            }
        }

        private void ResolveTargets()
        {
            ResolveMaterialOwners();
            if (_references.Count == 0 && _effectReferences.Count == 0 && _instanceReferences.Count == 0 && _clickNames.Count == 0) return;
            Dictionary<string, JsonElement> names = new(StringComparer.Ordinal);
            for (int i = 0; _namedLayers.At(i) is { ValueKind: not JsonValueKind.Undefined } item; i++)
                if (Text(item, "name") is { Length: > 0 } name) names.TryAdd(name, item);
            JsonElement Resolve(string? name, int index)
            {
                if (name == null) return _namedLayers.At(index);
                if (index != IdOnly && names.TryGetValue(name, out var layer)) return layer;
                if (int.TryParse(name, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int id) &&
                    id.ToString(CultureInfo.InvariantCulture) == name)
                    return _namedLayers.ById(id);
                return default;
            }
            foreach (var name in _clickNames)
                if (names.TryGetValue(name, out var sprite) && !Empty(Field(sprite, "image")))
                    _clickTargets.Add(sprite);
            foreach (var (name, index, effect, slot) in _effectReferences)
                TargetEffect(Resolve(name, index), effect, slot);
            foreach (var (name, index, key) in _instanceReferences)
            {
                var layer = Resolve(name, index);
                if (Text(layer, "particle").Length != 0) _instanceFields.Add((layer, key));
            }
            foreach (var (name, index, field) in _references)
            {
                var layer = Resolve(name, index);
                if (layer.ValueKind != JsonValueKind.Object) continue;
                _writes.Add((layer, field));
                _trackTargets.Add((layer, field));
                if (field == WallpaperField.Visible) _visibilityTargets.Add(layer);
                else if (field == WallpaperField.Alpha) _alphaTargets.Add(layer);
            }
        }
    }
}
