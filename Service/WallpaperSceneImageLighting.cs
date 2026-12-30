using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed record WallpaperImageLighting(WallpaperPixels? Mask, Matrix4x4 World, Vector4 Emissive,
    float Metallic, float Roughness, int Channels, bool Legacy = false,
    WallpaperPixels? ReflectionNormal = null, float Reflectivity = 1);

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private bool LitImageContract(string shader, JsonElement pass, JsonElement textures, JsonElement combos)
        {
            bool reflective = shader == "genericimage3";
            if (Number(Field(combos, "LIGHTING")) != 1 || !Empty(Field(pass, "usertextures")) ||
                !Empty(Field(pass, "usershadervalues"))) return false;
            if (reflective)
            {
                if (Number(Field(combos, "REFLECTION")) != 1 || Number(Field(combos, "VERSION")) != 2 ||
                    textures.GetArrayLength() != 2 || textures[1].ValueKind != JsonValueKind.String) return false;
            }
            else if (textures.GetArrayLength() is not (1 or 3) ||
                textures.GetArrayLength() == 3 &&
                    (textures[1].ValueKind != JsonValueKind.Null || textures[2].ValueKind != JsonValueKind.String))
                return false;
            foreach (var option in combos.EnumerateObject())
                if (option.Name != "LIGHTING" && !(reflective && option.Name == "REFLECTION") &&
                    !(option.Name == "VERSION" && Number(option.Value) == 2))
                    return false;
            var values = Field(pass, "constantshadervalues");
            if (values.ValueKind == JsonValueKind.Object)
            {
                foreach (var value in values.EnumerateObject())
                    if (value.Name is not ("roughness" or "metallic" or "emissivecolor" or "emissivebrightness") &&
                        !(reflective && value.Name == "reflectivity"))
                        return false;
            }
            else if (!Empty(values)) return false;
            if (reflective)
                return InstalledModelShader(shader) && !assets.Contains("shaders/common_pbr.h") &&
                    !assets.Contains("shaders/common_pbr_legacy.h") && !assets.Contains("shaders/common_vertex.h") &&
                    !assets.Contains("shaders/common_blending.h");
            if (shader == "genericimage2")
                return Number(Field(combos, "VERSION")) == 2 && textures.GetArrayLength() == 1 &&
                    InstalledModelShader(shader) && !assets.Contains("shaders/common_pbr.h") &&
                    !assets.Contains("shaders/common_blending.h");
            return InstalledModelShader(shader) && !assets.Contains("shaders/common_pbr_2.h") &&
                !assets.Contains("shaders/common_fragment.h") && !assets.Contains("shaders/common_blending.h");
        }

        // Only spend the remaining shared map budget after the model pass.
        // A missing channel map must not cost the scene its albedo or geometry.
        private void BindImageLighting(List<WallpaperLayer> layers, WallpaperObjectIr[] nodes, WallpaperLight[] lights)
        {
            for (int i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                if (layer.SourceIndex < 0) continue;
                var node = nodes[layer.SourceIndex];
                if (node.Model is not { Lighting: true, Material.Passes: [var stage] }) continue;
                bool legacy = stage.Shader == "genericimage2";
                if (legacy && (lights.Length > 4 || Array.Exists(lights, static light => !light.LegacyPoint)))
                {
                    Report(node, WallpaperSceneLimitations.Material, "Legacy image requires up to four point slots.");
                    continue;
                }
                if (layer.Skin != null || layer.Quad != null || layer.Pixels.Atlas != null ||
                    layer.Pixels.Stream != null || layer.LocalSize == null || Animated(stage.Data))
                {
                    Report(node, WallpaperSceneLimitations.Material, "Image lighting unavailable. Using base texture.");
                    continue;
                }
                var checkpoint = TextureCheckpoint();
                int count = _meshTextureCount;
                int failures = _textureBudgetFailures;
                try
                {
                    var pass = stage.Data;
                    var textures = Field(pass, "textures");
                    var values = Field(pass, "constantshadervalues");
                    var world = WorldPose(node.Instance, out _);
                    if (world == default) throw new InvalidDataException();
                    var emissive = MeshColor(values, "emissivecolor", 1);
                    float brightness = (float)Math.Clamp(Number(Field(values, "emissivebrightness"), 1), 0, 64);
                    float metallic = (float)Math.Clamp(Number(Field(values, "metallic"), legacy ? .5 : 0), 0, 1);
                    float roughness = (float)Math.Clamp(Number(Field(values, "roughness"), legacy ? .5 : .7), 0, 1);
                    float reflectivity = (float)Math.Clamp(Number(Field(values, "reflectivity"), 1), 0, 1);
                    if (layer.Passes.Length > 0 && !(legacy && BindLitSource(node, layer, lights.Length)))
                    {
                        Report(node, WallpaperSceneLimitations.Material, "Unsupported lighting before image effects. Using base texture.");
                        continue;
                    }
                    var mask = textures.GetArrayLength() == 3
                        ? MeshTexture(textures[2].GetString()!, componentMap: true) : null;
                    int channels = (mask?.TextureFlags ?? 0) >> 20 & 15;
                    if (mask != null && (channels == 0 || mask.Channels != 4)) throw new InvalidDataException();
                    WallpaperPixels? normal = null;
                    if (stage.Shader == "genericimage3")
                    {
                        normal = MeshTexture(textures[1].GetString()!);
                        if (normal is not { Channels: 2, TextureFormat: 8 }) throw new InvalidDataException();
                    }
                    layers[i] = layer with
                    {
                        Lighting = new(mask, world, new(emissive, brightness), metallic, roughness, channels, legacy,
                            normal, reflectivity)
                    };
                }
                catch (Exception ex) when (IsDeclarationError(ex))
                {
                    ReleaseTextures(checkpoint);
                    _meshTextureCount = count;
                    Report(node, failures == _textureBudgetFailures ? FailureKind(ex) : WallpaperSceneLimitations.Budget,
                        "Image lighting inputs unavailable. Using base texture.");
                }
            }
        }

        // A single source read can evaluate lighting at the displaced UV before
        // applying the first effect. Do not create an additional full-size FBO
        // or displace any admitted operation. The first draw has fixed bounds.
        private readonly List<WallpaperInstruction[]> _litPrograms = [];

        private bool BindLitSource(WallpaperObjectIr node, WallpaperLayer layer, int lightCount)
        {
            if (!allowDialect || _compilerUnavailable || layer.Source != WallpaperLayerSource.Image ||
                layer.Passes is not [WallpaperDialect { Visibility: null } first, _, ..] ||
                first.Graph is not { Steps: [var step], History: null, Feedback.Length: 0 } ||
                !WallpaperDialectHlsl.CanLightInput(first.Instructions) ||
                !Array.Exists(step.Inputs, static input => input is { Slot: 0, Kind: WallpaperInputKind.Resource, Resource: 0 }) ||
                Array.Exists(step.Inputs, static input => input is { Slot: not 0, Kind: WallpaperInputKind.Resource, Resource: 0 }))
                return false;
            bool known = _litPrograms.Exists(code => code.AsSpan().SequenceEqual(first.Instructions));
            if ((long)layer.Pixels.Width * layer.Pixels.Height * Math.Max(1, lightCount) > SampleLimit ||
                (!known && _dialectPrograms.Count + _litPrograms.Count >= WallpaperDialectHlsl.MaxPrograms) ||
                _dialectAttempts-- <= 0)
            {
                Report(node, WallpaperSceneLimitations.Budget, "Image source lighting exceeds the shader budget.");
                return false;
            }
            if (!known) _litPrograms.Add(first.Instructions);
            try
            {
                var program = WallpaperDialectCompiler.Compile(first.Instructions, first.Constants.Length,
                    first.TextureMask, first.Samples, cancellation, WallpaperDialectStage.LitImage);
                layer.Passes[0] = first with { Program = program, Reservation = null, LitInput = true };
                return true;
            }
            catch (NotSupportedException)
            {
                _compilerUnavailable = true;
                return false;
            }
        }
    }
}
