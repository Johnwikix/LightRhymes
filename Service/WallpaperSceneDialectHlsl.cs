using System;
using System.Globalization;
using System.IO;
using System.Text;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

// Closed, forward-only data flow. This file also compiles into the isolated
// shader compiler. Neither names nor expressions cross that boundary as text.
internal enum WallpaperOpcode
{
    Literal, Constant, Time, UV, Resolution, Sample, Swizzle, Construct,
    Add, Subtract, Multiply, Divide, Negative, Not, And, Or, Select,
    Less, LessEqual, Greater, GreaterEqual, Equal, Unequal,
    Min, Max, Step, Pow, Atan2, Fmod, Dot, Distance, Cross, Reflect,
    Mix, SmoothStep, Clamp, Abs, Sin, Cos, Tan, Asin, Acos, Atan,
    Exp, Exp2, Log, Log2, Sqrt, Rsqrt, Length, Normalize, Floor, Ceil,
    Round, Frac, Saturate, Sign, FrameTime, Pointer, PreviousPointer, Screen, ProjectLayer,
    Spectrum16, Spectrum32, Spectrum64, Parallax, RgbToHsl, HslToRgb, RgbToHsv, HsvToRgb, Repeat, Carry,
    MeshPosition, MeshNormal, MeshTangent, MeshColor, MeshUv, MeshUv1, MeshWrite, MeshRead,
    MeshWorld, MeshViewProjection, MeshMvp, MeshDirection, MeshEye, MeshTexel, MeshAmbient, MeshSky,
    Ddx, Ddy, MeshLightPosition, MeshLightEnergy, ProjectedXY, LinearGather, SoftLight, ConstantPrefix,
    CapturedColor, ImageCase, KernelOffset, KernelSum, SineSum, TableOffset, TableSum,
    Rotate2, AddConstant, SubtractConstant, MultiplyConstant, DivideConstant, DotConstant
}

internal enum WallpaperDialectStage { Image, MeshVertex, MeshPixel, LitImage, CanvasImage, CanvasMeshPixel }

internal readonly record struct WallpaperInstruction(WallpaperOpcode Op, int A = -1, int B = -1,
    int C = -1, int D = -1, int Index = 0, float Value = 0);

internal static class WallpaperDialectHlsl
{
    internal const int MaxInstructions = 192;
    internal const int MaxVertexInstructions = 384;
    internal const int MaxConstants = 48;
    internal const int MaxSamples = 12;
    internal const int MaxIterations = 64;
    internal const int MaxSampleCost = MaxIterations + 3;
    internal const int MaxPrograms = 8;
    internal const int MaxImageCases = 3;
    internal const int Boolean = 5;

    // Only straight-line image code can occupy a case. In particular, a
    // capture uses a different source contract and loops have separate costs.
    internal static bool CanSelect(ReadOnlySpan<WallpaperInstruction> code)
    {
        foreach (var op in code)
            if (op.Op is Op.Repeat or Op.Carry or Op.LinearGather or Op.SoftLight or Op.KernelOffset or Op.KernelSum or Op.SineSum or
                Op.Ddx or Op.Ddy or Op.ProjectedXY or Op.ProjectLayer or Op.CapturedColor or
                Op.TableOffset or Op.TableSum or Op.ImageCase or >= Op.Rotate2 or >= Op.RgbToHsl and <= Op.HsvToRgb) return false;
        return true;
    }

    // Checked at both ends. Each case has its own SSA name space and
    // returns a float4. The selector is a draw-uniform, outside all authored
    // ranges. Even the *sum* of the branches must fit one image program.
    internal static string EmitCases(ReadOnlySpan<WallpaperInstruction> code, int constants, int textures, int samples)
    {
        if (code.Length > MaxInstructions || constants != MaxConstants || (uint)samples > MaxSamples)
            throw new InvalidDataException();
        var text = new StringBuilder();
        int count = 0, reads = 0;
        while (!code.IsEmpty)
        {
            var header = code[0];
            if (count >= MaxImageCases || header != new WallpaperInstruction(Op.ImageCase, Index: header.Index) ||
                header.Index < 1 || header.Index >= code.Length) throw new InvalidDataException();
            var body = code.Slice(1, header.Index);
            code = code[(1 + header.Index)..];
            if (!CanSelect(body)) throw new InvalidDataException();
            int cost = SampleCost(body);
            reads += cost;
            if (!code.IsEmpty)
                text.Append("[branch] if (Constants[47].x == ").Append((char)('0' + count)).Append(".0f) ");
            text.Append("{\n").Append(Emit(body.ToArray(), MaxConstants - 1, textures, cost)).Append("\n}\n");
            count++;
        }
        if (count < 2 || reads != samples) throw new InvalidDataException();
        return text.ToString();
    }

    // Only a single, unconditional read from the source photograph may
    // incorporate lighting. No loop, derivative walk or additional light reads.
    internal static bool CanLightInput(ReadOnlySpan<WallpaperInstruction> instructions)
    {
        int reads = 0;
        foreach (var op in instructions)
        {
            if (op.Op is Op.Repeat or Op.LinearGather or Op.SoftLight or Op.ConstantPrefix or Op.KernelOffset or
                Op.KernelSum or Op.SineSum or Op.TableOffset or Op.TableSum or >= Op.Rotate2) return false;
            if (op.Op == Op.Sample && op.Index == 0) reads++;
        }
        return reads == 1;
    }

