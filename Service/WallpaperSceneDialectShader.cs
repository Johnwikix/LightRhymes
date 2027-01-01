using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using WinExSpectrumTest.Service;
using WinExSpectrumTest.Effects.Wallpapers;

namespace WinExSpectrumTest.Rendering;

// Shared by the application, shader catalogue and AOT worker. The only
// substitution accepts checked numeric instructions, never shader text.
internal static partial class ShaderCompiler
{
    internal const string DialectEntry = "DialectPS";
    internal const string DialectVertex = """
        cbuffer Layer : register(b0) { float4 rowX, rowY, parameters[6], rowZ, rowW; };
        struct Vertex { float4 position : SV_Position; float2 uv : TEXCOORD0; float boneOpacity : TEXCOORD1; float2 clipZW : SV_ClipDistance0; };
        Vertex DialectVS(uint id : SV_VertexID)
        {
            Vertex output;
            output.uv = float2(id & 1, id >> 1);
            output.boneOpacity = 1;
            float3 local = float3(output.uv - 0.5, 1);
            output.position = float4(dot(rowX.xyz, local), dot(rowY.xyz, local),
                dot(rowZ.xyz, local), dot(rowW.xyz, local));
            float w = output.position.w;
            output.clipZW = rowW.w > 0 ? float2(w - (rowZ.w < 0 ? 5 : rowZ.w), rowW.w - w)
                : float2(output.position.z, w - output.position.z);
            return output;
        }
        """;
    internal const string DialectProfile = "ps_6_0";
    internal const int DialectVersion = 21;
    internal const int MeshDialectVersion = 0x4D530001;
    internal const int LitImageVersion = 0x4C490004;
    internal const int CanvasDepthVersion = 0x4344000A;
    internal const int DialectRootVectors = 13;
    internal const int DialectHeader = 64;
    internal const int DialectCapacity = 256 * 1024;
    internal const int DialectUniformSize = 1024;
    internal static int DialectGeneration = 0;

    internal static int ProtocolVersion(WallpaperDialectStage stage) => stage switch
    {
        WallpaperDialectStage.Image => DialectVersion,
        WallpaperDialectStage.LitImage => LitImageVersion,
        WallpaperDialectStage.CanvasImage or WallpaperDialectStage.CanvasMeshPixel => CanvasDepthVersion,
        WallpaperDialectStage.MeshVertex or WallpaperDialectStage.MeshPixel => MeshDialectVersion,
        _ => throw new InvalidDataException()
    };

    internal static string DialectIdentity(WallpaperDialectStage stage = WallpaperDialectStage.Image) => DialectSource(
        [new(WallpaperOpcode.UV), new(WallpaperOpcode.Sample, 0)], 0, 1, 1, stage);

    internal static string DialectSource(WallpaperInstruction[] ops, int constants, int textures, int samples,
        WallpaperDialectStage stage = WallpaperDialectStage.Image)
    {
        bool lit = stage == WallpaperDialectStage.LitImage;
        if (lit && !WallpaperDialectHlsl.CanLightInput(ops)) throw new InvalidDataException();
        var language = stage switch
        {
            WallpaperDialectStage.LitImage or WallpaperDialectStage.CanvasImage => WallpaperDialectStage.Image,
            WallpaperDialectStage.CanvasMeshPixel => WallpaperDialectStage.MeshPixel,
            _ => stage
        };
        if (ops is [{ Op: WallpaperOpcode.ImageCase }, ..])
        {
            if (stage != WallpaperDialectStage.Image) throw new InvalidDataException();
            return Prelude + ImageFunctions + PlainRead + SecondaryReads +
                WallpaperDialectHlsl.EmitCases(ops, constants, textures, samples) + Epilogue;
        }
        string body = WallpaperDialectHlsl.Emit(ops, constants, textures, samples, language);
        if (Array.Exists(ops, static op => op.Op == WallpaperOpcode.CapturedColor))
        {
            if (stage != WallpaperDialectStage.Image) throw new InvalidDataException();
            return Prelude + ImageFunctions + CaptureSampling + CapturedRead + PlainRead + SecondaryReads + body + Epilogue;
        }
        return stage switch
        {
            WallpaperDialectStage.Image => Prelude + ImageFunctions + PlainRead + SecondaryReads + body + Epilogue,
            WallpaperDialectStage.LitImage => Prelude + LightCoordinates + ImageFunctions + LitRead + SecondaryReads + body + Epilogue,
            WallpaperDialectStage.MeshVertex => WallpaperMeshShaderSource.ModelVertexSource(body),
            WallpaperDialectStage.MeshPixel => WallpaperMeshShaderSource.ModelPixelSource(body),
            WallpaperDialectStage.CanvasImage => Prelude + ImageFunctions + PlainRead + SecondaryReads + body +
                Epilogue + CanvasDepthCode + CanvasImagePixel,
            WallpaperDialectStage.CanvasMeshPixel => WallpaperMeshShaderSource.ModelPixelSource(body) +
                CanvasDepthCode + CanvasMeshPixel,
            _ => throw new InvalidDataException()
        };
    }

