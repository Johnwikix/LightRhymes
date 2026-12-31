using System;
using System.Collections.Generic;
using System.Text.Json;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperDialectReader
{
    private int Rotate(int vector, int angle)
    {
        int x = Part(vector, 0), y = Part(vector, 1);
        int sine = Emit(new(Op.Sin, angle)), cosine = Emit(new(Op.Cos, angle));
        int horizontal = Emit(new(Op.Subtract, Emit(new(Op.Multiply, x, cosine)), Emit(new(Op.Multiply, y, sine))));
        int vertical = Emit(new(Op.Add, Emit(new(Op.Multiply, x, sine)), Emit(new(Op.Multiply, y, cosine))));
        int result = Vector(2, [horizontal, vertical]);
        if (!_vertex && FixedImage.X > 0)
            (_rotations ??= [])[result] = new(Op.Rotate2, vector, angle);
        return result;
    }

    // Only the verified composite header contributes these uniforms. Use
    // the ordinary material binder for defaults, overrides and animation.
    private void DeclareComposite(HashSet<string> globals)
    {
        globals.Add("ApplyComposite");
        globals.Add("ApplyCompositeOffset");
        Add("g_CompositeAlpha", "float", """{"material":"compositealpha","default":1}""");
        Add("g_CompositeOffset", "vec2", """{"material":"compositeoffset","default":"0 0"}""");
        Add("g_CompositeColor", "vec3", """{"material":"compositecolor","default":"1 1 1"}""");

        void Add(string name, string type, string annotation)
        {
            Require(!_uniformTypes.TryGetValue(name, out var existing) || existing == type, "composite uniform type");
            globals.Add(name);
            _uniformTypes[name] = type;
            _uniforms.Add(name, (Size(type), JsonElement.Parse(annotation)));
        }
    }

    private int Composite(int original, int effect)
    {
        int rgb = Vector(3, [effect]);
        if (_mono == 1)
        {
            int grey = Emit(new(Op.Dot, rgb, Vector(3, [Num(.11f), Num(.59f), Num(.3f)])));
            rgb = Vector(3, [grey]);
        }
        rgb = Emit(new(Op.Multiply, rgb, Uniform("g_CompositeColor")));
        int alpha = Part(effect, 3);
        if (_compositeMode == 0) return Vector(4, [rgb, alpha]);
        int opacity = Uniform("g_CompositeAlpha");
        int coverage = Emit(new(Op.Multiply, alpha, Emit(new(Op.Saturate, opacity))));
        int background = Part(original, 3);
        if (_compositeMode == 1)
        {
            // Overbright blend amounts are intentional. Clamp opacity only
            // for coverage, keeping RGB independent of the alpha ceiling.
            rgb = Blend(Num(_blendMode), Vector(3, [original]), rgb, Emit(new(Op.Multiply, alpha, opacity)));
            coverage = Emit(new(Op.Max, coverage, background));
        }
        else if (_compositeMode == 3)
            coverage = Emit(new(Op.Multiply, coverage, Emit(new(Op.Subtract, Num(1), background))));
        int result = Vector(4, [rgb, coverage]);
        return _compositeMode == 2 ? Emit(new(Op.Mix, result, original, background)) : result;
    }

    // Only declarations from the verified blur header introduce these names.
    // Expand them before checking resource usage so every tap counts against
    // the same sampler and instruction budgets as a direct texture lookup.
    private int Library(string name, ReadOnlySpan<int> args)
    {
        if (_composite && name == "ApplyCompositeOffset")
        {
            Require(args.Length == 2 && _width[args[0]] == 2 && _width[args[1]] == 2, "composite UV arguments");
            if (_compositeMode == 0) return args[0];
            int offset = Emit(new(Op.Divide, Uniform("g_CompositeOffset"), args[1]));
            return Emit(new(Op.Add, args[0], offset));
        }
        if (_composite && name == "ApplyComposite")
        {
            Require(args.Length == 2 && _width[args[0]] == 4 && _width[args[1]] == 4, "composite arguments");
            return Composite(args[0], args[1]);
        }
        if (!_blur) return -1;
        int taps = name switch
        {
            "blur3" or "blur3a" or "blurRadial3a" => 3,
            "blur7" or "blur7a" or "blurRadial7a" => 7,
            "blur13" or "blur13a" or "blurRadial13a" => 13,
            _ => 0
        };
        if (taps == 0) return -1;
        bool radial = args.Length == 3 && _width[args[2]] == 1;
        Require(!_vertex && (radial && name.StartsWith("blurRadial", StringComparison.Ordinal) ||
            args.Length == 2 && !name.StartsWith("blurRadial", StringComparison.Ordinal)) &&
            _width[args[0]] == 2 && _width[args[1]] == 2 &&
            _slots.ContainsKey("g_Texture0"), "blur arguments or sampler");
        int uv = args[0], delta = args[1], slot = _slots["g_Texture0"];
        RegisterSample(slot);
        int result = -1;
        int pivot = radial ? delta : -1;
        int angle = radial ? Emit(new(Op.Multiply, args[2], Num(.025f))) : -1;
        if (radial) delta = Emit(new(Op.Subtract, uv, pivot));
        // The same one-dimensional kernels as WallpaperShaderSource.Gaussian.
        // Adjacent weights a,b fold into a linear tap at i + b/(a+b).
        if (taps == 3)
        {
            Add(Sample(radial ? Emit(new(Op.Add, pivot, delta)) : uv), .5f);
            Pair(1, .25f);
        }
        else if (taps == 7)
        {
            Add(At(2.3515644f), .20281755f);
            Add(At(.46943378f), .40448566f);
            Add(At(-1.4091999f), .32139335f);
            Add(At(-3), .07130343f);
        }
        else
        {
            Add(Sample(uv), .19764065f);
            Pair(1.4091999f, .29598551f);
            Pair(3.2979348f, .09353336f);
            Pair(5.2062901f, .011660806f);
        }
        return name.EndsWith('a') ? result : Vector(3, [result]);

        int Sample(int position) => Emit(new(Op.Sample, position, Index: slot));
        int Displacement(float offset) => radial
            ? Emit(new(Op.Subtract, Rotate(delta, Emit(new(Op.Multiply, Num(offset), angle))), delta))
            : Emit(new(Op.Multiply, delta, Num(offset)));
        int Position(int displacement, Op direction)
        {
            int moved = Emit(new(direction, radial ? pivot : uv, displacement));
            return radial ? Emit(new(Op.Add, moved, delta)) : moved;
        }
        int At(float offset) => Sample(Position(Displacement(offset), Op.Add));

        void Pair(float distance, float weight)
        {
            int displacement = Displacement(distance);
            Add(Sample(Position(displacement, Op.Add)), weight);
            Add(Sample(Position(displacement, Op.Subtract)), weight);
        }

        void Add(int sample, float weight)
        {
            int term = Emit(new(Op.Multiply, sample, Num(weight)));
            result = result < 0 ? term : Emit(new(Op.Add, result, term));
        }
    }
}