    internal static string Emit(WallpaperInstruction[] instructions, int constantCount, int textureMask, int samples,
        WallpaperDialectStage stage = WallpaperDialectStage.Image)
    {
        if ((uint)constantCount > MaxConstants || (uint)textureMask > (stage == WallpaperDialectStage.Image ? 15 : 63) ||
            samples != SampleCost(instructions, stage, reducedGather: textureMask == 1)) throw new InvalidDataException();
        Span<int> widths = stackalloc int[instructions.Length];
        for (int i = 0; i < instructions.Length; i++)
            widths[i] = Check(instructions[i], widths[..i], constantCount, textureMask, stage);
        var traversal = DepthTraversal(instructions);
        var text = new StringBuilder();
        int conversions = 0;
        int projections = 0;
        int written = 0;
        int kernelCost = 0;
        for (int i = 0; i < instructions.Length; i++)
        {
            var op = instructions[i];
            int width = widths[i];
            if (op.Op == Op.TableOffset)
            {
                // SampleCost established a single closed region. Its leading
                // index packs the first constant register and the tap count.
                int end = Array.FindIndex(instructions, static x => x.Op == Op.TableSum);
                int count = op.Index & 255;
                CheckTableCost(instructions, widths, i, end, count);
                string accumulator = Reg(end);
                text.Append("float");
                if (widths[end] > 1) text.Append(Digit(widths[end]));
                text.Append(' ').Append(accumulator).Append('=').Append(Reg(instructions[end].C))
                    .Append(";[loop]for(uint tap=0;tap<").Append(Digit(count))
                    .Append("u;++tap){float4 pair=Constants[").Append(Digit(op.Index >> 8))
                    .Append("u+(tap>>1)];float2 ").Append(Reg(i)).Append("=(tap&1u)==0u?pair.xy:pair.zw;\n");
                continue;
            }
            if (op.Op == Op.TableSum)
            {
                text.Append(Reg(i)).Append("+=").Append(Reg(op.B)).Append(";}\n");
                continue;
            }
            if (op.Op == Op.KernelOffset)
            {
                // The only admitted 2D stencil fits nine taps. The index
                // and accumulator are compiler-owned and never address memory.
                kernelCost = 8;
                text.Append("float sum=0;[loop]for(uint tap=0;tap<9u;++tap){float2 ")
                    .Append(Reg(i)).Append("=float2(tap/3u,tap%3u)-1.0f;\n");
                continue;
            }
            if (op.Op == Op.KernelSum)
            {
                if (kernelCost * 9 > MaxIterations * 12) throw new InvalidDataException();
                kernelCost = 0;
                text.Append("sum+=").Append(Reg(op.B)).Append(";}\nfloat ").Append(Reg(i)).Append("=sum;\n");
                continue;
            }
            if (kernelCost > 0)
            {
                kernelCost += op.Op switch
                {
                    Op.Swizzle or Op.Construct => 0,
                    Op.Length or Op.Dot => 2 * widths[op.A],
                    Op.SmoothStep => 8 * width,
                    _ => width
                };
            }
            if (op.Op == Op.SoftLight)
            {
                // Keep the same operation order and component selection as
                // Blend.SoftLight. A lerp would leak NaN from an unused sqrt.
                text.Append("float3 ").Append(Reg(i)).Append(";{float3 baseRgb=").Append(Reg(op.A))
                    .Append(",topRgb=").Append(Reg(op.B)).Append(";\n")
                    .Append("float3 twice=2.0f*baseRgb,light=2.0f*topRgb;\n")
                    .Append("float3 dark=twice*topRgb+(baseRgb*baseRgb)*(1.0f-light);\n")
                    .Append("float3 bright=sqrt(baseRgb)*(light-1.0f)+twice*(1.0f-topRgb);\n")
                    .Append(Reg(i)).Append("=float3(topRgb.r<0.5f?dark.r:bright.r,")
                    .Append("topRgb.g<0.5f?dark.g:bright.g,topRgb.b<0.5f?dark.b:bright.b);}\n");
                continue;
            }
            if (op.Op == Op.MeshWrite)
            {
                int bit = 1 << op.Index;
                if ((written & bit) != 0 || i == instructions.Length - 1) throw new InvalidDataException();
                written |= bit;
                text.Append("result.varying").Append(Digit(op.Index)).Append('.').Append("xyzw", 0, widths[op.A])
                    .Append('=').Append(Reg(op.A)).Append(";\n");
                continue;
            }
            if (op.Op is >= WallpaperOpcode.RgbToHsl and <= WallpaperOpcode.HsvToRgb && ++conversions > 4)
                throw new InvalidDataException();
            if (op.Op == Op.ProjectedXY && ++projections > 1) throw new InvalidDataException();
            string type = width switch { Boolean => "bool", 1 => "float", _ => "float" + Digit(width) };
            if (op.Op == Op.SineSum)
            {
                // Fixed packing: N amplitudes, N phase offsets, 32 factors.
                // The loop never uses an authored index or dynamic bound.
                // Keep sequential float additions, including the second sum.
                string result = Reg(i);
                text.Append("float2 ").Append(result).Append("=0;[loop]for(uint band=0;band<")
                    .Append(Digit(op.Index)).Append("u;++band){uint f=band")
                    .Append(op.Index == 64 ? ">>1;" : ";")
                    .Append("float amp=Constants[band>>2][band&3u];float shift=Constants[")
                    .Append(Digit(op.Index / 4)).Append("u+(band>>2)][band&3u];float factor=Constants[")
                    .Append(Digit(op.Index / 2)).Append("u+(f>>2)][f&3u];")
                    .Append(result).Append("+=float2(sin(((").Append(Reg(op.A))
                    .Append("+(float)f)+shift)*factor*").Append(Reg(op.B)).Append(")*amp,amp);}\n");
                continue;
            }
            if (op.Op == Op.Rotate2)
            {
                string v = Reg(op.A), angle = Reg(op.B);
                text.Append("float2 ").Append(Reg(i)).Append(";{float2 cs=float2(cos(").Append(angle)
                    .Append("),sin(").Append(angle).Append("));").Append(Reg(i)).Append("=float2(")
                    .Append(v).Append(".x*cs.x-").Append(v).Append(".y*cs.y,")
                    .Append(v).Append(".x*cs.y+").Append(v).Append(".y*cs.x);}\n");
                continue;
            }
            if (op.Op == Op.LinearGather)
            {
                bool tinted = op.D >= 0;
                text.Append("float4 ").Append(Reg(i)).Append('=').Append(tinted ? "0.0f" : Reg(op.C)).Append(";{float2 at=")
                    .Append(Reg(op.A)).Append(";[loop]for(uint tap=0;tap<").Append(Digit(op.Index))
                    .Append("u;++tap){float weight=(float)tap/").Append(Digit(op.Index - 1))
                    .Append(".0f;float4 texel=Sample0(at);");
                if (tinted)
                    text.Append("texel.rgb*=lerp(").Append(Reg(op.C)).Append(',').Append(Reg(op.D)).Append(",weight);");
                text.Append(Reg(i)).Append("+=texel*weight;at-=").Append(Reg(op.B)).Append(";}}\n");
                continue;
            }
            if (op.Op == WallpaperOpcode.Repeat)
            {
                text.Append(type).Append(' ').Append(Reg(i)).Append('=').Append(Reg(op.A)).Append(';');
                if (traversal is { } ray) text.Append(ray.Interpolated ? ray.HeightEstimate() : ray.Branch());
                text.Append("[loop]for(uint iter=0;iter<").Append(Digit(op.Index)).Append("u;++iter){\n");
                continue;
            }
            if (op.Op == WallpaperOpcode.Carry)
            {
                // All intermediate expressions are pure. Only commit the
                // candidate state if this iteration's entry guard was true.
                text.Append("if(!").Append(Reg(op.B)).Append(")break;").Append(Reg(op.A))
                    .Append('=').Append(Reg(op.C)).Append(traversal is { Interpolated: false } ? ";}}\n" : ";}\n")
                    .Append(type).Append(' ').Append(Reg(i)).Append('=').Append(Reg(op.A)).Append(";\n");
                continue;
            }
            // The emitter and worker validate the complete packed interval.
            // Check range before converting to uint, including NaN and infinity.
            int size = SpectrumSize(op.Op);
            if (size > 0)
            {
                text.Append("uint j").Append(Digit(i)).Append("=uint(").Append(Reg(op.A))
                    .Append(">=0.0f&&").Append(Reg(op.A)).Append('<').Append(Digit(size))
                    .Append(".0f?").Append(Reg(op.A)).Append(":0.0f);\n");
            }
            text.Append(type).Append(' ').Append(Reg(i)).Append('=');
            string a = Reg(op.A), b = Reg(op.B), c = Reg(op.C);
            string? infix = op.Op switch
            {
                WallpaperOpcode.Add => "+",
                WallpaperOpcode.Subtract => "-",
                WallpaperOpcode.Multiply => "*",
                WallpaperOpcode.Divide => "/",
                WallpaperOpcode.Less => "<",
                WallpaperOpcode.LessEqual => "<=",
                WallpaperOpcode.Greater => ">",
                WallpaperOpcode.GreaterEqual => ">=",
                WallpaperOpcode.Equal => "==",
                WallpaperOpcode.Unequal => "!=",
                WallpaperOpcode.And => "&&",
                WallpaperOpcode.Or => "||",
                _ => null
            };
            if (infix != null) text.Append(a).Append(infix).Append(b);
            else switch (op.Op)
                {
                    case WallpaperOpcode.Literal:
                        text.Append(op.Value.ToString("E9", CultureInfo.InvariantCulture)).Append('f');
                        break;
                    case WallpaperOpcode.Constant: text.Append("Constants[").Append(Digit(op.Index)).Append(']'); break;
                    case Op.ConstantPrefix:
                        text.Append("Constants[").Append(Digit(op.Index >> 2)).Append("].").Append("xyzw", 0, width);
                        break;
                    case >= Op.AddConstant and <= Op.DotConstant:
                        if (op.Op == Op.DotConstant) text.Append("dot(");
                        text.Append(a).Append(op.Op switch
                        {
                            Op.AddConstant => '+', Op.SubtractConstant => '-', Op.MultiplyConstant => '*',
                            Op.DivideConstant => '/', _ => ','
                        }).Append("Constants[").Append(Digit(op.Index >> 4)).Append("].")
                            .Append("xyzw", (op.Index >> 2) & 3, (op.Index & 3) + 1);
                        if (op.Op == Op.DotConstant) text.Append(')');
                        break;
                    case WallpaperOpcode.Spectrum16 or WallpaperOpcode.Spectrum32 or WallpaperOpcode.Spectrum64:
                        // Vertex UVs can reach either endpoint. Match integer
                        // truncation and return silence outside the declared
                        // channel. j is independently bounded above.
                        if (stage != WallpaperDialectStage.Image)
                            text.Append(a).Append(">-1.0f&&").Append(a).Append('<').Append(Digit(size)).Append(".0f?");
                        text.Append("Constants[").Append(Digit(op.Index)).Append("u+(j").Append(Digit(i))
                            .Append(">>2)][j").Append(Digit(i)).Append("&3u]");
                        if (stage != WallpaperDialectStage.Image) text.Append(":0.0f");
                        break;
                    case WallpaperOpcode.Time: text.Append("time"); break;
                    case Op.MeshPosition: text.Append("input.position"); break;
                    case Op.MeshNormal: text.Append("input.normal"); break;
                    case Op.MeshTangent: text.Append("input.tangent"); break;
                    case Op.MeshColor: text.Append("input.color"); break;
                    case Op.MeshUv: text.Append("input.uv"); break;
                    case Op.MeshUv1: text.Append("input.uv1"); break;
                    case Op.MeshRead: text.Append("input.varying").Append(Digit(op.Index)); break;
                    case Op.MeshWorld: text.Append("mul(").Append(a).Append(",world)"); break;
                    case Op.MeshDirection: text.Append("mul(").Append(a).Append(",(float3x3)world)"); break;
                    case Op.MeshViewProjection: text.Append("mul(").Append(a).Append(",viewProjection)"); break;
                    case Op.MeshMvp: text.Append("mul(mul(").Append(a).Append(",world),viewProjection)"); break;
                    case Op.MeshEye: text.Append("eyeTime.xyz"); break;
                    case Op.MeshTexel: text.Append("viewport.zw"); break;
                    case Op.MeshAmbient: text.Append("ambientHdr.xyz"); break;
                    case Op.MeshSky: text.Append("skyCount.xyz"); break;
                    case Op.MeshLightPosition: text.Append("lights[").Append(Digit(op.Index)).Append("].positionType.xyz"); break;
                    case Op.MeshLightEnergy: text.Append("lights[").Append(Digit(op.Index)).Append("].radianceRadius"); break;
                    case WallpaperOpcode.FrameTime: text.Append("delta"); break;
                    case WallpaperOpcode.Pointer: text.Append("pointer"); break;
                    case WallpaperOpcode.Parallax: text.Append("parallax"); break;
                    case WallpaperOpcode.PreviousPointer: text.Append("lastPointer"); break;
                    case WallpaperOpcode.Screen: text.Append("screenSize"); break;
                    case WallpaperOpcode.UV: text.Append("uv"); break;
                    case Op.CapturedColor: text.Append("ReadCapturedColor(uv)"); break;
                    case WallpaperOpcode.ProjectedXY: text.Append("ProjectedXY(uv)"); break;
                    case WallpaperOpcode.Resolution: text.Append("resolution").Append(Digit(op.Index)); break;
                    case WallpaperOpcode.Sample: text.Append("Sample").Append(Digit(op.Index)).Append('(').Append(a).Append(')'); break;
                    case WallpaperOpcode.Swizzle:
                        text.Append(a).Append('.');
                        for (int j = 0; j < width; j++) text.Append("xyzw"[(op.Index >> (2 * j)) & 3]);
                        break;
                    case WallpaperOpcode.Negative: text.Append('-').Append(a); break;
                    case WallpaperOpcode.Not: text.Append('!').Append(a); break;
                    case WallpaperOpcode.Select: text.Append(a).Append('?').Append(b).Append(':').Append(c); break;
                    default:
                        string name = op.Op switch
                        {
                            WallpaperOpcode.Construct => type,
                            Op.Ddx => "ddx",
                            Op.Ddy => "ddy",
                            WallpaperOpcode.Mix => "lerp",
                            WallpaperOpcode.Min => "min",
                            WallpaperOpcode.Max => "max",
                            WallpaperOpcode.Step => "step",
                            WallpaperOpcode.Pow => "pow",
                            WallpaperOpcode.Atan2 => "atan2",
                            WallpaperOpcode.Fmod => "fmod",
                            WallpaperOpcode.Dot => "dot",
                            WallpaperOpcode.Distance => "distance",
                            WallpaperOpcode.Cross => "cross",
                            WallpaperOpcode.Reflect => "reflect",
                            WallpaperOpcode.SmoothStep => "smoothstep",
                            WallpaperOpcode.Clamp => "clamp",
                            WallpaperOpcode.Abs => "abs",
                            WallpaperOpcode.Sin => "sin",
                            WallpaperOpcode.Cos => "cos",
                            WallpaperOpcode.Tan => "tan",
                            WallpaperOpcode.Asin => "asin",
                            WallpaperOpcode.Acos => "acos",
                            WallpaperOpcode.Atan => "atan",
                            WallpaperOpcode.Exp => "exp",
                            WallpaperOpcode.Exp2 => "exp2",
                            WallpaperOpcode.Log => "log",
                            WallpaperOpcode.Log2 => "log2",
                            WallpaperOpcode.Sqrt => "sqrt",
                            WallpaperOpcode.Rsqrt => "rsqrt",
                            WallpaperOpcode.Length => "length",
                            WallpaperOpcode.Normalize => "normalize",
                            WallpaperOpcode.Floor => "floor",
                            WallpaperOpcode.Ceil => "ceil",
                            WallpaperOpcode.Round => "round",
                            WallpaperOpcode.Frac => "frac",
                            WallpaperOpcode.Saturate => "saturate",
                            WallpaperOpcode.ProjectLayer => "ProjectLayer",
                            WallpaperOpcode.RgbToHsl => "ToHsl",
                            WallpaperOpcode.HslToRgb => "FromHsl",
                            WallpaperOpcode.RgbToHsv => "ToHsv",
                            WallpaperOpcode.HsvToRgb => "FromHsv",
                            WallpaperOpcode.Sign => "sign",
                            _ => throw new InvalidDataException()
                        };
                        text.Append(name).Append('(').Append(a);
                        if (op.B >= 0) text.Append(',').Append(b);
                        if (op.C >= 0) text.Append(',').Append(c);
                        if (op.D >= 0) text.Append(',').Append(Reg(op.D));
                        text.Append(')');
                        break;
                }
            text.Append(";\n");
        }
        if (widths[^1] != 4) throw new InvalidDataException();
        if (stage == WallpaperDialectStage.MeshVertex)
            return text.Append("result.position=").Append(Reg(widths.Length - 1)).Append(';').ToString();
        if (stage == WallpaperDialectStage.MeshPixel)
            return text.Append("return EncodeMesh(").Append(Reg(widths.Length - 1)).Append(");").ToString();
        return text.Append("return ").Append(Reg(widths.Length - 1)).Append(';').ToString();

        static string Digit(int n) => n.ToString(CultureInfo.InvariantCulture);
        static string Reg(int n) => n < 0 ? "" : "r" + Digit(n);
    }

