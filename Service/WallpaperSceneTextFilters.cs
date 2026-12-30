using System;
using System.Numerics;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

// Closed native operations for local premultiplied RGBA8 inputs. Match
// data flow, including all swizzles, rather than a material name or path.
// Other blend modes, masks, time functions and audio variants stay generic.
internal abstract record WallpaperTextFilter(WallpaperDialect Inputs) : WallpaperPass(null, 0)
{
    internal abstract void Write(Span<Vector4> constants, double seconds, Vector2 pointer, WallpaperScriptPlayer? scripts);

    protected static WallpaperDialect? SingleInput(WallpaperPass pass, int reads, ReadOnlySpan<int> widths)
    {
        if (pass is not WallpaperDialect
            {
                Graph: { Feedback.Length: 0, History: null, Steps: [{ Inputs:
                    [{ Slot: 0, Resource: 0, Kind: WallpaperInputKind.Resource }] }] },
                TextureMask: 1, Mask: null, TimeOffset: null, OpacityMask: null,
                TerminalMask: false, NativeFallback: null, LitInput: false, RepeatSource: false,
                Audio.Length: 0
            } program || program.Samples != reads || program.Constants.Length != widths.Length ||
            Array.Exists(program.Textures, static texture => texture != null)) return null;
        foreach (var value in program.Constants)
            if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) ||
                !float.IsFinite(value.Z) || !float.IsFinite(value.W)) return null;
        foreach (var binding in program.Bindings)
            if ((uint)binding.Slot >= widths.Length || binding.Width != widths[binding.Slot]) return null;
        return program;
    }

    internal WallpaperTextFilter ForDrawing() => this with
    {
        Graph = null,
        Visibility = null,
        Inputs = Inputs with { Graph = null, Textures = [], Instructions = [], Program = null,
            CanvasProgram = null, Reservation = null, Visibility = null }
    };
}

internal sealed record WallpaperChannelShift(WallpaperDialect Inputs, float Period) : WallpaperTextFilter(Inputs)
{
    internal const int Reads = 4;

    internal static WallpaperChannelShift? Match(WallpaperPass pass)
    {
        if (SingleInput(pass, Reads, [1, 1, 1, 1, 1, 1]) is not { Instructions.Length: 49 } program) return null;

        var code = program.Instructions;
        float period = code[8].Value / code[9].Value;
        if (!(code[8].Value is >= .001f and <= 65536 && code[9].Value is >= .001f and <= 65536 &&
            period is >= .001f and <= 65536) || !float.IsFinite(code[40].Value)) return null;

        // The first six scalar constants control pointer scale, time scale,
        // the three displacements and the blend factor. The discarded fourth
        // lane of the RGB constructor cannot affect output alpha.
        const int x = 1 << 8, xy = (2 << 8) | 4, xyz = (3 << 8) | 36;
        Span<WallpaperInstruction> expected = stackalloc WallpaperInstruction[49];
        int i = 0;
        expected[i++] = new(Op.UV);
        expected[i++] = new(Op.Pointer);
        expected[i++] = new(Op.Sample, 0);
        expected[i++] = new(Op.Constant);
        expected[i++] = new(Op.Swizzle, 3, Index: x);
        expected[i++] = new(Op.Multiply, 1, 4);
        expected[i++] = new(Op.Swizzle, 5, Index: x);
        expected[i++] = new(Op.Time);
        expected[i++] = new(Op.Literal, Value: code[8].Value);
        expected[i++] = new(Op.Literal, Value: code[9].Value);
        expected[i++] = new(Op.Divide, 8, 9);
        expected[i++] = new(Op.Fmod, 7, 10);
        expected[i++] = new(Op.Constant, Index: 1);
        expected[i++] = new(Op.Swizzle, 12, Index: x);
        expected[i++] = new(Op.Multiply, 11, 13);
        expected[i++] = new(Op.Add, 0, 14);
        for (int channel = 0; channel < 3; channel++)
        {
            int start = i;
            expected[i++] = new(Op.Constant, Index: 2 + channel);
            expected[i++] = new(Op.Swizzle, start, Index: x);
            expected[i++] = new(Op.Multiply, start + 1, 2);
            expected[i++] = new(Op.Add, start + 2, 6);
            expected[i++] = new(Op.Swizzle, start + 3, Index: xy);
            expected[i++] = new(Op.Subtract, 15, start + 4);
            expected[i++] = new(Op.Sample, start + 5);
        }
        expected[i++] = new(Op.Swizzle, 22, Index: x);
        expected[i++] = new(Op.Swizzle, 29, Index: x + 1);
        expected[i++] = new(Op.Swizzle, 36, Index: x + 2);
        expected[i++] = new(Op.Literal, Value: code[40].Value);
        expected[i++] = new(Op.Construct, 37, 38, 39, 40);
        expected[i++] = new(Op.Swizzle, 41, Index: xyz);
        expected[i++] = new(Op.Swizzle, 2, Index: xyz);
        expected[i++] = new(Op.Constant, Index: 5);
        expected[i++] = new(Op.Swizzle, 44, Index: x);
        expected[i++] = new(Op.Mix, 43, 42, 45);
        expected[i++] = new(Op.Swizzle, 2, Index: x + 3);
        expected[i] = new(Op.Construct, 46, 47);
        if (!expected.SequenceEqual(code)) return null;

        return new(program, period) { Graph = program.Graph, Visibility = program.Visibility };
    }

