using System;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Threading;

namespace WinExSpectrumTest.Service;

internal static unsafe partial class WallpaperGlyphs
{
    // A shape is identified by its whole word and Uniscribe analysis, never
    // by an isolated Unicode scalar. Only the renderer modifies cache state.
    internal sealed partial class LiveRuns
    {
        private const int Capacity = 48;
        private const int MaxChars = WallpaperScript.Value.WireLimit;
        private const int MaxMasks = 64;
        private const int Area = WideWidth * WideHeight;
        private const int Em = 56, Baseline = 64;

        // Non-negative tile indices and -1 belong to the immutable font.
        internal const int PendingTile = -2, FirstTile = -3;

        private sealed class Entry
        {
            internal readonly char[] Text = new char[MaxChars];
            internal readonly ushort[] Lengths = new ushort[MaxChars];
            internal readonly byte[] Masks = new byte[MaxChars];
            internal readonly int[] Slots = new int[MaxMasks];
            internal uint Analysis, Seen;
            internal int Length, Uploaded;
            internal bool Pending, Ready;
        }

        private readonly Entry[] _entries = new Entry[Capacity];
        private readonly Entry?[] _owners = new Entry?[WallpaperText.Capacity];
        private readonly WallpaperFont.Glyph[] _glyphs = new WallpaperFont.Glyph[WallpaperText.Capacity];
        private readonly Rasterizer _rasterizer;
        private uint _frame;
        internal int Published { get; private set; }
        internal int Rejected { get; private set; }

        // Single-producer / single-consumer work queue. A worker owns the
        // lengths and masks of a pending entry until it publishes the result.
        // There is just one output buffer. It remains pinned to that entry
        // across frame boundaries until every mask has reached GPU staging.
        private readonly Entry?[] _queue = new Entry[Capacity];
        private uint _submitted, _taken;
        private Entry? _completed;
        private byte[]? _coverage;
        private readonly WallpaperFont.Glyph[] _metrics = new WallpaperFont.Glyph[MaxMasks];
        private int _count;

        internal LiveRuns(Rasterizer rasterizer)
        {
            _rasterizer = rasterizer;
            for (int i = 0; i < Capacity; i++) _entries[i] = new();
        }

        internal void Apply(ReadOnlySpan<char> text, Span<WallpaperFont.Cluster> plan, uint analysis)
        {
            if (_rasterizer.Stopped) return;
            bool rtl = (analysis & RightToLeft) != 0;
            if (!rtl && !text.ContainsAnyInRange('\u0080', '\uffff')) return;
            for (int i = 0; i < text.Length;)
            {
                int start = i;
                i += WallpaperFont.WordLength(text[i..]);
                if (char.IsWhiteSpace(text[start])) continue;
                bool packed = false;
                for (int j = start; j < i; j++) packed |= plan[j].Tile > 0;
                if (packed || i - start > MaxChars) continue;
                var word = text[start..i];
                if (NeedsShaping(word, analysis)) Resolve(word, plan[start..i], analysis);
            }
        }

        private static bool NeedsShaping(ReadOnlySpan<char> word, uint analysis)
        {
            // SCRIPT_PROPERTIES.fComplex distinguishes contextual letters
            // from simple wide characters already handled by the GDI cache.
            uint** properties;
            int count;
            int script = (int)(analysis & 1023);
            bool complex = ScriptGetProperties(&properties, &count) >= 0 &&
                script < count && (*properties[script] & (1 << 17)) != 0;
            bool letters = false, marks = false;
            foreach (Rune rune in word.EnumerateRunes())
            {
                if ((analysis & RightToLeft) != 0 && Mirror(rune.Value) != rune.Value) return true;
                letters |= Rune.IsLetter(rune);
                marks |= Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or
                    UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
                if (letters && (marks || complex)) return true;
            }
            return false;
        }