    internal static (string Entry, string Profile) DialectTarget(WallpaperDialectStage stage) => stage switch
    {
        WallpaperDialectStage.Image or WallpaperDialectStage.LitImage => (DialectEntry, DialectProfile),
        WallpaperDialectStage.MeshVertex => ("MeshVS", "vs_6_0"),
        WallpaperDialectStage.MeshPixel => ("MeshPS", "ps_6_0"),
        WallpaperDialectStage.CanvasImage => ("CanvasDialectPS", DialectProfile),
        WallpaperDialectStage.CanvasMeshPixel => ("CanvasMeshPS", DialectProfile),
        _ => throw new InvalidDataException()
    };

    internal static byte[] DialectFingerprint(string source, WallpaperDialectStage stage = WallpaperDialectStage.Image)
    {
        var (entry, profile) = DialectTarget(stage);
        string prefix = stage switch
        {
            WallpaperDialectStage.Image => "wallpaper/",
            WallpaperDialectStage.LitImage => "wallpaper/lit-image/",
            WallpaperDialectStage.CanvasImage => "wallpaper/canvas-image/",
            WallpaperDialectStage.CanvasMeshPixel => "wallpaper/canvas-mesh/",
            _ => "wallpaper/mesh/"
        };
        // The high word identifies the family. Use the wire revision in
        // the cache key even when an existing IR emits identical HLSL.
        prefix += (ProtocolVersion(stage) & 0xffff).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return SHA256.HashData(Encoding.UTF8.GetBytes(prefix + "/dxc-1.9.2609.5/-O3/-Gis/-HV2021/" +
            entry + "/" + profile + "\n" + source));
    }

    // A fixed anonymous section is the entire protocol. Both sides reconstruct
    // the source independently, including the ABI version and compiler flags.
    internal static string ReadDialectRequest(ReadOnlySpan<byte> packet) => ReadDialectRequest(packet, out _);

    internal static string ReadDialectRequest(ReadOnlySpan<byte> packet, out WallpaperDialectStage stage)
    {
        if (packet.Length < DialectHeader) throw new InvalidDataException();
        var fields = MemoryMarshal.Cast<byte, int>(packet[..32]);
        stage = (WallpaperDialectStage)fields[6];
        if (fields[0] != ProtocolVersion(stage) ||
            fields[1] <= 0 || fields[1] > (stage == WallpaperDialectStage.MeshVertex
                ? WallpaperDialectHlsl.MaxVertexInstructions : WallpaperDialectHlsl.MaxInstructions) ||
            fields[5] != 0 || fields[7] != 0) throw new InvalidDataException();
        var instructions = MemoryMarshal.Cast<byte, WallpaperInstruction>(packet[DialectHeader..]);
        if (instructions.Length < fields[1]) throw new InvalidDataException();
        string source = DialectSource(instructions[..fields[1]].ToArray(), fields[2], fields[3], fields[4], stage);
        if (!packet[32..DialectHeader].SequenceEqual(DialectFingerprint(source, stage))) throw new InvalidDataException();
        return source;
    }

