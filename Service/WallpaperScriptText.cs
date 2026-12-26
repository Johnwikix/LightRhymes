using System;
using System.Globalization;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperScript
{
    internal readonly partial record struct Value
    {
        // Negative sizes are bounded inline strings. Six ASCII bytes fit exactly in each
        // existing register component, so clocks need neither a heap string nor a pool.
        internal const int TextLimit = 24;
        internal int TextLength => Size < 0 ? -1 - Size : 0;

        internal char Character(int index)
        {
            if ((uint)index >= TextLength) return '\0';
            double word = index switch { < 6 => X, < 12 => Y, < 18 => Z, _ => W };
            return (char)((ulong)word >> ((index % 6) * 8) & 255);
        }

        internal static Value Text(ReadOnlySpan<char> text)
        {
            if (text.Length > TextLimit) return Invalid;
            Span<ulong> words = stackalloc ulong[4];
            words.Clear();
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '\n' && text[i] is < ' ' or > '~') return Invalid;
                words[i / 6] |= (ulong)text[i] << ((i % 6) * 8);
            }
            return new(words[0], words[1], words[2], words[3], -1 - text.Length);
        }

        internal Value Index(Value index, Value[] constants)
        {
            if (index.Size != 1 || index.X < 0 || !(index.X < 32) || index.X != Math.Truncate(index.X))
                return Invalid;
            int position = (int)index.X;
            if (Size == 5 && position < Y && X >= 0 && X < constants.Length - position)
                return constants[(int)X + position];
            if (position >= TextLength) return Invalid;
            return new(Character(position), Size: -2);
        }

        internal Value AsText()
        {
            if (Size < 0) return this;
            Span<char> digits = stackalloc char[TextLimit];
            if (Size != 1 || !Valid || X != Math.Truncate(X) ||
                !((long)X).TryFormat(digits, out int count, provider: CultureInfo.InvariantCulture)) return Invalid;
            return Text(digits[..count]);
        }

        internal static Value Concat(Value left, Value right)
        {
            left = left.AsText();
            right = right.AsText();
            int n = left.TextLength + right.TextLength;
            if (left.Size >= 0 || right.Size >= 0 || n > TextLimit) return Invalid;
            Span<char> text = stackalloc char[TextLimit];
            for (int i = 0; i < left.TextLength; i++) text[i] = left.Character(i);
            for (int i = 0; i < right.TextLength; i++) text[left.TextLength + i] = right.Character(i);
            return Text(text[..n]);
        }

        internal Value Slice(Value start, Value end)
        {
            if (Size >= 0 || start.Size != 1 || end.Size != 1 || !start.Valid || !end.Valid) return Invalid;
            static int Position(double x, int length)
            {
                int i = (int)Math.Clamp(x, -length, length);
                return i < 0 ? length + i : i;
            }
            int first = Position(start.X, TextLength);
            int last = Position(end.X, TextLength);
            Span<char> text = stackalloc char[TextLimit];
            for (int i = first; i < last; i++) text[i - first] = Character(i);
            return Text(text[..Math.Max(0, last - first)]);
        }
    }
}