    // A recognized height traversal can spend fewer texture reads only in
    // place of a bypass. The shader and scheduler must agree on the shape.
    // No operands other than the final UV may escape the traversal.
    internal static int DepthSteps(WallpaperInstruction[] code) =>
        DepthTraversal(code) is { Interpolated: false } ray ? ray.Steps : 0;

    internal static int InterpolatedDepthSteps(WallpaperInstruction[] code) =>
        DepthTraversal(code) is { Interpolated: true } ray ? ray.Steps : 0;

    // A zero height map makes every entry guard true. Keep the authored
    // sequence of FP32 subtractions and the final interpolation: multiplying
    // the ray step by N instead changes UV rounding on large images.
    internal static WallpaperInstruction[]? ZeroDepth(WallpaperInstruction[] code)
    {
        if (DepthTraversal(code) is not { Interpolated: true } ray) return null;
        var start = code[ray.State - 1];
        int prefix = ray.State - 3;
        int length = prefix + 2 * ray.Steps + 11;
        if (prefix < 0 || length > MaxInstructions || code[ray.State].A != ray.State - 1 ||
            start.B != prefix + 1 || code[start.B].A != prefix || start.A >= prefix || start.C >= prefix ||
            ray.Offset >= prefix || ray.Drop >= prefix) return null;
        var result = new WallpaperInstruction[length];
        code.AsSpan(0, prefix).CopyTo(result);
        int n = prefix;
        int uv = start.A, height = start.C;
        for (int i = 0; i < ray.Steps; i++)
        {
            uv = Append(new(Op.Subtract, uv, ray.Offset));
            height = Append(new(Op.Subtract, height, ray.Drop));
        }
        int zero = Append(new(Op.Literal));
        int previous = Append(new(Op.Add, uv, ray.Offset));
        int after = Append(new(Op.Subtract, zero, height));
        int before = Append(new(Op.Subtract, after, ray.Drop));
        int span = Append(new(Op.Subtract, after, before));
        int weight = Append(new(Op.Divide, after, span));
        int a = Append(new(Op.Multiply, previous, weight));
        int rest = Append(new(Op.Subtract, start.C, weight));
        int b = Append(new(Op.Multiply, uv, rest));
        int at = Append(new(Op.Add, a, b));
        Append(new(Op.Sample, at));
        return SampleCost(result) == 1 ? result : null;

        int Append(WallpaperInstruction op)
        {
            result[n] = op;
            return n++;
        }
    }