    internal override void Write(Span<Vector4> constants, double seconds, Vector2 pointer, WallpaperScriptPlayer? scripts)
    {
        Span<Vector4> values = stackalloc Vector4[6];
        Inputs.UpdateConstants(values, seconds, scripts, default, default);
        constants[4] = new((float)(seconds % (5 * 86400)), Period, values[1].X, pointer.X * values[0].X);
        constants[5] = new(values[2].X, values[3].X, values[4].X, values[5].X);
    }
}

// Two separable filters in a downsample/combine chain. The horizontal
// result is raw RGBA, so the pair must be substituted atomically. A
// translated combine also consumes the vertical result as raw data.
internal sealed record WallpaperAxisFilter(WallpaperDialect Inputs, bool Vertical,
    Vector4 Outer, Vector3 Inner) : WallpaperTextFilter(Inputs)
{
    internal const int Reads = 13;
    internal bool RawOutput { get; init; }

    internal static WallpaperSequence? Match(WallpaperPass pass, bool translatedCombine = false)
    {
        if (pass is not WallpaperSequence
            {
                Operators: [WallpaperBlur { Precise: false } first, WallpaperDialect x,
                    WallpaperDialect y, var last],
                Graph: { History: null, Feedback.Length: 0, Resources.Length: 5,
                    Steps: [{ Inputs: [{ Slot: 0, Resource: 0 }] },
                        { Inputs: [{ Slot: 0, Resource: 1 }] },
                        { Inputs: [{ Slot: 0, Resource: 2 }] },
                        { Inputs: [{ Slot: 0, Resource: 3 }, { Slot: 2, Resource: 0 }] }] } graph,
                ProjectedReads: null, TerminalMask: false
            } sequence) return null;
        if (translatedCombine ? last is not WallpaperDialect : last is not WallpaperBlur { Precise: false })
            return null;
        for (int i = 0; i < graph.Steps.Length; i++)
        {
            var step = graph.Steps[i];
            if (step.Kind != WallpaperOperationKind.Draw || step.Output != i + 1 ||
                Array.Exists(step.Inputs, static edge => edge.Kind != WallpaperInputKind.Resource)) return null;
            if (i < 3 && (graph.Resources[i + 1] is not { Address: null, LastRead: var lastRead,
                    Format: "rgba_backbuffer" or "rgba8888" } target || lastRead != i + 1 ||
                !target.CanCopyTo(graph.Resources[1]))) return null;
        }
        if (Axis(x, false) is not { } horizontal || Axis(y, true) is not { } vertical ||
            horizontal.Outer != vertical.Outer || horizontal.Inner != vertical.Inner) return null;
        if (translatedCombine) vertical = vertical with { RawOutput = true };
        return sequence with { Operators = [first, horizontal, vertical, last] };
    }

    private static WallpaperAxisFilter? Axis(WallpaperDialect input, bool vertical)
    {
        if (input is not { Instructions.Length: 105, Samples: Reads, Constants.Length: 1,
                TextureMask: 1, Mask: null, TimeOffset: null, OpacityMask: null, Visibility: null,
                TerminalMask: false, NativeFallback: null, LitInput: false, RepeatSource: false,
                Audio.Length: 0, Bindings: [] or [{ Slot: 0, Width: 2 }] } ||
            Array.Exists(input.Textures, static image => image != null) ||
            !float.IsFinite(input.Constants[0].X) || !float.IsFinite(input.Constants[0].Y)) return null;

        // Match every instruction, including the left-to-right addition
        // order, mirror references and RGBA output. Only positive literal
        // coefficients may vary. The axis scales remain live uniforms.
        const int x = 256, y = 257;
        var code = input.Instructions;
        Span<WallpaperInstruction> expected = stackalloc WallpaperInstruction[105];
        int k = 0;
        expected[k++] = new(Op.UV);
        if (vertical) expected[k++] = new(Op.Literal);
        int scale = k;
        expected[k++] = new(Op.Constant);
        expected[k++] = new(Op.Swizzle, scale, Index: vertical ? y : x);
        expected[k++] = new(Op.Resolution);
        expected[k++] = new(Op.Swizzle, scale + 2, Index: vertical ? y + 2 : x + 2);
        expected[k++] = new(Op.Divide, scale + 1, scale + 3);
        if (!vertical) expected[k++] = new(Op.Literal);
        int dx = vertical ? 1 : 5;
        const int dy = 6;
        int u = k, v = -1;
        expected[k++] = new(Op.Swizzle, 0, Index: x);
        Span<int> offsetsX = stackalloc int[7], offsetsY = stackalloc int[7], coords = stackalloc int[Reads];
        coords[6] = 0;
        for (int distance = 6; distance > 0; distance--)
        {
            int factor = k;
            if (distance > 1) expected[k++] = new(Op.Literal, Value: distance);
            offsetsX[distance] = distance == 1 ? dx : k;
            if (distance > 1) expected[k++] = new(Op.Multiply, dx, factor);
            int left = k;
            expected[k++] = new(Op.Subtract, u, offsetsX[distance]);
            if (distance == 6)
            {
                v = k;
                expected[k++] = new(Op.Swizzle, 0, Index: y);
            }
            offsetsY[distance] = distance == 1 ? dy : k;
            if (distance > 1) expected[k++] = new(Op.Multiply, dy, factor);
            int top = k;
            expected[k++] = new(Op.Subtract, v, offsetsY[distance]);
            coords[6 - distance] = k;
            expected[k++] = new(Op.Construct, left, top);
        }
        for (int distance = 1; distance <= 6; distance++)
        {
            int right = k;
            expected[k++] = new(Op.Add, u, offsetsX[distance]);
            expected[k++] = new(Op.Add, v, offsetsY[distance]);
            coords[6 + distance] = k;
            expected[k++] = new(Op.Construct, right, right + 1);
        }
        Span<int> weights = stackalloc int[7];
        Span<float> values = stackalloc float[7];
        double sum = 0;
        for (int tap = 0; tap < Reads; tap++)
        {
            int sample = k;
            expected[k++] = new(Op.Sample, coords[tap]);
            int weight = Math.Min(tap, Reads - 1 - tap);
            if (tap <= 6)
            {
                if (!(code[k].Value is > 0 and < 1)) return null;
                weights[tap] = k;
                values[tap] = code[k].Value;
                expected[k++] = new(Op.Literal, Value: values[tap]);
            }
            sum += values[weight];
            int product = k;
            expected[k++] = new(Op.Multiply, sample, weights[weight]);
            if (tap != 0) expected[k++] = new(Op.Add, sample - 1, product);
        }
        if (Math.Abs(sum - 1) > .0001 || !expected.SequenceEqual(code)) return null;
        return new(input, vertical, new(values[0], values[1], values[2], values[3]),
            new(values[4], values[5], values[6]));
    }

    internal override void Write(Span<Vector4> constants, double seconds, Vector2 pointer, WallpaperScriptPlayer? scripts)
    {
        Span<Vector4> values = stackalloc Vector4[1];
        Inputs.UpdateConstants(values, seconds, scripts, default, default);
        constants[4] = Outer;
        constants[5] = new(Inner, RawOutput ? 2 : Vertical ? 1 : 0);
        constants[6] = values[0];
    }
}