    internal static string CanvasMeshIdentity() =>
        WallpaperMeshShaderSource.PixelIdentity() + CanvasDepthCode + CanvasMeshPixel;

    // Keep per-camera clipping, XY and perspective interpolation intact. In
    // D3D pixel shaders SV_Position.w is the interpolated clip W for perspective
    // primitives. Measure from the same (possibly rotated) canvas as the
    // orthographic eye, whose clip interval is -2000..2000. Reserve the
    // middle half of the D32 range for this interval. Perspective surfaces
    // can extend past either end. Use a smooth monotone continuation there
    // to keep them ordered without losing precision near the canvas.
    internal const string CanvasDepthCode = "\n" + """
        float CanvasDepth(float4 position, float focal)
        {
            if (focal <= 0) return 0.25 + 0.5 * position.z;
            float d = (position.w - focal) / 2000;
            if (abs(d) <= 1) return 0.5 + 0.25 * d;
            float tail = 0.25 / abs(d);
            return d < 0 ? tail : 1 - tail;
        }
        """ + "\n";

    private const string CanvasImagePixel = """
        float4 CanvasDialectPS(float4 position : SV_Position, float2 uv : TEXCOORD0, float boneOpacity : TEXCOORD1,
            out float depth : SV_Depth) : SV_Target
        {
            depth = CanvasDepth(position, -rowZ.w);
            return DialectPS(position, uv, boneOpacity);
        }
        """;