    internal static int DepthProbes(int steps, int samples, long pixels, long remaining)
    {
        if (steps is < 8 or > MaxIterations || samples < steps || pixels <= 0 || remaining <= 0) return 0;
        long probes = remaining / pixels - (samples - steps);
        return probes < 2 ? 0 : (int)Math.Min(probes, 4);
    }

    private readonly record struct DepthRay(int State, int Steps, int Offset, bool Subtract,
        int Drop, int Texture, int Component, int Uv, int Height, int Hit, bool Interpolated)
    {
        // In the interpolated variant the previous sample and the depth
        // difference are observable. Do not feed a partial loop to that
        // expression. Solve t = 1 - height(uv + t * ray) directly, with
        // the initial sample already available and a bounded refinement.
        // Negative reserved values are used exclusively for this variant.
        internal string HeightEstimate() => FormattableString.Invariant($$"""

            [branch] if (reserved < 0.0f) {
                uint probes = uint(clamp(-reserved, 1.0f, 4.0f));
                float2 origin = r{{State}}.xy;
                float2 ray = -float({{Steps}}) * r{{Offset}};
                float t = saturate(1.0f - r{{State}}.z);
                [loop] for (uint i = 1; i < probes; ++i) {
                    t = saturate(1.0f - Sample{{Texture}}(origin + t * ray).r);
                }
                return Sample0(origin + t * ray);
            }
            """);

        // Sample each interval at its midpoint. Treat the measured height as
        // constant in that interval to estimate the first discrete crossing.
        // The final image is still sampled at full display resolution.
        internal string Branch()
        {
            const string axes = "xyzw";
            string xy = axes.Substring(Uv, 2);
            return FormattableString.Invariant($$"""

                [branch] if (reserved >= 2.0f) {
                    uint probes = uint(min(reserved, 4.0f));
                    float2 origin = r{{State}}.{{xy}};
                    float2 offset = {{(Subtract ? "-" : "")}}r{{Offset}};
                    float height = r{{State}}.{{axes[Height]}};
                    if (height > r{{State}}.{{axes[Hit]}}) {
                        uint begin = 0;
                        [loop] for (uint i = 0; i < probes; ++i) {
                            uint end = (i + 1u) * {{Steps}}u / probes;
                            float midpoint = float((begin + end + 1u) / 2u);
                            float h = Sample{{Texture}}(origin + midpoint * offset).{{axes[Component]}};
                            if (height - float(end) * r{{Drop}} <= h || i + 1u == probes) {
                                float n = ceil((height - h) / r{{Drop}});
                                r{{State}}.{{xy}} = origin + offset * clamp(n, float(begin + 1u), float(end));
                                break;
                            }
                            begin = end;
                        }
                    }
                } else {
                """);
        }
    }

