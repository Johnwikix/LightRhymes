using System;
using System.Collections.Generic;
using System.Globalization;

namespace WinExSpectrumTest.Service;

// A small settings-only grammar. Missing properties and unsupported syntax
// leave the row accessible. No expression from the project is executed.
internal static class WallpaperPropertyCondition
{
    internal enum Kind { Unknown, Boolean, Number, String }

    internal readonly record struct Operand(Kind Type, double Number, string? Text = null)
    {
        internal static Operand From(string type, string value) => type switch
        {
            "combo" or "textinput" or "scenetexture" => new(Kind.String, 0, value),
            "bool" when value is "true" or "false" => new(Kind.Boolean, value == "true" ? 1 : 0),
            "slider" when Numeric(value, out double n) => new(Kind.Number, n),
            _ => default
        };

        internal bool Truth => Type == Kind.String ? Text!.Length != 0 : Number != 0;

        internal bool AsNumber(out double number)
        {
            number = Number;
            return Type != Kind.String || string.IsNullOrWhiteSpace(Text) || Numeric(Text, out number);
        }

        private static bool Numeric(string value, out double n) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out n) && double.IsFinite(n);
    }

    internal static bool Visible(string expression, IReadOnlyDictionary<string, Operand> values)
    {
        if (expression.Length is 0 or > 512) return true;
        foreach (string alternative in expression.Split("||", StringSplitOptions.None))
        {
            bool matches = true;
            foreach (string term in alternative.Split("&&", StringSplitOptions.None))
            {
                if (Test(term.AsSpan().Trim(), values) is not bool ok) return true;
                matches &= ok;
            }
            if (matches) return true;
        }
        return false;
    }

    private static bool? Test(ReadOnlySpan<char> term, IReadOnlyDictionary<string, Operand> values)
    {
        bool negate = term.StartsWith('!');
        if (negate) term = term[1..].TrimStart();
        int end = term.IndexOf(".value", StringComparison.Ordinal);
        if (end <= 0 || !values.TryGetValue(term[..end].ToString(), out var actual) || actual.Type == Kind.Unknown)
            return null;
        var tail = term[(end + 6)..].TrimStart();
        if (tail.IsEmpty) return negate ^ actual.Truth;
        if (negate) return null;
        int length = tail.StartsWith("===") || tail.StartsWith("!==") ? 3 :
            tail.StartsWith("==") || tail.StartsWith("!=") || tail.StartsWith(">=") || tail.StartsWith("<=") ? 2 :
            tail[0] is '>' or '<' ? 1 : 0;
        if (length == 0) return null;
        var raw = tail[length..].TrimStart();
        Operand expected;
        if (raw.EndsWith(".value"))
        {
            if (!values.TryGetValue(raw[..^6].ToString(), out expected)) return null;
        }
        else if (raw.Length >= 2 && raw[0] is '\'' or '"' && raw[^1] == raw[0])
        {
            if (raw[1..^1].IndexOfAny(raw[0], '\\') >= 0) return null;
            expected = Operand.From("textinput", raw[1..^1].ToString());
        }
        else expected = Operand.From(raw is "true" or "false" ? "bool" : "slider", raw.ToString());

        if (expected.Type == Kind.Unknown) return null;
        if (length == 3 && actual.Type != expected.Type) return tail[0] == '!';
        int order;
        if (actual.Type == Kind.String && expected.Type == Kind.String)
            order = string.CompareOrdinal(actual.Text, expected.Text);
        else if (actual.AsNumber(out double a) && expected.AsNumber(out double b))
            order = a.CompareTo(b);
        else return null;
        return tail[..length] switch
        {
            "==" or "===" => order == 0,
            "!=" or "!==" => order != 0,
            "<" => order < 0,
            ">" => order > 0,
            "<=" => order <= 0,
            ">=" => order >= 0,
            _ => null
        };
    }
}
