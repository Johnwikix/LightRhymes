using System;
using System.Globalization;
using System.IO;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperScript
{
    internal readonly partial record struct Value
    {
        // Keep short ASCII values inline for the local interpreter. Wider values
        // reference the frame's bounded storage or an immutable loader preview.
        internal const int TextLimit = 24;
        internal const int WireLimit = 256;
        internal const int LabelLimit = 1024;
        private readonly char[]? _wide;
        private readonly int _offset;

        private Value(char[] characters, int offset, int count) : this(0, Size: -1 - count)
        {
            _wide = characters;
            _offset = offset;
        }

        internal static Value Preview(ReadOnlySpan<char> source)
        {
            if (source.Length > WireLimit || !WellFormed(source)) return Invalid;
            var inline = Text(source);
            return inline.Valid ? inline : new(source.ToArray(), 0, source.Length);
        }

        // Immutable loader-only labels can be longer than an IPC slot. The
        // renderer still charges each character to its shared layout budget.
        internal static Value Label(ReadOnlySpan<char> source) =>
            source.Length <= LabelLimit && WellFormed(source) ? new(source.ToArray(), 0, source.Length) : Invalid;

        internal static Value FromWire(char[] storage, int slot, int count)
        {
            if ((uint)count > WireLimit || (uint)slot >= storage.Length / WireLimit)
                throw new InvalidDataException();
            int offset = slot * WireLimit;
            var source = storage.AsSpan(offset, count);
            if (!WellFormed(source)) throw new InvalidDataException();
            var inline = Text(source);
            return inline.Valid ? inline : new(storage, offset, count);
        }

        private static bool WellFormed(ReadOnlySpan<char> text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (char.IsControl(c) && c is not ('\n' or '\r' or '\t')) return false;
                if (!char.IsSurrogate(c)) continue;
                if (++i == text.Length || !char.IsSurrogatePair(c, text[i])) return false;
            }
            return true;
        }
        internal int TextLength => Size < 0 ? -1 - Size : 0;

        internal char Character(int index)
        {
            if ((uint)index >= TextLength) return '\0';
            if (_wide != null) return _wide[_offset + index];
            double word = index switch { < 6 => X, < 12 => Y, < 18 => Z, _ => W };
            return (char)((ulong)word >> ((index % 6) * 8) & 255);
        }

        internal void CopyCharacters(Span<char> destination)
        {
            if (_wide != null) _wide.AsSpan(_offset, TextLength).CopyTo(destination);
            else for (int i = 0; i < TextLength; i++) destination[i] = Character(i);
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
            if (Size >= 0 || _wide != null || start.Size != 1 || end.Size != 1 || !start.Valid || !end.Valid) return Invalid;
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
