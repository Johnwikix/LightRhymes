using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private readonly Dictionary<string, WallpaperParticleMap> _particleChannels = new(StringComparer.OrdinalIgnoreCase);
        private int _remainingParticleTextures = 64;

        private readonly record struct ParticleMaterial(WallpaperPixels Pixels, WallpaperParticleMap Map,
            bool Additive, float Brightness);

        private ParticleMaterial ReadParticleMaterial(string name)
        {
            using var document = assets.ReadJson(name) ?? throw new InvalidDataException();
            var passes = Field(document.RootElement, "passes");
            if (passes.ValueKind != JsonValueKind.Array || passes.GetArrayLength() != 1)
                throw new NotSupportedException();
            var pass = passes[0];
            var blend = Text(pass, "blending");
            if (Text(pass, "shader") != "genericparticle" || blend is not ("additive" or "translucent") ||
                Text(pass, "cullmode") is not ("" or "nocull") || Text(pass, "depthtest") != "disabled" ||
                Text(pass, "depthwrite") != "disabled") throw new NotSupportedException();
            var combos = Field(pass, "combos");
            if (combos.ValueKind == JsonValueKind.Object)
            {
                foreach (var pair in combos.EnumerateObject())
                    if (!pair.NameEquals("REFRACT") || Number(pair.Value, double.NaN) != 0)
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
            var textures = Field(pass, "textures");
            if (textures.ValueKind != JsonValueKind.Array || textures.GetArrayLength() is < 1 or > 2 ||
                textures[0].ValueKind != JsonValueKind.String) throw new NotSupportedException();

            string key = WallpaperScenePackage.Normalize(textures[0].GetString()!);
            string path = "materials/" + key + ".tex";
            var pixels = ParticlePixels(path, key);
            return new(pixels, _particleChannels[path], blend == "additive", brightness);
        }

        private WallpaperPixels ParticlePixels(string path, string key)
        {
            // Preserve project-local overrides, including failures. A malformed project texture
            // must not silently resolve to a different image with the same name in the installation.
            if (_particleChannels.ContainsKey(path))
                return _textures[path] ?? throw new InvalidDataException();
            if (_remainingPixels <= 0 || _remainingParticleTextures <= 0 || _textures.Count >= 1024)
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
            var pixels = existing ?? WallpaperTexture.Decode(bytes, Math.Min(_remainingPixels, 4 * 1024 * 1024), cancellation);
            if (pixels.Stream != null || pixels.Encoded && map != WallpaperParticleMap.Rgba)
                throw new NotSupportedException();
            if (!shared) _remainingPixels -= checked(pixels.Width * pixels.Height);
            _particleChannels.Add(path, map);
            return _textures[path] = pixels;
        }
    }
}
