using System;
using System.Collections.Generic;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperDialectReader
{
    private sealed record Macro(string? Parameter, List<Token> Body, bool OffsetList = false);
    private readonly Dictionary<string, Macro> _macros = new(StringComparer.Ordinal);
    private int _expansionFuel;

    // Some authors guard the very same definition on both sides of a
    // runtime comparison. The result is invariant even though a uniform
    // cannot be resolved by the preprocessor. No other directives or
    // declarations (including annotations) can participate in this fold.
    private bool EquivalentDefinitions(string[] lines, int index, string test)
    {
        if (test.Length is 0 or > 256 || index + 4 >= lines.Length ||
            lines[index + 2].Trim() != "#else" || lines[index + 4].Trim() != "#endif")
            return false;
        string yes = lines[index + 1].Trim();
        if (!yes.StartsWith("#define ", StringComparison.Ordinal) || yes != lines[index + 3].Trim()) return false;
        // Unknown backend switches remain errors. Verify a comparison of
        // lanes from an already declared uniform without evaluating either.
        List<Token> terms = [];
        Tokenize(test, index + 1, terms, 16);
        if (terms.Count != 7 || terms[1].Text != "." || terms[5].Text != "." ||
            terms[3].Text is not ("<" or ">" or "<=" or ">=" or "==" or "!=") ||
            terms[0].Text != terms[4].Text || terms[2].Text.Length != 1 || terms[6].Text.Length != 1)
            return false;
        for (int i = 0; i + 3 < _tokens.Count; i++)
        {
            if (_tokens[i].Text != "uniform" || _tokens[i + 2].Text != terms[0].Text ||
                _tokens[i + 3].Text != ";") continue;
            int width = Size(_tokens[i + 1].Text);
            return width is >= 2 and <= 4 &&
                (uint)"xyzw".IndexOf(terms[2].Text[0]) < width && (uint)"xyzw".IndexOf(terms[6].Text[0]) < width;
        }
        return false;
    }

    // Replacement lists use the ordinary lexer, never raw strings passed
    // to a compiler. Support expressions and a single positional argument,
    // with no line splicing, token pasting, declarations or control flow.
    private void DefineExpression(string directive, int line)
    {
        int split = directive.AsSpan().IndexOfAny(' ', '\t');
        Require(split > 0 && _macros.Count < 12, "expression definition budget");
        string name = directive[..split];
        string? parameter = null;
        int open = name.IndexOf('(');
        if (open >= 0)
        {
            Require(name.EndsWith(')'), "invalid macro parameters");
            parameter = name[(open + 1)..^1];
            name = name[..open];
            Require(SwitchName(parameter) && name != parameter, "macro parameter");
        }
        Require(SwitchName(name) && !_defines.ContainsKey(name) && !_options.ContainsKey(name) &&
            !_defaults.ContainsKey(name) && !_macros.ContainsKey(name), "ambiguous expression definition");
        List<Token> body = [];
        bool vectors = parameter == null && !_mesh && !_vertex &&
            directive.AsSpan(split).TrimStart().StartsWith("vec2", StringComparison.Ordinal);
        Tokenize(directive[split..], line, body, vectors ? 9 * MaxDeclaredOffsets : 64);
        Require(body.Count > 0, "empty definition");
        // Inactive quality variants may declare larger lists. Admit only
        // literal coordinate pairs here, never a general comma expression.
        // The active declaration pays the ordinary token and loop budgets.
        if (vectors && IsOffsetList(body))
        {
            _macros.Add(name, new(null, body, OffsetList: true));
            return;
        }
        Require(body.Count <= 64, "expression definition size");
        Span<char> closing = stackalloc char[64];
        int level = 0;
        foreach (var token in body)
        {
            string t = token.Text;
            if (t is "(" or "[") closing[level++] = t == "(" ? ')' : ']';
            if (t is ")" or "]") Require(level > 0 && closing[--level] == t[0], "mismatched macro delimiters");
            Require(t != name && t is not ("{" or "}" or "=" or "+=" or "-=" or "*=" or
                "/=" or "++" or "--" or "if" or "else" or "for" or "return" or "uniform" or
                "attribute" or "varying" or "const" or "void") && (t != "," || level > 0) &&
                (t != ";" || parameter == null && body.Count == 2 && token == body[1] &&
                    char.IsAsciiDigit(body[0].Text[0])), "invalid replacement expression");
        }
        Require(level == 0, "unbalanced replacement expression");
        _macros.Add(name, new(parameter, body));
    }

    // Preserve the author's parentheses and precedence. Count intermediate
    // substitutions too, so repeated arguments cannot grow exponentially
    // before hitting the final stage token limit.
    private void Expand(List<Token> row, int depth)
    {
        Require(depth <= 8, "macro expansion depth");
        for (int i = 0; i < row.Count; i++)
        {
            Token site = row[i];
            Require(--_expansionFuel >= 0, "macro work budget");
            if (!_macros.TryGetValue(site.Text, out var macro))
            {
                Require(_tokens.Count < 4096, "expanded token budget");
                if (site.Text is "texSample2D" or "texture2D" or "texSample2DLod") _sampleSites++;
                _tokens.Add(site);
                continue;
            }
            int begin = 0, length = 0;
            if (macro.OffsetList)
                Require(_tokens.Count >= 2 && _tokens[^2].Text == "=" && _tokens[^1].Text == "{",
                    "offset list requires an initializer");
            if (macro.Parameter != null)
            {
                Require(++i < row.Count && row[i].Text == "(", "macro invocation");
                begin = ++i;
                int level = 0;
                for (; i < row.Count; i++)
                {
                    string t = row[i].Text;
                    if (t == ")" && level == 0) break;
                    if (t == "(") level++;
                    if (t == ")") level--;
                    Require((t != "," || level > 0) && t is not (";" or "{" or "}"), "macro argument");
                }
                length = i - begin;
                Require(i < row.Count && length is > 0 and <= 64, "macro argument size");
            }
            // A trailing terminator on a numeric definition is only valid
            // where the caller already ends the expression with a semicolon.
            if (macro.Body[^1].Text == ";")
                Require(i + 1 < row.Count && row[i + 1].Text == ";", "macro terminator");
            List<Token> replacement = [];
            foreach (var item in macro.Body)
            {
                bool argument = item.Text == macro.Parameter;
                _expansionFuel -= argument ? length : 1;
                Require(_expansionFuel >= 0, "macro work budget");
                if (argument)
                {
                    for (int n = 0; n < length; n++) replacement.Add(row[begin + n]);
                }
                else replacement.Add(site with { Text = item.Text });
            }
            Expand(replacement, depth + 1);
        }
    }
}
