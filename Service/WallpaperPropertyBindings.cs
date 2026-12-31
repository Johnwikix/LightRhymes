using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Threading;

namespace WinExSpectrumTest.Service;

/// <summary>Resolve declarative project defaults without evaluating expressions or executing SceneScript.</summary>
internal sealed class WallpaperPropertyBindings
{
    private readonly record struct Definition(string Type, JsonElement Value);
    private readonly Dictionary<string, Definition> _definitions = new(StringComparer.Ordinal);

    internal readonly JsonElement Properties;
    internal readonly JsonElement DeclaredProperties;
    internal readonly WallpaperPropertyPlan? Plan;

    internal WallpaperPropertyBindings(JsonElement project, WallpaperPropertyPlan? plan = null,
        CancellationToken token = default)
    {
        Plan = plan;
        var declared = DeclaredProperties = Field(Field(project, "general"), "properties");
        var properties = Properties = plan?.Project(declared, token) ?? declared;
        if (properties.ValueKind != JsonValueKind.Object) return;
        foreach (var property in properties.EnumerateObject())
        {
            if (_definitions.Count == 4096)
            {
                _definitions.Clear();
                return;
            }
            if (property.Name is not { Length: > 0 and <= 256 } name) continue;
            var value = Field(property.Value, "value");
            string? type = Text(Field(property.Value, "type"));
            if (type is not ("bool" or "combo" or "slider" or "color" or "textinput")) continue;
            if (value.ValueKind == JsonValueKind.String && value.GetString()!.Length > 256) continue;
            _definitions[name] = new(type, value);
        }
    }

    internal JsonDocument? Resolve(JsonElement scene, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        // Most projects either have no bindings or already store the same values in the scene.
        // Only create a second document when a value changes, preserving the other fields.
        if (_definitions.Count == 0 || !Visit(scene, null)) return null;
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Visit(scene, writer);
            writer.Flush();
        }
        return JsonDocument.Parse(buffer.WrittenMemory);

        bool Visit(JsonElement element, Utf8JsonWriter? writer, bool isAlpha = false, bool isText = false)
        {
            cancellation.ThrowIfCancellationRequested();
            if (writer != null && writer.BytesCommitted + writer.BytesPending > 32 * 1024 * 1024)
                throw new JsonException("Scene properties exceed budget.");
            if (element.ValueKind == JsonValueKind.Array)
            {
                writer?.WriteStartArray();
                foreach (var child in element.EnumerateArray())
                    if (Visit(child, writer) && writer == null) return true;
                writer?.WriteEndArray();
                return false;
            }
            if (element.ValueKind != JsonValueKind.Object)
            {
                if (writer != null) element.WriteTo(writer);
                return false;
            }

            var updated = ResolveValue(element, isAlpha, isText);
            if (updated.ValueKind != JsonValueKind.Undefined && writer == null) return true;
            writer?.WriteStartObject();
            foreach (var item in element.EnumerateObject())
            {
                if (item.NameEquals("scriptproperties") || item.NameEquals("animation"))
                {
                    if (writer != null) item.WriteTo(writer);
                    continue;
                }
                writer?.WritePropertyName(item.Name);
                if (updated.ValueKind != JsonValueKind.Undefined && item.NameEquals("value"))
                {
                    if (updated.ValueKind == JsonValueKind.Number) writer!.WriteNumberValue(updated.GetDouble());
                    else updated.WriteTo(writer!);
                }
                else if (Visit(item.Value, writer, item.NameEquals("alpha"), item.NameEquals("text")) && writer == null) return true;
            }
            writer?.WriteEndObject();
            return false;
        }
    }

    private static JsonElement Field(JsonElement root, string key) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static readonly JsonElement True = JsonElement.Parse("true");
    private static readonly JsonElement False = JsonElement.Parse("false");
    private static readonly JsonElement One = JsonElement.Parse("1");
    private static readonly JsonElement Zero = JsonElement.Parse("0");

    private JsonElement ResolveValue(JsonElement element, bool isAlpha, bool isText)
    {
        if (!element.TryGetProperty("user", out var binding) || !element.TryGetProperty("value", out var fallback)
            || Field(element, "script").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            || Field(element, "animation").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) return default;
        string? name = Text(binding) ?? Text(Field(binding, "name"));
        if (name == null || !_definitions.TryGetValue(name, out var property)) return default;
        Plan?.StaticKeys.Add(name);
        var (type, value) = property;
        // A definition's own "condition" controls the settings editor. Only the binding's
        // condition compares a combo's selected value with an option.
        if (binding.ValueKind == JsonValueKind.Object)
        {
            if (type != "combo" || fallback.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                Text(Field(binding, "condition")) is not { } expected || Text(value) is not { } selected)
                return default;
            value = expected == selected ? True : False;
            type = "bool";
        }

        if (type == "textinput" && isText && Text(value) is { Length: <= WallpaperProperty.TextLimit } text &&
            Text(fallback) is { } priorText && text != priorText) return value;
        if (type == "bool" && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            if (fallback.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return fallback.ValueKind == value.ValueKind ? default : value;
            if (isAlpha && fallback.ValueKind == JsonValueKind.Number && fallback.TryGetDouble(out double alpha)
                && alpha is 0 or 1 && (alpha == 1) != value.GetBoolean())
                return value.GetBoolean() ? One : Zero;
        }
        if (type == "slider" && value.ValueKind == JsonValueKind.Number && fallback.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out double number) && Math.Abs(number) <= 1_000_000
            && fallback.TryGetDouble(out double old) && (float)number != (float)old)
            return value;
        if (type == "color" && Text(value) is { Length: <= 128 } color && Text(fallback) is { } original
            && color != original && TryRgb(color, out var next) && TryRgb(original, out var prior) && next != prior)
            return value;
        return default;
    }

    // The scene walk cannot distinguish a linked shader vector from a
    // position, direction or color. Project a slider only at a typed read.
    internal bool TryLinkedSlider(JsonElement parameter, out float value)
    {
        value = 0;
        if (Text(Field(parameter, "user")) is not { } key ||
            Field(parameter, "value").ValueKind != JsonValueKind.String ||
            Field(parameter, "script").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
            Field(parameter, "animation").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
            !_definitions.TryGetValue(key, out var definition) || definition.Type != "slider" ||
            definition.Value.ValueKind != JsonValueKind.Number || !definition.Value.TryGetSingle(out float scalar) ||
            !float.IsFinite(scalar) || Math.Abs(scalar) > 1_000_000) return false;
        Plan?.StaticKeys.Add(key);
        value = scalar;
        return true;
    }

    internal static bool TryRgb(ReadOnlySpan<char> color, out Vector3 rgb)
    {
        rgb = default;
        int channels = 0;
        foreach (var range in color.Split(' '))
        {
            if (color[range].IsEmpty) continue;
            if (channels >= 3 || !float.TryParse(color[range], NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                || !(value >= 0 && value <= 1)) return false;
            rgb[channels++] = value;
        }
        return channels == 3;
    }
}
