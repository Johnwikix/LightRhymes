using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinExSpectrumTest.Model;

public enum FoliaPluginParameterType
{
    Slider,
    Toggle,
    Choice,
    Color
}

public enum FoliaPluginParameterAffects
{
    Frame,
    Prepare
}

public enum FoliaPluginSavedValueKind
{
    Number,
    Boolean,
    String
}

/// <summary>NativeAOT-safe discriminated union for persisted plugin parameter values (avoids System.Object).</summary>
[JsonConverter(typeof(FoliaPluginSavedValueConverter))]
public readonly struct FoliaPluginSavedValue : IEquatable<FoliaPluginSavedValue>
{
    public FoliaPluginSavedValueKind Kind { get; }
    public double NumberValue { get; }
    public bool BoolValue { get; }
    public string? StringValue { get; }

    private FoliaPluginSavedValue(FoliaPluginSavedValueKind kind, double number, bool flag, string? text)
    {
        Kind = kind;
        NumberValue = number;
        BoolValue = flag;
        StringValue = text;
    }

    public static FoliaPluginSavedValue FromNumber(double value) => new(FoliaPluginSavedValueKind.Number, value, false, null);
    public static FoliaPluginSavedValue FromBool(bool value) => new(FoliaPluginSavedValueKind.Boolean, 0, value, null);
    public static FoliaPluginSavedValue FromString(string value) => new(FoliaPluginSavedValueKind.String, 0, false, value);

    public bool Equals(FoliaPluginSavedValue other) =>
        Kind == other.Kind && Kind switch
        {
            FoliaPluginSavedValueKind.Number => NumberValue.Equals(other.NumberValue),
            FoliaPluginSavedValueKind.Boolean => BoolValue == other.BoolValue,
            FoliaPluginSavedValueKind.String => string.Equals(StringValue, other.StringValue, StringComparison.Ordinal),
            _ => false
        };

    public override bool Equals(object? obj) => obj is FoliaPluginSavedValue other && Equals(other);
    public override int GetHashCode() => Kind switch
    {
        FoliaPluginSavedValueKind.Number => HashCode.Combine(Kind, NumberValue),
        FoliaPluginSavedValueKind.Boolean => HashCode.Combine(Kind, BoolValue),
        FoliaPluginSavedValueKind.String => HashCode.Combine(Kind, StringValue),
        _ => 0
    };
}

public sealed class FoliaPluginSavedValueConverter : JsonConverter<FoliaPluginSavedValue>
{
    public override FoliaPluginSavedValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.Number => FoliaPluginSavedValue.FromNumber(reader.GetDouble()),
            JsonTokenType.True => FoliaPluginSavedValue.FromBool(true),
            JsonTokenType.False => FoliaPluginSavedValue.FromBool(false),
            JsonTokenType.String => FoliaPluginSavedValue.FromString(reader.GetString() ?? ""),
            _ => throw new JsonException($"Unexpected token {reader.TokenType} for FoliaPluginSavedValue.")
        };

    public override void Write(Utf8JsonWriter writer, FoliaPluginSavedValue value, JsonSerializerOptions options)
    {
        switch (value.Kind)
        {
            case FoliaPluginSavedValueKind.Number:
                if (double.IsFinite(value.NumberValue)) writer.WriteNumberValue(value.NumberValue);
                else writer.WriteNumberValue(0);
                break;
            case FoliaPluginSavedValueKind.Boolean:
                writer.WriteBooleanValue(value.BoolValue);
                break;
            case FoliaPluginSavedValueKind.String:
                writer.WriteStringValue(value.StringValue ?? "");
                break;
            default:
                writer.WriteNumberValue(0);
                break;
        }
    }
}

public sealed class FoliaPluginSavedParameters
{
    public const int MaxGroupsPerWindow = 64;
    public const int MaxKeysPerGroup = 32;