    // Called only on validated SSA. Require a straight ray, an independent
    // positive depth decrement and a single unmodified sampled channel. In
    // particular, never approximate a general feedback or accumulation loop.
    private static DepthRay? DepthTraversal(WallpaperInstruction[] code)
    {
        int first = Array.FindIndex(code, static op => op.Op == Op.Repeat);
        if (first < 0 || code[first].Index < 8) return null;
        int last = Array.FindIndex(code, static op => op.Op == Op.Carry);
        if (last <= first) return null;
        var guard = code[code[last].B];
        var state = code[code[last].C];
        if (guard.Op is not (Op.Greater or Op.Less) || state.Op != Op.Construct ||
            state.C < 0 || state.D >= 0) return null;
        int height = guard.Op == Op.Greater ? guard.A : guard.B;
        int hit = guard.Op == Op.Greater ? guard.B : guard.A;
        int h = Channel(height, 1), s = Channel(hit, 1);
        if (h < 0 || s < 0 || h == s) return null;
        int uv = -1, move = -1, drop = -1, fetch = -1, component = -1, position = 0;
        foreach (int id in (ReadOnlySpan<int>)[state.A, state.B, state.C])
        {
            var field = code[id];
            if (position == h)
            {
                if (field.Op != Op.Subtract || field.A != height || field.B >= first ||
                    !Positive(field.B)) return null;
                drop = field.B;
            }
            else if (position == s)
            {
                if (field.Op != Op.Swizzle || field.Index >> 8 != 1 ||
                    code[field.A].Op != Op.Sample || field.A <= first) return null;
                fetch = field.A;
                component = field.Index & 3;
            }
            else
            {
                if (field.Op is not (Op.Add or Op.Subtract) || field.B >= first ||
                    Channel(field.A, 2) != position || move >= 0) return null;
                uv = position++;
                move = id;
            }
            position++;
        }
        if (fetch < 0 || drop < 0 || move < 0 || code[fetch].A != move) return null;
        int texture = code[fetch].Index;
        bool interpolated = uv == 0 && h == 3 && s == 2 && component == 0 && texture == 1 &&
            code[move].Op == Op.Subtract && InterpolatedHit(code, first, last, code[move].B, drop);
        for (int i = last + 1; !interpolated && i < code.Length; i++)
        {
            var op = code[i];
            if (op.B == last || op.C == last || op.D == last ||
                op.A == last && (op.Op != Op.Swizzle || op.Index != code[code[move].A].Index)) return null;
        }
        if (last == code.Length - 1) return null;
        return new(first, code[first].Index, code[move].B, code[move].Op == Op.Subtract,
            drop, texture, component, uv, h, s, interpolated);

        int Channel(int id, int width)
        {
            var op = code[id];
            if (op.Op != Op.Swizzle || op.A != first || op.Index >> 8 != width) return -1;
            int channel = op.Index & 3;
            return width == 1 || (op.Index >> 2 & 3) == channel + 1 ? channel : -1;
        }

        bool Positive(int id)
        {
            var op = code[id];
            return op is { Op: Op.Literal, Value: >= 1e-6f } ||
                op.Op == Op.Divide && code[op.A] is { Op: Op.Literal, Value: 1 } &&
                    code[op.B] is { Op: Op.Literal, Value: >= 1 and <= MaxIterations };
        }
    }

    // Match the entire authored hit interpolation, including both depth
    // reads, the same ray step and the final unmodified source sample.
    // Any change to alpha, mixing, masks or the output texture must retain
    // the original all-or-nothing budget fallback.
    private static bool InterpolatedHit(WallpaperInstruction[] code, int first, int last, int step, int drop)
    {
        var start = code[code[first].A];
        if (start is not { Op: Op.Construct, C: >= 0, D: -1 } ||
            code[start.C] is not { Op: Op.Literal, Value: 1 } ||
            code[start.B] is not { Op: Op.Swizzle, Index: 0x100 } initial ||
            code[initial.A] != new WallpaperInstruction(Op.Sample, start.A, Index: 1) ||
            code[drop] is not { Op: Op.Divide } decrement || decrement.A != start.C ||
            code[decrement.B] is not { Op: Op.Literal } divisor || divisor.Value != code[first].Index ||
            code.Length != last + 17) return false;

        int uv = last + 1;
        int hit = uv + 1, height = uv + 2, previous = uv + 3, after = uv + 4;
        int before = uv + 8, weight = uv + 10;
        return code[uv] == new WallpaperInstruction(Op.Swizzle, last, Index: 0x204) &&
            code[hit] == new WallpaperInstruction(Op.Swizzle, last, Index: 0x102) &&
            code[height] == new WallpaperInstruction(Op.Swizzle, last, Index: 0x103) &&
            code[previous] == new WallpaperInstruction(Op.Add, uv, step) &&
            code[after] == new WallpaperInstruction(Op.Subtract, hit, height) &&
            code[uv + 5] == new WallpaperInstruction(Op.Sample, previous, Index: 1) &&
            code[uv + 6] == new WallpaperInstruction(Op.Swizzle, uv + 5, Index: 0x100) &&
            code[uv + 7] == new WallpaperInstruction(Op.Subtract, uv + 6, height) &&
            code[before] == new WallpaperInstruction(Op.Subtract, uv + 7, drop) &&
            code[uv + 9] == new WallpaperInstruction(Op.Subtract, after, before) &&
            code[weight] == new WallpaperInstruction(Op.Divide, after, uv + 9) &&
            code[uv + 11] == new WallpaperInstruction(Op.Multiply, previous, weight) &&
            code[uv + 12] == new WallpaperInstruction(Op.Subtract, start.C, weight) &&
            code[uv + 13] == new WallpaperInstruction(Op.Multiply, uv, uv + 12) &&
            code[uv + 14] == new WallpaperInstruction(Op.Add, uv + 11, uv + 13) &&
            code[uv + 15] == new WallpaperInstruction(Op.Sample, uv + 14);
    }

