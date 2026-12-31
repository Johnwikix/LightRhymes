using System;
using System.Globalization;
using System.Runtime.InteropServices;

namespace WinExSpectrumTest.Service;

// Live strings may contain media metadata. Resolve their direction locally,
// with no font handles, IPC or access to an untrusted font file. Uniscribe
// writes into caller-owned storage, including a terminal SCRIPT_ITEM.
internal static unsafe partial class WallpaperTextDirection
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ScriptItem
    {
        internal int Start;
        internal ushort Analysis, State;
    }

    [LibraryImport("icu.dll", EntryPoint = "ubidi_getBaseDirection")]
    private static partial int BaseDirection(char* text, int length);

    [LibraryImport("usp10.dll")]
    private static partial int ScriptItemize(char* text, int length, int capacity, uint* control,
        ushort* state, ScriptItem* items, int* count);

    internal static void Resolve(ReadOnlySpan<char> text, Span<WallpaperFont.Cluster> plan,
        WallpaperFont? font = null, WallpaperGlyphs.LiveRuns? runs = null,
        ReadOnlySpan<WallpaperFont.Cluster> prepared = default)
    {
        if (prepared.IsEmpty) plan.Clear();
        else prepared.CopyTo(plan);
        ScriptItem* items = stackalloc ScriptItem[text.Length + 1];
        fixed (char* chars = text)
        {
            for (int start = 0; start < text.Length;)
            {
                int end = start;
                while (end < text.Length && text[end] is not ('\r' or '\n')) end++;
                int length = end - start;
                if (length > 0)
                {
                    byte direction = BaseDirection(chars + start, length) == 1 ? (byte)1 : (byte)0;
                    ushort state = direction;
                    uint control = 0;
                    int count;
                    if (ScriptItemize(chars + start, length, length + 1, &control, &state, items, &count) >= 0)
                    {
                        // Item boundaries can fall inside an extended grapheme
                        // (e.g. emoji + ZWJ). Keep it with its first script.
                        int boundary = 0;
                        for (int i = 1; i < count; i++)
                        {
                            while (boundary < items[i].Start)
                                boundary += StringInfo.GetNextTextElementLength(text.Slice(start + boundary, length - boundary));
                            items[i].Start = boundary;
                        }
                        if (prepared.IsEmpty)
                        {
                            for (int i = 0; i < count; i++)
                            {
                                int position = items[i].Start;
                                int size = items[i + 1].Start - position;
                                byte level = (byte)(items[i].State & 31);
                                plan.Slice(start + position, size).Fill(new(0, level, direction, 0));
                            }
                            font?.MatchWords(text.Slice(start, length), plan.Slice(start, length));
                        }
                        if (runs != null)
                        {
                            for (int i = 0; i < count; i++)
                            {
                                int position = items[i].Start;
                                int size = items[i + 1].Start - position;
                                uint analysis = items[i].Analysis | ((uint)items[i].State << 16);
                                runs.Apply(text.Slice(start + position, size), plan.Slice(start + position, size), analysis);
                            }
                        }
                    }
                }
                start = end + 1;
            }
        }
    }
}