        private void Resolve(ReadOnlySpan<char> word, Span<WallpaperFont.Cluster> plan, uint analysis)
        {
            Entry? candidate = null;
            foreach (Entry entry in _entries)
            {
                if (entry.Length == word.Length && entry.Analysis == analysis &&
                    word.SequenceEqual(entry.Text.AsSpan(0, word.Length)))
                {
                    entry.Seen = _frame;
                    if (entry.Pending) MarkPending(plan);
                    else if (entry.Ready)
                    {
                        for (int i = 0; i < word.Length; i += entry.Lengths[i])
                            plan[i] = plan[i] with
                            {
                                Length = entry.Lengths[i],
                                Tile = FirstTile - entry.Slots[entry.Masks[i]]
                            };
                    }
                    return;
                }
                if (entry.Pending || entry.Length != 0 && _frame - entry.Seen <= 2) continue;
                if (candidate == null || entry.Length == 0 ||
                    candidate.Length != 0 && _frame - entry.Seen > _frame - candidate.Seen)
                    candidate = entry;
            }
            if (candidate == null || _submitted - Volatile.Read(ref _taken) >= Capacity) return;
            Release(candidate);
            candidate.Length = word.Length;
            word.CopyTo(candidate.Text);
            candidate.Analysis = analysis;
            candidate.Pending = true;
            candidate.Seen = _frame;
            MarkPending(plan);
            _queue[_submitted % Capacity] = candidate;
            Volatile.Write(ref _submitted, _submitted + 1);
            _rasterizer.Wake();
        }

        private static void MarkPending(Span<WallpaperFont.Cluster> plan)
        {
            for (int i = 0; i < plan.Length; i++) plan[i] = plan[i] with { Tile = PendingTile };
        }

        internal WallpaperFont.Glyph Lookup(int tile, WallpaperFont? face)
        {
            var glyph = _glyphs[FirstTile - tile];
            float scale = face == null ? .8f : face.Step.X * 2 / face.Step.Y;
            Vector2 factor = new(1, scale);
            return glyph with
            {
                Offset = glyph.Offset * factor + new Vector2(0, face?.Baseline ?? .3f),
                Size = glyph.Size * factor
            };
        }

        private void Release(Entry entry)
        {
            for (int i = 0; i < entry.Uploaded; i++) _owners[entry.Slots[i]] = null;
            entry.Uploaded = 0;
            entry.Ready = false;
            entry.Text.AsSpan(0, entry.Length).Clear();
            entry.Length = 0;
        }

        internal bool TryEvict(int slot)
        {
            if (_owners[slot] is not { } entry) return true;
            if (entry.Pending || _frame - entry.Seen <= 2) return false;
            Release(entry);
            return true;
        }

        internal void Begin(uint frame) => _frame = frame;

        internal bool HasUpload()
        {
            if (Volatile.Read(ref _completed) is not { } entry) return false;
            if (_count > 0 && _frame - entry.Seen <= 2) return true;
            Reject();
            return false;
        }

        internal void Reject()
        {
            Entry entry = _completed!;
            // Permanent font failures fall back without repeated requests.
            // Stale entries and temporary slot pressure may be retried.
            if (_count > 0 || _frame - entry.Seen > 2) Release(entry);
            entry.Pending = false;
            Rejected++;
            Volatile.Write(ref _completed, null);
            _rasterizer.Wake();
        }

        internal void Upload(Span<byte> destination, int pitch, int slot, int prefixHeight)
        {
            var entry = _completed!;
            int i = entry.Uploaded++;
            var pixels = _coverage!.AsSpan(i * Area, Area);
            for (int row = 0; row < WideHeight; row++)
                pixels.Slice(row * WideWidth, WideWidth).CopyTo(destination[(row * pitch)..]);
            entry.Slots[i] = slot;
            _owners[slot] = entry;
            int columns = WallpaperText.Columns / 2;
            Vector4 origin = new(slot % columns * WideWidth, prefixHeight + slot / columns * WideHeight, 0, 0);
            _glyphs[slot] = _metrics[i] with { Pixels = _metrics[i].Pixels + origin };
            if (entry.Uploaded != _count) return;
            entry.Ready = true;
            entry.Pending = false;
            Published++;
            Volatile.Write(ref _completed, null);
            _rasterizer.Wake();
        }

        // Font thread only. Neither the device nor its upload pointer is shared.
        internal bool Produce(nint dc, Span<byte> image, Span<nint> fonts)
        {
            if (Volatile.Read(ref _completed) != null || _taken == Volatile.Read(ref _submitted)) return false;
            var entry = _queue[_taken % Capacity]!;
            Volatile.Write(ref _taken, _taken + 1);
            _coverage ??= new byte[MaxMasks * Area];
            _count = Compose(entry, dc, image, fonts);
            Volatile.Write(ref _completed, entry);
            return true;
        }
    }
}
