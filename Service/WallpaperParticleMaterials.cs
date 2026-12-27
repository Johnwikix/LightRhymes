using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private readonly Dictionary<string, WallpaperParticleMap> _particleChannels = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (WallpaperPixels? Pixels, int Format)> _straightMaps = new(StringComparer.OrdinalIgnoreCase);
        private int _remainingParticleTextures = 64;

        private readonly record struct ParticleMaterial(WallpaperPixels Pixels, WallpaperParticleMap Map,
            bool Additive, float Brightness, bool DepthTest, bool DepthWrite, bool Refract, float Amount,
            WallpaperPixels? Normal, int NormalFormat, bool CullBack, ParticlePalette? Palette = null);

        private ParticleMaterial ReadParticleMaterial(string name)
        {
            using var document = assets.ReadJson(name) ?? throw new InvalidDataException();
            var passes = Field(document.RootElement, "passes");
            if (passes.ValueKind != JsonValueKind.Array || passes.GetArrayLength() != 1)
                throw new NotSupportedException();
            var pass = passes[0];
            var blend = Text(pass, "blending");
            if (Number(Field(Field(pass, "combos"), "USERCOLORBLEND")) == 1)
                return ReadPaletteMaterial(pass, blend);
            if (Text(pass, "shader") != "genericparticle" || blend is not ("additive" or "translucent") ||
                Text(pass, "cullmode") is not ("" or "nocull" or "normal") ||
                !Empty(Field(pass, "depthtest")) && Text(pass, "depthtest") is not ("disabled" or "enabled") ||
                !Empty(Field(pass, "depthwrite")) && Text(pass, "depthwrite") is not ("disabled" or "enabled"))
                throw new NotSupportedException();
            var combos = Field(pass, "combos");
            if (combos.ValueKind == JsonValueKind.Object)
            {
                foreach (var pair in combos.EnumerateObject())
                    if (pair.Name is not ("REFRACT" or "NORMALMAP") || Number(pair.Value, double.NaN) is not (0 or 1))
                        throw new NotSupportedException();
            }
            else if (!Empty(combos)) throw new NotSupportedException();
            var constants = Field(pass, "constantshadervalues");
            if (constants.ValueKind == JsonValueKind.Object)
            {
                foreach (var pair in constants.EnumerateObject())
                    if (pair.Name is not ("ui_editor_properties_overbright" or "ui_editor_properties_refract_amount"))
                        throw new NotSupportedException();
            }
            else if (!Empty(constants)) throw new NotSupportedException();
            var brightness = Scalar(constants, "ui_editor_properties_overbright", 1, 0, 5);
            bool refract = Number(Field(combos, "REFRACT")) == 1;
            float amount = Scalar(constants, "ui_editor_properties_refract_amount", .05f, -4, 4);
            var textures = Field(pass, "textures");
            if (textures.ValueKind != JsonValueKind.Array || textures.GetArrayLength() is < 1 or > 2 ||
                textures[0].ValueKind != JsonValueKind.String) throw new NotSupportedException();

            string key = WallpaperScenePackage.Normalize(textures[0].GetString()!);
            string path = "materials/" + key + ".tex";
            var pixels = ParticlePixels(path, key);
            WallpaperPixels? normal = null;
            int format = 8;
            if (refract && Number(Field(combos, "NORMALMAP"), 1) == 1 && textures.GetArrayLength() == 2 &&
                !Empty(textures[1]))
            {
                if (textures[1].ValueKind != JsonValueKind.String) throw new InvalidDataException();
                (normal, format) = ReadStraightMap(WallpaperScenePackage.Normalize(textures[1].GetString()!));
                if (format == 9) throw new NotSupportedException();
            }
            return new(pixels, _particleChannels[path], blend == "additive", brightness,
                Text(pass, "depthtest") != "disabled", Text(pass, "depthwrite") != "disabled",
                refract, amount, normal, format, Text(pass, "cullmode") == "normal");
        }

        // Older sprite materials use a red-channel distance map and two user
        // colours. Match the declared interface, never a project or shader path.
        private ParticleMaterial ReadPaletteMaterial(JsonElement pass, string blend)
        {
            var combos = Field(pass, "combos");
            var textures = Field(pass, "textures");
            var users = Field(pass, "usershadervalues");
            if (blend != "additive" || Text(pass, "cullmode") != "nocull" ||
                !Empty(Field(pass, "depthtest")) && Text(pass, "depthtest") != "disabled" ||
                Text(pass, "depthwrite") != "disabled" || !Empty(Field(pass, "constantshadervalues")) ||
                textures.ValueKind != JsonValueKind.Array || textures.GetArrayLength() != 1 ||
                textures[0].ValueKind != JsonValueKind.String || users.ValueKind != JsonValueKind.Object)
                throw new NotSupportedException();
            foreach (var option in combos.EnumerateObject())
                if (option.Name is not ("USERCOLORBLEND" or "WORLDBLUR") || Number(option.Value, -1) is not (0 or 1))
                    throw new NotSupportedException();

            Vector3? first = null, second = null;
            foreach (var mapping in users.EnumerateObject())
            {
                if (mapping.Value.ValueKind != JsonValueKind.String) throw new NotSupportedException();
                var property = Field(_defaults, mapping.Name);
                if (Text(property, "type") != "color" || Empty(Field(property, "value")))
                    throw new NotSupportedException();
                properties.Plan?.StaticKeys.Add(mapping.Name);
                var color = ParticleColor(property, "value", 1);
                switch (mapping.Value.GetString())
                {
                    case "color1" when first == null: first = color; break;
                    case "color2" when second == null: second = color; break;
                    default: throw new NotSupportedException();
                }
            }
            string shader = WallpaperScenePackage.Normalize(Text(pass, "shader"));
            if (!first.HasValue || !second.HasValue || !PaletteStage(shader, false) || !PaletteStage(shader, true))
                throw new NotSupportedException();
            var (pixels, _) = ReadStraightMap(WallpaperScenePackage.Normalize(textures[0].GetString()!));
            if (pixels.Atlas != null) throw new NotSupportedException();
            return new(pixels, WallpaperParticleMap.Coverage, true, 1, false, false, false, 0, null, 0, false,
                new(first.Value, second.Value, Number(Field(combos, "WORLDBLUR")) == 1));
        }

        private bool PaletteStage(string shader, bool fragment)
        {
            var data = assets.ReadShader("shaders/" + shader + (fragment ? ".frag" : ".vert"), "");
            if (data is not { Length: > 0 and <= 32768 } || !Contract(data, "", fragment, particle: true))
                return false;
            bool blur = false, color = false, depth = false, smooth = false;
            bool first = false, second = false, mix = false, distance = false;
            foreach (var line in Encoding.ASCII.GetString(data).Split('\n'))
            {
                int comment = line.IndexOf("//", StringComparison.Ordinal);
                var code = (comment < 0 ? line : line[..comment]).Trim();
                if (code.StartsWith("uniform ", StringComparison.Ordinal))
                {
                    if (fragment && code == "uniform sampler2D g_Texture0;") continue;
                    if (fragment) return false;
                    switch (code)
                    {
                        case "uniform lowp vec3 g_Color1;" or "uniform vec3 g_Color1;": first = true; break;
                        case "uniform lowp vec3 g_Color2;" or "uniform vec3 g_Color2;": second = true; break;
                        case "uniform mat4 g_ModelMatrix;": break;
                        default: return false;
                    }
                }
                blur |= code == "varying float v_Blur;";
                color |= code == "varying vec4 v_Color;";
                depth |= code == "#if WORLDBLUR";
                smooth |= code.Contains("smoothstep(", StringComparison.Ordinal);
                if (code.Contains("texSample2D(", StringComparison.Ordinal))
                {
                    if (!fragment || distance || !code.Contains("g_Texture0", StringComparison.Ordinal) ||
                        !code.Contains(").r", StringComparison.Ordinal)) return false;
                    distance = true;
                }
                mix |= code.Contains("mix(", StringComparison.Ordinal) && code.Contains("g_Color1", StringComparison.Ordinal) &&
                    code.Contains("g_Color2", StringComparison.Ordinal) && code.Contains(".r", StringComparison.Ordinal);
            }
            return blur && color && depth && smooth && (fragment ? distance : first && second && mix);
        }

        // Both normals and distance fields need straight RGB, including texels
        // with zero alpha. Never reuse a cropped or premultiplied image.
        private (WallpaperPixels, int) ReadStraightMap(string key)
        {
            if (_straightMaps.TryGetValue(key, out var cached))
                return (cached.Pixels ?? throw new InvalidDataException(), cached.Format);
            if (_remainingPixels == 0 || _remainingLogical == 0 || _remainingParticleTextures == 0)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                throw new NotSupportedException();
            }
            _straightMaps.Add(key, default);
            _remainingParticleTextures--;
            var bytes = assets.ReadTexture("materials/" + key + ".tex", 8 * 1024 * 1024) ??
                WallpaperBuiltinTextures.Read(key, cancellation) ?? throw new InvalidDataException();
            if (bytes.Length < 55) throw new InvalidDataException();
            int format = BitConverter.ToInt32(bytes, 18);
            if (format is not (0 or 4 or 6 or 7 or 8 or 9)) throw new NotSupportedException();
            var pixels = WallpaperTexture.Decode(bytes, Math.Min(_remainingLogical, 4 * 1024 * 1024),
                cancellation, straightAlpha: true);
            _remainingLogical -= checked(pixels.Width * pixels.Height);
            if (pixels.Encoded || !ReserveTexture(pixels)) throw new NotSupportedException();
            _straightMaps[key] = (pixels, format);
            return (pixels, format);
        }

        private WallpaperPixels ParticlePixels(string path, string key)
        {
            // Preserve project-local overrides, including failures. A malformed project texture
            // must not silently resolve to a different image with the same name in the installation.
            if (_particleChannels.ContainsKey(path))
                return _textures[path] ?? throw new InvalidDataException();
            if (_remainingPixels <= 0 || _remainingLogical <= 0 || _remainingParticleTextures <= 0 ||
                _textures.Count + _images.Count >= 1024)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                throw new NotSupportedException();
            }

            // An ordinary image can already reference the same TEX. Preserve its channel layout
            // and budget charge. R8/RG88 are interpreted by the particle shader, never rewritten.
            bool shared = _textures.TryGetValue(path, out var existing);
            if (shared && existing == null) throw new InvalidDataException();
            if (!shared) _textures.Add(path, null);
            // Charge missing or invalid maps too. Each distinct miss may consult local Steam libraries.
            _remainingParticleTextures--;
            var bytes = assets.ReadTexture(path, 8 * 1024 * 1024) ??
                WallpaperBuiltinTextures.Read(key, cancellation) ?? throw new InvalidDataException();
            if (bytes.Length < 55 || !bytes.AsSpan().StartsWith("TEXV0005\0TEXI0001\0"u8))
                throw new InvalidDataException();
            var map = BitConverter.ToInt32(bytes, 18) switch
            {
                0 or 4 or 6 or 7 => WallpaperParticleMap.Rgba,
                8 => WallpaperParticleMap.LuminanceAlpha,
                9 => WallpaperParticleMap.Coverage,
                _ => throw new NotSupportedException()
            };
            var pixels = existing ?? WallpaperTexture.Decode(bytes, Math.Min(_remainingLogical, 4 * 1024 * 1024), cancellation);
            if (pixels.Stream != null || pixels.Encoded && map != WallpaperParticleMap.Rgba)
                throw new NotSupportedException();
            if (!shared)
            {
                _remainingLogical -= checked(pixels.Width * pixels.Height);
                if (!ReserveTexture(pixels)) throw new NotSupportedException();
            }
            _particleChannels.Add(path, map);
            return _textures[path] = pixels;
        }
    }
}
