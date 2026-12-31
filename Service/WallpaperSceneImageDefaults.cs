using System;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private bool _sceneFogDeclared;

        private static bool StaticImageState(JsonElement pass)
        {
            var alpha = Field(pass, "alphawriting");
            return (Empty(alpha) || alpha.ValueKind == JsonValueKind.String && alpha.ValueEquals("default")) &&
                Plain(Field(pass, "blending")) && Plain(Field(pass, "cullmode")) &&
                Plain(Field(pass, "depthtest")) && Plain(Field(pass, "depthwrite")) &&
                Field(pass, "shader").ValueKind == JsonValueKind.String;

            static bool Plain(JsonElement value) => Empty(value) || value.ValueKind == JsonValueKind.String;
        }

        private static WallpaperAdditiveImage? AdditiveImage(JsonElement pass)
        {
            var combos = Field(pass, "combos");
            if (Field(pass, "textures").GetArrayLength() != 1 || !Empty(Field(pass, "usertextures")) ||
                !Empty(Field(pass, "usershadervalues")) || !Empty(combos) &&
                (combos.ValueKind != JsonValueKind.Object || combos.GetPropertyCount() != 0)) return null;
            var values = Field(pass, "constantshadervalues");
            float alpha = 1;
            Vector2 velocity = default;
            if (values.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in values.EnumerateObject())
                {
                    if (field.Value.ValueKind != JsonValueKind.Number || !field.Value.TryGetSingle(out float value))
                        return null;
                    switch (field.Name)
                    {
                        case "Alpha" when value is >= 0 and <= 1: alpha = value; break;
                        case "Scroll 1 X" when value is >= -2 and <= 2: velocity.X = value * MathF.Abs(value); break;
                        case "Scroll 1 Y" when value is >= -2 and <= 2: velocity.Y = value * MathF.Abs(value); break;
                        case "Bright" or "Power" when value == 1: break;
                        default: return null;
                    }
                }
            }
            else if (!Empty(values)) return null;
            return new(velocity, alpha);
        }

        // The image switch alone cannot enable fog. Both stages of genericimage4
        // require FOG_COMPUTED && (FOG_DIST || FOG_HEIGHT). Treat even a bound
        // or unfamiliar scene fog setting as potentially active.
        private static bool HasFogDeclaration(JsonElement settings)
        {
            if (settings.ValueKind == JsonValueKind.Object)
                foreach (var setting in settings.EnumerateObject())
                    if (setting.Name.Contains("fog", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private bool InstalledImageDefaults(string shader)
        {
            if (!InstalledModelShader(shader) || assets.Contains("shaders/common_vertex.h")) return false;
            if (shader is "genericimage" or "genericimage4" &&
                (assets.Contains("shaders/common_fragment.h") || assets.Contains("shaders/common_normal.h")))
                return false;
            if (shader == "genericimage") return true;
            if (assets.Contains("shaders/common_blending.h") ||
                shader != "genericimage2" && assets.Contains("shaders/base/morph_vertex_v1.h")) return false;
            return shader == "genericimage4"
                ? !assets.Contains("shaders/common_pbr_2.h") && !assets.Contains("shaders/common_fog.h")
                : !assets.Contains("shaders/common_pbr.h") &&
                    (shader != "genericimage3" || !assets.Contains("shaders/common_pbr_legacy.h"));
        }

        private static bool UnlitImageContract(string shader, JsonElement pass, bool sceneFog, out bool needsStock)
        {
            var textures = Field(pass, "textures");
            var constants = Field(pass, "constantshadervalues");
            var combos = Field(pass, "combos");
            needsStock = textures.GetArrayLength() != 1 || !Empty(constants);
            bool versioned = false;
            bool fog = shader == "genericimage4"; // default 1
            if (combos.ValueKind == JsonValueKind.Object)
            {
                const int versionBit = 1, fogBit = 16;
                int seen = 0;
                foreach (var combo in combos.EnumerateObject())
                {
                    if (combo.Value.ValueKind != JsonValueKind.Number || !combo.Value.TryGetInt32(out int value))
                        return false;
                    int bit = (combo.Name.ToUpperInvariant(), value) switch
                    {
                        ("VERSION", 2) => versionBit,
                        ("SPRITESHEET", 0 or 1) => 2,
                        ("LIGHTING", 0) => 4,
                        ("REFLECTION", 0) => 8,
                        ("FOG", 0 or 1) when shader == "genericimage4" => fogBit,
                        _ => 0
                    };
                    if (bit == 0 || (seen & bit) != 0) return false;
                    seen |= bit;
                    if (bit == versionBit) versioned = true;
                    if (bit == fogBit)
                    {
                        fog = value != 0;
                        needsStock = true;
                    }
                }
            }
            else if (!Empty(combos)) return false;
            if (fog && sceneFog) return false;

            // In genericimage2..4 both switches default to zero. The normal
            // and PBR samplers require at least one of them, as do their uniforms.
            if (textures.GetArrayLength() > (shader == "genericimage" ? 1 : 3)) return false;
            for (int i = 1; i < textures.GetArrayLength(); i++)
                if (textures[i].ValueKind is not (JsonValueKind.Null or JsonValueKind.String)) return false;
            if (Empty(constants)) return true;
            if (constants.ValueKind != JsonValueKind.Object) return false;
            foreach (var field in constants.EnumerateObject())
            {
                if (field.Value.ValueKind != JsonValueKind.Number || !field.Value.TryGetDouble(out double number) ||
                    !double.IsFinite(number)) return false;
                // genericimage2 replaces both legacy multipliers with g_Color4
                // under VERSION. Never unwrap bindings to their current value.
                bool unused = (shader, field.Name) switch
                {
                    ("genericimage", "Alpha" or "Bright" or "Power") => number == 1,
                    ("genericimage", "Scroll 1 X" or "Scroll 1 Y") => number == 0,
                    ("genericimage2", "Alpha" or "Brightness") => versioned || number == 1,
                    ("genericimage2" or "genericimage3" or "genericimage4",
                        "roughness" or "metallic" or "emissivebrightness" or "reflectivity") => true,
                    ("genericimage4", "reflectivitydistance") => true,
                    _ => false
                };
                if (!unused) return false;
            }
            return true;
        }
    }
}
