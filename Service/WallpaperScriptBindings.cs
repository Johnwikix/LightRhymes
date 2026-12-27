using System;
using System.Collections.Generic;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperScript
{
    internal int Cost => _code.Length;

    internal static WallpaperScript? Compile(string source, WallpaperField field, JsonElement property,
        JsonElement owner, JsonElement defaults, IReadOnlyDictionary<string, JsonElement> namedLayers,
        WallpaperAnimation? track = null, bool startPaused = false)
    {
        if (source.Length is 0 or > 8192 || property.ValueKind != JsonValueKind.Object ||
            (property.TryGetProperty("animation", out var animation) && animation.ValueKind != JsonValueKind.Null)
                != (track != null)) return null;
        property.TryGetProperty("scriptproperties", out var options);
        try
        {
            if (field == WallpaperField.Text)
            {
                if (!property.TryGetProperty("value", out var preview) ||
                    preview.ValueKind != JsonValueKind.String) return null;
                var text = Value.Text(preview.GetString());
                if (!text.Valid) return null;
                return new Compiler(source, field, text, owner, options, defaults, namedLayers).Parse();
            }
            var initial = Compiler.InitialValue(property);
            if (!initial.Valid || initial.Size != (field is WallpaperField.Origin or WallpaperField.Scale
                or WallpaperField.Angles or WallpaperField.Color ? 3 : 1)) return null;
            // The scene format stores radians. SceneScript exposes layer angles in degrees.
            if (field == WallpaperField.Angles) initial = initial.Degrees();
            return new Compiler(source, field, initial, owner, options, defaults, namedLayers)
            {
                Track = track,
                StartPaused = startPaused
            }.Parse();
        }
        catch (NotSupportedException) { return null; }
    }
}

internal sealed partial record WallpaperScene
{
    internal int ScriptCount { get; init; }
    internal WallpaperScript[] Scripts { get; init; } = [];
    internal bool NeedsScriptAudio => Array.Exists(Scripts, static script => script.Audio);

    private sealed partial class Loader
    {
        private readonly WallpaperScriptLayers _namedLayers = new();
        private int _scriptBytes = 512 * 1024, _instructions = 8192, _bindings = 256;
        private JsonElement _defaults;
        private JsonElement _scriptOwner;

        private int CountScripts(JsonElement obj)
        {
            int count = 0;
            if (obj.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in obj.EnumerateObject())
                    if (property.NameEquals("script") && property.Value.ValueKind == JsonValueKind.String) count++;
                    else count += CountScripts(property.Value);
            }
            else if (obj.ValueKind == JsonValueKind.Array)
                foreach (var child in obj.EnumerateArray()) count += CountScripts(child);
            return count;
        }

        private WallpaperScript? Bind(JsonElement property, WallpaperField field,
            WallpaperAnimation? track = null, bool startPaused = false)
        {
            if (Field(property, "script") is not { ValueKind: JsonValueKind.String } text) return null;
            if (_bindings <= 0 || _instructions <= 0 || _scriptBytes <= 0)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                return null;
            }
            string source = text.GetString()!;
            _scriptBytes -= source.Length * 2;
            var script = WallpaperScript.Compile(source, field, property, _scriptOwner, _defaults, _namedLayers,
                track, startPaused);
            if (script == null) return null;
            if (script.Cost > _instructions)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                return null;
            }
            _bindings--;
            _instructions -= script.Cost;
            return script;
        }

        private WallpaperScript[] BindLayer(JsonElement item, bool particle)
        {
            _scriptOwner = item;
            List<WallpaperScript>? bindings = null;
            void Add(JsonElement property, WallpaperField field)
            {
                if (Bind(property, field) is { } script) (bindings ??= []).Add(script);
            }
            Add(Field(item, "visible"), WallpaperField.Visible);
            Add(Field(particle ? Field(item, "instanceoverride") : item, "alpha"), WallpaperField.Alpha);
            if (particle) Add(Field(Field(item, "instanceoverride"), "rate"), WallpaperField.Rate);
            bool canResolvePose = WallpaperScriptLayers.Id(item) is int id && _namedLayers.ById(id).Equals(item);
            if (canResolvePose || Field(item, "parent").ValueKind == JsonValueKind.Undefined)
                Add(Field(item, "origin"), WallpaperField.Origin);
            if (!particle)
            {
                Add(Field(item, "color"), WallpaperField.Color);
                if (canResolvePose || Field(item, "parent").ValueKind == JsonValueKind.Undefined && Text(item, "alignment") is "" or "center")
                {
                    Add(Field(item, "scale"), WallpaperField.Scale);
                    Add(Field(item, "angles"), WallpaperField.Angles);
                }
            }
            return bindings == null ? [] : [.. bindings];
        }

        private WallpaperScript[] CollectScripts(List<WallpaperLayer> layers, int total)
        {
            if (total == 0 && !_hasMaterialScripts) return [];
            List<WallpaperScript> programs = [];
            foreach (var layer in layers)
            {
                programs.AddRange(layer.Scripts);
                foreach (var pass in layer.Passes)
                {
                    if (pass is WallpaperSequence sequence)
                    {
                        foreach (var op in sequence.Operators) Collect(op);
                    }
                    else Collect(pass);
                }
            }
            LinkPoses(layers, programs);
            foreach (var area in _hoverAreas)
                if (!programs.Contains(area) && area.Supplies(programs)) programs.Add(area);
            foreach (var layer in layers)
            {
                if (layer.Particle != null || layer.RotationAnimation != null || layer.TranslateXAnimation != null ||
                    layer.TranslateYAnimation != null) continue;
                foreach (var binding in layer.Scripts)
                    if (binding.Hover)
                        binding.HitRegion = new(layer.CenterX, layer.CenterY, layer.Width, layer.Height,
                            layer.Rotation, layer.ParallaxDepth, layer.Layout);
            }
            var ordered = WallpaperScript.Link(programs);
            if (ordered.Length < total || ordered.Length < programs.Count)
                _limitations |= WallpaperSceneLimitations.Script;
            return ordered;

            void Collect(WallpaperPass pass)
            {
                if (pass is WallpaperOpacity { Script: { } script }) programs.Add(script);
                else if (pass is WallpaperWaves { StrengthScript: { } strength }) programs.Add(strength);
                else if (pass is WallpaperBlend { MultiplyScript: { } multiply }) programs.Add(multiply);
            }
        }
    }
}
