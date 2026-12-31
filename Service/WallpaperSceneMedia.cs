using System;
using System.IO;
using System.Numerics;
using System.Text.Json;
using System.Threading;

namespace WinExSpectrumTest.Service;

internal enum WallpaperMediaSlot { None, Current, Previous }

// Art is shared between native renderers only. The isolated interpreter's
// media snapshot still contains just the requested metadata and palette.
internal sealed class WallpaperArtwork
{
    internal const int Side = 512;
    internal const int Length = Side * Side * 4;
    internal static readonly WallpaperArtwork Pending = new([]);
    internal readonly byte[] Pixels;

    private WallpaperArtwork(byte[] pixels) => Pixels = pixels;

    internal static WallpaperArtwork FromCover(byte[] rgba, int width, int height, CancellationToken token) =>
        new(Resize(rgba, width, height, true, token));

    // Both the fallback and the replacement use the same normalized UVs,
    // pitch and descriptor. Resample in premultiplied space off the GPU thread.
    internal static byte[] Resize(byte[] source, int width, int height, bool straightRgba, CancellationToken token)
    {
        if (width is < 1 or > 16384 || height is < 1 or > 16384 || source.Length != width * height * 4)
            throw new InvalidDataException();
        if (!straightRgba && width == Side && height == Side) return source;
        byte[] result = new byte[Length];
        for (int y = 0; y < Side; y++)
        {
            token.ThrowIfCancellationRequested();
            float v = Math.Clamp((y + .5f) * height / Side - .5f, 0, height - 1);
            int top = (int)v;
            int bottom = Math.Min(top + 1, height - 1);
            for (int x = 0; x < Side; x++)
            {
                float u = Math.Clamp((x + .5f) * width / Side - .5f, 0, width - 1);
                int left = (int)u;
                int right = Math.Min(left + 1, width - 1);
                var a = Vector4.Lerp(Read(left, top), Read(right, top), u - left);
                var b = Vector4.Lerp(Read(left, bottom), Read(right, bottom), u - left);
                var color = Vector4.Lerp(a, b, v - top);
                int i = (y * Side + x) * 4;
                result[i] = (byte)(color.X + .5f);
                result[i + 1] = (byte)(color.Y + .5f);
                result[i + 2] = (byte)(color.Z + .5f);
                result[i + 3] = (byte)(color.W + .5f);
            }
        }
        return result;

        Vector4 Read(int x, int y)
        {
            int i = (y * width + x) * 4;
            float alpha = source[i + 3];
            if (!straightRgba) return new(source[i], source[i + 1], source[i + 2], alpha);
            float scale = alpha / 255;
            return new(source[i + 2] * scale, source[i + 1] * scale, source[i] * scale, alpha);
        }
    }
}

internal sealed partial record WallpaperScene
{
    // Inspect the admitted graph only. Discarded effects and declarations
    // hidden by the project cannot activate a media subscription.
    internal bool NeedsMediaTexture
    {
        get
        {
            if (DynamicPlan is { } plan)
                foreach (var template in plan.Templates)
                    if (template.Pixels.Media != WallpaperMediaSlot.None ||
                        template.Shader != null && UsesMedia(template.Shader)) return true;
            foreach (var layer in Layers)
            {
                if (layer.Pixels.Media != WallpaperMediaSlot.None) return true;
                foreach (var pass in layer.Passes)
                    if (UsesMedia(pass)) return true;
            }
            return false;

            static bool UsesMedia(WallpaperPass pass) => pass switch
            {
                WallpaperBlend { Overlay.Media: not WallpaperMediaSlot.None } => true,
                WallpaperSequence sequence => Array.Exists(sequence.Operators, UsesMedia),
                WallpaperDialect shader => Array.Exists(shader.Textures, static p =>
                    p is { Media: not WallpaperMediaSlot.None }),
                _ => false
            };
        }
    }

    private sealed partial class Loader
    {
        private int _mediaAttempts = 32;

        private static JsonElement UserTextures(WallpaperRenderStep step)
        {
            var material = Field(step.Material, "usertextures");
            var bindings = Field(step.Override, "usertextures");
            if (Empty(bindings)) return material;
            if (!Empty(material)) throw new NotSupportedException();
            return bindings;
        }

        private static bool HasSystemTexture(JsonElement bindings)
        {
            if (bindings.ValueKind != JsonValueKind.Array || bindings.GetArrayLength() > 10) return false;
            foreach (var item in bindings.EnumerateArray())
                if (Text(item, "type") == "system") return true;
            return false;
        }

