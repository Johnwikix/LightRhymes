using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace WinExSpectrumTest.Services.Lyrics;

/// <summary>
/// Separates mixed bilingual LRC / Enhanced LRC lines into original and translation tracks for display only.
/// Matches music_player's LyricsParser.MixedTranslation rules without modifying source files or saved choices.
/// </summary>
internal static partial class MixedTranslationSeparator
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);
    private static readonly Regex TimeTag = new(@"[\[<](\d{1,5}:\d{2}(?:[.:]\d{1,3})?)[\]>]", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex NumericLine = new(@"^\[(\d+),(\d+)\](.*)$", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex KrcWord = new(@"<(\d+),(\d+),\d+>([^<]*)", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex QrcWord = new(@"(.*?)\((\d+),(\d+)\)", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex Offset = new(@"(?i)(?:^|[\r\n])\[offset:([+-]?\d+)\]", RegexOptions.CultureInvariant, RegexTimeout);

    [Flags]
    private enum Script { None = 0, Han = 1, Kana = 2, Hangul = 4, Latin = 8, Cyrillic = 16, Other = 32 }

    private sealed record SourceLine(string Text, double Start, bool Enhanced, int LrcRow);

    private sealed record MixedRow(int Index, string Text, double? Start, bool Enhanced)
    {
        public bool Timed => Start.HasValue;
    }

    private sealed record MixedPair(MixedRow Anchor, MixedRow? Remove, string Original, string Translation, bool Explicit, bool Strong);

    /// <summary>
    /// Returns a display projection with separated tracks when mixed bilingual lines are detected,
    /// otherwise returns the original <paramref name="content"/> instance unchanged.
    /// </summary>
    internal static LyricsContent Separate(LyricsContent content, string? preferredLanguage = null,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(content.Original) || !string.IsNullOrWhiteSpace(content.Translation))
            return content;

        string text = content.Original;
        if (text.Length > LyricsTextFile.MaxBytes)
            return content;

        var target = LanguageFamily(preferredLanguage) switch
        {
            "" or "cmn" or "yue" => Script.Han,
            "ja" => Script.Kana,
            "ko" => Script.Hangul,
            "en" or "de" or "fr" or "es" or "it" or "pt" or "tr" => Script.Latin,
            "ru" => Script.Cyrillic,
            _ => Script.None
        };

        try
        {
            if (text.AsSpan().TrimStart().StartsWith('<'))
                return content;

            // 单语文件无需建行索引。明确标出的译文也可能与原文使用相同文字。
            Script scripts = ScriptsOf(text);
            bool mayHaveLabels = text.AsSpan().ContainsAny('译', '譯')
                || text.Contains("translation", StringComparison.OrdinalIgnoreCase);
            if (!mayHaveLabels && ((scripts & target) == 0 || (scripts & ~target) == 0))
                return content;

            if (!IsLrcFormat(text, token))
                return content;

            var lines = ParseLrcLines(text, token);
            if (lines.Count == 0)
                return content;

            var rows = ReadMixedRows(text, lines, token);
            var partners = FindPartners(lines, rows.Count, token);
            if (mayHaveLabels)
            {
                Script marked = CollectPairs(rows, partners, null, token, out _).Marked;
                if (marked is Script.Han or Script.Latin or Script.Kana or Script.Hangul or Script.Cyrillic)
                    target = marked;
            }

            var pairs = CollectPairs(rows, partners, target, token, out int timedCount).Pairs;
            if (pairs is null)
                return content;

            // 一处偶合可能是和声，多处稀疏偶合也不足以改变整首混唱的显示。
            bool single = pairs.Count == 1 && pairs[0].Strong && timedCount == (pairs[0].Remove is null ? 1 : 2);
            if (!single && (pairs.Count < 2 || pairs.Count * 4 < timedCount))
                pairs.RemoveAll(static pair => !pair.Explicit);
            if (pairs.Count == 0)
                return content;

            return ProjectMixedRows(content, pairs, token);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or RegexMatchTimeoutException)
        {
            return content;
        }
    }

    private static bool IsLrcFormat(string content, CancellationToken token)
    {
        foreach (var raw in content.AsSpan().EnumerateLines())
        {
            token.ThrowIfCancellationRequested();
            var line = raw.Trim();
            if (line.Length < 4 || line[0] != '[' || !char.IsAsciiDigit(line[1]) || !line.Contains(','))
                continue;
            var numeric = NumericLine.Match(line.ToString());
            if (!numeric.Success)
                continue;
            string body = numeric.Groups[3].Value;
            if (KrcWord.IsMatch(body) || QrcWord.IsMatch(body))
                return false;
        }
        return true;
    }

    private static List<SourceLine> ParseLrcLines(string content, CancellationToken token)
    {
        var result = new List<SourceLine>();
        var offsetMatch = Offset.Match(content);
        double offset = 0;
        if (offsetMatch.Success && (!double.TryParse(offsetMatch.Groups[1].Value, NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out offset) || !double.IsFinite(offset) || Math.Abs(offset) > 604800000))
            throw new FormatException("Invalid lyrics offset.");

        int lrcRow = -1;
        foreach (var raw in content.AsSpan().EnumerateLines())
        {
            token.ThrowIfCancellationRequested();
            lrcRow++;
            string line = raw.Trim().ToString();
            if (line.Length == 0 || line[0] != '[') continue;

            var tags = TimeTag.Matches(line);
            if (tags.Count == 0 || tags[0].Index != 0) continue;

            bool enhanced = false;
            for (int i = 1; i < tags.Count; i++)
                enhanced |= tags[i].Value[0] == '<'
                    || !string.IsNullOrWhiteSpace(line[(tags[i - 1].Index + tags[i - 1].Length)..tags[i].Index]);

            if (enhanced)
            {
                var builder = new StringBuilder();
                bool hasWord = false;
                for (int i = 0; i < tags.Count; i++)
                {
                    int nextIndex = i + 1 < tags.Count ? tags[i + 1].Index : line.Length;
                    string segment = line[(tags[i].Index + tags[i].Length)..nextIndex];
                    if (segment.Length == 0) continue;
                    // Validate timestamps just like music_player's parser before accepting this row.
                    _ = Time(tags[i].Groups[1].Value);
                    if (i + 1 < tags.Count) _ = Time(tags[i + 1].Groups[1].Value);
                    builder.Append(segment);
                    hasWord = true;
                }
                if (hasWord)
                {
                    string text = builder.ToString();
                    if (!string.IsNullOrWhiteSpace(text))
                        result.Add(new(text, Time(tags[0].Groups[1].Value) - offset, true, lrcRow));
                }
            }
            else
            {
                string text = line[(tags[^1].Index + tags[^1].Length)..].Trim();
                if (string.IsNullOrEmpty(text) || text == "//") continue;
                var seen = new HashSet<double>();
                foreach (Match tag in tags)
                {
                    double start = Time(tag.Groups[1].Value) - offset;
                    if (seen.Add(start))
                        result.Add(new(text, start, false, lrcRow));
                }
            }
        }
        return result;
    }

    private static double Number(string text)
    {
        if (!double.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out double number) || number > 604800000)
            throw new FormatException("Invalid lyric time.");
        return number;
    }

    private static double Time(string value)
    {
        int colon = value.IndexOf(':');
        string seconds = value[(colon + 1)..].Replace(':', '.');
        if (!double.TryParse(seconds, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double s) || s >= 60)
            throw new FormatException("Invalid lyric timestamp.");
        return Number(value[..colon]) * 60000 + s * 1000;
    }

    // 预判标签和最终投影使用同一套配对优先级，避免把完整行旁的“翻译：姓名”等署名当作译文。
    private static PairCollector CollectPairs(List<MixedRow?> rows, int[] partners, Script? target,
        CancellationToken token, out int timedCount)
    {
        PairCollector pairs = new(target), following = new(target), preceding = new(target);
        timedCount = 0;
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (row is not { Timed: true }) continue;
            timedCount++;
            int partner = partners[row.Index];
            if (partner != NoPartner)
            {
                if (partner > row.Index && partners[partner] == row.Index)
                    pairs.TryAdd(row, rows[partner]!);
                continue;
            }

            if (!row.Enhanced && pairs.TryAddInline(row)) continue;
            if (row.Index + 1 < rows.Count && rows[row.Index + 1] is { Timed: false } next)
                following.TryAdd(row, next);
            if (row.Index > 0 && rows[row.Index - 1] is { Timed: false } previous)
                preceding.TryAdd(row, previous);
        }

        // 无时标的续行可能在句首或句尾。两种方向覆盖量相同时无法排除整轨错一行。
        if (following.Count != preceding.Count)
            pairs.Merge(following.Count > preceding.Count ? following : preceding);
        return pairs;
    }

    private static List<MixedRow?> ReadMixedRows(string content, List<SourceLine> lines, CancellationToken token)
    {
        var rows = new List<MixedRow?>(lines.Count);
        int cursor = 0;
        foreach (var raw in content.AsSpan().EnumerateLines())
        {
            token.ThrowIfCancellationRequested();
            int index = rows.Count;
            if (cursor < lines.Count && lines[cursor].LrcRow == index)
            {
                var line = lines[cursor++];
                rows.Add(new(index, line.Text, line.Start, line.Enhanced));
                while (cursor < lines.Count && lines[cursor].LrcRow == index) cursor++;
                continue;
            }

            var text = raw.Trim();
            // 原解析器会忽略无时标行，其中的时间样文本不能进入新轨道重新解析。
            rows.Add(text.IsEmpty || text is "//" || TimeTag.IsMatch(text)
                || text[0] is '[' or '<' && !HasTranslationLabel(text, out _)
                ? null : new(index, text.ToString(), null, false));
        }
        return rows;
    }

    private const int NoPartner = -1;
    private const int Ambiguous = -2;

    // 与独立译轨一样容许 100ms 误差。排除三声部、连锁近邻及多时间标签中仅部分匹配的行。
    private static int[] FindPartners(List<SourceLine> lines, int rowCount, CancellationToken token)
    {
        var partners = new int[rowCount];
        const int unseen = -3;
        Array.Fill(partners, unseen);
        List<SourceLine> ordered = lines;
        for (int i = 1; i < lines.Count; i++)
        {
            if (lines[i].Start >= lines[i - 1].Start) continue;
            ordered = new(lines);
            ordered.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            break;
        }
        for (int i = 0; i < ordered.Count;)
        {
            token.ThrowIfCancellationRequested();
            int start = i++;
            while (i < ordered.Count && Math.Round(ordered[i].Start) - Math.Round(ordered[i - 1].Start) <= 100) i++;
            for (int j = start; j < i; j++)
            {
                int index = ordered[j].LrcRow;
                int match = (i - start) switch
                {
                    1 => NoPartner,
                    2 => ordered[j == start ? start + 1 : start].LrcRow,
                    _ => Ambiguous
                };
                if (partners[index] != unseen && partners[index] != match)
                    partners[index] = Ambiguous;
                else
                    partners[index] = match;
            }
        }
        return partners;
    }

    // target 为空时只统计覆盖量和明确标出的文字种类，避免预判时分配行副本和配对集合。
    private struct PairCollector(Script? target)
    {
        public int Count { get; private set; }
        public Script Marked { get; private set; }
        public List<MixedPair>? Pairs { get; private set; }

        public void TryAdd(MixedRow first, MixedRow second)
        {
            if (!TryOrient(first.Text, second.Text, target, out bool reverse, out int prefix)) return;
            if (reverse) (first, second) = (second, first);
            if (second.Enhanced) return; // 不将逐字行降级成纯文本。
            Count++;
            if (target is null)
            {
                if (prefix != 0) Marked |= SingleScript(second.Text.AsSpan(prefix));
                return;
            }

            string translation = second.Text[prefix..].Trim();
            var anchor = first.Timed ? first : second;
            bool exact = first.Start == second.Start && first.Text[0] is not ('(' or '（') && translation[0] is not ('(' or '（');
            (Pairs ??= []).Add(new(anchor, first.Timed ? second : first, first.Text, translation, prefix != 0, exact));
        }

        public bool TryAddInline(MixedRow row)
        {
            if (!TrySplitInline(row.Text, out var left, out var right, out bool strong, out bool bracketed)
                || !TryOrient(left, right, target, out bool reverse, out int prefix)) return false;
            // 目标语言正文后面的外语括号通常是和声，不能仅凭括号倒置主唱和和声。
            if (bracketed && reverse && prefix == 0) return false;
            Count++;
            var translation = (reverse ? left : right)[prefix..].Trim();
            if (target is null)
            {
                if (prefix != 0) Marked |= SingleScript(translation);
                return true;
            }

            var original = reverse ? right : left;
            (Pairs ??= []).Add(new(row, null, original.ToString(), translation.ToString(), prefix != 0, strong));
            return true;
        }

        public void Merge(PairCollector other)
        {
            Count += other.Count;
            Marked |= other.Marked;
            if (Pairs is null) Pairs = other.Pairs;
            else if (other.Pairs is not null) Pairs.AddRange(other.Pairs);
        }
    }

    private static bool TrySplitInline(ReadOnlySpan<char> text, out ReadOnlySpan<char> left,
        out ReadOnlySpan<char> right, out bool strong, out bool bracketed)
    {
        left = right = default;
        if (text.IsEmpty)
        {
            strong = bracketed = false;
            return false;
        }
        int split = text.IndexOfAny("/／|｜\t");
        strong = split > 0;
        if (split < 0) split = text.IndexOf("  ");
        if (split < 0) split = text.IndexOf('　');
        bracketed = split <= 0;
        if (!bracketed)
        {
            right = text[(split + 1)..].TrimStart("/／|｜\t").Trim();
            if (right.IndexOfAny("/／|｜\t") >= 0) return false;
        }
        else
        {
            char open = text[^1] switch { ')' => '(', '）' => '（', '】' => '【', ']' => '[', _ => '\0' };
            if (open == '\0') return false;
            split = text.LastIndexOf(open);
            if (split <= 0) return false;
            right = text[(split + 1)..^1].Trim();
        }

        left = text[..split].Trim();
        return true;
    }

    private static bool HasTranslationLabel(ReadOnlySpan<char> text, out int prefix)
    {
        prefix = 0;
        int end = text.IndexOfAny(":：]】");
        if (end < 1) return false;
        var label = text[..end].TrimStart("[【").Trim();
        if (label is not ("译" or "譯" or "译文" or "譯文" or "翻译" or "翻譯")
            && !label.Equals("translation", StringComparison.OrdinalIgnoreCase)) return false;
        prefix = end + 1;
        return true;
    }

    private static bool TryOrient(ReadOnlySpan<char> left, ReadOnlySpan<char> right,
        Script? target, out bool reverse, out int prefix)
    {
        reverse = HasTranslationLabel(left, out int leftPrefix);
        bool rightMarked = HasTranslationLabel(right, out int rightPrefix);
        prefix = leftPrefix + rightPrefix;
        if (left.IsEmpty || right.IsEmpty || left is "//" || right is "//" || reverse && rightMarked) return false;
        if (prefix != 0)
        {
            var original = reverse ? right : left;
            var translation = (reverse ? left : right)[prefix..].Trim();
            return original.IndexOfAny(":：") < 0 && !translation.IsEmpty && translation is not "//"
                && !translation.SequenceEqual(original);
        }

        if (target == Script.None || left.IndexOfAny(":：") >= 0 || right.IndexOfAny(":：") >= 0)
            return false; // 保留制作人员、角色名和网址。
        var a = SingleScript(left);
        var b = SingleScript(right);
        if (a == b || a == Script.None || b == Script.None) return false;
        if (target is null) return true; // 预判续行覆盖量时尚未选定译文方向。
        reverse = a == target;
        return reverse || b == target;
    }

    private static Script SingleScript(ReadOnlySpan<char> text)
    {
        return ScriptsOf(text) switch
        {
            Script.Han => Script.Han,
            Script.Kana or (Script.Han | Script.Kana) => Script.Kana,
            Script.Hangul => Script.Hangul,
            Script.Latin => Script.Latin,
            Script.Cyrillic => Script.Cyrillic,
            _ => Script.None
        };
    }

    private static Script ScriptsOf(ReadOnlySpan<char> text)
    {
        var result = Script.None;
        foreach (char c in text)
        {
            if (!char.IsLetter(c)) continue;
            result |= c switch
            {
                >= '\u3400' and <= '\u4dbf' or >= '\u4e00' and <= '\u9fff' or >= '\uf900' and <= '\ufaff' => Script.Han,
                >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '\u00c0' and <= '\u024f' => Script.Latin,
                >= '\u0400' and <= '\u04ff' => Script.Cyrillic,
                _ when IsHiraganaOrKatakana(c) => Script.Kana,
                _ when IsHangul(c) => Script.Hangul,
                _ => Script.Other
            };
        }
        return result;
    }

    private static string LanguageFamily(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return "";
        string[] parts = language.Replace('_', '-').Split('-');
        string baseLanguage = parts[0].Trim().ToLowerInvariant();
        if (baseLanguage == "yue"
            || (baseLanguage == "zh" && parts.Any(static part => part.Equals("HK", StringComparison.OrdinalIgnoreCase)
                || part.Equals("MO", StringComparison.OrdinalIgnoreCase))))
            return "yue";
        return baseLanguage switch
        {
            "zh" => "cmn",
            "cmn" => "cmn",
            "ja" => "ja",
            "ko" => "ko",
            "yue" => "yue",
            _ => baseLanguage,
        };
    }

    private static bool IsHiraganaOrKatakana(char value)
        => value is >= '\u3040' and <= '\u30ff' or >= '\u31f0' and <= '\u31ff';

    private static bool IsHangul(char value)
        => value is >= '\u1100' and <= '\u11ff' or >= '\uac00' and <= '\ud7af';

    private static LyricsContent ProjectMixedRows(LyricsContent content, List<MixedPair> pairs, CancellationToken token)
    {
        string text = content.Original;
        var original = new StringBuilder(text.Length);
        var translation = new StringBuilder();
        // 两轨使用同一原始行头及 offset，避免负偏移被钳到 0、重复标签展开或毫秒被重新舍入。
        var offset = Offset.Match(text);
        if (offset.Success) translation.Append(offset.ValueSpan.Trim()).Append('\n');
        var edits = new Dictionary<int, MixedPair?>();
        foreach (var pair in pairs)
        {
            edits.Add(pair.Anchor.Index, pair);
            if (pair.Remove is not null) edits.Add(pair.Remove.Index, null);
        }

        int index = 0;
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            token.ThrowIfCancellationRequested();
            if (!edits.TryGetValue(index++, out var pair))
            {
                original.Append(raw).Append('\n');
                continue;
            }
            if (pair is null) continue;
            var trimmed = raw.Trim();
            var prefix = pair.Anchor.Enhanced
                ? trimmed[..(trimmed.IndexOfAny(']', '>') + 1)]
                : trimmed[..^pair.Anchor.Text.Length];
            if (pair.Anchor.Enhanced || pair.Original == pair.Anchor.Text)
                original.Append(raw).Append('\n');
            else
                original.Append(prefix).Append(pair.Original).Append('\n');
            translation.Append(prefix).Append(pair.Translation).Append('\n');
        }
        if (original.Length > LyricsTextFile.MaxBytes || translation.Length > LyricsTextFile.MaxBytes)
            return content;
        return new LyricsContent(original.ToString(), translation.ToString());
    }
}
