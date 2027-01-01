using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperScript
{
    internal int Cost => _code.Length;
    internal byte[]? Package { get; set; }
    internal Dictionary<string, int>? PropertyIndices { get; set; }
    internal WallpaperSkin[] PoseSources { get; set; } = [];
    internal bool HasLocalPlan { get; set; } = true;
    internal bool HostOnly { get; set; }
    internal bool ExternalLayerTrack { get; set; }
    internal bool HasSource { get; set; }
    internal int MaterialScriptOrdinal { get; set; }
    internal WallpaperScriptStorage.Location? Storage { get; set; }
    internal bool ReceivesMedia { get; private set; }
    internal bool ReceivesThumbnail { get; private set; }
    internal bool ReceivesButton { get; private set; }
    internal bool CursorEvents { get; set; }
    internal bool ClickTarget { get; set; }
    internal bool InitialSolid { get; set; } = true;
    internal int CameraChannel { get; set; } = -1;
    internal double VideoDuration { get; set; }
    internal WallpaperSound? Sound { get; set; }
    internal WallpaperRigClip[]? AnimationBank { get; set; }

    internal void InspectEvents(WallpaperScriptCapabilities inputs)
    {
        ReceivesThumbnail = (inputs & WallpaperScriptCapabilities.Thumbnail) != 0;
        ReceivesMedia = (inputs & WallpaperScriptCapabilities.Media) != 0;
        ReceivesButton = (inputs & WallpaperScriptCapabilities.Button) != 0;
    }
    internal static string? TextPreview(JsonElement text)
    {
        if (text.ValueKind != JsonValueKind.String) return null;
        // JsonDocument accepts an escaped lone surrogate when tokenizing.
        // Reject the field if UTF-16 decoding subsequently fails.
        try { return text.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    internal static Value InitialFor(JsonElement property, WallpaperField field)
    {
        if (field == WallpaperField.Text)
        {
            var text = property.ValueKind == JsonValueKind.Object && property.TryGetProperty("value", out var value)
                ? value : property;
            return TextPreview(text) is { } preview ? Value.Preview(preview) : Value.Invalid;
        }
        try
        {
            var value = Compiler.InitialValue(property);
            return field == WallpaperField.Angles ? value.Degrees() : value;
        }
        catch (NotSupportedException) { return Value.Invalid; }
    }

    internal void InitializePaused(WallpaperAnimation?[] tracks)
    {
        // Called once while building the immutable program. Decode relative
        // keys first, while Initial still holds the authored offset.
        var value = Initial;
        for (int i = 0; i < tracks.Length; i++)
            if (tracks[i] is { } track) value = value.Set(i, track.Frames[0].Value);
        _registers[0] = _registers[1] = value;
    }

    internal static WallpaperScript? Compile(string source, WallpaperField field, JsonElement property,
        JsonElement owner, JsonElement defaults, IReadOnlyDictionary<string, JsonElement> namedLayers,
        WallpaperAnimation? track = null, bool startPaused = false, Value? particleInitial = null)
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
            var initial = particleInitial ?? Compiler.InitialValue(property);
            if (!initial.Valid || initial.Size != (field is WallpaperField.Origin or WallpaperField.Scale
                or WallpaperField.Angles or WallpaperField.Color or WallpaperField.ParticleColor ? 3 : 1)) return null;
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
    internal WallpaperScriptCapabilities LocalCapabilities
    {
        get
        {
            WallpaperScriptCapabilities result = 0;
            foreach (var program in Scripts)
            {
                if (!program.HasLocalPlan || program.Cost == 0) continue;
                if (program.Audio) result |= WallpaperScriptCapabilities.Audio;
                if (program.Cursor) result |= WallpaperScriptCapabilities.Cursor;
            }
            return result;
        }
    }
    internal bool NeedsScriptAudio => NeedsMaterialAudio || Array.Exists(Scripts, static script => script.Audio);
    internal bool NeedsScriptMedia => Scripts is [{ Package: not null }, ..] && Array.Exists(Scripts, static script => script.ReceivesMedia);
    internal bool NeedsScriptThumbnail => NeedsScriptMedia && Array.Exists(Scripts, static script => script.ReceivesThumbnail);
    internal bool NeedsScriptInput => Scripts is [{ Package: not null }, ..] && Array.Exists(Scripts, static script => script.ReceivesButton);

    private sealed partial class Loader
    {
        private readonly WallpaperScriptLayers _namedLayers = new();
        private int _scriptBytes = 512 * 1024, _instructions = 8192, _bindings = WallpaperScriptSession.MaximumBindings;
        private readonly HashSet<string> _chargedSources = new(StringComparer.Ordinal);
        private JsonElement _defaults;
        private JsonElement _scriptOwner;
        private bool _sceneHasScripts;

        private partial void CollectMaterialPrograms(WallpaperPass pass, List<WallpaperScript> programs);

        private WallpaperScript? BindMaterial(JsonElement property, string name, string resolvedName, Vector4 initial, int width,
            WallpaperAnimation?[]? tracks, bool startPaused, JsonElement effect = default)
        {
            if (width is < 1 or > 4 || Field(property, "script").ValueKind != JsonValueKind.String &&
                (!startPaused || !_sceneHasScripts) && !WritesMaterial(name, resolvedName) &&
                !WantsTrack(property, name, resolvedName)) return null;
            return Bind(property, WallpaperField.Material, tracks?[0], startPaused, name,
                new(initial.X, initial.Y, initial.Z, initial.W, width), effect, tracks);
        }

        private enum ScriptScope { Root, Layers, Layer, LayerProperty, Nested }
        private readonly Dictionary<JsonElement, int> _scriptOrdinals = [];

        private int CountScripts(JsonElement obj, JsonElement owner = default, ScriptScope scope = ScriptScope.Root)
        {
            int count = 0;
            if (obj.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in obj.EnumerateObject())
                    if (property.NameEquals("script") && property.Value.ValueKind == JsonValueKind.String)
                    {
                        count++;
                        _sceneHasScripts = true;
                        // A second placement can promote a host-only controller
                        // into a shader binding. Identify the declaration even
                        // when two parameters share both script text and owner.
                        if (_scriptOrdinals.Count < WallpaperScriptSession.MaximumBindings)
                            _scriptOrdinals.TryAdd(obj, _scriptOrdinals.Count + 1);
                        InspectWrites(owner, Hints(property.Value.GetString()!).Code, scope == ScriptScope.LayerProperty);
                    }
                    else
                    {
                        // Only a property directly on the layer has thisObject === thisLayer.
                        // Effects, materials, animation layers and instances have their own owners.
                        var child = scope switch
                        {
                            ScriptScope.Root when property.NameEquals("objects") => ScriptScope.Layers,
                            ScriptScope.Layer => ScriptScope.LayerProperty,
                            _ => ScriptScope.Nested
                        };
                        count += CountScripts(property.Value, owner, child);
                    }
            }
            else if (obj.ValueKind == JsonValueKind.Array)
                foreach (var child in obj.EnumerateArray())
                    count += scope == ScriptScope.Layers
                        ? CountScripts(child, child, ScriptScope.Layer)
                        : CountScripts(child, owner, ScriptScope.Nested);
            return count;
        }

        private WallpaperScript? Bind(JsonElement property, WallpaperField field,
            WallpaperAnimation? track = null, bool startPaused = false, string? name = null,
            WallpaperScript.Value? supplied = null, JsonElement effect = default, WallpaperAnimation?[]? tracks = null,
            bool compileParticle = false)
        {
            var text = Field(property, "script");
            if (text.ValueKind != JsonValueKind.String && supplied == null &&
                NeedsWriteSlot(_scriptOwner, property, field))
                supplied = InitialField(_scriptOwner, property, field);
            if (text.ValueKind != JsonValueKind.String && supplied == null) return null;
            if (_bindings <= 0)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                return null;
            }
            string source = text.ValueKind == JsonValueKind.String ? text.GetString()! : "";
            // Identical sources still get separate module instances. Charge unique
            // text here and all expanded instances against the wire and JS heap limits.
            if (!_chargedSources.Contains(source))
            {
                int bytes = Encoding.UTF8.GetByteCount(source);
                if (bytes > 256 * 1024 || bytes > _scriptBytes)
                {
                    _limitations |= WallpaperSceneLimitations.Budget;
                    return null;
                }
                _chargedSources.Add(source);
                _scriptBytes -= bytes;
            }
            var script = supplied == null || compileParticle && !source.Contains("thisObject", StringComparison.Ordinal)
                ? WallpaperScript.Compile(source, field, property, _scriptOwner, _defaults, _namedLayers,
                    track, startPaused, supplied)
                : null;
            if (script == null || script.Cost > _instructions)
            {
                var initial = supplied ?? WallpaperScript.InitialFor(property, field);
                if (!initial.Valid || field is not (WallpaperField.Material or WallpaperField.Text or
                    WallpaperField.AnimationLayer or WallpaperField.TextureAnimation or WallpaperField.ParticlePlayback or
                    WallpaperField.General) &&
                    initial.Size != (field is WallpaperField.Angles or WallpaperField.Origin or WallpaperField.Scale
                        or WallpaperField.Color or WallpaperField.ParticleColor ? 3 : 1)) return null;
                script = new(field, initial, Hints(source), WallpaperScriptLayers.Id(_scriptOwner), track, startPaused);
            }
            if (track != null && tracks == null) tracks = [track];
            if (tracks == null && field is WallpaperField.Alpha or WallpaperField.Scale or
                WallpaperField.Origin or WallpaperField.Angles or WallpaperField.Color &&
                Field(property, "animation") is { ValueKind: JsonValueKind.Object } animation)
            {
                tracks = ReadScriptTracks(property, field, script.Initial);
                startPaused = Enabled(Field(animation, "options"), "startpaused");
                script.ExternalLayerTrack = source.Length == 0;
            }
            if (startPaused && tracks != null) script.InitializePaused(tracks);
            _declarations[script] = new(_scriptOwner, effect, property, name ?? FieldName(field), tracks, startPaused);
            script.HasSource = source.Length != 0;
            if (script.HasSource && field == WallpaperField.Material)
                script.MaterialScriptOrdinal = _scriptOrdinals.GetValueOrDefault(property);
            // A script can enumerate the initial property object or look up a
            // computed key. A dynamic consumer does not imply a static reload.
            if (script.HasSource && properties.Plan is { ScriptReadsSchemeColor: false } plan &&
                Field(_defaults, "schemecolor").ValueKind == JsonValueKind.Object)
            {
                if (source.Contains("userProperties", StringComparison.Ordinal) ||
                    source.Contains("applyUserProperties", StringComparison.Ordinal))
                    plan.ScriptReadsSchemeColor = true;
                else if (Field(property, "scriptproperties") is { ValueKind: JsonValueKind.Object } options)
                    foreach (var option in options.EnumerateObject())
                        if (Text(option.Value, "user") == "schemecolor") plan.ScriptReadsSchemeColor = true;
            }
            var hints = Hints(source);
            script.InspectEvents(hints.Inputs);
            script.ClickTarget = field == WallpaperField.Visible && Empty(effect) &&
                _clickTargets.Contains(_scriptOwner) && Field(_scriptOwner, "visible").Equals(property);
            script.CursorEvents = hints.CursorEvents || script.ClickTarget;
            if (script.CursorEvents)
                script.InitialSolid = Value(Field(_scriptOwner, "solid")).ValueKind != JsonValueKind.False;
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
            if (particle) BindParticleControls(item, ref bindings);
            bool canResolvePose = WallpaperScriptLayers.Id(item) is int id && _namedLayers.ById(id).Equals(item);
            if (particle && (canResolvePose || WallpaperScriptLayers.Id(item) == null &&
                Field(item, "parent").ValueKind == JsonValueKind.Undefined))
            {
                Add(Field(item, "scale"), WallpaperField.Scale);
                Add(Field(item, "angles"), WallpaperField.Angles);
            }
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
                if (_sceneHasScripts)
                {
                    BindFlag("solid", Value(Field(item, "solid")).ValueKind != JsonValueKind.False);
                    bool blocks = Enabled(item, "disablepropagation");
                    BindFlag("disablepropagation", blocks);
                    if (blocks || _mayChangePropagation || !Empty(Field(Field(item, "disablepropagation"), "script")))
                    {
                        // Even a layer without an event listener can absorb hits.
                        // Reuse a projected binding, including on transparent controls.
                        var target = bindings?.Find(static b => b.CursorEvents) ?? bindings?.Find(static b =>
                            b.HasSource || b.Field is WallpaperField.Visible or WallpaperField.Origin or
                                WallpaperField.Scale or WallpaperField.Angles);
                        if (target == null)
                        {
                            var visible = Field(item, "visible");
                            target = Bind(visible, WallpaperField.Visible, supplied: InitialField(item, visible, WallpaperField.Visible));
                            if (target != null) (bindings ??= []).Add(target);
                        }
                        if (target != null) target.CursorEvents = true;
                    }
                }
            }
            return bindings == null ? [] : [.. bindings];

            void BindFlag(string key, bool initial)
            {
                var property = Field(item, key);
                if (Field(property, "script").ValueKind != JsonValueKind.String) return;
                if (Bind(property, WallpaperField.Material, name: key, supplied: new(initial ? 1 : 0)) is not { } flag)
                    return;
                _declarations[flag] = _declarations[flag] with { Boolean = true };
                (bindings ??= []).Add(flag);
            }
        }

        private WallpaperScript? BindClip(JsonElement clip, int index, List<WallpaperScript> bindings, bool hostOnly)
        {
            // One transport per clip. The visible module shares its packed
            // state slot with the sampler. Additional modules all write the
            // same handle before the host advances that clock exactly once.
            var visible = Field(clip, "visible");
            var value = new WallpaperScript.Value(0, Number(Field(clip, "rate"), 1),
                Number(Field(clip, "blend"), 1), Value(visible).ValueKind == JsonValueKind.False ? 0 : 1, 4);
            if (Bind(visible, WallpaperField.AnimationLayer, name: "visible", supplied: value) is not { } control)
                return null;
            control.AnimationIndex = index;
            control.HostOnly = hostOnly;
            bindings.Add(control);
            Add("rate", value.Y);
            Add("blend", value.Z);
            return control;

            void Add(string name, double initial)
            {
                var property = Field(clip, name);
                if (Field(property, "script").ValueKind != JsonValueKind.String) return;
                if (Bind(property, WallpaperField.AnimationLayer, name: name, supplied: new(initial)) is not { } script)
                    return;
                script.AnimationIndex = index;
                script.HostOnly = hostOnly;
                bindings.Add(script);
            }
        }

        private WallpaperScript[] CollectScripts(List<WallpaperLayer> layers, int total,
            WallpaperMesh[] meshes, WallpaperLight[] lights)
        {
            List<WallpaperScript> programs = [];
            BindCameras(programs);
            _sceneBloom?.Collect(programs);
            if (_fogPrograms != null) programs.AddRange(_fogPrograms);
            foreach (var layer in layers)
            {
                if (_queriesParticles && layer.SourceId is int rootId &&
                    layer.Particle is { Parent: < 0, Rope: null } emitter &&
                    !(_families.TryGetValue(emitter, out var children) && children.Count > 0) &&
                    _namedLayers.ById(rootId) is { ValueKind: JsonValueKind.Object } root)
                {
                    _scriptOwner = root;
                    if (Bind(default, WallpaperField.ParticlePlayback, name: "playback",
                        supplied: new(0, 1, 0, Size: 3)) is { } playback)
                        layer.Scripts = [.. layer.Scripts, playback];
                }
                if (_queriesAtlas && layer.SourceId is int id && layer.Particle == null &&
                    layer.Pixels.Atlas is { Duration: > 0, FrameCount: > 0 and <= 4096 } &&
                    _namedLayers.ById(id) is { ValueKind: JsonValueKind.Object } owner)
                {
                    _scriptOwner = owner;
                    if (Bind(default, WallpaperField.TextureAnimation, name: "textureTime",
                        supplied: new(0)) is { } atlas) layer.Scripts = [.. layer.Scripts, atlas];
                }
                programs.AddRange(layer.Scripts);
                if (layer.Text?.RotationVisibility is { } rotationVisibility) programs.Add(rotationVisibility);
                if (layer.Text?.Opacity is { } opacity)
                {
                    if (opacity.Visibility != null) programs.Add(opacity.Visibility);
                    if (opacity.Script != null) programs.Add(opacity.Script);
                }
                foreach (var pass in layer.Passes)
                {
                    if (pass.Visibility != null) programs.Add(pass.Visibility);
                    if (pass is WallpaperSequence sequence)
                    {
                        foreach (var op in sequence.Operators) Collect(op);
                    }
                    else Collect(pass);
                }
            }
            LinkPoses(layers, programs, meshes, lights);
            if (!_sceneHasScripts) return LinkModules(programs, total, layers);
            Dictionary<JsonElement, WallpaperScript.Region> regions = [];
            foreach (var layer in layers)
            {
                if (layer.Particle != null) continue;
                var region = new WallpaperScript.Region(layer.CenterX, layer.CenterY, layer.Width, layer.Height,
                    layer.Rotation, layer.ParallaxDepth, layer.Layout, layer.Shear, layer.ParallaxOrigin, layer.Plane, layer.Text,
                    Fullscreen: layer.Source == WallpaperLayerSource.Fullscreen ? layer.Scripts : null);
                if (layer.SourceId is int sourceId && _namedLayers.ById(sourceId) is { ValueKind: JsonValueKind.Object } item)
                    regions.TryAdd(item, region);
                foreach (var binding in layer.Scripts)
                    if (binding.Hover || binding.Cursor || binding.CursorEvents) binding.HitRegion = region;
            }
            // Hover is a prerequisite for linking the local fallback. Resolve
            // it before linking, then include any additional controller modules.
            foreach (var binding in programs) AttachRegion(binding);
            var linked = LinkModules(programs, total, layers);
            foreach (var binding in linked) AttachRegion(binding);
            return linked;

            void AttachRegion(WallpaperScript binding)
            {
                if (binding.HitRegion == null && (binding.Hover || binding.Cursor || binding.CursorEvents) &&
                    _declarations.TryGetValue(binding, out var declaration) &&
                    regions.TryGetValue(declaration.Owner, out var region))
                    binding.HitRegion = region;
            }

            void Collect(WallpaperPass pass)
            {
                CollectMaterialPrograms(pass, programs);
                if (pass is WallpaperOpacity { Script: { } script }) programs.Add(script);
                else if (pass is WallpaperWaves { StrengthScript: { } strength }) programs.Add(strength);
                else if (pass is WallpaperBlend { MultiplyScript: { } multiply }) programs.Add(multiply);
            }
        }
    }
}
