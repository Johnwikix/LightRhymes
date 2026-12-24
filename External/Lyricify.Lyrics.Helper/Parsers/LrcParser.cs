using Lyricify.Lyrics.Models;
using System.Globalization;

namespace Lyricify.Lyrics.Parsers;

public static class LrcParser
{
    public static LyricsData Parse(ReadOnlySpan<char> input)
    {
        var metadata = new TrackMetadata();
        return new LyricsData
        {
            TrackMetadata = metadata,
            Lines = ParseLines(input, metadata),
            File = new()
            {
                SyncTypes = SyncTypes.LineSynced,
                Type = LyricsTypes.Lrc,
            }
        };
    }

    // The subtitle-only API historically ignores file metadata, including offset.
    public static List<ILineInfo> ParseLyrics(ReadOnlySpan<char> input) => ParseLines(input, null);

    private static List<ILineInfo> ParseLines(ReadOnlySpan<char> input, TrackMetadata? metadata)
    {
        var lines = new List<LineInfo>();
        var timestamps = new List<int>();
        int offset = 0;
        foreach (var line in input.EnumerateLines())
        {
            timestamps.Clear();
            int start = line.IndexOf('[');
            if (start < 0) continue;
            var rest = line[start..];
            while (!rest.IsEmpty && rest[0] == '[')
            {
                int end = rest.IndexOf(']');
                if (end < 0) break;
                var tag = rest[1..end];
                if (TryTimestamp(tag, out int timestamp))
                    timestamps.Add(timestamp);
                else if (timestamps.Count != 0)
                    break; // A bracketed lyric such as [2x] belongs to the text.
                else if (metadata != null)
                    ReadAttribute(tag, metadata, ref offset);
                rest = rest[(end + 1)..];
            }

            if (timestamps.Count == 0) continue;
            string text = rest.Trim().ToString();
            foreach (int timestamp in timestamps)
            {
                long adjusted = (long)timestamp - offset;
                if (adjusted is >= int.MinValue and <= int.MaxValue)
                    lines.Add(new LineInfo(text, (int)adjusted));
            }
        }
        lines.Sort();
        return lines.Cast<ILineInfo>().ToList();
    }

    // Keep the accepted seconds, mm:ss and mm:ss.fraction forms and legacy
    // separator variants. Commit a timestamp only after validating the entire tag.
    private static bool TryTimestamp(ReadOnlySpan<char> tag, out int timestamp)
    {
        timestamp = 0;
        int first = tag.IndexOfAny(':', '.');
        int minutes = 0;
        if (first >= 0)
        {
            if (!TryNumber(tag[..first], out minutes)) return false;
            tag = tag[(first + 1)..];
        }
        int second = tag.IndexOfAny(':', '.');
        if (!TryNumber(second < 0 ? tag : tag[..second], out int seconds)) return false;
        int fraction = 0;
        if (second >= 0)
        {
            var digits = tag[(second + 1)..];
            if (digits.IsEmpty || digits.ContainsAnyExceptInRange('0', '9')) return false;
            for (int i = 0; i < 3; i++)
                fraction = fraction * 10 + (i < digits.Length ? digits[i] - '0' : 0);
        }
        long value = (minutes * 60L + seconds) * 1000 + fraction;
        if (value > int.MaxValue) return false;
        timestamp = (int)value;
        return true;
    }

    private static bool TryNumber(ReadOnlySpan<char> digits, out int value)
    {
        value = 0;
        return !digits.IsEmpty && !digits.ContainsAnyExceptInRange('0', '9') &&
            int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static void ReadAttribute(ReadOnlySpan<char> tag, TrackMetadata metadata, ref int offset)
    {
        int colon = tag.IndexOf(':');
        if (colon <= 0) return;
        var key = tag[..colon];
        var value = tag[(colon + 1)..];
        if (key.Equals("offset", StringComparison.OrdinalIgnoreCase))
        {
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out offset);
            return;
        }
        switch (key)
        {
            case "ar": metadata.Artist = value.ToString(); break;
            case "al": metadata.Album = value.ToString(); break;
            case "ti": metadata.Title = value.ToString(); break;
            case "length":
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int length))
                    metadata.DurationMs = length;
                break;
        }
    }
}
