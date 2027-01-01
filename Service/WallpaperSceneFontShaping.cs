using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperFont
{
    private const int MaxText = 4096;
    private Dictionary<string, Cluster[]>? _plans;
    private Dictionary<string, ReadOnlyMemory<Cluster>>? _words;
    internal bool HasLatinWords { get; private set; }

    // The UTF-16 index is also the map index. Only cluster starts are read.
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Cluster(ushort Length, byte Level, byte Paragraph, int Tile);

    internal sealed class Samples
    {
        private readonly HashSet<string> _previews = new(StringComparer.Ordinal);
        private readonly HashSet<string> _latin = new(StringComparer.Ordinal);
        private readonly HashSet<string> _hints = new(StringComparer.Ordinal);
        private int _length, _latinLength, _optional;

        internal void Preview(string label)
        {
            if (label.Length is 0 or > WallpaperScript.Value.LabelLimit || label.Contains('\0')) return;
            int size = label.Length + 1;
            var text = label.AsSpan();
            if (text.ContainsAnyInRange('\u0080', '\uffff'))
            {
                if (_length + size <= MaxText && _previews.Add(label)) _length += size;
            }
            else if (label.Length > 1 && _latinLength + size <= MaxText &&
                (text.ContainsAnyInRange('a', 'z') || text.ContainsAnyInRange('A', 'Z')) && _latin.Add(label))
                _latinLength += size;
        }

        private void Hint(string label)
        {
            if (label.Length is 0 or > WallpaperScript.Value.WireLimit ||
                _optional + label.Length + 1 > WallpaperScript.Value.LabelLimit ||
                label.Contains('\0') || !_hints.Add(label)) return;
            _optional += label.Length + 1;
        }

        internal void Hints(List<string>? literals)
        {
            if (literals == null) return;
            foreach (string label in literals) Hint(label);
        }

        internal void IncludeMissing(Samples source, ReadOnlySpan<int> missing)
        {
            foreach (var label in source._previews)
                if (Contains(label, missing)) Preview(label);
            foreach (var label in source._latin)
                if (Contains(label, missing)) Preview(label);
            foreach (var label in source._hints)
                if (Contains(label, missing)) Hint(label);

            static bool Contains(string label, ReadOnlySpan<int> missing)
            {
                foreach (Rune rune in label.EnumerateRunes())
                    if (missing.Contains(rune.Value)) return true;
                return false;
            }
        }

        internal IEnumerable<string> Labels()
        {
            foreach (string label in _previews) yield return label;
            int remaining = MaxText - _length;
            // Reserve contextual scripts first. Latin labels may still need
            // OpenType ligatures and positioning, unlike numeric clock slots.
            foreach (string label in _latin)
            {
                if (label.Length + 1 > remaining) continue;
                remaining -= label.Length + 1;
                yield return label;
            }
            foreach (string label in _hints)
            {
                if (label.Length + 1 > remaining || _previews.Contains(label) || _latin.Contains(label)) continue;
                remaining -= label.Length + 1;
                yield return label;
            }
        }

        internal string Text => string.Join('\0', Labels());
        internal bool Optional(string label) => !_previews.Contains(label) && !_latin.Contains(label);
    }

    internal ReadOnlySpan<Cluster> Plan(ReadOnlySpan<char> text) =>
        _plans != null && _plans.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(text, out var plan)
            ? plan : default;

    internal static bool Invisible(ReadOnlySpan<char> cluster) =>
        !cluster.IsEmpty && Rune.DecodeFromUtf16(cluster, out var rune, out int count) == System.Buffers.OperationStatus.Done &&
        count == cluster.Length && Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format;

    private void ReadPlans(Page page, Samples samples, byte[] result, int scalarCount)
    {
        int tileCount = (result.Length - Header) / Tile;
        var map = MemoryMarshal.Cast<byte, Cluster>(result.AsSpan(MapStart, Header - MapStart));
        Span<bool> packed = stackalloc bool[MaxGlyphs + 1];
        packed.Clear();
        int offset = 0;
        foreach (string label in samples.Labels())
        {
            var source = map.Slice(offset, label.Length);
            offset += label.Length + 1;
            var plan = new Cluster[label.Length];
            for (int i = 0; i < label.Length;)
            {
                int n = StringInfo.GetNextTextElementLength(label.AsSpan(i));
                plan[i] = new((ushort)n, 0, 0, 0);
                i += n;
            }
            // Rebuild boundaries from the host's copy. Untrusted mappings may
            // only merge complete graphemes within a single paragraph.
            for (int i = 0; i < label.Length;)
            {
                var entry = source[i];
                int n = StringInfo.GetNextTextElementLength(label.AsSpan(i));
                if (entry.Level > 126 || entry.Paragraph > 1 || entry.Tile < -1 ||
                    entry.Tile > tileCount || entry.Tile > 0 && entry.Tile <= scalarCount)
                    entry = default;
                if (entry.Tile > 0)
                {
                    int end = i + entry.Length;
                    bool valid = end <= label.Length && !label.AsSpan(i, entry.Length).ContainsAny('\t', '\r', '\n');
                    int next = i + n;
                    while (valid && next < end)
                        next += StringInfo.GetNextTextElementLength(label.AsSpan(next));
                    if (!valid || next != end) entry = default;
                    else
                    {
                        n = entry.Length;
                        if (!packed[entry.Tile])
                        {
                            packed[entry.Tile] = true;
                            Add(page, -entry.Tile, result.AsSpan(Header + (entry.Tile - 1) * Tile, Tile),
                                samples.Optional(label));
                        }
                    }
                }
                plan[i] = entry with { Length = (ushort)n };
                i += n;
            }
            (_plans ??= new(StringComparer.Ordinal)).Add(label, plan);
        }
    }

    // Marks and join controls normally have no standalone advance. Request
    // them only for failed clusters, including those found only in a script
    // literal. The scalar selects the worker batch, not the fallback glyph.
    internal static bool Attachment(int scalar) => scalar > '~' && Rune.GetUnicodeCategory(new Rune(scalar)) is
        UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format;

    internal sealed class ClusterRequests
    {
        private readonly Dictionary<int, List<(string Label, Cluster[] Plan, int Start)>> _pending = [];

        internal void Collect(WallpaperFont font, Samples samples, HashSet<int> scalars,
            HashSet<int> required, HashSet<int> optional)
        {
            if (font._plans == null) return;
            foreach (var (label, plan) in font._plans)
            {
                for (int i = 0; i < label.Length; i += plan[i].Length)
                {
                    var cluster = plan[i];
                    if (cluster.Tile != -1 || cluster.Length < 2) continue;
                    foreach (var rune in label.AsSpan(i, cluster.Length).EnumerateRunes())
                    {
                        int scalar = rune.Value;
                        if (!Attachment(scalar) || scalar is 0xfe0e or 0xfe0f) continue;
                        if (samples.Optional(label))
                        {
                            if (optional.Count >= WallpaperScriptHints.MaximumLiteralGlyphs && !optional.Contains(scalar))
                                continue;
                            optional.Add(scalar);
                        }
                        else
                        {
                            if (!scalars.Contains(scalar)) continue;
                            required.Add(scalar);
                        }
                        if (!_pending.TryGetValue(scalar, out var requests)) _pending[scalar] = requests = [];
                        requests.Add((label, plan, i));
                        break;
                    }
                }
            }
        }

        internal bool Resolved(int scalar, WallpaperFont face)
        {
            if (!_pending.TryGetValue(scalar, out var requests)) return !face.Missing(scalar);
            for (int i = requests.Count - 1; i >= 0; i--)
            {
                var (label, plan, start) = requests[i];
                var backup = face.Plan(label);
                if (backup.IsEmpty || !CanReplace(plan, start, backup[start]) ||
                    !face._glyphs.ContainsKey(-backup[start].Tile)) continue;
                requests[i] = requests[^1];
                requests.RemoveAt(requests.Count - 1);
            }
            return requests.Count == 0;
        }
    }

    private static bool CanReplace(Cluster[] plan, int start, Cluster backup)
    {
        if (backup.Tile <= 0) return false;
        // A fallback ligature may merge failed graphemes, but must not
        // consume a neighbour already covered by the authored face.
        int end = start;
        while (end < start + backup.Length && plan[end].Tile == -1) end += plan[end].Length;
        return end == start + backup.Length;
    }

    internal void CompletePlans(List<WallpaperFont> alternates)
    {
        if (_plans == null) return;
        int next = MaxGlyphs;
        var substitutes = new Dictionary<(WallpaperFont, int), int>();
        var candidates = new List<(WallpaperFont Face, Cluster[] Plan)>();
        foreach (var (label, plan) in _plans)
        {
            candidates.Clear();
            foreach (var face in alternates)
                if (face._plans != null && face._plans.TryGetValue(label, out var shaped))
                    candidates.Add((face, shaped));
            for (int i = 0; i < label.Length; i += plan[i].Length)
            {
                ref var cluster = ref plan[i];
                if (cluster.Tile > 0 && _glyphs.ContainsKey(-cluster.Tile)) continue;
                if (cluster.Tile > 0)
                    cluster = cluster with { Tile = -1, Length = (ushort)StringInfo.GetNextTextElementLength(label.AsSpan(i)) };
                if (cluster.Tile != -1) continue;
                var nominal = Lookup(label.AsSpan(i, cluster.Length));
                if (nominal.Advance > 0 && !nominal.Substitute) continue;
                // A font covering the first scalar can still lack an accent
                // or a conjunct. Find the first face shaping the entire span.
                foreach (var (alternate, backup) in candidates)
                {
                    if (!CanReplace(plan, i, backup[i]) ||
                        !alternate._glyphs.TryGetValue(-backup[i].Tile, out var glyph)) continue;
                    if (!substitutes.TryGetValue((alternate, backup[i].Tile), out int key))
                    {
                        if (_glyphs.Count == MaxGlyphs) continue;
                        key = ++next;
                        substitutes.Add((alternate, backup[i].Tile), key);
                        _glyphs.Add(-key, Align(glyph, alternate));
                    }
                    cluster = cluster with { Length = backup[i].Length, Tile = key };
                    break;
                }
            }
            // Never cache a substring inside a joining sequence. Initial,
            // medial and final forms can all differ for the same scalar.
            int boundary = 0;
            for (int i = 0; i < label.Length;)
            {
                int start = i;
                i += WordLength(label.AsSpan(i));
                bool aligned = boundary == start;
                bool shaped = false;
                while (boundary < i)
                {
                    shaped |= plan[boundary].Tile > 0;
                    boundary += plan[boundary].Length;
                }
                if (!aligned || !shaped || boundary != i || char.IsWhiteSpace(label[start])) continue;
                var word = label[start..i];
                HasLatinWords |= char.IsAsciiLetter(word[0]);
                (_words ??= new(StringComparer.Ordinal)).TryAdd(word, plan.AsMemory(start, i - start));
            }
        }
    }

    // Script counters and surrounding punctuation change independently of
    // the contextual letters. Split only between complete graphemes, keeping
    // combining marks and format controls with the joining run.
    internal static int WordLength(ReadOnlySpan<char> text)
    {
        int n = StringInfo.GetNextTextElementLength(text);
        if (char.IsWhiteSpace(text[0])) return n;
        var kind = Kind(text);
        while (n < text.Length && !char.IsWhiteSpace(text[n]) && Kind(text[n..]) == kind)
            n += StringInfo.GetNextTextElementLength(text[n..]);
        return n;

        static UnicodeCategory Kind(ReadOnlySpan<char> value)
        {
            Rune.DecodeFromUtf16(value, out Rune rune, out _);
            if (Rune.IsDigit(rune)) return UnicodeCategory.DecimalDigitNumber;
            if (Rune.IsPunctuation(rune)) return UnicodeCategory.OtherPunctuation;
            if (Rune.IsSymbol(rune)) return UnicodeCategory.OtherSymbol;
            return UnicodeCategory.OtherLetter;
        }
    }

    internal void MatchWords(ReadOnlySpan<char> text, Span<Cluster> plan)
    {
        if (_words == null) return;
        var words = _words.GetAlternateLookup<ReadOnlySpan<char>>();
        for (int i = 0; i < text.Length;)
        {
            int start = i;
            i += WordLength(text[i..]);
            if (char.IsWhiteSpace(text[start])) continue;
            if (!words.TryGetValue(text[start..i], out var memory)) continue;
            var word = memory.Span;
            for (int j = 0; j < word.Length; j++)
            {
                var entry = word[j];
                ref var live = ref plan[start + j];
                if (entry.Tile > 0 && entry.Length <= word.Length - j && (entry.Level & 1) == (live.Level & 1))
                    live = live with { Tile = entry.Tile, Length = entry.Length };
            }
        }
    }
}
