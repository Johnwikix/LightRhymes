using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

// Layer references are resolved on the loader, while the JSON owner is alive. Only slot
// numbers and numeric constants cross the boundary into the renderer.
internal sealed class WallpaperScriptLayers : Dictionary<string, JsonElement>
{
    private readonly Dictionary<int, JsonElement> _ids = [];
    private readonly List<JsonElement> _ordered = [];
    private (JsonElement Owner, WallpaperScript.Value Origin)? _canvas;

    internal void CenterOnCanvas(JsonElement owner, double width, double height) =>
        _canvas = (owner, new(width / 2, height / 2, Size: 3));

    internal WallpaperScript.Value? AutoOrigin(JsonElement owner) =>
        _canvas is { } canvas && canvas.Owner.Equals(owner) ? canvas.Origin : null;

    internal void Register(JsonElement item)
    {
        _ordered.Add(item);
        if (item.ValueKind != JsonValueKind.Object) return;
        if (item.TryGetProperty("name", out var field) && field.ValueKind == JsonValueKind.String &&
            field.GetString() is { Length: > 0 and <= 256 } name && !TryAdd(name, item)) this[name] = default;
        if (Id(item) is int id && !_ids.TryAdd(id, item)) _ids[id] = default;
    }

    internal static int? Id(JsonElement item) => item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty("id", out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int id) ? id : null;

    internal JsonElement At(int index) => (uint)index < (uint)_ordered.Count ? _ordered[index] : default;
    internal JsonElement ById(int id) => _ids.GetValueOrDefault(id);
}

internal sealed partial class WallpaperScript
{
    private readonly record struct Reference(int Target, WallpaperField Field);
    private readonly int? _owner;
    internal int? OwnerId => _owner;
    private readonly Reference[] _references;
    private readonly int[] _dependencies;
    internal bool MissingPose { get; set; }

    // Visit producers first without changing compositing order. An unavailable layer or a
    // reference cycle rejects the complete consumer and all of its dependents.
    internal static WallpaperScript[] Link(List<WallpaperScript> programs)
    {
        // Expanded child emitters share their source layer's bindings.
        var unique = new HashSet<WallpaperScript>(ReferenceEqualityComparer.Instance);
        programs.RemoveAll(program => !unique.Add(program));
        Dictionary<Reference, WallpaperScript?> targets = [];
        Dictionary<string, (WallpaperScript? Writer, int Slot)> shared = new(StringComparer.Ordinal);
        foreach (var program in programs)
        {
            program.Index = -1;
            foreach (var name in program._shared)
                if (name.Writer && !shared.TryAdd(name.Name, (program, shared.Count)))
                    shared[name.Name] = (null, -1);
            if (program._owner is not int id) continue;
            Reference key = new(id, program.Field);
            if (!targets.TryAdd(key, program)) targets[key] = null;
        }
        var ordered = new List<WallpaperScript>(programs.Count);
        foreach (var program in programs) Visit(program);
        return [.. ordered];

        bool Visit(WallpaperScript program)
        {
            if (program.Index != -1) return program.Index >= 0;
            program.Index = -2;
            if (program.MissingPose) return false;
            if (program.Hover && program.HitRegion == null) return false;
            for (int i = 0; i < program._shared.Length; i++)
            {
                // Reject missing or competing producers instead of guessing their update order.
                if (!shared.TryGetValue(program._shared[i].Name, out var source) || source.Writer == null ||
                    (source.Writer != program && !Visit(source.Writer))) return false;
                program._slots[i] = source.Slot;
            }
            for (int i = 0; i < program._references.Length; i++)
            {
                if (targets.GetValueOrDefault(program._references[i]) is not { } other || !Visit(other))
                    return false;
                program._dependencies[i] = other.Index;
            }
            program.Index = ordered.Count;
            ordered.Add(program);
            return true;
        }
    }

    internal int SharedCapacity
    {
        get
        {
            int n = 0;
            foreach (var slot in _slots) n = Math.Max(n, slot + 1);
            return n;
        }
    }

    private sealed partial class Compiler
    {
        private readonly Dictionary<int, JsonElement> _aliases = [];
        internal readonly List<Reference> References = [];
        internal int? OwnerId => WallpaperScriptLayers.Id(_owner);

        private int Layer(JsonElement item)
        {
            if (item.ValueKind != JsonValueKind.Object) throw Unsupported();
            int slot = Slot(Value.Invalid);
            _aliases.Add(slot, item);
            return slot;
        }

        private int LookupLayer()
        {
            Need("."); Need("getLayer"); Need("(");
            JsonElement target;
            if (_layers is WallpaperScriptLayers indexed && int.TryParse(Token, NumberStyles.None,
                CultureInfo.InvariantCulture, out int index))
            {
                Pop();
                target = indexed.At(index);
            }
            else
            {
                var name = ConstantString();
                if (!_layers.TryGetValue(name, out target) && _layers is WallpaperScriptLayers catalog &&
                    int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int id))
                    target = catalog.ById(id);
            }
            Need(")");
            return Layer(target);
        }

        private int LayerMember(JsonElement target, string name)
        {
            if (name == "getParent" && _layers is WallpaperScriptLayers catalog &&
                Get(target, "parent") is { ValueKind: JsonValueKind.Number } parent && parent.TryGetInt32(out int id))
            {
                Need("("); Need(")");
                return Layer(catalog.ById(id));
            }
            var field = name switch
            {
                "visible" => WallpaperField.Visible, "alpha" => WallpaperField.Alpha,
                "origin" => WallpaperField.Origin, "angles" => WallpaperField.Angles,
                "scale" => WallpaperField.Scale, "color" => WallpaperField.Color,
                "size" => (WallpaperField?)null, _ => throw Unsupported()
            };
            if (field == WallpaperField.Origin && _layers is WallpaperScriptLayers indexed &&
                indexed.AutoOrigin(target) is { } origin) return Slot(origin);
            var source = Get(target, name);
            if (Get(source, "animation").ValueKind != JsonValueKind.Undefined) throw Unsupported();
            if (Get(source, "script").ValueKind == JsonValueKind.String)
            {
                if (target.Equals(_owner) && IsSelf(name)) return Emit(Op.Copy, 1);
                if (field == null || WallpaperScriptLayers.Id(target) is not int other) throw Unsupported();
                References.Add(new(other, field.Value));
                return Emit(Op.ReadLayer, d: References.Count - 1);
            }
            if (source.ValueKind != JsonValueKind.Undefined)
            {
                var value = ParseValue(source);
                return Slot(name == "angles" ? value.Degrees() : value);
            }
            return name switch
            {
                "visible" or "alpha" => Number(1),
                "color" or "scale" => Slot(Value.Scalar(1, 3)),
                "angles" => Slot(Value.Scalar(0, 3)),
                _ => throw Unsupported()
            };
        }

        private void Assign(int slot, int value)
        {
            if (_aliases.ContainsKey(slot)) throw Unsupported();
            if (_aliases.TryGetValue(value, out var layer))
            {
                if (slot < 2 || Registers[slot].Valid) throw Unsupported();
                _aliases.Add(slot, layer);
            }
            else Emit(Op.Copy, value, destination: slot);
        }
    }
}