        // Distinct logical samplers can share a static fallback filename but
        // request different covers. Bind by slot before the reader remaps them.
        private WallpaperPixels?[]? MediaInputs(WallpaperRenderStep step, int mask, string?[] textures)
        {
            var bindings = UserTextures(step);
            if (bindings.ValueKind == JsonValueKind.Array && bindings.GetArrayLength() == 2 &&
                bindings[1].ValueKind == JsonValueKind.String && UserTexture(step) is { Type: "user" } user &&
                ImportedTexture(user.Name) is { } selected)
            {
                if ((mask & 2) != 0) throw new NotSupportedException();
                var inputs = new WallpaperPixels?[textures.Length];
                inputs[1] = selected;
                return inputs;
            }
            if (!HasSystemTexture(bindings)) return null;
            var result = new WallpaperPixels?[textures.Length];
            for (int i = 0; i < bindings.GetArrayLength(); i++)
            {
                if (Empty(bindings[i])) continue;
                if ((mask & (1 << i)) != 0 || Text(bindings[i], "type") != "system")
                    throw new NotSupportedException();
                var binding = TextureBinding(bindings[i], textures[i] ?? "util/white");
                WallpaperPixels? fallback = i == 1 && step.LayerTexture != null ? step.LayerTexture :
                    binding.Fallback == "util/white" ? null : StaticMap(binding.Fallback);
                result[i] = MediaTexture(binding, fallback) ?? throw new NotSupportedException();
            }
            return result;
        }

        private WallpaperPixels? MediaTexture(WallpaperTextureBinding binding, WallpaperPixels? fallback)
        {
            if (binding.Type != "system") return null;
            var slot = binding.Name switch
            {
                "$mediaThumbnail" => WallpaperMediaSlot.Current,
                "$mediaPreviousThumbnail" => WallpaperMediaSlot.Previous,
                _ => throw new NotSupportedException()
            };
            // The private cache key is never accepted as a filesystem path.
            string key = "\0" + binding.Name + "\0" + binding.Fallback;
            if (_textures.TryGetValue(key, out var retained)) return retained;
            if (_mediaAttempts-- <= 0 || _remainingPixels < WallpaperArtwork.Side * WallpaperArtwork.Side ||
                _textures.Count + _images.Count >= 1024)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                return null;
            }
            byte[] data;
            if (fallback == null || binding.Fallback == "util/white")
                data = new byte[WallpaperArtwork.Length];
            else
            {
                if (fallback.Encoded && decode != null) fallback = decode(fallback, cancellation);
                if (fallback is not { Encoded: false, Channels: 4, BlockCompressed: false, Atlas: null,
                    Stream: null, Video: null, StraightAlpha: false } || fallback.Width != fallback.StoredWidth ||
                    fallback.Height != fallback.StoredHeight) return null;
                data = WallpaperArtwork.Resize(fallback.Data, fallback.Width, fallback.Height, false, cancellation);
            }
            var pixels = new WallpaperPixels(WallpaperArtwork.Side, WallpaperArtwork.Side, data, false) { Media = slot };
            if (!ReserveTexture(pixels)) return null;
            _newTextures.Add((key, false));
            return _textures[key] = pixels;
        }

        private WallpaperTextureBinding? MediaInstance(WallpaperObjectIr node)
        {
            if (node.Model is not { Source: WallpaperLayerSource.Image, Texture: null,
                Material: { Origin: WallpaperAssetOrigin.Installation, Passes: [{ Shader: var shader }] },
                Graph.Steps: [{ Shader: "flat" }] } model ||
                shader is not ("genericimage2" or "genericimage4") ||
                !Enabled(model.Model.Data, "solidlayer") || assets.Contains($"shaders/{shader}.vert") ||
                assets.Contains($"shaders/{shader}.frag")) return null;
            var instance = Field(node.Instance, "instance");
            var bindings = Field(instance, "usertextures");
            var textures = Field(instance, "textures");
            var combos = Field(instance, "combos");
            if (bindings.ValueKind != JsonValueKind.Array || bindings.GetArrayLength() != 1 ||
                bindings[0].ValueKind != JsonValueKind.String && Text(bindings[0], "type") != "system" ||
                textures.ValueKind != JsonValueKind.Array ||
                textures.GetArrayLength() != 1 || textures[0].ValueKind != JsonValueKind.String ||
                !textures[0].ValueEquals("util/white") || Number(Field(combos, "version")) != 2) return null;
            foreach (var field in instance.EnumerateObject())
                if (field.Name is not ("id" or "combos" or "textures" or "usertextures")) return null;
            foreach (var combo in combos.EnumerateObject())
                if (!combo.NameEquals("version")) return null;
            return TextureBinding(bindings[0], "util/white");
        }
    }
}
