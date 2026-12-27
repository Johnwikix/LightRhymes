using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Rendering;

// Shared by the application, shader catalogue and AOT worker. The only
// substitution accepts checked numeric instructions, never shader text.
internal static partial class ShaderCompiler
{
    internal const string DialectEntry = "DialectPS";
    internal const string DialectVertex = """
        cbuffer Layer : register(b0) { float4 rowX, rowY; };
        struct Vertex { float4 position : SV_Position; float2 uv : TEXCOORD0; };
        Vertex DialectVS(uint id : SV_VertexID)
        {
            Vertex output;
            output.uv = float2(id & 1, id >> 1);
            float3 local = float3(output.uv - 0.5, 1);
            output.position = float4(dot(rowX.xyz, local), dot(rowY.xyz, local), 0, 1);
            return output;
        }
        """;
    internal const string DialectProfile = "ps_6_0";
    internal const int DialectVersion = 6;
    internal const int DialectRootVectors = 10;
    internal const int DialectHeader = 64;
    internal const int DialectCapacity = 256 * 1024;
    internal const int DialectUniformSize = 1024;
    internal static int DialectGeneration = 0;

    internal static string DialectIdentity() => DialectSource(
        [new(WallpaperOpcode.UV), new(WallpaperOpcode.Sample, 0)], 0, 1, 1);

    internal static string DialectSource(WallpaperInstruction[] ops, int constants, int textures, int samples) =>
        Prelude + WallpaperDialectHlsl.Emit(ops, constants, textures, samples) + Epilogue;

    internal static byte[] DialectFingerprint(string source) =>
        SHA256.HashData(Encoding.UTF8.GetBytes("wallpaper/6/dxc-1.9.2609.5/-O3/-Gis/-HV2021/" +
            DialectEntry + "/" + DialectProfile + "\n" + source));

    // A fixed anonymous section is the entire protocol. Both sides reconstruct
    // the source independently, including the ABI version and compiler flags.
    internal static string ReadDialectRequest(ReadOnlySpan<byte> packet)
    {
        var fields = MemoryMarshal.Cast<byte, int>(packet[..32]);
        if (fields[0] != DialectVersion || fields[1] is <= 0 or > WallpaperDialectHlsl.MaxInstructions ||
            fields[5] != 0 || fields[6] != 0 || fields[7] != 0) throw new InvalidDataException();
        var ops = MemoryMarshal.Cast<byte, WallpaperInstruction>(packet[DialectHeader..])[..fields[1]].ToArray();
        string source = DialectSource(ops, fields[2], fields[3], fields[4]);
        if (!packet[32..DialectHeader].SequenceEqual(DialectFingerprint(source))) throw new InvalidDataException();
        return source;
    }

