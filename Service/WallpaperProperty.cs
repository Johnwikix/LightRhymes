using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace WinExSpectrumTest.Service;

// Both the editor and the loader validate against the current project. Saved
// strings are never interpreted as identifiers, asset paths or expressions.
internal sealed record WallpaperProperty(string Name, string Label, string Type, string Default,
    string Condition, double Order)
{
    internal const int TextLimit = 123;
    internal double Minimum { get; init; }
    internal double Maximum { get; init; }
    internal double Step { get; init; }
    internal string[] Choices { get; init; } = [];
    internal string[] Labels { get; init; } = [];

    private static bool Number(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && Math.Abs(value) <= 1_000_000;

    internal bool TryValue(string text, out WallpaperUserProperty result)
    {
        result = default;
        if (text is not { Length: <= TextLimit }) return false;
        switch (Type)
        {
            case "bool" when text is "true" or "false":
                result = new(Name, new(text == "true" ? 1 : 0));
                return true;
            case "slider" when Number(text, out double n) && n >= Minimum && n <= Maximum:
                result = new(Name, new(n));
                return true;
            case "color" when WallpaperPropertyBindings.TryRgb(text, out Vector3 rgb):
                result = new(Name, new(rgb.X, rgb.Y, rgb.Z, Size: 3));
                return true;
            case "combo" when Array.IndexOf(Choices, text) >= 0:
            case "textinput" when SafeText(text):
            case "scenetexture" when text.Length == 0 || WallpaperSceneTexture.IsSelection(text):
                result = new(Name, default, text);
                return true;
            default:
                return false;
        }
    }

    private static bool SafeText(string text)
    {
        foreach (var rune in text.EnumerateRunes())
            if (Rune.IsControl(rune) || rune == Rune.ReplacementChar) return false;
        return true;
    }

    internal string Read(IReadOnlyDictionary<string, string>? values) =>
        values != null && values.TryGetValue(Name, out string? saved) && TryValue(saved, out _) ? saved : Default;

    internal static WallpaperProperty[] ReadProject(string path, CancellationToken token)
    {
        if (!WallpaperLibrary.IsLocalPath(path) || !WallpaperLibrary.IsProjectPath(path)) return [];
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        for (var directory = new DirectoryInfo(folder); directory != null; directory = directory.Parent)
        {
            token.ThrowIfCancellationRequested();
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return [];
        }
        using var manifest = WallpaperLibrary.ReadManifest(folder);
        return WallpaperLibrary.ReadKind(manifest.RootElement) == WallpaperKind.Scene
            ? Parse(manifest.RootElement, token) : [];
    }

    private static JsonElement Field(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var field) ? field : default;

    private static string Text(JsonElement item, string name) =>
        Field(item, name) is { ValueKind: JsonValueKind.String } field ? field.GetString()! : "";

    private static double Numeric(JsonElement item, string name, double fallback = double.NaN) =>
        Field(item, name) is { ValueKind: JsonValueKind.Number } f && f.TryGetDouble(out double n) &&
        Math.Abs(n) <= 1_000_000 ? n : fallback;

    // Workshop labels may contain HTML, remote images and editor resource
    // keys. Only plain, bounded text ever reaches the native controls.
    private static string Plain(string raw, string fallback)
    {
        if (raw.Length > 2048) return fallback;
        if (raw.StartsWith("ui_", StringComparison.Ordinal))
        {
            foreach (string prefix in new[] { "ui_browse_properties_", "ui_editor_properties_", "ui_editor_", "ui_settings_" })
                if (raw.StartsWith(prefix, StringComparison.Ordinal))
                {
                    raw = raw[prefix.Length..].Replace('_', ' ');
                    break;
                }
        }
        var result = new StringBuilder();
        bool tag = false;
        foreach (var rune in raw.EnumerateRunes())
        {
            if (rune.Value == '<') tag = true;
            else if (rune.Value == '>') tag = false;
            else if (!tag && !Rune.IsControl(rune) && Rune.GetUnicodeCategory(rune) != UnicodeCategory.Format)
                result.Append(rune);
            if (result.Length >= 120) break;
        }
        string label = result.ToString().Trim();
        return label.Length > 0 ? label : fallback;
    }

    internal static WallpaperProperty[] Parse(JsonElement project, CancellationToken token)
    {
        var fields = Field(Field(project, "general"), "properties");
        if (fields.ValueKind != JsonValueKind.Object) return [];
        var list = new List<WallpaperProperty>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in fields.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            if (names.Count >= 4096 || !names.Add(pair.Name)) return [];
            if (list.Count >= 256 || pair.Name is "__proto__" or "constructor" or "prototype"
                or "hasOwnProperty" or { Length: 0 or > 128 } || !SafeText(pair.Name)) continue;
            var node = pair.Value;
            string type = Text(node, "type");
            if (type is not ("slider" or "color" or "bool" or "combo" or "textinput" or "scenetexture")) continue;
            var value = Field(node, "value");
            string? initial = (type, value.ValueKind) switch
            {
                ("bool", JsonValueKind.True or JsonValueKind.False) or ("slider", JsonValueKind.Number) => value.GetRawText(),
                ("color" or "combo" or "textinput", JsonValueKind.String) => value.GetString(),
                // Only a picker result may identify an import. A non-empty
                // authored value is diagnosed by the loader and never opened.
                ("scenetexture", JsonValueKind.String) => "",
                _ => null
            };
            if (initial == null) continue;
            string condition = Text(node, "condition");
            var row = new WallpaperProperty(pair.Name, Plain(Text(node, "text"), pair.Name), type, initial,
                condition.Length <= 512 ? condition : "", Numeric(node, "order", Numeric(node, "index", 0)));
            if (type == "slider")
            {
                double min = Numeric(node, "min"), max = Numeric(node, "max");
                if (!(max - min >= 1e-9)) continue;
                double step = Numeric(node, "step", Field(node, "fraction").ValueKind == JsonValueKind.True ? .01 : 1);
                if (step <= 0) step = 1;
                row = row with { Minimum = min, Maximum = max, Step = Math.Clamp(step, 1e-9, max - min) };
            }
            if (type == "combo")
            {
                var options = Field(node, "options");
                if (options.ValueKind != JsonValueKind.Array || options.GetArrayLength() is 0 or > 128) continue;
                var labels = new List<string>();
                var choices = new List<string>();
                foreach (var option in options.EnumerateArray())
                {
                    if (Field(option, "value") is not { ValueKind: JsonValueKind.String } entry ||
                        entry.GetString() is not { Length: <= TextLimit } key || !SafeText(key) || choices.Contains(key)) continue;
                    choices.Add(key);
                    labels.Add(Plain(Text(option, "label"), key));
                }
                row = row with { Choices = [.. choices], Labels = [.. labels] };
            }
            if (row.TryValue(initial, out _)) list.Add(row);
        }
        list.Sort(static (a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order) :
            string.CompareOrdinal(a.Name, b.Name));
        return [.. list];
    }
}
