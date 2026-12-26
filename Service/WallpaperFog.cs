using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

// Range pairs are minimum and maximum. Radius holds the emitter's horizontal and vertical extent.
internal sealed record WallpaperFog(WallpaperPixels Pixels, int Count, double Rate, double StartTime,
    Vector2 Radius, Vector2 Lifetime, Vector2 Size, Vector2 Speed, Vector2 Rotation, Vector2 Alpha,
    Vector3 Color, double FadeIn, double FadeOut);

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private readonly Dictionary<string, WallpaperPixels?> _fogAtlases = new();

        private WallpaperFog? ReadFog(JsonElement item)
        {
            try { return ReadFogPreset(item); }
            catch (NotSupportedException)
            {
                _limitations |= WallpaperSceneLimitations.UnsupportedObject;
                return null;
            }
        }

        private WallpaperFog? ReadFogPreset(JsonElement item)
        {
            string name = Text(item, "particle");
            bool first = name == "particles/presets/fog1.json";
            if (!first && name != "particles/presets/fog2.json") throw new NotSupportedException();
            CheckFields(item, "name", "particle", "origin", "scale", "angles", "parallaxDepth", "visible",
                "instanceoverride", "locktransforms", "parent", "disablepropagation", "solid");

            // Projects often bundle edited versions of a preset. Read the actual descriptors
            // and accept only the emitter, operators and material implemented by this renderer.
            using var document = assets.ReadJson(name) ?? throw new InvalidDataException();
            var root = document.RootElement;
            CheckFields(root, "controlpoint", "emitter", "initializer", "material", "maxcount",
                "operator", "renderer", "starttime");
            var points = Field(root, "controlpoint");
            if (points.ValueKind == JsonValueKind.Array && points.GetArrayLength() <= 8)
            {
                foreach (var point in points.EnumerateArray())
                {
                    CheckFields(point, "flags", "offset");
                    if (FogNumber(point, "flags", 0) != 0 || Vector(point, "offset") != default)
                        throw new NotSupportedException();
                }
            }
            else if (points.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                throw new NotSupportedException();

            var renderer = FogEntry(root, "renderer", "sprite");
            CheckFields(renderer, "name");
            var emitter = FogEntry(root, "emitter", "sphererandom");
            CheckFields(emitter, "name", "origin", "directions", "distancemin", "distancemax", "rate");
            var direction = Vector(emitter, "directions");
            double radius = FogNumber(emitter, "distancemax");
            if (Vector(emitter, "origin") != default || FogNumber(emitter, "distancemin") != 0 ||
                direction.Z != 0 || direction.X is < 0 or > 1 || direction.Y is < 0 or > 1 || radius is < 0 or > 8192)
                throw new NotSupportedException();

            var operators = Field(root, "operator");
            if (operators.ValueKind != JsonValueKind.Array || operators.GetArrayLength() != 2 ||
                Text(operators[0], "name") != "movement" || Text(operators[1], "name") != "alphafade" ||
                Vector(operators[0], "gravity") != default) throw new NotSupportedException();
            CheckFields(operators[0], "name", "gravity");
            CheckFields(operators[1], "name", "fadeintime", "fadeouttime");
            double fadeIn = FogNumber(operators[1], "fadeintime", .5);
            double fadeOut = FogNumber(operators[1], "fadeouttime", .5);
            if (fadeIn != .5 || fadeOut != .5) throw new NotSupportedException();

            var overrides = Field(item, "instanceoverride");
            if (overrides.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                CheckFields(overrides, "rate", "alpha", "size", "speed", "lifetime", "count", "colorn");
            double count = FogNumber(root, "maxcount") * FogNumber(overrides, "count", 1);
            double rate = FogNumber(emitter, "rate") * FogNumber(overrides, "rate", 1);
            double start = FogNumber(root, "starttime");
            if (count == 0 || rate == 0) return null;
            if (!(count is >= 1 and <= 64 && rate is > 0 and <= 32 && start is >= 0 and <= 10))
                throw new NotSupportedException();
            ReadInitializers(root, overrides, out var life, out var size, out var speed, out var rotation, out var alpha);
            var tint = Vector(overrides, "colorn", 1);
            if (tint.X is < 0 or > 1 || tint.Y is < 0 or > 1 || tint.Z is < 0 or > 1)
                throw new NotSupportedException();
            string map = first ? "particle/fog/fog1" : "particle/fog/fog3";
            float brightness = FogMaterial(root, first, map);
            var color = new Vector3((float)tint.X, (float)tint.Y, (float)tint.Z) * brightness;
            var pixels = FogPixels(map, first);
            return new(pixels, (int)count, rate, start, new((float)(radius * direction.X), (float)(radius * direction.Y)),
                life, size, speed, rotation, alpha, color, fadeIn, fadeOut);
        }

        private static void ReadInitializers(JsonElement root, JsonElement overrides, out Vector2 life,
            out Vector2 size, out Vector2 speed, out Vector2 rotation, out Vector2 alpha)
        {
            life = size = speed = rotation = alpha = default;
            var initializers = Field(root, "initializer");
            if (initializers.ValueKind != JsonValueKind.Array || initializers.GetArrayLength() is < 5 or > 6)
                throw new NotSupportedException();
            int seen = 0;
            foreach (var init in initializers.EnumerateArray())
            {
                CheckFields(init, "name", "min", "max");
                switch (Text(init, "name"))
                {
                    case "lifetimerandom":
                        life = FogRange(init, FogNumber(overrides, "lifetime", 1), 60);
                        seen |= 1;
                        break;
                    case "sizerandom":
                        size = FogRange(init, FogNumber(overrides, "size", 1), 16384);
                        seen |= 2;
                        break;
                    case "alpharandom":
                        alpha = FogRange(init, 1, 1);
                        seen |= 4;
                        break;
                    case "rotationrandom":
                        var lo = Vector(init, "min");
                        var hi = Field(init, "max").ValueKind == JsonValueKind.Undefined
                            ? (X: 0d, Y: 0d, Z: Math.Tau) : Vector(init, "max");
                        if (lo.X != 0 || lo.Y != 0 || hi.X != 0 || hi.Y != 0 || lo.Z > hi.Z)
                            throw new NotSupportedException();
                        rotation = new((float)lo.Z, (float)hi.Z);
                        seen |= 8;
                        break;
                    case "colorrandom":
                        if (Vector(init, "min") != (255, 255, 255) || Vector(init, "max", 255) != (255, 255, 255))
                            throw new NotSupportedException();
                        seen |= 16;
                        break;
                    case "velocityrandom":
                        var a = Vector(init, "min");
                        var b = Vector(init, "max");
                        if (a.Y != 0 || a.Z != 0 || b.Y != 0 || b.Z != 0 || a.X > b.X)
                            throw new NotSupportedException();
                        speed = new Vector2((float)a.X, (float)b.X) * (float)FogNumber(overrides, "speed", 1);
                        if (!(speed.X >= -8192 && speed.Y <= 8192 && speed.X <= speed.Y))
                            throw new NotSupportedException();
                        seen |= 32;
                        break;
                    default: throw new NotSupportedException();
                }
            }
            if ((seen & 31) != 31 || BitOperations.PopCount((uint)seen) != initializers.GetArrayLength() ||
                life.X <= 0 || size.X <= 0) throw new NotSupportedException();
        }

        private float FogMaterial(JsonElement root, bool first, string map)
        {
            string name = Text(root, "material");
            if (name != (first ? "materials/presets/fog1.json" : "materials/presets/fog2.json"))
                throw new NotSupportedException();
            using var document = assets.ReadJson(name) ?? throw new InvalidDataException();
            CheckFields(document.RootElement, "passes");
            var passes = Field(document.RootElement, "passes");
            if (passes.ValueKind != JsonValueKind.Array || passes.GetArrayLength() != 1)
                throw new NotSupportedException();
            var pass = passes[0];
            CheckFields(pass, "shader", "textures", "blending", "cullmode", "depthtest", "depthwrite",
                "constantshadervalues", "combos");
            var textures = Field(pass, "textures");
            if (Text(pass, "shader") != "genericparticle" || Text(pass, "blending") != "additive" ||
                Text(pass, "cullmode") != "nocull" || Text(pass, "depthtest") != "disabled" ||
                Text(pass, "depthwrite") != "disabled" || textures.ValueKind != JsonValueKind.Array ||
                textures.GetArrayLength() != 1 || textures[0].ValueKind != JsonValueKind.String ||
                textures[0].GetString() != map) throw new NotSupportedException();
            if (Field(pass, "combos") is { ValueKind: not JsonValueKind.Undefined } combos) CheckFields(combos);
            var constants = Field(pass, "constantshadervalues");
            const string overbright = "ui_editor_properties_overbright";
            if (constants.ValueKind != JsonValueKind.Undefined) CheckFields(constants, overbright);
            double brightness = FogNumber(constants, overbright, 1);
            return brightness is >= 0 and <= 5 ? (float)brightness : throw new NotSupportedException();
        }

        private WallpaperPixels FogPixels(string key, bool first)
        {
            if (_fogAtlases.TryGetValue(key, out var cached)) return cached ?? throw new InvalidDataException();
            _fogAtlases.Add(key, null);
            const int pixels = 1024 * 1024;
            if (_remainingPixels < pixels)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                throw new InvalidDataException();
            }
            var data = assets.ReadTexture("materials/" + key + ".tex", 1024 * 1024)
                ?? WallpaperBuiltinTextures.Read(key, cancellation) ?? throw new InvalidDataException();
            if (data.Length < 55 || !data.AsSpan().StartsWith("TEXV0005\0TEXI0001\0"u8) ||
                BitConverter.ToInt32(data, 18) != (first ? 9 : 8)) throw new InvalidDataException();
            var image = WallpaperTexture.Decode(data, pixels, cancellation);
            if (image.Encoded || image.Width != 1024 || image.Height != 1024 ||
                image.Atlas is not { Width: 128, Height: 128, FrameCount: 64 }) throw new NotSupportedException();
            // genericparticle samples RG88 as luminance/coverage and R8 as white/coverage.
            // Keep the channels separate for interpolation before the additive blend.
            if (first)
                for (int i = 0; i < image.Data.Length; i += 4)
                    image.Data[i + 2] = 255;
            _remainingPixels -= pixels;
            return _fogAtlases[key] = image;
        }

        private static JsonElement FogEntry(JsonElement root, string key, string name)
        {
            var items = Field(root, key);
            if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() != 1 ||
                Text(items[0], "name") != name) throw new NotSupportedException();
            return items[0];
        }

        private static Vector2 FogRange(JsonElement init, double factor, double limit)
        {
            double min = FogNumber(init, "min") * factor;
            double max = FogNumber(init, "max") * factor;
            if (!(min >= 0 && max >= min && max <= limit)) throw new NotSupportedException();
            return new((float)min, (float)max);
        }

        private static double FogNumber(JsonElement obj, string key, double fallback = double.NaN)
        {
            var field = Field(obj, key);
            double value = field.ValueKind == JsonValueKind.Undefined ? fallback : Number(field, double.NaN);
            return double.IsFinite(value) ? value : throw new InvalidDataException();
        }

        private static void CheckFields(JsonElement obj, params ReadOnlySpan<string> allowed)
        {
            if (obj.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
            foreach (var property in obj.EnumerateObject())
            {
                if (property.NameEquals("id") || property.Value.ValueKind == JsonValueKind.Null) continue;
                if (!allowed.Contains(property.Name) || Field(property.Value, "script").ValueKind != JsonValueKind.Undefined ||
                    (!property.NameEquals("alpha") && Field(property.Value, "animation").ValueKind != JsonValueKind.Undefined))
                    throw new NotSupportedException();
            }
        }
    }
}
