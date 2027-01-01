using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

// JSON handles live only in Loader. Programs retain one bounded, immutable payload
// of projected scene fields. Do not send project paths, files or texture contents.
internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private sealed record Declaration(JsonElement Owner, JsonElement Effect, JsonElement Property,
            string Key, WallpaperAnimation?[]? Tracks, bool Paused, int Material = -1, string? Alias = null,
            int MeshPart = -1, bool Boolean = false);

        private readonly Dictionary<WallpaperScript, Declaration> _declarations = [];
        private readonly HashSet<(JsonElement Owner, WallpaperField Field)> _writes = [];
        private readonly HashSet<JsonElement> _visibilityTargets = [];
        private readonly HashSet<JsonElement> _atlasTargets = [];
        private readonly Dictionary<WallpaperScript, WallpaperAtlas> _controllerAtlases = [];
        private readonly HashSet<string> _materialWrites = new(StringComparer.Ordinal);
        private readonly HashSet<string> _animationQueries = new(StringComparer.Ordinal);
        private bool _dynamicAnimationQuery;
        private bool _listensForMarkers;
        private int _remainingMarkers = 1024;
        private bool _queriesAtlas;
        private bool _queriesParticles;
        private bool _queriesClips, _createsClips;
        private static readonly WallpaperField[] LayerFields =
            [WallpaperField.Origin, WallpaperField.Angles, WallpaperField.Scale, WallpaperField.Color,
             WallpaperField.Visible, WallpaperField.Alpha, WallpaperField.Rate];
        private static readonly WallpaperField[] WritableFields = [.. LayerFields, WallpaperField.Text];
        private bool _writesPointSize, _writesMaxWidth, _writesTextAnchor;
        private bool _queriesWorld;
        private bool _mayChangePropagation;
        private bool _usesStorage;

        private static string FieldName(WallpaperField field) => field switch
        {
            WallpaperField.Alpha or WallpaperField.Opacity => "alpha",
            WallpaperField.Color => "color",
            WallpaperField.Origin => "origin",
            WallpaperField.Angles => "angles",
            WallpaperField.Scale => "scale",
            WallpaperField.Rate => "rate",
            WallpaperField.ParticleSize => "size",
            WallpaperField.ParticleCount => "count",
            WallpaperField.ParticleColor => "colorn",
            WallpaperField.ParticleBrightness => "brightness",
            WallpaperField.Visible => "visible",
            WallpaperField.WaveStrength => "strength",
            WallpaperField.BlendMultiply => "multiply",
            WallpaperField.Text => "text",
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };

        // Over-estimate possible cross-layer writes. This is an allocation hint,
        // never a parser, a capability check or a substitute for executing the module.
        private void InspectWrites(JsonElement owner, string source, bool thisObjectIsLayer)
        {
            _usesStorage |= source.Contains("localStorage", StringComparison.Ordinal);
            _mayChangePropagation |= source.Contains("disablepropagation", StringComparison.Ordinal);
            InspectTweenWrites(owner, source, thisObjectIsLayer);
            InspectAnimationQueries(source);
            _queriesWorld |= source.Contains("getTransformMatrix", StringComparison.Ordinal) ||
                source.Contains("getAttachment", StringComparison.Ordinal);
            _cameraRequested |= source.Contains("Camera", StringComparison.Ordinal) ||
                source.Contains("thisScene.fov", StringComparison.Ordinal) ||
                source.Contains("thisScene.zoom", StringComparison.Ordinal) ||
                source.Contains("thisScene.nearz", StringComparison.Ordinal) ||
                source.Contains("thisScene.farz", StringComparison.Ordinal) ||
                source.Contains("thisScene.perspectiveoverridefov", StringComparison.Ordinal);
            _listensForMarkers |= source.Contains("animationEvent", StringComparison.Ordinal);
            _queriesAtlas |= source.Contains("getTextureAnimation", StringComparison.Ordinal);
            _createsClips |= source.Contains("playSingleAnimation", StringComparison.Ordinal) ||
                source.Contains("createAnimationLayer", StringComparison.Ordinal);
            _queriesClips |= _createsClips || source.Contains("getAnimationLayer", StringComparison.Ordinal) ||
                source.Contains("destroyAnimationLayer", StringComparison.Ordinal);
            if (!Empty(owner))
            {
                if (source.Contains("thisLayer.getTextureAnimation", StringComparison.Ordinal))
                {
                    _atlasTargets.Add(owner);
                    _visibilityTargets.Add(owner);
                }
            }
            InspectTargets(owner, source, thisObjectIsLayer);
            _queriesParticles |= source.Contains(".play(", StringComparison.Ordinal) ||
                source.Contains(".pause(", StringComparison.Ordinal) ||
                source.Contains(".stop(", StringComparison.Ordinal) ||
                source.Contains(".isPlaying(", StringComparison.Ordinal) ||
                source.Contains(".emitParticles(", StringComparison.Ordinal);
            InspectTopology(source);
            bool usesScene = source.Contains("thisScene", StringComparison.Ordinal);
            _mayControlFog |= usesScene || Empty(owner) && source.Contains("thisObject", StringComparison.Ordinal);
            if (usesScene && source.Contains("bloom", StringComparison.Ordinal) ||
                source.Contains("getMaterial", StringComparison.Ordinal) ||
                source.Contains("setMaterialProperty", StringComparison.Ordinal) ||
                !thisObjectIsLayer && source.Contains("thisObject.", StringComparison.Ordinal))
                InspectMaterialWrites(source);
            bool crossLayer = source.Contains("getLayer", StringComparison.Ordinal) ||
                source.Contains("getChildren", StringComparison.Ordinal) ||
                source.Contains("getActiveCamera", StringComparison.Ordinal) ||
                source.Contains("enumerateLayers", StringComparison.Ordinal);
            _writesPointSize |= WritesTextField("pointsize");
            _writesMaxWidth |= WritesTextField("maxwidth");
            _writesTextAnchor |= WritesTextField("anchor");
            foreach (string key in SpatialKeys)
                if (WritesTextField(key)) _spatialWrites.Add(key);

            bool WritesTextField(string key)
            {
                if (!source.Contains(key, StringComparison.Ordinal)) return false;
                // A local variable can alias a layer. Only exclude the known
                // non-layer receiver, and never reserve a slot for a mere read.
                ReadOnlySpan<char> rest = source;
                while (rest.IndexOf('.') is int dot && dot >= 0)
                {
                    var target = rest[..dot].TrimEnd();
                    if (Assignment(rest[dot..], key) && (thisObjectIsLayer ||
                        !target.EndsWith("thisObject", StringComparison.Ordinal) ||
                        target.Length > 10 && IsIdentifier(target[^11]))) return true;
                    rest = rest[(dot + 1)..];
                }
                return false;
            }
            foreach (var field in WritableFields)
            {
                var rest = source.AsSpan();
                string key = "." + FieldName(field);
                while (rest.IndexOf(key, StringComparison.Ordinal) is int start && start >= 0)
                {
                    rest = rest[(start + key.Length)..].TrimStart();
                    if (rest.StartsWith("=") && !rest.StartsWith("==") ||
                        rest.Length > 1 && rest[1] == '=' && rest[0] is '+' or '-' or '*' or '/')
                    {
                        if (!Empty(owner)) _writes.Add((owner, field));
                        if (crossLayer) _writes.Add((default, field));
                        break;
                    }
                }
            }
        }

        private void InspectMaterialWrites(ReadOnlySpan<char> text)
        {
            while (_materialWrites.Count < 256)
            {
                int dot = text.IndexOf('.');
                if (dot < 0) return;
                text = text[(dot + 1)..].TrimStart();
                bool setter = text.StartsWith("setMaterialProperty", StringComparison.Ordinal);
                if (setter)
                {
                    text = text["setMaterialProperty".Length..].TrimStart();
                    if (text.IsEmpty || text[0] != '(') continue;
                    text = text[1..].TrimStart();
                    if (text.IsEmpty || text[0] is not ('"' or '\'')) continue;
                    text = text[1..];
                }
                int n = 0;
                while (n < text.Length && (char.IsAsciiLetterOrDigit(text[n]) || text[n] == '_')) n++;
                if (n is 0 or > 128) continue;
                var tail = text[n..].TrimStart();
                if (setter || tail.StartsWith("=") && !tail.StartsWith("==") ||
                    tail.Length > 1 && tail[1] == '=' && tail[0] is '+' or '-' or '*' or '/')
                    _materialWrites.Add(text[..n].ToString());
            }
        }

        // Literal lookups reserve matching clocks only. A computed key can refer
        // to any animated property, still subject to the scene binding limit.
        private void InspectAnimationQueries(ReadOnlySpan<char> text)
        {
            const string call = "getAnimation(";
            while (!_dynamicAnimationQuery && text.IndexOf(call, StringComparison.Ordinal) is int start && start >= 0)
            {
                text = text[(start + call.Length)..];
                if (text.StartsWith(")")) continue; // The calling property's own script binds it.
                int end = text.IndexOf("')", StringComparison.Ordinal);
                if (text.StartsWith("'") && end is > 1 and <= 257 &&
                    text[1..end].IndexOfAny('\'', '\\') < 0 && _animationQueries.Count < 256)
                    _animationQueries.Add(text[1..end].ToString());
                else _dynamicAnimationQuery = true;
            }
        }

        private const string EditorLabel = "ui_editor_properties_";

        private static bool MatchesKey(HashSet<string> keys, string key) => keys.Count != 0 &&
            (keys.Contains(key) || (key.StartsWith(EditorLabel, StringComparison.Ordinal)
                ? keys.Contains(key[EditorLabel.Length..]) : keys.Contains(EditorLabel + key)));

        private bool WantsTrack(JsonElement property, string key, string? resolvedName = null) =>
            Field(property, "animation") is { ValueKind: JsonValueKind.Object } animation &&
            (HasMarkers(property) || _dynamicAnimationQuery || MatchesKey(_animationQueries, key) ||
             resolvedName != null && resolvedName != key && MatchesKey(_animationQueries, resolvedName) ||
             _animationQueries.Contains(Text(Field(animation, "options"), "name")));

        private bool WritesMaterial(string key) => MatchesKey(_materialWrites, key);

        // Only aliases selected by this pass's EffectInputs.Find are equivalent.
        // A custom shader may declare both a_b and ab as distinct inputs.
        private bool WritesMaterial(string key, string resolvedName) =>
            WritesMaterial(key) || key != resolvedName && WritesMaterial(resolvedName);

        private void IdentifyMaterial(WallpaperScript script, WallpaperEffectIr effect, WallpaperRenderStep step)
        {
            if (!_declarations.TryGetValue(script, out var declaration)) return;
            string name = new EffectInputs(step).Find(declaration.Key).Name;
            string? alias = name != declaration.Key ? name : null;
            if (alias == null && !name.StartsWith(EditorLabel, StringComparison.Ordinal) &&
                (_materialWrites.Contains(EditorLabel + name) || _animationQueries.Contains(EditorLabel + name)))
                alias = EditorLabel + name;
            _declarations[script] = declaration with
            {
                Owner = _namedLayers.At(effect.LayerIndex),
                Material = Math.Max(0, step.MaterialIndex),
                Alias = alias
            };
        }

        private bool NeedsWriteSlot(JsonElement owner, JsonElement property, WallpaperField field)
        {
            // Never turn arbitrary static hidden layers into rendering candidates
            // just because a script assigns .visible on an unrelated object.
            if (Field(property, "animation").ValueKind == JsonValueKind.Object)
                return field is WallpaperField.Origin or WallpaperField.Angles or
                    WallpaperField.Scale or WallpaperField.Color or WallpaperField.Alpha &&
                    (_trackTargets.Contains((owner, field)) || WantsTrack(property, FieldName(field)) ||
                     field is WallpaperField.Origin or WallpaperField.Angles or WallpaperField.Scale &&
                     (_queriesWorld || _cameraAncestors.Contains(owner)));
            if (field == WallpaperField.Visible && Value(property).ValueKind == JsonValueKind.False)
                return _visibilityTargets.Contains(owner);
            if (field == WallpaperField.Visible && _clickTargets.Contains(owner)) return true;
            if (field == WallpaperField.Alpha && Text(owner, "particle").Length != 0 &&
                InstanceTarget(owner, "alpha")) return true;
            if (field == WallpaperField.Alpha && Number(property, 1) == 0) return _alphaTargets.Contains(owner);
            return _writes.Contains((owner, field)) ||
                field != WallpaperField.Rate && _writes.Contains((default, field));
        }

        private bool ControlsVisibility(JsonElement item) =>
            Field(Field(item, "visible"), "script").ValueKind == JsonValueKind.String ||
            _visibilityTargets.Contains(item);

        private bool HasControlledAncestor(JsonElement item)
        {
            for (int depth = 0; depth < 32; depth++)
            {
                if (Field(item, "parent") is not { ValueKind: JsonValueKind.Number } id ||
                    !id.TryGetInt32(out int key) || _objects.GetValueOrDefault(key) is not { } node) break;
                item = node.Instance;
                if (Value(Field(item, "visible")).ValueKind == JsonValueKind.False)
                    return ControlsVisibility(item);
            }
            return false;
        }

        private WallpaperScript.Value InitialField(JsonElement owner, JsonElement property, WallpaperField field)
        {
            if (field == WallpaperField.Origin && _namedLayers.AutoOrigin(owner) is { } origin) return origin;
            if (!Empty(property)) return WallpaperScript.InitialFor(property, field);
            return field switch
            {
                WallpaperField.Origin or WallpaperField.Angles => WallpaperScript.Value.Scalar(0, 3),
                WallpaperField.Scale or WallpaperField.Color => WallpaperScript.Value.Scalar(1, 3),
                _ => new(1)
            };
        }

        private WallpaperAnimation?[]? ReadScriptTracks(JsonElement property, WallpaperField field,
            WallpaperScript.Value initial)
        {
            var animation = Field(property, "animation");
            bool paused = Enabled(Field(animation, "options"), "startpaused");
            if (paused && !CompleteChannels(animation, initial.Size))
            {
                _limitations |= WallpaperSceneLimitations.Timeline;
                return null;
            }
            int remaining = _remainingFrames;
            var tracks = new WallpaperAnimation?[initial.Size];
            double factor = field == WallpaperField.Angles ? 180 / Math.PI : 1;
            for (int i = 0; i < tracks.Length; i++)
            {
                string channel = i switch { 0 => "c0", 1 => "c1", 2 => "c2", _ => "c3" };
                if (Empty(Field(animation, channel))) continue;
                tracks[i] = ReadAnimation(property, channel, initial.At(i), factor, 0,
                    opacity: field == WallpaperField.Alpha, allowPaused: true);
                if (tracks[i] == null)
                {
                    _remainingFrames = remaining;
                    _limitations |= WallpaperSceneLimitations.Timeline;
                    return null;
                }
            }
            return Array.Exists(tracks, static t => t != null) ? tracks : null;
        }

        private WallpaperScript[] LinkModules(List<WallpaperScript> programs, int total, List<WallpaperLayer> layers)
        {
            var local = WallpaperScript.Link(programs);
            if (!_sceneHasScripts)
            {
                if (total != 0) _limitations |= WallpaperSceneLimitations.Script;
                return local;
            }
            var bound = new HashSet<JsonElement>();
            var rendered = new HashSet<int>();
            foreach (var layer in layers)
                if (layer.SourceId.HasValue) rendered.Add(layer.SourceId.Value);
            foreach (var program in programs)
                if (_declarations.TryGetValue(program, out var info)) bound.Add(info.Property);

            // Non-drawing controllers (null layers or hidden objects) can publish
            // shared state read by a script on another layer.
            for (int i = 0; _namedLayers.At(i) is { ValueKind: not JsonValueKind.Undefined } layer; i++)
            {
                if (layer.ValueKind != JsonValueKind.Object) continue;
                _scriptOwner = layer;
                bool skipped = WallpaperScriptLayers.Id(layer) is int id && !rendered.Contains(id);
                if (skipped && _atlasTargets.Contains(layer)) AddAtlasController(layer, programs);
                foreach (var field in LayerFields)
                    Add(Field(layer, FieldName(field)), field);
                if (!Empty(Field(layer, "camera")))
                {
                    Add(Field(layer, "fov"), WallpaperField.Material, "fov");
                    Add(Field(layer, "zoom"), WallpaperField.Material, "zoom");
                }
                Add(Field(layer, "text"), WallpaperField.Text);
                if (!Empty(Field(layer, "text"))) Add(Field(layer, "anchor"), WallpaperField.Text, "anchor");
                Add(Field(layer, "maxwidth"), WallpaperField.Material, "maxwidth");
                Add(Field(layer, "pointsize"), WallpaperField.Material, "pointsize");
                Add(Field(layer, "intensity"), WallpaperField.Material, "intensity");
                if (!Empty(Field(layer, "sound")))
                {
                    foreach (string key in SoundControls)
                        Add(Field(layer, key), WallpaperField.Material, key, sound: true);
                    Add(Field(layer, "playbackmode"), WallpaperField.Text, "playbackmode");
                }
                var overrides = Field(layer, "instanceoverride");
                Add(Field(overrides, "alpha"), WallpaperField.Alpha);
                Add(Field(overrides, "rate"), WallpaperField.Rate);
                Add(Field(overrides, "colorn"), WallpaperField.Material, "colorn");
                Add(Field(overrides, "count"), WallpaperField.Material, "count");
                Add(Field(overrides, "size"), WallpaperField.Material, "size");
                Add(Field(overrides, "brightness"), WallpaperField.Material, "brightness");
                if (Field(layer, "animationlayers") is { ValueKind: JsonValueKind.Array } clips &&
                    !(WallpaperScriptLayers.Id(layer) is int skinId && _skins.ContainsKey(skinId)))
                {
                    int before = programs.Count;
                    for (int k = 0; k < Math.Min(128, clips.GetArrayLength()); k++)
                    {
                        var clip = clips[k];
                        if (!_queriesClips && Empty(Field(Field(clip, "visible"), "script")) &&
                            Empty(Field(Field(clip, "rate"), "script")) &&
                            Empty(Field(Field(clip, "blend"), "script"))) continue;
                        BindClip(clip, k, programs, hostOnly: true);
                    }
                    if (programs.Count > before)
                        Record(i, WallpaperScriptLayers.Id(layer), -1, "", WallpaperSceneLimitations.Timeline,
                            "Animation layers have no active skin. Controls affect script state only.",
                            stage: WallpaperDiagnosticStage.Lowering);
                }
                if (Field(layer, "effects") is not { ValueKind: JsonValueKind.Array } effects) continue;
                foreach (var effect in effects.EnumerateArray())
                {
                    Add(Field(effect, "visible"), WallpaperField.Visible, "visible", effect);
                    if (Field(effect, "passes") is not { ValueKind: JsonValueKind.Array } passes) continue;
                    foreach (var pass in passes.EnumerateArray())
                        if (Field(pass, "constantshadervalues") is { ValueKind: JsonValueKind.Object } values)
                            foreach (var parameter in values.EnumerateObject())
                                Add(parameter.Value, WallpaperField.Material, parameter.Name, effect);
                }
            }

            void Add(JsonElement prop, WallpaperField field, string? key = null, JsonElement effect = default,
                bool sound = false)
            {
                bool hasScript = Field(prop, "script").ValueKind == JsonValueKind.String;
                bool animated = field is WallpaperField.Material or WallpaperField.Origin or WallpaperField.Alpha or
                    WallpaperField.Angles or WallpaperField.Scale or WallpaperField.Color;
                bool hasTrack = animated && (sound && !Empty(Field(prop, "animation")) ||
                    WantsTrack(prop, key ?? FieldName(field)) || _queriesWorld &&
                    field is WallpaperField.Origin or WallpaperField.Angles or WallpaperField.Scale &&
                    !Empty(Field(prop, "animation")));
                if ((!hasScript && !hasTrack) || !bound.Add(prop)) return;
                var initial = sound ? new WallpaperScript.Value(SoundValue(prop, key!)) :
                    WallpaperScript.InitialFor(prop, field);
                if (field == WallpaperField.Text && !initial.Valid) initial = WallpaperScript.Value.Text("");
                if (!initial.Valid) return;
                var tracks = animated && !Empty(Field(prop, "animation"))
                    ? ReadScriptTracks(prop, field, initial) : null;
                if (!hasScript && tracks == null) return;
                var paused = Enabled(Field(Field(prop, "animation"), "options"), "startpaused");
                if (Bind(prop, field, tracks?[0], paused, key, initial, effect, tracks) is not { } controller) return;
                bool soundControl = sound || key == "playbackmode" && !Empty(Field(_scriptOwner, "sound"));
                controller.HostOnly = !soundControl && (_cameraRig == null || Empty(Field(_scriptOwner, "camera")) ||
                    field is not (WallpaperField.Visible or WallpaperField.Origin or WallpaperField.Angles or
                        WallpaperField.Scale) && key is not ("fov" or "zoom"));
                controller.Index = -1;
                programs.Add(controller);
            }

            bool needsHost = programs.Count != local.Length || programs.Exists(static p => p.Cost == 0);
            int projected = programs.FindAll(static p => p.HasSource).Count;
            if (!needsHost && projected >= total) return local;
            if (projected < total)
                Record(-1, null, -1, "", WallpaperSceneLimitations.Script,
                    "One or more script declarations have no supported property target.", stage: WallpaperDiagnosticStage.Lowering);
            if (programs.Count > WallpaperScriptSession.MaximumBindings)
            {
                Record(-1, null, -1, "", WallpaperSceneLimitations.Script,
                    "SceneScript binding capacity exceeded. Using available local programs and saved values.",
                    stage: WallpaperDiagnosticStage.Lowering);
                return local;
            }
            if (!needsHost) return local;

            // Preserve local producer indices. Rejected cyclic or late references
            // are valid ECMAScript and run solely in the isolated interpreter.
            var ordered = new List<WallpaperScript>(local);
            foreach (var program in programs)
            {
                if (program.Index >= 0) continue;
                program.HasLocalPlan = false;
                program.Index = ordered.Count;
                ordered.Add(program);
            }
            try
            {
                if (_dynamicRequested) PrepareDynamicPlan(layers, _dynamicModels, ref _dynamicPlan);
                // One private transport per admitted texture, shared by clones.
                // Scenes with no worker retain the native scene clock.
                foreach (var layer in layers) BindVideo(layer.Pixels.Video);
                if (_dynamicPlan != null)
                    foreach (var template in _dynamicPlan.Templates) BindVideo(template.Pixels.Video);
                BindSounds(ordered);
                var all = ordered.ToArray();
                all[0].Package = BuildModules(all, layers);
                if (_usesStorage) all[0].Storage = properties.Plan?.Source.Storage;
                // The package is an execution route. The renderer reports
                // actual failures and API gaps from the active session.
                return all;
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or JsonException or ArgumentException)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                Record(-1, null, -1, "", WallpaperSceneLimitations.Script,
                    "SceneScript projection rejected. Using available local programs and saved values.",
                    stage: WallpaperDiagnosticStage.Lowering);
            }
            return ordered.ToArray();

            void BindVideo(WallpaperVideo? clip)
            {
                if (clip == null || clip.Controller != null) return;
                if (ordered.Count >= WallpaperScriptSession.MaximumBindings) throw new InvalidDataException();
                _scriptOwner = default;
                var slot = Bind(default, WallpaperField.General, name: "video", supplied: new(0, Size: 2))
                    ?? throw new InvalidDataException();
                slot.HasLocalPlan = false;
                slot.Index = ordered.Count;
                slot.VideoDuration = clip.Duration;
                clip.Controller = slot;
                ordered.Add(slot);
            }
        }

        // A control script can continue to operate a hidden sprite sheet. Resolve
        // the declared, fixed source through the normal texture budget and retain
        // just the timeline in the wire payload. Never give scripts a loader.
        private void AddAtlasController(JsonElement layer, List<WallpaperScript> programs)
        {
            if (_controllerAtlases.Count >= 32 || WallpaperScriptLayers.Id(layer) is not int id ||
                _objects.GetValueOrDefault(id)?.Model is not { Texture: { Length: > 0 } path } model) return;
            try
            {
                var pixels = model.Material == null ? Texture(path, image: true) : MaterialTexture(path, image: true);
                if (pixels?.Atlas is not { Duration: > 0, FrameCount: > 0 and <= 4096 } atlas ||
                    Bind(default, WallpaperField.TextureAnimation, name: "textureTime", supplied: new(0)) is not { } script)
                    return;
                script.HostOnly = true;
                _controllerAtlases.Add(script, atlas);
                programs.Add(script);
            }
            catch (Exception error) when (IsDeclarationError(error))
            {
                _limitations |= WallpaperSceneLimitations.Timeline;
            }
        }

        private bool HasMarkers(JsonElement property) => _listensForMarkers &&
            Field(Field(Field(property, "animation"), "options"), "events") is { ValueKind: JsonValueKind.Array } events &&
            events.GetArrayLength() > 0;

        private void WriteMarkers(Utf8JsonWriter json, JsonElement options, int layer, JsonElement owner)
        {
            var events = Field(options, "events");
            int count = events.GetArrayLength();
            if (count > 256 || count > _remainingMarkers)
            {
                Record(layer, WallpaperScriptLayers.Id(owner), -1, "", WallpaperSceneLimitations.Budget,
                    "Timeline events exceeded the per-track or scene limit.", stage: WallpaperDiagnosticStage.Lowering);
                return;
            }
            _remainingMarkers -= count;
            double length = Number(Field(options, "length"));
            json.WriteStartArray("markers");
            foreach (var entry in events.EnumerateArray())
            {
                double frame = Number(Field(entry, "frame"), -1);
                string name = Text(entry, "name");
                if (frame < 0 || frame > length || name.Length is 0 or > 128)
                {
                    _limitations |= WallpaperSceneLimitations.Timeline;
                    continue;
                }
                json.WriteStartObject();
                json.WriteString("name", name);
                json.WriteNumber("frame", frame);
                json.WriteEndObject();
            }
            json.WriteEndArray();
        }

        private byte[] BuildModules(WallpaperScript[] programs, List<WallpaperLayer> rendered)
        {
            using var stream = new MemoryStream();
            using var json = new Utf8JsonWriter(stream);
            Dictionary<JsonElement, int> layers = [];
            HashSet<(JsonElement Owner, JsonElement Property)> markerSources = [];
            Dictionary<JsonElement, (int Effect, int Pass)> locations = [];
            Dictionary<JsonElement, WallpaperOperationIr[]> operations = [];
            foreach (var node in _objects.Values)
                if (node != null)
                    foreach (var fx in node.Effects)
                        operations[fx.Instance] = fx.Operations;
            Dictionary<int, WallpaperLayer> renderedById = [];
            // The declaration index is stable even for missing or duplicate IDs.
            // A skipped input is not proof of a still image (it may be a video).
            Dictionary<int, bool> animatedImages = [];
            Dictionary<int, int> videos = [];
            foreach (var layer in rendered)
            {
                if (layer.SourceId is int key) renderedById.TryAdd(key, layer);
                if (layer.Pixels.Video?.Controller is { } controller)
                    videos[layer.SourceIndex] = controller.Index;
                if (layer is { SourceIndex: >= 0, Source: WallpaperLayerSource.Image, Text: null, Particle: null })
                    animatedImages.Add(layer.SourceIndex, layer.Pixels.Atlas != null || layer.Pixels.Stream != null);
            }
            json.WriteStartObject();
            json.WriteString("language", System.Globalization.CultureInfo.CurrentUICulture.Name.ToLowerInvariant());
            json.WriteStartObject("general");
            ProjectBloom(json);
            _distanceFog?.Project(json, "fogdistance");
            _heightFog?.Project(json, "fogheight");
            json.WriteEndObject();
            ProjectCameras(json);
            json.WriteStartObject("properties");
            var indices = programs[0].PropertyIndices = new(StringComparer.Ordinal);
            List<WallpaperSkin> poses = [];
            int boneCount = 0;
            if (_defaults.ValueKind == JsonValueKind.Object)
                foreach (var property in _defaults.EnumerateObject())
                {
                    string type = Text(property.Value, "type");
                    if (type is not ("slider" or "bool" or "color" or "combo" or "textinput" or "text" or "scenetexture")) continue;
                    var value = Value(property.Value);
                    if (Empty(value) || value.ValueKind is JsonValueKind.Array or JsonValueKind.Object) continue;
                    if (indices.Count >= 4096) throw new InvalidDataException();
                    if (!indices.TryAdd(property.Name, indices.Count)) throw new InvalidDataException();
                    json.WriteStartObject(property.Name);
                    json.WriteNumber("index", indices.Count - 1);
                    json.WriteString("type", type);
                    json.WritePropertyName("value");
                    // The worker can test whether an image was bound. It never
                    // receives a path, an import ID or an authored file name.
                    if (type == "scenetexture") json.WriteStringValue(HasImportedTexture(property.Name) ? "selected" : "");
                    else value.WriteTo(json);
                    json.WriteEndObject();
                    Check();
                }
            json.WriteEndObject();
            json.WriteStartArray("layers");
            for (int i = 0; _namedLayers.At(i) is { ValueKind: not JsonValueKind.Undefined } item; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                layers.TryAdd(item, i);
                json.WriteStartObject();
                json.WriteString("name", Text(item, "name"));
                if (videos.TryGetValue(i, out int video)) json.WriteNumber("video", video);
                if (animatedImages.TryGetValue(i, out bool animated))
                    json.WriteBoolean("animatedTexture", animated);
                else if (Text(item, "image").Length != 0)
                    json.WriteNull("animatedTexture");
                if (!Empty(Field(item, "sound"))) ProjectSound(json, item, i);
                if (_modelProperties.TryGetValue(i, out var materials))
                {
                    json.WriteStartObject("modelMaterials");
                    foreach (var (index, properties) in materials)
                    {
                        json.WriteStartObject(index.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        if (properties.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var parameter in properties.EnumerateObject())
                            {
                                if (parameter.Name.Length > 128) continue;
                                var value = WallpaperScript.InitialFor(parameter.Value, WallpaperField.Material);
                                if (value.Valid && value.Size is >= 1 and <= 4) WriteValue(parameter.Name, value);
                            }
                        }
                        json.WriteEndObject();
                        Check();
                    }
                    json.WriteEndObject();
                }
                if (Text(item, "particle").Length != 0)
                {
                    // Invalid, skipped controllers cannot abort projection of
                    // the rest of the script host.
                    var instance = WallpaperParticleControls.Default;
                    try { instance = ParticleControls(Field(item, "instanceoverride")); }
                    catch (Exception ex) when (IsDeclarationError(ex))
                    {
                        _limitations |= WallpaperSceneLimitations.UnsupportedObject;
                    }
                    json.WriteStartObject("instance");
                    json.WriteNumber("size", instance.Size);
                    json.WriteNumber("count", instance.Count);
                    json.WriteNumber("brightness", instance.Brightness);
                    if (instance.Color is { } c) WriteValue("colorn", new(c.X, c.Y, c.Z, Size: 3));
                    json.WriteEndObject();
                }
                WallpaperLayer? output = null;
                if (WallpaperScriptLayers.Id(item) is { } id)
                {
                    json.WriteNumber("id", id);
                    renderedById.TryGetValue(id, out output);
                }
                if ((output?.Rig ?? RigFor(item)) is { } rig)
                {
                    if (_createsClips && rig.Clips.Length != 0)
                    {
                        json.WriteStartArray("animationBank");
                        foreach (var clip in rig.Clips)
                        {
                            json.WriteStartObject();
                            json.WriteNumber("id", clip.Id);
                            json.WriteString("name", clip.Name);
                            json.WriteNumber("fps", clip.Fps);
                            json.WriteNumber("duration", clip.Duration);
                            json.WriteString("mode", clip.Mode);
                            json.WriteEndObject();
                        }
                        json.WriteEndArray();
                        json.WriteNumber("animationSlots", output == null ? 4 : output.Skin?.AnimationSlots.Length ?? 0);
                        json.WriteBoolean("animationHostOnly", output == null);
                    }
                    WriteJoints("bones", rig.Bones);
                    WriteJoints("attachments", rig.Attachments);
                    if (output?.Skin is { } skin)
                    {
                        json.WriteNumber("pose", 2048 + 3 * programs.Length + 12 * boneCount);
                        boneCount += skin.Rig.Bones.Length;
                        if (boneCount > 2048) throw new InvalidDataException();
                        poses.Add(skin);
                    }
                }
                if (Text(item, "attachment") is { Length: > 0 } link)
                    json.WriteString("attachment", link);
                if (Field(item, "parent").ValueKind == JsonValueKind.Number)
                    json.WriteNumber("parent", Number(Field(item, "parent")));
                json.WriteStartObject("fields");
                json.WriteBoolean("solid", Value(Field(item, "solid")).ValueKind != JsonValueKind.False);
                json.WriteBoolean("disablepropagation", Enabled(item, "disablepropagation"));
                if (Text(item, "light") is "point" or "lpoint" or "lspot" or "ltube" or "ldirectional")
                {
                    json.WriteString("light", Text(item, "light"));
                    json.WriteNumber("intensity", Number(Field(item, "intensity"), 1));
                    json.WriteNumber("radius", Number(Field(item, "radius"), 1));
                    json.WriteNumber("exponent", Number(Field(item, "exponent"), 1));
                    json.WriteNumber("innercone", Number(Field(item, "innercone"), WallpaperLight.DefaultInnerCone));
                    json.WriteNumber("outercone", Number(Field(item, "outercone"), WallpaperLight.DefaultOuterCone));
                    if (Text(item, "light") == "ldirectional")
                    {
                        json.WriteNumber("cascadedistance0", Number(Field(item, "cascadedistance0"), 3));
                        json.WriteNumber("cascadedistance1", Number(Field(item, "cascadedistance1"), 10));
                        json.WriteNumber("cascadedistance2", Number(Field(item, "cascadedistance2"), 100));
                    }
                    if (Text(item, "light") == "lpoint")
                        json.WriteNumber("lightsourcesize", Number(Field(item, "lightsourcesize"), 0));
                    var endpoint = WallpaperScript.InitialFor(Field(item, "controlpoint"), WallpaperField.Material);
                    WriteValue("controlpoint", endpoint is { Valid: true, Size: 3 } ? endpoint : new(0, Size: 3));
                }
                foreach (var field in LayerFields)
                {
                    string key = FieldName(field);
                    var prop = Field(item, key);
                    var alternate = Field(Field(item, "instanceoverride"), key);
                    if (!Empty(alternate)) prop = alternate;
                    var initial = InitialField(item, prop, field);
                    if (!initial.Valid) continue;
                    // Layers without script slots are still visible through
                    // getLayer and the initial configuration used by clones.
                    if (TryPausedStart(prop, field, field == WallpaperField.Angles
                        ? WallpaperScript.InitialFor(prop, WallpaperField.Material) : initial, out var start))
                        initial = field == WallpaperField.Angles ? start.Degrees() : start;
                    if (field == WallpaperField.Visible) json.WriteBoolean(key, initial.Truth);
                    else WriteValue(key, initial);
                }
                if (!Empty(Field(item, "text")))
                {
                    var anchor = WallpaperTextAnchor.Parse(WallpaperScript.TextPreview(Value(Field(item, "anchor"))));
                    json.WriteString("anchor", anchor.Name);
                }
                if (WallpaperScript.TextPreview(Value(Field(item, "text"))) is { } text)
                {
                    json.WriteString("text", text);
                    if (Text(item, "font") is { Length: > 0 and <= 256 } font) json.WriteString("font", font);
                    foreach (string key in (ReadOnlySpan<string>)["limitwidth", "limitrows", "limituseellipsis"])
                        if (!Empty(Field(item, key))) json.WriteBoolean(key, Enabled(item, key));
                }
                foreach (string key in (ReadOnlySpan<string>)["horizontalalign", "verticalalign", "alignment"])
                {
                    if (Text(item, key) is { Length: > 0 } label) json.WriteString(key, label);
                    else if (key == "alignment" ? !Empty(Field(item, "image")) : !Empty(Field(item, "text")))
                        json.WriteString(key, "center");
                }
                foreach (string key in (ReadOnlySpan<string>)["pointsize", "maxwidth", "maxrows", "brightness"])
                    if (!Empty(Field(item, key))) json.WriteNumber(key, Number(Field(item, key)));
                // A disabled camera zeroes the draw offset, not the layer's
                // declared depth. Hidden controllers can also query this field.
                var depth = _parallax != null && output != null ? output.ParallaxDepth : ReadDepth(item);
                WriteValue("parallaxDepth", WallpaperScript.Value.Vector(depth));
                if (!Empty(Field(item, "perspective"))) json.WriteBoolean("perspective", Enabled(item, "perspective"));
                else if (Text(item, "model").Length != 0) json.WriteBoolean("perspective", _cameraTrack != null);
                // Object fields are in local space. Draw dimensions already
                // include parent scale, mirroring and any attached transform.
                if (output is { Particle: null, Text: null, Source: WallpaperLayerSource.Image })
                    WriteValue("size", WallpaperScript.Value.Vector(ImageSize(item, output.Pixels)));
                else if (output == null && TemplateSize(item) is { } local)
                    WriteValue("size", WallpaperScript.Value.Vector(local));
                else
                {
                    var size = WallpaperScript.InitialFor(Field(item, "size"), WallpaperField.Origin);
                    if (size.Valid && size.Size >= 2) WriteValue("size", size with { Size = 2 });
                    else if (output != null) WriteValue("size", new(output.Width, output.Height, Size: 2));
                }
                json.WriteEndObject();
                json.WriteStartArray("effects");
                var effects = Field(item, "effects");
                if (effects.ValueKind == JsonValueKind.Array)
                {
                    int index = 0;
                    foreach (var fx in effects.EnumerateArray())
                    {
                        locations[fx] = (index, 0);
                        json.WriteStartObject();
                        json.WriteString("name", Text(fx, "name"));
                        if (WallpaperScriptLayers.Id(fx) is { } effectId) json.WriteNumber("id", effectId);
                        json.WriteBoolean("visible", Value(Field(fx, "visible")).ValueKind != JsonValueKind.False);
                        json.WriteStartArray("materials");
                        int pass = 0;
                        if (operations.TryGetValue(fx, out var declared) && declared.Length > 0)
                        {
                            foreach (var op in declared)
                                if (op.Kind == WallpaperOperationKind.Draw)
                                    WriteMaterial(op.Override, Text(op.Declaration, "material"),
                                        op.Material?.Passes is [var first, ..] ? first.Data : default);
                        }
                        else if (Field(fx, "passes") is { ValueKind: JsonValueKind.Array } passes)
                            foreach (var step in passes.EnumerateArray()) WriteMaterial(step, Text(step, "name"));
                        if (pass == 0) { json.WriteStartObject(); json.WriteEndObject(); }
                        json.WriteEndArray();
                        json.WriteEndObject();
                        index++;

                        void WriteMaterial(JsonElement step, string name, JsonElement settings = default)
                        {
                            json.WriteStartObject();
                            json.WriteString("name", name);
                            if (!Empty(settings))
                            {
                                json.WriteStartObject("settings");
                                foreach (string key in (ReadOnlySpan<string>)["blending", "colorwrite", "depthtest", "depthwrite", "cullmode"])
                                {
                                    var label = Text(step, key);
                                    if (label.Length == 0) label = Text(settings, key);
                                    if (label.Length is > 0 and <= 32) json.WriteString(key, label);
                                }
                                json.WriteEndObject();
                            }
                            json.WriteStartObject("fields");
                            if (Field(step, "constantshadervalues") is { ValueKind: JsonValueKind.Object } values)
                                foreach (var value in values.EnumerateObject())
                                {
                                    if (value.Value.ValueKind == JsonValueKind.Object)
                                        locations[value.Value] = (index, pass);
                                    var initial = WallpaperScript.InitialFor(value.Value, WallpaperField.Material);
                                    if (initial.Valid) WriteValue(value.Name, initial);
                                }
                            json.WriteEndObject();
                            json.WriteEndObject();
                            pass++;
                            Check();
                        }
                    }
                }
                json.WriteEndArray();
                json.WriteEndObject();
                Check();
            }
            json.WriteEndArray();
            ProjectTopology(json, programs[0], layers);
            json.WriteStartArray("bindings");
            foreach (var program in programs)
            {
                cancellation.ThrowIfCancellationRequested();
                int layer = -1;
                if (!_declarations.TryGetValue(program, out var info) ||
                    program.Field != WallpaperField.General && !layers.TryGetValue(info.Owner, out layer))
                    throw new InvalidDataException();
                var prop = info.Property;
                json.WriteStartObject();
                json.WriteNumber("layer", layer);
                if (program.ClickTarget && program.HitRegion != null) json.WriteBoolean("clickTarget", true);
                if (info.MeshPart >= 0) json.WriteNumber("meshPart", info.MeshPart);
                if (program.CameraChannel >= 0) json.WriteNumber("cameraChannel", program.CameraChannel);
                if (program.VideoDuration > 0) json.WriteNumber("videoDuration", program.VideoDuration);
                if (program.AnimationBank != null) json.WriteBoolean("animationSlot", true);
                if (program.Field == WallpaperField.ParticlePlayback)
                    json.WriteBoolean("playback", true);
                if (program.Field == WallpaperField.TextureAnimation &&
                    WallpaperScriptLayers.Id(info.Owner) is int textureId &&
                    (renderedById.GetValueOrDefault(textureId)?.Pixels.Atlas ??
                        _controllerAtlases.GetValueOrDefault(program)) is { } atlas)
                {
                    json.WriteStartArray("atlas");
                    foreach (ref readonly var frame in atlas.Timeline) json.WriteNumberValue(frame.End);
                    json.WriteEndArray();
                }
                if (program.Field is WallpaperField.ParticleSize or WallpaperField.ParticleCount
                    or WallpaperField.ParticleColor or WallpaperField.ParticleBrightness ||
                    program.Field is WallpaperField.Alpha or WallpaperField.Rate &&
                        Text(info.Owner, "particle").Length != 0 ||
                    program.HostOnly && info.Key is "size" or "count" or "colorn" or "brightness" &&
                        Field(Field(info.Owner, "instanceoverride"), info.Key).Equals(prop))
                    json.WriteBoolean("override", true);
                if (program.AnimationIndex >= 0 && info.Key != "visible")
                    json.WriteNumber("clipTarget", program.AnimationIndex);
                else if (program.AnimationIndex >= 0)
                {
                    var clip = Field(info.Owner, "animationlayers")[program.AnimationIndex];
                    json.WriteNumber("clip", program.AnimationIndex);
                    json.WriteString("clipName", Text(clip, "name"));
                    json.WriteBoolean("additive", Enabled(clip, "additive"));
                    var id = Number(Field(clip, "animation"), -1);
                    if (RigFor(info.Owner) is { } rig &&
                        Array.Find(rig.Clips, c => c.Id == id) is { } sequence)
                    {
                        json.WriteNumber("fps", sequence.Fps);
                        json.WriteNumber("duration", sequence.Duration);
                        json.WriteBoolean("loop", sequence.Mode is "loop" or "mirror");
                        json.WriteBoolean("mirror", sequence.Mode == "mirror");
                        json.WriteBoolean("paused", Enabled(clip, "startpaused"));
                    }
                    else program.HostOnly = true;
                }
                (int Effect, int Pass) location = default;
                bool material = !Empty(info.Effect) && locations.TryGetValue(info.Effect, out location);
                if (!material || info.Material < 0 && locations.ContainsKey(prop))
                    material = locations.TryGetValue(prop, out location);
                json.WriteNumber("effect", material ? location.Effect : -1);
                int passIndex = info.Material < 0 ? location.Pass : info.Material;
                json.WriteNumber("pass", material && program.Field != WallpaperField.Visible ? passIndex : -1);
                json.WriteBoolean("hostOnly", program.HostOnly);
                json.WriteString("key", info.Key);
                if (info.Alias != null) json.WriteString("alias", info.Alias);
                int width = program.Field == WallpaperField.Visible || info.Boolean ? 0 : program.Initial.Size;
                json.WriteNumber("width", width);
                WriteValue("value", program.Initial);
                if (_cloneFactories?.GetValueOrDefault(program.Index) is { } factory)
                {
                    json.WriteBoolean("cloneFactory", true);
                    json.WriteString("source", factory);
                }
                else if (Field(prop, "script") is { ValueKind: JsonValueKind.String } source)
                    json.WriteString("source", source.GetString());
                if (Field(prop, "scriptproperties") is { ValueKind: JsonValueKind.Object } options)
                {
                    json.WritePropertyName("options");
                    options.WriteTo(json);
                }
                if (info.Tracks != null && Array.Find(info.Tracks, static t => t != null) is { } timeline)
                {
                    if (program.ExternalLayerTrack && !info.Paused && !HasMarkers(prop) &&
                        (program.Field is WallpaperField.Origin or WallpaperField.Angles or WallpaperField.Scale ||
                         info.Key is "fov" or "zoom"))
                        json.WriteBoolean("localPose", true);
                    var optionsNode = Field(Field(prop, "animation"), "options");
                    json.WriteString("name", Text(optionsNode, "name"));
                    json.WriteNumber("duration", timeline.Duration.TotalSeconds);
                    json.WriteNumber("fps", Number(Field(optionsNode, "fps"), 30));
                    json.WriteBoolean("paused", info.Paused);
                    json.WriteBoolean("loop", timeline.Loop);
                    json.WriteBoolean("mirror", timeline.AutoReverse);
                    if (HasMarkers(prop) && markerSources.Add((info.Owner, prop)))
                        WriteMarkers(json, optionsNode, layer, info.Owner);
                    json.WriteStartArray("tracks");
                    foreach (var track in info.Tracks)
                    {
                        if (track == null) { json.WriteNullValue(); continue; }
                        if (track.Fps > 0)
                        {
                            json.WriteStartObject();
                            json.WriteNumber("fps", track.Fps);
                            json.WriteBoolean("opacity", track.ClampOpacity);
                            json.WriteStartArray("keys");
                            foreach (ref readonly var key in track.Frames.AsSpan())
                            {
                                json.WriteNumberValue(key.Frame);
                                json.WriteNumberValue(key.Value);
                                json.WriteNumberValue(key.Back.X);
                                json.WriteNumberValue(key.Back.Y);
                                json.WriteNumberValue(key.Front.X);
                                json.WriteNumberValue(key.Front.Y);
                                json.WriteBooleanValue(key.Step);
                            }
                            json.WriteEndArray();
                            json.WriteEndObject();
                            continue;
                        }
                        json.WriteStartArray();
                        foreach (var key in track.Frames)
                        {
                            json.WriteNumberValue(key.Time.TotalSeconds);
                            json.WriteNumberValue(key.Value);
                        }
                        json.WriteEndArray();
                    }
                    json.WriteEndArray();
                }
                json.WriteEndObject();
                Check();
            }
            json.WriteEndArray();
            json.WriteEndObject();
            json.Flush();
            Check();
            programs[0].PoseSources = [.. poses];
            return stream.ToArray();

            void Check()
            {
                if (json.BytesCommitted + json.BytesPending > WallpaperScriptSession.PayloadLimit)
                    throw new InvalidDataException();
            }

            void WriteJoints(string key, WallpaperJoint[] joints)
            {
                json.WriteStartArray(key);
                foreach (var joint in joints)
                {
                    json.WriteStartObject();
                    json.WriteString("name", joint.Name);
                    json.WriteNumber("parent", joint.Parent);
                    Matrix("local", joint.Local);
                    Matrix("model", joint.Model);
                    json.WriteEndObject();
                }
                json.WriteEndArray();

                void Matrix(string name, Matrix3x2 m)
                {
                    json.WriteStartArray(name);
                    json.WriteNumberValue(m.M11);
                    json.WriteNumberValue(m.M12);
                    json.WriteNumberValue(m.M21);
                    json.WriteNumberValue(m.M22);
                    json.WriteNumberValue(m.M31);
                    json.WriteNumberValue(m.M32);
                    json.WriteEndArray();
                }
            }

            void WriteValue(string key, WallpaperScript.Value v)
            {
                if (v.Size < 0)
                {
                    Span<char> text = stackalloc char[v.TextLength];
                    for (int i = 0; i < text.Length; i++) text[i] = v.Character(i);
                    json.WriteString(key, text);
                }
                else if (v.Size == 1) json.WriteNumber(key, v.X);
                else
                {
                    json.WriteStartArray(key);
                    for (int i = 0; i < v.Size; i++) json.WriteNumberValue(v.At(i));
                    json.WriteEndArray();
                }
            }
        }
    }
}