    // Bound scalar work as well as texture reads. A non-linear gather may
    // have one power operation per tap and no nested control flow. Swizzles
    // and constructors still count towards the body length cap.
    private static void CheckTableCost(WallpaperInstruction[] code, ReadOnlySpan<int> widths,
        int first, int end, int count)
    {
        int cost = 4 + widths[end];
        for (int i = first + 1; i < end; i++)
        {
            var op = code[i];
            cost += op.Op switch
            {
                Op.Swizzle or Op.Construct => 0,
                Op.Dot => 2 * widths[op.A],
                Op.Pow => 4 * widths[i],
                Op.Divide => 2 * widths[i],
                _ => widths[i]
            };
        }
        if (cost * count > MaxIterations * 32) throw new InvalidDataException();
    }

    // Independently verify the same cost in the parent and the worker.
    // A recurrence is one flat, statically capped region with a single
    // dependent read and a single state vector. No nested regions, expensive
    // functions, or references to temporaries outside their scope.
    internal static int SampleCost(ReadOnlySpan<WallpaperInstruction> code,
        WallpaperDialectStage stage = WallpaperDialectStage.Image, bool reducedGather = false)
    {
        if (code.Length == 0 || code.Length > (stage == WallpaperDialectStage.MeshVertex ?
            MaxVertexInstructions : MaxInstructions)) throw new InvalidDataException();
        int first = -1, last = -1, samples = 0, reads = 0, taps = 0, blends = 0;
        int kernel = -1, sum = -1, bands = 0;
        int arithmetic = 0;
        bool captured = false, table = false, power = false, packed = false;
        for (int i = 0; i < code.Length; i++)
        {
            var op = code[i];
            if (op.Op == Op.SineSum)
            {
                if (stage != WallpaperDialectStage.Image || bands != 0 || op.Index is not (32 or 64))
                    throw new InvalidDataException();
                bands = op.Index;
            }
            if (op.Op is Op.KernelOffset or Op.TableOffset)
            {
                if (stage != WallpaperDialectStage.Image || kernel >= 0 || first >= 0)
                    throw new InvalidDataException();
                kernel = i;
                table = op.Op == Op.TableOffset;
                if (table && (op.Index & 255) is < 2 or > MaxIterations) throw new InvalidDataException();
            }
            else if (op.Op is Op.KernelSum or Op.TableSum)
            {
                if (kernel < 0 || op.A != kernel || sum >= 0 || op.B <= kernel || op.B >= i || reads != 1 ||
                    table != (op.Op == Op.TableSum) || table && (op.C < 0 || op.C >= kernel))
                    throw new InvalidDataException();
                sum = i;
                samples += table ? (code[kernel].Index & 255) - 1 : 8;
            }
            else if (kernel >= 0 && sum < 0)
            {
                if (table)
                {
                    if (i - kernel > 20 || op.Op is not (Op.Swizzle or Op.Construct or Op.Sample or Op.Add or
                        Op.Subtract or Op.Multiply or Op.Divide or Op.Max or Op.Min or Op.Dot or Op.Saturate or Op.Pow) ||
                        power && op.Op == Op.Pow) throw new InvalidDataException();
                    power |= op.Op == Op.Pow;
                }
                else if (op.Op is not (Op.Swizzle or Op.Construct or Op.Sample or Op.Add or Op.Subtract or
                    Op.Multiply or Op.Divide or Op.Max or Op.Min or Op.Length or Op.Dot or Op.SmoothStep))
                    throw new InvalidDataException();
                if (op.Op == Op.Sample) reads++;
            }
            else if (sum >= 0 && (Local(op.A) || Local(op.B) || Local(op.C) || Local(op.D)))
                throw new InvalidDataException();
            // In addition to the wire limit, pay for the entire fixed blend:
            // 13 RGB operations and three scalar comparisons and selections.
            // Register routing has no arithmetic, but still consumes IR slots.
            if (op.Op >= Op.Rotate2)
            {
                packed = true;
                // Two transcendentals, four products and two sums, as in the
                // unpacked common-header rotation. Uniform reads add no ALU.
                arithmetic += op.Op == Op.Rotate2 ? 8 : 1;
            }
            else if (op.Op == Op.SoftLight)
            {
                if (stage != WallpaperDialectStage.Image || ++blends > 1) throw new InvalidDataException();
                arithmetic += 13 * 3 + 6;
            }
            else if (op.Op is not (Op.Swizzle or Op.Construct)) arithmetic++;
            if (op.Op == WallpaperOpcode.Repeat)
            {
                if (first >= 0 || op.Index is < 1 or > MaxIterations) throw new InvalidDataException();
                first = i;
            }
            else if (op.Op == WallpaperOpcode.Carry)
            {
                if (first < 0 || last >= 0 || first != op.A || reads != 1)
                    throw new InvalidDataException();
                last = i;
            }
            else if (last >= 0 && (Hidden(op.A) || Hidden(op.B) || Hidden(op.C) || Hidden(op.D)))
                throw new InvalidDataException();
            else if (first >= 0 && last < 0)
            {
                if (i - first > 12 || op.Op is not (WallpaperOpcode.Swizzle or WallpaperOpcode.Construct or
                    WallpaperOpcode.Sample or WallpaperOpcode.Add or WallpaperOpcode.Subtract or
                    WallpaperOpcode.Multiply or WallpaperOpcode.Literal or >= WallpaperOpcode.Less and <= WallpaperOpcode.Unequal))
                    throw new InvalidDataException();
                if (op.Op == WallpaperOpcode.Sample) reads++;
            }
            if (op.Op == WallpaperOpcode.Sample) samples++;
            if (op.Op == Op.CapturedColor)
            {
                if (stage != WallpaperDialectStage.Image || captured) throw new InvalidDataException();
                samples += 4;
                captured = true;
            }
            if (op.Op == Op.LinearGather)
            {
                if (stage != WallpaperDialectStage.Image || op.Index is < 4 or > MaxIterations)
                    throw new InvalidDataException();
                taps += op.Index;
            }
        }
        if (packed && (stage != WallpaperDialectStage.Image || arithmetic > MaxInstructions ||
            kernel >= 0 || first >= 0 || taps != 0 || bands != 0 || captured || blends != 0))
            throw new InvalidDataException();
        if (kernel >= 0)
        {
            int limit = table ? (code[kernel].Index & 255) + 3 : MaxSamples;
            if (sum < 0 || first >= 0 || taps != 0 || bands != 0 || captured || blends != 0 || samples > limit)
                throw new InvalidDataException();
            return samples;
        }
        if (bands != 0)
        {
            // Charge a full tap per term even though all three operands
            // are read from uniforms. Never combine two iteration budgets.
            if (kernel >= 0 || first >= 0 || taps != 0 || blends != 0 || captured || samples > 3)
                throw new InvalidDataException();
            return samples + bands;
        }
        if (captured && (first >= 0 || taps != 0 || samples > MaxSamples)) throw new InvalidDataException();
        if (blends != 0 && (arithmetic > MaxInstructions || first >= 0 || taps != 0))
            throw new InvalidDataException();
        if (taps > 0)
        {
            if (first >= 0 || samples != 0 ||
                taps > MaxIterations && (!reducedGather || !IndependentGathers(code))) throw new InvalidDataException();
            return taps;
        }
        if (first < 0)
        {
            if (samples > MaxSamples && (samples != 13 || !NormalizedFilter(code))) throw new InvalidDataException();
            return samples;
        }
        if (last < 0 || samples > 4) throw new InvalidDataException();
        return samples + code[first].Index - 1;

        bool Hidden(int id) => id >= first && id < last;
        bool Local(int id) => id >= kernel && id < sum;
    }

