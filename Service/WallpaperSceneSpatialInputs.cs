using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal enum WallpaperSpatialField
{
    Perspective, Color, Intensity, Radius, Exponent, InnerCone, OuterCone, TubeEnd,
    Alpha, Brightness, Metallic, Roughness, Light, Reflectivity, AlphaCutoff, UvScrollSpeed,
    SpecularTint, TintFront, TintBack, TintPigmentation, TintExponent, EmissiveColor,
    EmissiveBrightness, RimAmount, RimExponent, CastShadow, LightSourceSize, Cascade0, Cascade1, Cascade2,
    CastVolume, VolumeDensity, VolumeScattering, VolumeExponent, VolumeDistance, UseCookie
}

internal sealed record WallpaperSpatialInput(WallpaperSpatialField Field, WallpaperScript.Value Initial,
    WallpaperScript? Program, WallpaperAnimation?[]? Tracks)
{
    internal Vector4 Read(WallpaperScriptPlayer? scripts, double seconds)
    {
        var value = Initial;
        if (Program is { Index: >= 0 } program && scripts != null &&
            (program.HasLocalPlan && program.Cost > 0 || scripts.HasResult(program)))
            value = scripts[program];
        else if (Tracks != null)
        {
            return new((float)(Tracks[0]?.Sample(seconds) ?? value.X),
                (float)(Tracks.Length > 1 ? Tracks[1]?.Sample(seconds) ?? value.Y : value.Y),
                (float)(Tracks.Length > 2 ? Tracks[2]?.Sample(seconds) ?? value.Z : value.Z), 0);
        }
        return new((float)value.X, (float)value.Y, (float)value.Z, (float)value.W);
    }
}

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private int _meshScriptCount;
        private readonly Dictionary<int, List<(int Index, JsonElement Properties)>> _modelProperties = [];
        private static readonly string[] SpatialKeys =
            ["perspective", "intensity", "radius", "exponent", "innercone", "outercone", "controlpoint",
             "lightsourcesize", "cascadedistance0", "cascadedistance1", "cascadedistance2", "castvolumetrics",
             "density", "volumetricsscattering", "volumetricsexponent", "distance"];
        private readonly HashSet<string> _spatialWrites = new(StringComparer.Ordinal);

        // The editor exposes castshadow as a declaration, but does not
        // advertise a general script accessor. Bind only explicit tracks or
        // scripts on that declaration, never infer writes on unrelated layers.
        private WallpaperSpatialInput? ShadowInput(JsonElement item, bool initial, List<WallpaperScript> programs) =>
            SpatialInput(Field(item, "castshadow"), "castshadow", WallpaperSpatialField.CastShadow,
                new(initial ? 1 : 0), programs, writes: false);

        private void BindLight(JsonElement item, WallpaperLight light, List<WallpaperScript> programs)
        {
            _scriptOwner = item;
            List<WallpaperSpatialInput> inputs = [];
            Add("color", WallpaperSpatialField.Color, new(light.Color.X, light.Color.Y, light.Color.Z, Size: 3));
            Add("intensity", WallpaperSpatialField.Intensity, new(light.Intensity));
            Add("radius", WallpaperSpatialField.Radius, new(light.Radius));
            Add("exponent", WallpaperSpatialField.Exponent, new(light.Exponent));
            if (light.Kind == WallpaperLightKind.Spot)
            {
                Add("innercone", WallpaperSpatialField.InnerCone, new(Math.Acos(light.InnerCone) * 180 / Math.PI));
                Add("outercone", WallpaperSpatialField.OuterCone, new(Math.Acos(light.OuterCone) * 180 / Math.PI));
            }
            if (light.Kind == WallpaperLightKind.Tube)
                Add("controlpoint", WallpaperSpatialField.TubeEnd,
                    new(light.TubeEnd.X, light.TubeEnd.Y, light.TubeEnd.Z, Size: 3));
            if (light.Kind == WallpaperLightKind.Directional)
            {
                Add("cascadedistance0", WallpaperSpatialField.Cascade0, new(light.Cascades.X));
                Add("cascadedistance1", WallpaperSpatialField.Cascade1, new(light.Cascades.Y));
                Add("cascadedistance2", WallpaperSpatialField.Cascade2, new(light.Cascades.Z));
            }
            if (light.Kind == WallpaperLightKind.Point && !light.LegacyPoint)
                Add("lightsourcesize", WallpaperSpatialField.LightSourceSize, new(light.SourceSize));
            if (light.Kind != WallpaperLightKind.Tube && !light.LegacyPoint)
                light.ShadowInput = ShadowInput(item, light.CastShadow, programs);
            if (light.Cookie != null)
                Add("usecookie", WallpaperSpatialField.UseCookie, new(light.UseCookie ? 1 : 0));
            if (light.Volume is { } volume)
            {
                Add("castvolumetrics", WallpaperSpatialField.CastVolume, new(volume.Enabled ? 1 : 0));
                Add("density", WallpaperSpatialField.VolumeDensity, new(volume.Density));
                Add("volumetricsscattering", WallpaperSpatialField.VolumeScattering, new(volume.Scattering));
                if (light.Kind == WallpaperLightKind.Directional)
                    Add("distance", WallpaperSpatialField.VolumeDistance, new(volume.Distance));
                else Add("volumetricsexponent", WallpaperSpatialField.VolumeExponent, new(volume.Exponent));
            }
            light.Inputs = [.. inputs];

            void Add(string name, WallpaperSpatialField field, WallpaperScript.Value initial)
            {
                var property = Field(item, name);
                bool writes = field == WallpaperSpatialField.Color
                    ? NeedsWriteSlot(item, property, WallpaperField.Color) : _spatialWrites.Contains(name);
                var input = SpatialInput(property, name, field, initial, programs, writes);
                if (input != null) inputs.Add(input);
            }
        }

        private void BindModel(JsonElement item, WallpaperMesh mesh, List<WallpaperScript> programs)
        {
            _scriptOwner = item;
            if (Array.Exists(mesh.Parts, static part => part.Material.ShadowCaster))
                mesh.ShadowInput = ShadowInput(item, mesh.CastShadow, programs);
            mesh.PerspectiveInput = SpatialInput(Field(item, "perspective"), "perspective",
                WallpaperSpatialField.Perspective, new(mesh.Perspective ? 1 : 0), programs, _spatialWrites.Contains("perspective"));
            for (int i = 0; i < mesh.Parts.Length; i++)
            {
                var material = mesh.Parts[i].Material;
                var values = Field(material.Declaration, "constantshadervalues");
                if (material.Program != null)
                {
                    BindTranslatedMaterial(mesh, i, material, values, programs);
                    continue;
                }
                if (material.ProgramPath != null || values.ValueKind != JsonValueKind.Object)
                    continue;
                List<WallpaperSpatialInput>? inputs = null;
                foreach (var parameter in values.EnumerateObject())
                {
                    var property = parameter.Value;
                    string label = MeshLabel(parameter.Name);
                    bool writes = WritesMaterial(parameter.Name, label);
                    if (property.ValueKind != JsonValueKind.Object && !writes) continue;
                    if (!MeshConstant(material.Declaration, label).Equals(property)) continue;
                    WallpaperSpatialField? field = label.ToLowerInvariant() switch
                    {
                        "color" => WallpaperSpatialField.Color,
                        "alpha" => WallpaperSpatialField.Alpha,
                        "brightness" => WallpaperSpatialField.Brightness,
                        "metallic" or "metal" => WallpaperSpatialField.Metallic,
                        "roughness" or "rough" => WallpaperSpatialField.Roughness,
                        "light" => WallpaperSpatialField.Light,
                        "reflectivity" => WallpaperSpatialField.Reflectivity,
                        "alphatest" => WallpaperSpatialField.AlphaCutoff,
                        "speculartint" => WallpaperSpatialField.SpecularTint,
                        "tintfront" => WallpaperSpatialField.TintFront,
                        "tintback" => WallpaperSpatialField.TintBack,
                        "tintpigmentation" => WallpaperSpatialField.TintPigmentation,
                        "tintwexponent" or "tintexponent" => WallpaperSpatialField.TintExponent,
                        "emissivecolor" => WallpaperSpatialField.EmissiveColor,
                        "emissivebrightness" => WallpaperSpatialField.EmissiveBrightness,
                        "rimamount" => WallpaperSpatialField.RimAmount,
                        "rimexponent" => WallpaperSpatialField.RimExponent,
                        "uvscrollspeed" => WallpaperSpatialField.UvScrollSpeed,
                        _ => null
                    };
                    if (field == null) continue;
                    var value = WallpaperScript.InitialFor(property, WallpaperField.Material);
                    int width = field is WallpaperSpatialField.Color or WallpaperSpatialField.SpecularTint or
                        WallpaperSpatialField.TintFront or WallpaperSpatialField.TintBack or
                        WallpaperSpatialField.EmissiveColor ? 3 : field == WallpaperSpatialField.UvScrollSpeed ? 2 : 1;
                    if (!value.Valid || value.Size != width) continue;
                    var input = SpatialInput(property, parameter.Name, field.Value, value, programs, writes, i);
                    if (input != null) (inputs ??= []).Add(input);
                }
                if (inputs == null) continue;
                material.Inputs = [.. inputs];
                if (!inputs.Exists(static input => input.Program != null)) continue;
                DeclareModelMaterial(mesh.Order, i, values);
            }
        }

        private void DeclareModelMaterial(int order, int index, JsonElement values)
        {
            if (!_modelProperties.TryGetValue(order, out var properties))
                _modelProperties.Add(order, properties = []);
            properties.Add((index, values));
        }

        private void BindTranslatedMaterial(WallpaperMesh mesh, int part, WallpaperMeshMaterial material,
            JsonElement values, List<WallpaperScript> programs)
        {
            var program = material.Program!;
            var shader = program.Bindings;
            List<WallpaperMaterialBinding>? bindings = null;
            foreach (var (slot, width, key, property) in material.Parameters)
            {
                string label = MeshLabel(key);
                var animation = Field(property, "animation");
                bool scripted = Field(property, "script").ValueKind == JsonValueKind.String;
                if (!scripted && Empty(animation) && !WritesMaterial(key, label)) continue;
                var initial = shader.Constants[slot];
                // A shared uniform declared in both stages occupies two constant
                // slots but still runs just one script and one animation clock.
                if (bindings?.Find(item => item.Name == key) is { Width: > 0 } existing)
                {
                    if (existing.Width == width && shader.Constants[existing.Slot] == initial)
                        bindings.Add(existing with { Slot = slot });
                    else _limitations |= WallpaperSceneLimitations.Material;
                    continue;
                }
                var tracks = Empty(animation) ? null : ReadScriptTracks(property, WallpaperField.Material,
                    new(initial.X, initial.Y, initial.Z, initial.W, width));
                bool paused = Enabled(Field(animation, "options"), "startpaused");
                var script = BindMaterial(property, key, label, initial, width, tracks, paused);
                if (script != null)
                {
                    _declarations[script] = _declarations[script] with { MeshPart = part, Alias = label };
                    programs.Add(script);
                }
                else if (scripted || paused && tracks == null) _limitations |= WallpaperSceneLimitations.Material;
                (bindings ??= []).Add(new(slot, width, key, tracks, script));
            }
            if (bindings == null) return;
            if (bindings.Exists(static input => input.Script != null)) DeclareModelMaterial(mesh.Order, part, values);
            var bound = program with { Bindings = shader with { Bindings = [.. bindings] } };
            mesh.Parts[part] = mesh.Parts[part] with { Material = material with { Program = bound } };
        }

        private WallpaperSpatialInput? SpatialInput(JsonElement property, string key, WallpaperSpatialField field,
            WallpaperScript.Value initial, List<WallpaperScript> programs, bool writes, int material = -1)
        {
            bool script = Field(property, "script").ValueKind == JsonValueKind.String;
            bool paused = Enabled(Field(Field(property, "animation"), "options"), "startpaused");
            var tracks = Empty(Field(property, "animation")) ? null : ReadScriptTracks(property, WallpaperField.Material, initial);
            WallpaperScript? program = null;
            if (script || writes || tracks != null && _sceneHasScripts && WantsTrack(property, key))
            {
                program = Bind(property, WallpaperField.Material, tracks?[0], paused, key, initial, tracks: tracks);
                if (program != null)
                {
                    _declarations[program] = _declarations[program] with
                    {
                        MeshPart = material, Boolean = field is WallpaperSpatialField.Perspective or
                            WallpaperSpatialField.CastShadow or WallpaperSpatialField.CastVolume or WallpaperSpatialField.UseCookie,
                        Alias = material >= 0 ? MeshLabel(key) : null
                    };
                    programs.Add(program);
                }
            }
            return program == null && tracks == null ? null : new(field, initial, program, tracks);
        }
    }
}