    private const string CanvasMeshPixel = """
        float4 CanvasMeshPS(MeshVaryings input, out float depth : SV_Depth) : SV_Target
        {
            depth = CanvasDepth(input.position, padding);
            return MeshPS(input);
        }
        """;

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
            float4 rowZ, rowW;
            float4 inverseX, inverseY, inverseW;
        };
        cbuffer Uniforms : register(b1)
        {
            float4 Constants[48];
            float4 resolution0, resolution1, resolution2, resolution3;
            float4 crop[4];
        """ + "\n";

    private const string LightCoordinates = "    float4 lightOrigin, lightX, lightY, sourceTint;\n";

    private const string ImageFunctions = """
        };
        Texture2D<float4> tex0 : register(t0);
        Texture2D<float4> tex1 : register(t1);
        Texture2D<float4> tex2 : register(t2);
        Texture2D<float4> tex3 : register(t3);
        SamplerState linearClamp : register(s0);
        SamplerState linearWrap : register(s1);

        float4 ProjectLayer(float4 clip)
        {
            return float4(dot(inverseX, clip), dot(inverseY, clip), 0, dot(inverseW, clip));
        }

        float2 ProjectCorner(float2 corner)
        {
            float3 p = float3(corner - 0.5, 1);
            return float2(dot(rowX.xyz, p), dot(rowY.xyz, p)) / dot(rowW.xyz, p);
        }

        // Divide at the four strip vertices, then interpolate by the same
        // perspective-correct weights as the unit quad's texture coordinates.
        float2 ProjectedXY(float2 uv)
        {
            bool upper = uv.x + uv.y > 1;
            float2 a = ProjectCorner(float2(1, 0));
            float2 b = ProjectCorner(float2(0, 1));
            float2 c = ProjectCorner(upper ? float2(1, 1) : float2(0, 0));
            float2 w = upper ? 1 - uv.yx : uv;
            return c + w.x * (a - c) + w.y * (b - c);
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
        """ + "\n";

    // Reconstruct the four local RGBA8 texels that a bilinear sample of a
    // captured layer would read. Each center has its own clip transform,
    // alpha and transfer function. Clamp in local space before projection.
    internal const string CaptureSampling = """
        float4 CaptureTexel(Texture2D<float4> source, float2 size, float2 index)
        {
            float2 pixel = clamp(index, 0, size - 1);
            float3 local = float3((pixel + 0.5) / size - 0.5, 1);
            float w = dot(local, rowW.xyz);
            if (w <= 0) return 0;
            float2 uv = float2(dot(local, rowX.xyz), dot(local, rowY.xyz)) / w * float2(0.5, -0.5) + 0.5;
            float4 scene = source.SampleLevel(linearClamp, uv, 0);
            float3 c = saturate(scene.rgb / max(scene.a, 1e-6));
            float3 srgb = lerp(c * 12.92, 1.055 * pow(c, 1.0 / 2.4) - 0.055, step(0.0031308, c));
            return round(saturate(float4(srgb * scene.a, scene.a)) * 255) / 255;
        }
        float4 SampleCapture(Texture2D<float4> source, float2 size, float2 uv)
        {
            precise float2 at = round(uv * size * 256) / 256 - 0.5;
            float2 lo = floor(at);
            float2 f = at - lo;
            float4 a = lerp(CaptureTexel(source, size, lo), CaptureTexel(source, size, lo + float2(1, 0)), f.x);
            float4 b = lerp(CaptureTexel(source, size, lo + float2(0, 1)), CaptureTexel(source, size, lo + 1), f.x);
            return lerp(a, b, f.y);
        }
        """ + "\n";

    private const string CapturedRead = """
        float4 ReadCapturedColor(float2 uv)
        {
            // Bits 0..3 are the four texture formats. Bit 4 identifies the
            // optional full-size, premultiplied local capture in slot zero.
            [branch] if ((rawMask & 16u) != 0) return ReadSlot(tex0, 0, uv);
            float4 p = SampleCapture(tex0, resolution0.xy, uv);
            return float4(p.rgb / max(p.a, 1e-6), p.a);
        }
        """ + "\n";

    private const string PlainRead = "float4 Sample0(float2 uv) { return ReadSlot(tex0, 0, uv); }\n";
    private const string LitRead = WallpaperMeshShaderSource.LightLayout + "\nstruct SceneLighting\n" +
        WallpaperMeshShaderSource.CameraLayout + "\nConstantBuffer<SceneLighting> sceneLighting : register(b2);\n" +
        WallpaperMeshShaderSource.Normalize + "\n" + WallpaperMeshShaderSource.Lighting + "\n" +
        WallpaperMeshShaderSource.LegacyImage + "\n" + """
        float4 Sample0(float2 uv)
        {
            float4 pixel = ReadSlot(tex0, 0, uv);
            if (lightOrigin.w == 0 || !all(isfinite(uv))) return pixel;
            float2 halfTexel = .5 / max(resolution0.xy, 1);
            float2 local = clamp(uv, halfTexel, 1 - halfTexel) - .5;
            float3 position = lightOrigin.xyz + local.x * lightX.xyz - local.y * lightY.xyz;
            float3 normal = Unit(cross(lightX.xyz, lightY.xyz)) * lightOrigin.w;
            pixel.rgb = LegacyImageLight(position, normal, pixel.rgb * sourceTint.rgb, lightX.w, lightY.w,
                sceneLighting.ambientHdr, sceneLighting.lights, (int)sceneLighting.skyCount.w);
            return pixel;
        }
        """ + "\n";
    private const string SecondaryReads = """
        float4 Sample1(float2 uv) { return ReadSlot(tex1, 1, uv); }
        float4 Sample2(float2 uv) { return ReadSlot(tex2, 2, uv); }
        float4 Sample3(float2 uv) { return ReadSlot(tex3, 3, uv); }
        float4 Evaluate(float2 uv) {
        """ + "\n";

    // Native and translated layer terminals share one color-space and
    // opacity contract. t5 is reserved for the host's immediate snapshot,
    // outside the four sampler slots addressable by authored instructions.
    internal const string WallpaperLayerBlend = """
        Texture2D<float4> backdrop : register(t5);

        float3 HslComponents(float3 rgb)
        {
            float hi = max(rgb.r, max(rgb.g, rgb.b));
            float lo = min(rgb.r, min(rgb.g, rgb.b));
            float range = hi - lo;
            float lightness = 0.5 * (hi + lo);
            if (range <= 1e-6) return float3(0, 0, lightness);
            float hue = hi == rgb.r ? (rgb.g - rgb.b) / range :
                hi == rgb.g ? 2 + (rgb.b - rgb.r) / range : 4 + (rgb.r - rgb.g) / range;
            return float3(frac(hue / 6), range / max(1e-6, 1 - abs(2 * lightness - 1)), lightness);
        }

        float3 BlendRgb(float3 a, float3 b, float mode)
        {
            if (mode == 1) return min(a, b);
            if (mode == 2) return a * b;
            if (mode == 6) return max(a, b);
            if (mode == 7) return a + b - a * b;
            if (mode == 9) return saturate(a + b);
            if (mode == 11) return lerp(2 * a * b, 1 - 2 * (1 - a) * (1 - b), step(0.5, a));
            if (mode == 12)
                return a + (2 * b - 1) * lerp(a * (1 - a), sqrt(a) - a, step(0.5, b));
            if (mode == 14)
            {
                float3 burn = saturate(1 - (1 - a) / max(2 * b, 1e-6)) * sign(b);
                float3 dodge = max(step(1, b), saturate(a / max(2 - 2 * b, 1e-6)));
                return lerp(burn, dodge, step(0.5, b));
            }
            if (mode == 22) return max(step(1, a), saturate(b * b / max(1e-6, 1 - a)));
            if (mode >= 26 && mode <= 29)
            {
                float3 hsl = HslComponents(a);
                float3 other = HslComponents(b);
                if (mode == 26 || mode == 28) hsl.x = other.x;
                if (mode == 27 || mode == 28) hsl.y = other.y;
                if (mode == 29) hsl.z = other.z;
                float3 rgb = saturate(abs(frac(hsl.x + float3(0, 2, 1) / 3) * 6 - 3) - 1);
                return hsl.z + (rgb - 0.5) * (1 - abs(2 * hsl.z - 1)) * hsl.y;
            }
            if (mode == 30) return max(a.r, max(a.g, a.b)) * b;
            if (mode == 31) return a + b;
            if (mode == 32) return a * (1 + b);
            return b;
        }

        float3 SrgbToLinear(float3 value)
        {
            return lerp(value / 12.92, pow((value + 0.055) / 1.055, 2.4), step(0.04045, value));
        }

        float4 CompositeLayer(float4 position, float3 srgb, float alpha)
        {
            uint flags = (uint)rowY.w;
            [branch] if (flags >= 2u)
            {
                // Sample at the rasterized destination, independent of local UV,
                // atlas crop, depth projection and clipping. The scene starts
                // opaque. Apply authored alpha once, in the shader's RGB space.
                float3 base = max(backdrop.Load(int3(position.xy, 0)).rgb, 0);
                float3 under = lerp(base * 12.92, 1.055 * pow(base, 1.0 / 2.4) - 0.055, step(0.0031308, base));
                float3 rgb = lerp(under, BlendRgb(under, srgb, flags >> 1), alpha);
                return float4(min(65504, SrgbToLinear(max(rgb, 0))), 1);
            }
            return float4(min(65504, SrgbToLinear(srgb)) * alpha, alpha);
        }
        """ + "\n";

    private const string Epilogue = "\n}\n" + WallpaperLayerBlend + """
        float4 DialectPS(float4 position : SV_Position, float2 uv : TEXCOORD0, float boneOpacity : TEXCOORD1) : SV_Target
        {
            float4 color = Evaluate(uv);
            if (!all(isfinite(color))) return 0;
            if (terminal == 2) return clamp(color, -65504, 65504);
            if (terminal == 0)
                return clamp(float4(color.rgb * saturate(color.a), saturate(color.a)), -65504, 65504);
            float3 v = saturate(color.rgb * tint.rgb);
            float alpha = saturate(color.a) * rowX.w * boneOpacity;
            [branch] if (((uint)rowY.w & 1u) != 0) alpha *= tex3.SampleLevel(linearClamp, uv, 0).r;
            return CompositeLayer(position, v, alpha);
        }
        """;
}