    // Reduced intermediate targets can fit several independent short rays.
    // Both compiler processes verify the shape and return the full cost.
    // Only graph placement can verify the actual target's pixel count.
    private static bool IndependentGathers(ReadOnlySpan<WallpaperInstruction> code)
    {
        Span<bool> dependent = stackalloc bool[code.Length];
        int count = 0, length = 0;
        for (int i = 0; i < code.Length; i++)
        {
            var op = code[i];
            if (op.A >= i || op.B >= i || op.C >= i || op.D >= i) return false;
            bool prior = op.A >= 0 && dependent[op.A] || op.B >= 0 && dependent[op.B] ||
                op.C >= 0 && dependent[op.C] || op.D >= 0 && dependent[op.D];
            if (op.Op == Op.LinearGather)
            {
                if (prior || op.D >= 0 || op.Index > MaxIterations / 2 || ++count > 4 ||
                    length != 0 && length != op.Index) return false;
                length = op.Index;
            }
            dependent[i] = prior || op.Op == Op.LinearGather;
        }
        return true;
    }

    // A slightly longer fixed linear kernel is safe only if every fetch is
    // independent and contributes exactly once with a normalized weight.
    // The scene still pays for all taps, including in a projected final pass.
    private static bool NormalizedFilter(ReadOnlySpan<WallpaperInstruction> code)
    {
        Span<int> terms = stackalloc int[code.Length];
        int count = 0, slot = -1;
        double weight = 0;
        for (int i = 0; i < code.Length; i++)
        {
            var op = code[i];
            int a = op.A, b = op.B;
            if (a >= i || b >= i || op.C >= i || op.D >= i ||
                op.C >= 0 && terms[op.C] != 0 || op.D >= 0 && terms[op.D] != 0) return false;
            int left = a < 0 ? 0 : terms[a], right = b < 0 ? 0 : terms[b];
            terms[i] = 0;
            if (op.Op == WallpaperOpcode.Sample)
            {
                if (left != 0 || count != 0 && slot != op.Index) return false;
                slot = op.Index;
                terms[i] = -(1 << count++);
            }
            else if (op.Op == WallpaperOpcode.Multiply && (left < 0 || right < 0))
            {
                int factor = left < 0 ? b : a;
                if (factor < 0 || code[factor].Op != WallpaperOpcode.Literal ||
                    !(code[factor].Value is > 0 and <= 1)) return false;
                weight += code[factor].Value;
                terms[i] = -Math.Min(left, right);
            }
            else if (op.Op == WallpaperOpcode.Add && left > 0 && right > 0 && (left & right) == 0)
                terms[i] = left | right;
            else if (left != 0 || right != 0 || op.Op is not (WallpaperOpcode.Literal or WallpaperOpcode.Constant or
                WallpaperOpcode.Resolution or WallpaperOpcode.Swizzle or WallpaperOpcode.UV or WallpaperOpcode.Construct or
                WallpaperOpcode.Multiply or WallpaperOpcode.Divide or WallpaperOpcode.Add or
                WallpaperOpcode.Subtract or WallpaperOpcode.Negative)) return false;
        }
        return terms[^1] == (1 << count) - 1 && Math.Abs(weight - 1) <= .0001;
    }

    internal static int SpectrumSize(WallpaperOpcode op) => op switch
    {
        WallpaperOpcode.Spectrum16 => 16,
        WallpaperOpcode.Spectrum32 => 32,
        WallpaperOpcode.Spectrum64 => 64,
        _ => 0
    };

