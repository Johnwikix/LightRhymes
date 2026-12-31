using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;

namespace WinExSpectrumTest.Service;

// One source per window/selection. GPU recreation and native-shader fallback
// must start with the latest edits, even after the first CPU scene is released.
internal sealed class WallpaperPropertySource(string language, IReadOnlyDictionary<string, string>? saved)
{
    internal WallpaperScriptStorage.Location? Storage { get; init; }
    internal readonly string Language = language.Length is > 0 and <= 16 ? language : "en-us";
    private readonly Lock _gate = new();
    private volatile IReadOnlyDictionary<string, string>? _values = saved;
    private WallpaperPropertyPlan? _active;

    internal WallpaperPropertyPlan Prepare(JsonElement project, CancellationToken token) =>
        new(this, WallpaperProperty.Parse(project, token), _values);

    internal bool Publish(IReadOnlyDictionary<string, string>? values)
    {
        lock (_gate)
        {
            // A device recreation may overlap the UI's reload delay. Keep
            // the old plan coherent until the next source owns static changes.
            if (_active != null && !_active.Publish(values)) return false;
            _values = values;
            return true;
        }
    }

    internal bool Attach(WallpaperPropertyPlan plan, CancellationToken token = default,
        WallpaperPropertyPlan? replacing = null)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (plan.Source != this || replacing != null && _active != replacing) return false;
            if (_active == plan) return true;
            if (!plan.Publish(_values)) return false;
            token.ThrowIfCancellationRequested();
            _active = plan;
            return true;
        }
    }
}

// The loader resolves declarative bindings and local bytecode with this same
// snapshot. The UI publishes immutable typed inputs for the remaining keys.
internal sealed class WallpaperPropertyPlan
{
    internal readonly WallpaperPropertySource Source;
    internal readonly HashSet<string> StaticKeys = new(StringComparer.Ordinal);
    internal bool ScriptReadsSchemeColor { get; set; }
    internal bool UsesSchemeColor => ScriptReadsSchemeColor || StaticKeys.Contains("schemecolor");
    internal readonly WallpaperUserProperty[] Initial;
    private readonly WallpaperProperty[] _rows;
    private readonly Dictionary<string, string> _overrides = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _textures = new(StringComparer.Ordinal);
    internal string? TextureSelection(string name) => _textures.GetValueOrDefault(name, "");
    private volatile WallpaperUserProperty[] _current;
    internal WallpaperUserProperty[] Current => _current;

    internal WallpaperPropertyPlan(WallpaperPropertySource source, WallpaperProperty[] rows,
        IReadOnlyDictionary<string, string>? values)
    {
        Source = source;
        _rows = rows;
        _current = Initial = Snapshot(values);
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            if (row.Type == "scenetexture")
            {
                // Import IDs never enter the JSON projected to the scene or
                // script host. Replacing one import with another needs a reload.
                StaticKeys.Add(row.Name);
                _textures.Add(row.Name, Initial[i].Text);
                continue;
            }
            string value = row.Read(values);
            if (value != row.Default) _overrides.Add(row.Name, value);
        }
    }

    private WallpaperUserProperty[] Snapshot(IReadOnlyDictionary<string, string>? values)
    {
        var next = new WallpaperUserProperty[_rows.Length];
        for (int i = 0; i < next.Length; i++)
        {
            var row = _rows[i];
            if (row.Type == "scenetexture" && values != null && values.TryGetValue(row.Name, out var saved))
            {
                // Keep a malformed selection distinct from an explicit reset
                // so clearing it also clears the loader's fallback diagnostic.
                if (!row.TryValue(saved, out next[i])) next[i] = new(row.Name, default);
            }
            else row.TryValue(row.Read(values), out next[i]);
        }
        return next;
    }

    internal bool Publish(IReadOnlyDictionary<string, string>? values)
    {
        var next = Snapshot(values);
        for (int i = 0; i < next.Length; i++)
            if (next[i] != Initial[i] && StaticKeys.Contains(next[i].Name)) return false;
        _current = next;
        return true;
    }

    // Patch only general.properties.*.value with the original field type.
    // Never replace script source, project metadata, texture names or file paths.
    internal JsonElement Project(JsonElement properties, CancellationToken token)
    {
        if (_overrides.Count == 0) return properties;
        var buffer = new ArrayBufferWriter<byte>();
        using var json = new Utf8JsonWriter(buffer);
        json.WriteStartObject();
        foreach (var pair in properties.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            if (!_overrides.TryGetValue(pair.Name, out string? value))
            {
                pair.WriteTo(json);
                continue;
            }
            json.WriteStartObject(pair.Name);
            foreach (var item in pair.Value.EnumerateObject())
            {
                if (!item.NameEquals("value")) item.WriteTo(json);
                else if (item.Value.ValueKind == JsonValueKind.Number)
                    json.WriteNumber("value", double.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
                else if (item.Value.ValueKind == JsonValueKind.String) json.WriteString("value", value);
                else json.WriteBoolean("value", value == "true");
            }
            json.WriteEndObject();
        }
        json.WriteEndObject();
        json.Flush();
        return JsonElement.Parse(buffer.WrittenSpan);
    }
}

// Only one renderer owns this cursor. Acknowledgement follows actual queue
// admission. A newer snapshot coalesces rapid edits against submitted values.
internal sealed class WallpaperPropertyStream(WallpaperPropertyPlan plan)
{
    private readonly WallpaperUserProperty[] _sent = (WallpaperUserProperty[])plan.Initial.Clone();
    private readonly WallpaperUserProperty[] _batch = new WallpaperUserProperty[8];
    private readonly int[] _indices = new int[8];
    private WallpaperUserProperty[] _complete = plan.Initial;
    private WallpaperUserProperty[]? _target;
    private int _count;
    private bool _more;

    internal string Language => plan.Source.Language;

    internal ReadOnlySpan<WallpaperUserProperty> Read()
    {
        _count = 0;
        _more = false;
        _target = plan.Current;
        if (ReferenceEquals(_target, _complete)) return default;
        for (int i = 0; i < _target.Length; i++)
        {
            if (_sent[i] == _target[i]) continue;
            if (_count == _batch.Length)
            {
                _more = true;
                break;
            }
            _indices[_count] = i;
            _batch[_count++] = _target[i];
        }
        if (_count == 0) _complete = _target;
        return _batch.AsSpan(0, _count);
    }

    internal void Commit()
    {
        for (int i = 0; i < _count; i++) _sent[_indices[i]] = _batch[i];
        if (!_more) _complete = _target!;
    }
}