    private const string Prelude = """
        cbuffer Layer : register(b0)
        {
            float4 rowX, rowY, tint;
            float time;
            uint original, repeatMask, terminal;
            float2 pointer, lastPointer;
            float3 screenSize;
            float delta;
            uint rawMask;
            float2 parallax;
            float reserved;
            float4 frame;
            float4 inverseX, inverseY;
        };
        cbuffer Uniforms : register(b1)
        {
            float4 Constants[48];
            float4 resolution0, resolution1, resolution2, resolution3;
            float4 crop[4];
        };
        Texture2D<float4> tex0 : register(t0);
        Texture2D<float4> tex1 : register(t1);
        Texture2D<float4> tex2 : register(t2);
        Texture2D<float4> tex3 : register(t3);
        SamplerState linearClamp : register(s0);
        SamplerState linearWrap : register(s1);

        float4 ProjectLayer(float4 clip)
        {
            return float4(dot(inverseX, clip), dot(inverseY, clip), 0, clip.w);
        }

        // Hue and saturation in [0,1]. Derive hue from the dominant
        // channel's sector. Grays have neither chroma nor a preferred hue.
        float3 ToHsl(float3 rgb)
        {
            float hi = max(rgb.r, max(rgb.g, rgb.b));
            float lo = min(rgb.r, min(rgb.g, rgb.b));
            float chroma = hi - lo;
            float lightness = (hi + lo) * 0.5;
            if (chroma == 0) return float3(0, 0, lightness);
            float sector = hi == rgb.r ? (rgb.g - rgb.b) / chroma :
                           hi == rgb.g ? (rgb.b - rgb.r) / chroma + 2 :
                                         (rgb.r - rgb.g) / chroma + 4;
            float span = lightness < 0.5 ? hi + lo : 2 - hi - lo;
            return float3(frac(sector / 6), chroma / span, lightness);
        }

        float3 FromHsl(float3 hsl)
        {
            float3 ramps = abs(frac(hsl.xxx + float3(0, 2./3., 1./3.)) * 6 - 3);
            float chroma = (1 - abs(hsl.z * 2 - 1)) * hsl.y;
            return hsl.z + (saturate(ramps - 1) - 0.5) * chroma;
        }

        float3 ToHsv(float3 rgb)
        {
            float v = max(rgb.r, max(rgb.g, rgb.b));
            float chroma = v - min(rgb.r, min(rgb.g, rgb.b));
            float denom = 6 * chroma + 1e-10;
            float hue = v == rgb.r ? frac((rgb.g - rgb.b) / denom) :
                        v == rgb.g ? 1./3. + (rgb.b - rgb.r) / denom :
                                     2./3. + (rgb.r - rgb.g) / denom;
            return float3(hue, chroma / (v + 1e-10), v);
        }

        float3 FromHsv(float3 hsv)
        {
            float3 ramps = abs(frac(hsv.xxx + float3(1, 2./3., 1./3.)) * 6 - 3);
            return hsv.z * lerp(1, saturate(ramps - 1), hsv.y);
        }

        float4 ReadSlot(Texture2D<float4> tex, uint slot, float2 uv)
        {
            if (!all(isfinite(uv))) return 0;
            uint bit = 1u << slot;
            float4 rect = (original & bit) ? frame : crop[slot];
            uint w, h;
            tex.GetDimensions(w,h);
            if (rect.z > 0)
            {
                float2 margin = 0.5 / float2(w,h);
                uv = rect.xy + clamp(uv * rect.zw, margin, rect.zw - margin);
            }
            else if (rect.z < 0)
            {
                precise float2 logical = uv * float2(-rect.z,rect.w);
                uv = (round(logical * 256) / 256 - rect.xy) / float2(w,h);
            }
            float4 p;
            [branch] if ((repeatMask & bit) != 0) p = tex.SampleLevel(linearWrap, uv, 0);
            else p = tex.SampleLevel(linearClamp, uv, 0);
            if ((rawMask & bit) != 0) return p;
            return float4(p.rgb / max(p.a, 1e-6), p.a);
        }
        float4 Sample0(float2 uv) { return ReadSlot(tex0, 0, uv); }
        float4 Sample1(float2 uv) { return ReadSlot(tex1, 1, uv); }
        float4 Sample2(float2 uv) { return ReadSlot(tex2, 2, uv); }
        float4 Sample3(float2 uv) { return ReadSlot(tex3, 3, uv); }
        float4 Evaluate(float2 uv) {
        """ + "\n";

    private const string Epilogue = "\n" + """
        }
        float4 DialectPS(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
        {
            float4 color = Evaluate(uv);
            if (!all(isfinite(color))) return 0;
            if (terminal == 2) return clamp(color, -65504, 65504);
            if (terminal == 0)
                return clamp(float4(color.rgb * saturate(color.a), saturate(color.a)), -65504, 65504);
            float3 v = saturate(color.rgb * tint.rgb);
            float3 linearColor = lerp(v / 12.92, pow((v + 0.055) / 1.055, 2.4), step(0.04045, v));
            float alpha = saturate(color.a) * rowX.w;
            return float4(linearColor * alpha, alpha);
        }
        """;
}