    // Recompute all types at both ends. Index carries a slot or a packed
    // swizzle (length in the high byte, 2-bit components starting at bit 0).
    internal static int Check(WallpaperInstruction op, ReadOnlySpan<int> widths, int constants, int textures,
        WallpaperDialectStage stage = WallpaperDialectStage.Image)
    {
        int a = Width(op.A, widths), b = Width(op.B, widths), c = Width(op.C, widths), d = Width(op.D, widths);
        if (a == 0 && b != 0 || b == 0 && c != 0 || c == 0 && d != 0 ||
            op.Op != WallpaperOpcode.Literal && op.Value != 0 ||
            op.Op is not (WallpaperOpcode.Constant or Op.ConstantPrefix or WallpaperOpcode.Sample or WallpaperOpcode.Resolution or
                WallpaperOpcode.Swizzle or WallpaperOpcode.Repeat or Op.LinearGather or Op.SineSum or Op.MeshRead or Op.MeshWrite or
                Op.MeshLightPosition or Op.MeshLightEnergy or Op.TableOffset or >= Op.AddConstant and <= Op.DotConstant) &&
            op.Index != 0 && SpectrumSize(op.Op) == 0)
            throw new InvalidDataException();
        int n = d != 0 ? 4 : c != 0 ? 3 : b != 0 ? 2 : a != 0 ? 1 : 0;
        bool numbers = Math.Max(Math.Max(a, b), Math.Max(c, d)) < Boolean;
        if (stage != WallpaperDialectStage.Image)
        {
            bool vertex = stage == WallpaperDialectStage.MeshVertex;
            if (!vertex && stage != WallpaperDialectStage.MeshPixel ||
                vertex && op.Op == Op.Sample || op.Op is Op.Repeat or Op.Carry or Op.ProjectLayer or
                    Op.UV or Op.Pointer or Op.PreviousPointer or Op.Parallax or >= Op.RgbToHsl and <= Op.HsvToRgb)
                throw new InvalidDataException();
            switch (op.Op)
            {
                case Op.MeshPosition or Op.MeshNormal when vertex && n == 0: return 3;
                case Op.MeshTangent or Op.MeshColor when vertex && n == 0: return 4;
                case Op.MeshUv or Op.MeshUv1 when vertex && n == 0: return 2;
                case Op.MeshRead when !vertex && n == 0 && (uint)op.Index < 8: return 4;
                // A write is an export, never a register that can be read.
                case Op.MeshWrite when vertex && n == 1 && numbers && (uint)op.Index < 8: return 0;
                case Op.MeshWorld or Op.MeshViewProjection or Op.MeshMvp when n == 1 && a == 4: return 4;
                case Op.MeshDirection when n == 1 && a == 3: return 3;
                case Op.MeshEye or Op.MeshAmbient or Op.MeshSky when n == 0: return 3;
                case Op.MeshTexel when n == 0: return 2;
                case Op.MeshLightPosition when n == 0 && (uint)op.Index < 4: return 3;
                case Op.MeshLightEnergy when n == 0 && (uint)op.Index < 4: return 4;
                case Op.Ddx or Op.Ddy when !vertex && n == 1 && numbers: return a;
                case Op.Sample when n == 1 && a == 2 && (uint)op.Index < 6 && (textures & 1 << op.Index) != 0: return 4;
            }
        }
        switch (op.Op)
        {
            case WallpaperOpcode.Repeat when n == 1 && numbers && op.Index is >= 1 and <= MaxIterations: return a;
            case Op.KernelOffset when stage == WallpaperDialectStage.Image && n == 0: return 2;
            case Op.KernelSum when stage == WallpaperDialectStage.Image && n == 2 && a == 2 && b == 1: return 1;
            case Op.TableOffset when stage == WallpaperDialectStage.Image && n == 0 &&
                (op.Index & 255) is >= 2 and <= MaxIterations &&
                (uint)(op.Index >> 8) <= MaxConstants && (op.Index >> 8) + ((op.Index & 255) + 1) / 2 <= constants:
                return 2;
            case Op.TableSum when stage == WallpaperDialectStage.Image && n == 3 && a == 2 && b == c && numbers: return b;
            case Op.SineSum when stage == WallpaperDialectStage.Image && n == 2 && a == 1 && b == 1 &&
                op.Index is 32 or 64 && constants >= op.Index / 2 + 8: return 2;
            case Op.Ddx or Op.Ddy when stage == WallpaperDialectStage.Image && n == 1 && numbers: return a;
            case WallpaperOpcode.Carry when n == 3 && a < Boolean && b == Boolean && a == c: return a;
            case WallpaperOpcode.Literal when n == 0 && Math.Abs(op.Value) <= 1e10f: return 1;
            case WallpaperOpcode.Constant when n == 0 && (uint)op.Index < constants: return 4;
            // Low two bits encode the number of consecutive lanes from X, minus one.
            case Op.ConstantPrefix when stage == WallpaperDialectStage.Image && n == 0 &&
                (uint)(op.Index >> 2) < constants: return (op.Index & 3) + 1;
            case Op.Rotate2 when stage == WallpaperDialectStage.Image && n == 2 && a == 2 && b == 1:
                return 2;
            case >= Op.AddConstant and <= Op.DotConstant when stage == WallpaperDialectStage.Image &&
                n == 1 && numbers && (uint)(op.Index >> 4) < constants:
                int lanes = (op.Index & 3) + 1;
                if (((op.Index >> 2) & 3) + lanes > 4) throw new InvalidDataException();
                if (op.Op == Op.DotConstant)
                    return a == lanes && a >= 2 ? 1 : throw new InvalidDataException();
                if (a != lanes && a != 1 && lanes != 1) throw new InvalidDataException();
                return Math.Max(a, lanes);
            case WallpaperOpcode.Spectrum16 or WallpaperOpcode.Spectrum32 or WallpaperOpcode.Spectrum64
                when n == 1 && a == 1 && op.Index >= 0 && op.Index <= constants - SpectrumSize(op.Op) / 4: return 1;
            case WallpaperOpcode.Time or WallpaperOpcode.FrameTime when n == 0: return 1;
            case Op.CapturedColor when stage == WallpaperDialectStage.Image && n == 0 && (textures & 1) != 0: return 4;
            case WallpaperOpcode.UV or WallpaperOpcode.Pointer or WallpaperOpcode.PreviousPointer or
                WallpaperOpcode.Parallax when n == 0: return 2;
            case WallpaperOpcode.Screen when n == 0: return 3;
            case WallpaperOpcode.ProjectedXY when stage == WallpaperDialectStage.Image && n == 0: return 2;
            case WallpaperOpcode.ProjectLayer when n == 1 && a == 4: return 4;
            case Op.SoftLight when stage == WallpaperDialectStage.Image && n == 2 && a == 3 && b == 3: return 3;
            case Op.LinearGather when stage == WallpaperDialectStage.Image && a == 2 && b == 2 &&
                (n == 3 && c == 4 || n == 4 && c == 3 && d == 3) &&
                (textures & 1) != 0 && op.Index is >= 4 and <= MaxIterations: return 4;
            case >= WallpaperOpcode.RgbToHsl and <= WallpaperOpcode.HsvToRgb when n == 1 && a == 3: return 3;
            case WallpaperOpcode.Resolution when n == 0:
            case WallpaperOpcode.Sample when n == 1 && a == 2:
                if ((uint)op.Index < 4 && (textures & (1 << op.Index)) != 0) return 4;
                break;
            case WallpaperOpcode.Swizzle when n == 1 && numbers:
                int length = op.Index >> 8;
                if (length is < 1 or > 4 || (op.Index & 255) >= 1 << (2 * length)) break;
                for (int i = 0; i < length; i++)
                    if (((op.Index >> (i * 2)) & 3) >= a) throw new InvalidDataException();
                return length;
            case WallpaperOpcode.Construct when numbers && n >= 2 && a + b + c + d <= 4: return a + b + c + d;
            case WallpaperOpcode.Not when a == Boolean && n == 1:
            case WallpaperOpcode.And or WallpaperOpcode.Or when a == Boolean && b == Boolean && n == 2:
            case >= WallpaperOpcode.Less and <= WallpaperOpcode.Unequal when n == 2 && a == 1 && b == 1:
                return Boolean;
            case WallpaperOpcode.Select when n == 3 && a == Boolean && b == c: return b;
            case WallpaperOpcode.Negative or >= WallpaperOpcode.Abs and <= WallpaperOpcode.Sign when numbers && n == 1:
                return op.Op == WallpaperOpcode.Length ? 1 : a;
            case WallpaperOpcode.Dot or WallpaperOpcode.Distance when numbers && n == 2 && a == b: return 1;
            case WallpaperOpcode.Cross when n == 2 && a == 3 && b == 3: return 3;
            case WallpaperOpcode.Reflect when numbers && n == 2 && a == b: return a;
            case >= WallpaperOpcode.Add and <= WallpaperOpcode.Divide or >= WallpaperOpcode.Min and <= WallpaperOpcode.Fmod
                when numbers && n == 2 && (a == b || a == 1 || b == 1):
                return Math.Max(a, b);
            case WallpaperOpcode.Mix or WallpaperOpcode.SmoothStep or WallpaperOpcode.Clamp when numbers && n == 3:
                int size = Math.Max(a, Math.Max(b, c));
                if ((a == size || a == 1) && (b == size || b == 1) && (c == size || c == 1)) return size;
                break;
        }
        throw new InvalidDataException();

        static int Width(int id, ReadOnlySpan<int> types) =>
            id == -1 ? 0 : (uint)id < (uint)types.Length && types[id] != 0 ? types[id] : throw new InvalidDataException();
    }
}
