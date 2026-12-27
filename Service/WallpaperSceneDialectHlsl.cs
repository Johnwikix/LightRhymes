using System;
using System.Globalization;
using System.IO;
using System.Text;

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
    Round, Frac, Saturate, Sign, FrameTime, Pointer, PreviousPointer, Screen, ProjectLayer
}

internal readonly record struct WallpaperInstruction(WallpaperOpcode Op, int A = -1, int B = -1,
    int C = -1, int D = -1, int Index = 0, float Value = 0);

internal static class WallpaperDialectHlsl
{
    internal const int MaxInstructions = 192;
    internal const int MaxConstants = 16;
    internal const int MaxSamples = 12;
    internal const int MaxPrograms = 8;
    internal const int Boolean = 5;

    internal static string Emit(WallpaperInstruction[] instructions, int constantCount, int textureMask, int samples)
    {
        if (instructions.Length is 0 or > MaxInstructions || (uint)constantCount > MaxConstants ||
            (uint)textureMask > 15 || (uint)samples > MaxSamples) throw new InvalidDataException();
        Span<int> widths = stackalloc int[instructions.Length];
        var text = new StringBuilder();
        for (int i = 0; i < instructions.Length; i++)
        {
            var op = instructions[i];
            int width = widths[i] = Check(op, widths[..i], constantCount, textureMask);
            if (op.Op == WallpaperOpcode.Sample && --samples < 0) throw new InvalidDataException();
            string type = width switch { Boolean => "bool", 1 => "float", _ => "float" + Digit(width) };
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
                    case WallpaperOpcode.Time: text.Append("time"); break;
                    case WallpaperOpcode.FrameTime: text.Append("delta"); break;
                    case WallpaperOpcode.Pointer: text.Append("pointer"); break;
                    case WallpaperOpcode.PreviousPointer: text.Append("lastPointer"); break;
                    case WallpaperOpcode.Screen: text.Append("screenSize"); break;
                    case WallpaperOpcode.UV: text.Append("uv"); break;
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
        if (widths[^1] != 4 || samples != 0) throw new InvalidDataException();
        return text.Append("return ").Append(Reg(widths.Length - 1)).Append(';').ToString();

        static string Digit(int n) => n.ToString(CultureInfo.InvariantCulture);
        static string Reg(int n) => n < 0 ? "" : "r" + Digit(n);
    }

    // Recompute all types at both ends. Index carries a slot or a packed
    // swizzle (length in the high byte, 2-bit components starting at bit 0).
    internal static int Check(WallpaperInstruction op, ReadOnlySpan<int> widths, int constants, int textures)
    {
        int a = Width(op.A, widths), b = Width(op.B, widths), c = Width(op.C, widths), d = Width(op.D, widths);
        if (a == 0 && b != 0 || b == 0 && c != 0 || c == 0 && d != 0 ||
            op.Op != WallpaperOpcode.Literal && op.Value != 0 ||
            op.Op is not (WallpaperOpcode.Constant or WallpaperOpcode.Sample or WallpaperOpcode.Resolution or
                WallpaperOpcode.Swizzle) && op.Index != 0) throw new InvalidDataException();
        int n = d != 0 ? 4 : c != 0 ? 3 : b != 0 ? 2 : a != 0 ? 1 : 0;
        bool numbers = Math.Max(Math.Max(a, b), Math.Max(c, d)) < Boolean;
        switch (op.Op)
        {
            case WallpaperOpcode.Literal when n == 0 && Math.Abs(op.Value) <= 1e10f: return 1;
            case WallpaperOpcode.Constant when n == 0 && (uint)op.Index < constants: return 4;
            case WallpaperOpcode.Time or WallpaperOpcode.FrameTime when n == 0: return 1;
            case WallpaperOpcode.UV or WallpaperOpcode.Pointer or WallpaperOpcode.PreviousPointer when n == 0: return 2;
            case WallpaperOpcode.Screen when n == 0: return 3;
            case WallpaperOpcode.ProjectLayer when n == 1 && a == 4: return 4;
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
            id == -1 ? 0 : (uint)id < (uint)types.Length ? types[id] : throw new InvalidDataException();
    }
}