    [JsonPropertyName("SchemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("Values")]
    public Dictionary<string, FoliaPluginSavedValue> Values { get; set; } = new(StringComparer.Ordinal);

    public FoliaPluginSavedParameters Clone()
    {
        var copy = new FoliaPluginSavedParameters { SchemaVersion = SchemaVersion };
        foreach (var pair in Values)
        {
            if (copy.Values.Count >= MaxKeysPerGroup) break;
            copy.Values[pair.Key] = pair.Value;
        }
        return copy;
    }
}

internal sealed record FoliaPluginChoiceDefinition(
    string Value,
    IReadOnlyDictionary<string, string> Labels);

internal sealed record FoliaPluginParameterDefinition(
    string Key,
    int Slot,
    FoliaPluginParameterType Type,
    IReadOnlyDictionary<string, string> Labels,
    IReadOnlyDictionary<string, string>? Descriptions,
    FoliaPluginSavedValue DefaultValue,
    double Min,
    double Max,
    double Step,
    IReadOnlyList<FoliaPluginChoiceDefinition> Options,
    FoliaPluginParameterAffects Affects);

/// <summary>Immutable copy-on-write parameter snapshot read lock-free by the render thread.</summary>
internal sealed class FoliaPluginParameterSnapshot
{
    internal static readonly FoliaPluginParameterSnapshot Empty = new("", 0, new Vector4[32],
        new Dictionary<string, FoliaPluginSavedValue>(StringComparer.Ordinal));

    internal string PluginId { get; }
    internal long Revision { get; }
    internal Vector4[] Slots { get; }
    internal IReadOnlyDictionary<string, FoliaPluginSavedValue> Values { get; }

    private FoliaPluginParameterSnapshot(
        string pluginId,
        long revision,
        Vector4[] slots,
        IReadOnlyDictionary<string, FoliaPluginSavedValue> values)
    {
        PluginId = pluginId;
        Revision = revision;
        Slots = slots;
        Values = values;
    }

    internal static FoliaPluginParameterSnapshot Build(
        string pluginId,
        long revision,
        IReadOnlyList<FoliaPluginParameterDefinition> definitions,
        FoliaPluginSavedParameters? saved)
    {
        var slots = new Vector4[32];
        var resolved = new Dictionary<string, FoliaPluginSavedValue>(definitions.Count, StringComparer.Ordinal);
        for (int i = 0; i < definitions.Count; i++)
        {
            var def = definitions[i];
            if ((uint)def.Slot >= 32u) continue;
            var val = def.DefaultValue;
            if (saved != null && saved.Values.TryGetValue(def.Key, out var candidate))
                val = CoerceValue(def, candidate);
            resolved[def.Key] = val;
            slots[def.Slot] = ToVector4(def, val);
        }
        return new FoliaPluginParameterSnapshot(pluginId, revision, slots, resolved);
    }

    internal static FoliaPluginSavedValue CoerceValue(FoliaPluginParameterDefinition def, FoliaPluginSavedValue candidate)
    {
        switch (def.Type)
        {
            case FoliaPluginParameterType.Slider:
                if (candidate.Kind != FoliaPluginSavedValueKind.Number || !double.IsFinite(candidate.NumberValue))
                    return def.DefaultValue;
                double clamped = Math.Clamp(candidate.NumberValue, def.Min, def.Max);
                if (def.Step > 0)
                {
                    double steps = Math.Round((clamped - def.Min) / def.Step);
                    clamped = Math.Clamp(def.Min + steps * def.Step, def.Min, def.Max);
                }
                return FoliaPluginSavedValue.FromNumber(clamped);

            case FoliaPluginParameterType.Toggle:
                return candidate.Kind == FoliaPluginSavedValueKind.Boolean ? candidate : def.DefaultValue;

            case FoliaPluginParameterType.Choice:
                if (candidate.Kind != FoliaPluginSavedValueKind.String || string.IsNullOrEmpty(candidate.StringValue))
                    return def.DefaultValue;
                for (int i = 0; i < def.Options.Count; i++)
                    if (string.Equals(def.Options[i].Value, candidate.StringValue, StringComparison.Ordinal))
                        return candidate;
                return def.DefaultValue;

            case FoliaPluginParameterType.Color:
                if (candidate.Kind != FoliaPluginSavedValueKind.String || !TryParseHexColor(candidate.StringValue, out _))
                    return def.DefaultValue;
                return candidate;

            default:
                return def.DefaultValue;
        }
    }

    internal static Vector4 ToVector4(FoliaPluginParameterDefinition def, FoliaPluginSavedValue value) =>
        def.Type switch
        {
            FoliaPluginParameterType.Slider => new((float)value.NumberValue, 0, 0, 0),
            FoliaPluginParameterType.Toggle => new(value.BoolValue ? 1f : 0f, 0, 0, 0),
            FoliaPluginParameterType.Choice => new(FindChoiceIndex(def.Options, value.StringValue), 0, 0, 0),
            FoliaPluginParameterType.Color => TryParseHexColor(value.StringValue, out var linear) ? linear : Vector4.One,
            _ => Vector4.Zero
        };

    private static int FindChoiceIndex(IReadOnlyList<FoliaPluginChoiceDefinition> options, string? value)
    {
        for (int i = 0; i < options.Count; i++)
            if (string.Equals(options[i].Value, value, StringComparison.Ordinal))
                return i;
        return 0;
    }

    internal static bool TryParseHexColor(string? text, out Vector4 linearRgba)
    {
        linearRgba = default;
        if (string.IsNullOrEmpty(text) || text.Length != 9 || text[0] != '#')
            return false;
        if (!uint.TryParse(text.AsSpan(1, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgba))
            return false;
        float r = ((rgba >> 24) & 0xFF) / 255f;
        float g = ((rgba >> 16) & 0xFF) / 255f;
        float b = ((rgba >> 8) & 0xFF) / 255f;
        float a = (rgba & 0xFF) / 255f;
        linearRgba = new(SrgbToLinear(r), SrgbToLinear(g), SrgbToLinear(b), a);
        return true;
    }

    internal static bool TryParseHexColorSrgb(string? text, out byte r, out byte g, out byte b, out byte a)
    {
        r = g = b = 255; a = 255;
        if (string.IsNullOrEmpty(text) || text.Length != 9 || text[0] != '#')
            return false;
        if (!uint.TryParse(text.AsSpan(1, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgba))
            return false;
        r = (byte)((rgba >> 24) & 0xFF);
        g = (byte)((rgba >> 16) & 0xFF);
        b = (byte)((rgba >> 8) & 0xFF);
        a = (byte)(rgba & 0xFF);
        return true;
    }

    internal static string FormatHexColor(byte r, byte g, byte b, byte a) =>
        string.Create(CultureInfo.InvariantCulture, $"#{r:X2}{g:X2}{b:X2}{a:X2}");

    private static float SrgbToLinear(float c) =>
        c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
}
