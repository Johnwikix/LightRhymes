using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private static partial class GraphCompiler
    {
        // Conditions are a load-time conjunction over the effect instance's own
        // combo object. A pass override with the same key is a different scope.
        internal static bool Active(JsonElement declaration, JsonElement combos)
        {
            var conditions = Field(declaration, "conditions");
            if (conditions.ValueKind == JsonValueKind.Undefined) return true;
            if (conditions.ValueKind != JsonValueKind.Array || conditions.GetArrayLength() > 32)
                throw new InvalidDataException("Invalid condition list.");
            bool matches = true;
            int remaining = 64;
            foreach (var group in conditions.EnumerateArray())
            {
                if (group.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Invalid condition group.");
                foreach (var condition in group.EnumerateObject())
                {
                    if (--remaining < 0 || condition.Name.Length is 0 or > 128)
                        throw new InvalidDataException("Invalid combo predicate.");
                    var actual = Field(combos, condition.Name);
                    int value = actual.ValueKind switch
                    {
                        JsonValueKind.Number => Integer(actual),
                        JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.True or
                            JsonValueKind.False or JsonValueKind.String => 0,
                        _ => throw new NotSupportedException("Dynamic combo conditions require reloading.")
                    };
                    var test = condition.Value;
                    if (test.ValueKind == JsonValueKind.Number)
                    {
                        matches &= value == Integer(test);
                        continue;
                    }
                    if (test.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("Invalid condition value.");
                    foreach (var field in test.EnumerateObject())
                        if (field.Name is not ("value" or "op"))
                            throw new NotSupportedException("Unknown condition field.");
                    int expected = Integer(Field(test, "value"));
                    matches &= Text(test, "op") switch
                    {
                        "ge" => value >= expected,
                        "gt" => value > expected,
                        "le" => value <= expected,
                        "lt" => value < expected,
                        _ => throw new NotSupportedException("Unknown condition comparison.")
                    };
                }
            }
            return matches;

            static int Integer(JsonElement element)
            {
                if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out double number) &&
                    Math.Truncate(number) is >= int.MinValue and <= int.MaxValue)
                    return (int)number;
                throw new InvalidDataException("Invalid numeric condition operand.");
            }
        }

        private static Vector4? ReadClear(JsonElement fbo)
        {
            var clear = Field(fbo, "clear");
            if (clear.ValueKind == JsonValueKind.Undefined) return null;
            if (clear.ValueKind != JsonValueKind.String || clear.GetString() is not { Length: <= 128 } text)
                throw new InvalidDataException("Invalid history initialization.");
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 4) throw new InvalidDataException("Invalid history initialization.");
            Vector4 result = default;
            for (int i = 0; i < 4; i++)
            {
                if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
                    !float.IsFinite(value) || Math.Abs(value) > 65504)
                    throw new InvalidDataException("Invalid history component.");
                result[i] = value;
            }
            return result;
        }

        // Keep possible writers until every layer has been indexed. A separate
        // effect may read a shared target before writing it, including earlier
        // in the display order. Only those names need persistent storage.
        internal static void LinkSharedTargets(WallpaperObjectIr[] layers)
        {
            var shared = new HashSet<string>(StringComparer.Ordinal);
            foreach (var layer in layers)
                foreach (var effect in layer.Effects)
                    if (effect.Graph is { CanLower: true } graph)
                        foreach (var slot in graph.Feedback)
                            if (slot.Read && !slot.Initial.Unique) shared.Add(slot.Initial.Name);

            foreach (var layer in layers)
            {
                for (int i = 0; i < layer.Effects.Length; i++)
                {
                    var effect = layer.Effects[i];
                    if (effect.Graph is not { Feedback.Length: > 0 } graph) continue;
                    var kept = new List<WallpaperFeedback>();
                    foreach (var slot in graph.Feedback)
                    {
                        if (!slot.Read && (slot.Initial.Unique || !shared.Contains(slot.Initial.Name))) continue;
                        if (slot.WrittenResource > 0)
                        {
                            ref var resource = ref graph.Resources[slot.WrittenResource];
                            resource = resource with { LastRead = graph.Steps.Length - 1 };
                        }
                        kept.Add(slot);
                    }
                    layer.Effects[i] = effect with { Graph = graph with { Feedback = [.. kept] } };
                }
            }
        }
    }
}