internal sealed record WallpaperTextShadow(WallpaperDialect Inputs) : WallpaperTextFilter(Inputs)
{
    internal const int Reads = 2;

    internal static WallpaperTextShadow? Match(WallpaperPass pass)
    {
        if (SingleInput(pass, Reads, [2, 1, 3, 1]) is not { Instructions.Length: 41 } program) return null;
        const int x = 1 << 8, xy = (2 << 8) | 4, xyz = (3 << 8) | 36;
        // A percentage offset, alpha threshold and value-preserving color
        // blend. Both conditionals must fall back to the original RGBA.
        ReadOnlySpan<WallpaperInstruction> signature =
        [
            new(Op.UV), new(Op.Literal, Value: .5f), new(Op.Construct, 1, 1), new(Op.Subtract, 0, 2),
            new(Op.Constant), new(Op.Swizzle, 4, Index: xy), new(Op.Literal, Value: 100),
            new(Op.Divide, 5, 6), new(Op.Add, 3, 7), new(Op.Add, 2, 8),
            new(Op.Sample, 0), new(Op.Sample, 9), new(Op.Swizzle, 10, Index: x + 3),
            new(Op.Constant, Index: 1), new(Op.Swizzle, 13, Index: x), new(Op.Greater, 12, 14),
            new(Op.Swizzle, 11, Index: x + 3), new(Op.Literal), new(Op.Greater, 16, 17),
            new(Op.Swizzle, 10, Index: xyz), new(Op.Constant, Index: 2), new(Op.Swizzle, 20, Index: xyz),
            new(Op.Constant, Index: 3), new(Op.Swizzle, 22, Index: x),
            new(Op.Swizzle, 10, Index: x), new(Op.Swizzle, 10, Index: x + 1), new(Op.Swizzle, 10, Index: x + 2),
            new(Op.Max, 25, 26), new(Op.Max, 24, 27), new(Op.Multiply, 28, 21), new(Op.Mix, 19, 29, 23),
            new(Op.Swizzle, 30, Index: x), new(Op.Swizzle, 30, Index: x + 1), new(Op.Swizzle, 30, Index: x + 2),
            new(Op.Literal, Value: 1), new(Op.Multiply, 16, 23), new(Op.Add, 12, 35), new(Op.Min, 34, 36),
            new(Op.Construct, 31, 32, 33, 37), new(Op.Select, 18, 38, 10), new(Op.Select, 15, 10, 39)
        ];
        if (!signature.SequenceEqual(program.Instructions)) return null;
        return new(program) { Graph = program.Graph, Visibility = program.Visibility };
    }

    internal override void Write(Span<Vector4> constants, double seconds, Vector2 pointer, WallpaperScriptPlayer? scripts)
    {
        Span<Vector4> values = stackalloc Vector4[4];
        Inputs.UpdateConstants(values, seconds, scripts, default, default);
        constants[4] = new(values[0].X, values[0].Y, values[1].X, values[3].X);
        constants[5] = values[2];
    }
}
