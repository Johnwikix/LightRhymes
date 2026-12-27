using System;
using System.Collections.Generic;
using System.IO;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperDialectReader
{
    private bool _mesh;
    private bool _meshHeader;
    internal int MeshNormalFormat { get; init; }
    internal List<(int Slot, int Level)> MeshMips { get; } = [];
    private ulong _meshVertexConstants;
    private WallpaperDialectStage CurrentStage => !_mesh ? WallpaperDialectStage.Image :
        _vertex ? WallpaperDialectStage.MeshVertex : WallpaperDialectStage.MeshPixel;

    // Image effects collapse a verified affine VS into the PS. Mesh varyings
    // instead cross a real rasterizer. A fragment register can only reference
    // the vertex stage through an explicit fixed-width interpolator.
    internal (WallpaperInstruction[] Vertex, WallpaperDialect Pixel) ParseMesh(byte[] vertex, byte[] fragment, int layout)
    {
        _mesh = true;
        _meshLayout = layout;
        var v = Lines(vertex, true);
        var f = Lines(fragment, false);
        Lex(v, true);
        Stage();
        Prune();
        Require(_code.Count <= WallpaperDialectHlsl.MaxVertexInstructions && _samplers == 0, "mesh vertex budget");
        WallpaperInstruction[] vs = [.. _code];
        int used = _resolutions;
        _code.Clear();
        _ids.Clear();
        _parameters.Clear();
        Lex(f, false);
        // Preserve each writer's definite-assignment mask. Unwritten
        // components remain illegal reads even though the ABI pads with zero.
        int slot = 0;
        foreach (var name in _outputs.Keys)
        {
            if (_links[name] is not { Defined: > 0 } value) continue;
            int input = Emit(new(Op.MeshRead, Index: slot++));
            _links[name] = value with { Id = Vector(value.Width, [input]) };
        }
        Stage();
        Prune();
        Require(_code.Count <= WallpaperDialectHlsl.MaxInstructions, "mesh fragment budget");
        foreach (string key in _options.Keys)
            Require(_defaults.ContainsKey(key) || _switches.Contains(key), "unrecognized combo");
        used |= _samplers | _resolutions;
        Require((used & ~_inputMask & 15) == 0 && !MissingPointerState, "unavailable mesh input");
        WallpaperInstruction[] ps = [.. _code];
        int samples = WallpaperDialectHlsl.SampleCost(ps);
        return (vs, new WallpaperDialect(ps, [.. _constants], [], samples, used)
        {
            Audio = [.. _audioBindings]
        });
    }

    private int MeshSampler(int slot, int mip)
    {
        Require((uint)slot < 4, "model sampler range");
        if (mip == 0) return slot;
        Require((_inputMask & 1 << slot) != 0, "missing model mip source");
        int index = MeshMips.IndexOf((slot, mip));
        if (index >= 0) return index + 4;
        Require(MeshMips.Count < 2, "model mip budget");
        MeshMips.Add((slot, mip));
        return MeshMips.Count + 3;
    }

    // The authenticated vertex header constructs an object-space orthogonal
    // basis before applying the model's linear transform to all three axes.
    private readonly Dictionary<string, (int U, int V, int W)> _bases = new(StringComparer.Ordinal);
    private void TangentSpace(string symbol)
    {
        Eat("(");
        bool transform = Match("CAST3X3");
        if (transform)
        {
            Eat("(");
            Eat("g_ModelMatrix");
            Require(_uniformTypes.GetValueOrDefault("g_ModelMatrix") == "mat4" && !_vars.ContainsKey("g_ModelMatrix"),
                "missing model matrix");
            Eat(")");
            Eat(",");
        }
        int normal = Expression();
        Eat(",");
        int signed = Expression();
        Eat(")");
        Eat(";");
        Require(_width[normal] == 3 && _width[signed] == 4, "tangent types");
        int u = Vector(3, [signed]);
        int v = Emit(new(Op.Multiply, Emit(new(Op.Cross, normal, u)), Part(signed, 3)));
        _bases.Add(symbol, (Axis(u), Axis(v), Axis(normal)));
        int Axis(int id) => transform ? Emit(new(Op.MeshDirection, id)) : id;
    }

    private int Normal(int sample, int? imageFormat = null)
    {
        Require(_width[sample] == 4, "normal sample");
        int format = _options.GetValueOrDefault("TEX1FORMAT", imageFormat ?? MeshNormalFormat);
        _switches.Add("TEX1FORMAT");
        Require(format is 0 or 3 or 4 or 7 or 8 or 12, "normal format");
        int x = Emit(new(Op.Subtract, Emit(new(Op.Multiply, Num(2), Part(sample, format == 8 ? 0 : 3))), Num(1)));
        int y = Emit(new(Op.Subtract, Emit(new(Op.Multiply, Num(2), Part(sample, 1))), Num(format is 0 or 8 ? 1 : .965f)));
        int rest = Emit(new(Op.Subtract, Emit(new(Op.Subtract, Num(1), Emit(new(Op.Multiply, x, x)))),
            Emit(new(Op.Multiply, y, y))));
        return Vector(3, [x, y, Emit(new(Op.Sqrt, Emit(new(Op.Saturate, rest))))]);
    }

    private int _meshLayout;
    private Dictionary<string, (int X, int Y)>? _matrices2;

    private void Matrix2()
    {
        Require(_loopDepth == 0 && _blockDepth <= 1, "mat2 scope");
        string name = Name();
        Require(_vars.Count < 96 && !_vars.ContainsKey(name) && !_uniforms.ContainsKey(name) &&
            !_matrices.ContainsKey(name) && !_bases.ContainsKey(name) && !SpectrumOf(name, out _),
            "mat2 name");
        Eat("=");
        Eat("mat2");
        Eat("(");
        int xx = Expression();
        Eat(",");
        int xy = Expression();
        Eat(",");
        int yx = Expression();
        Eat(",");
        int yy = Expression();
        Eat(")");
        Eat(";");
        (_matrices2 ??= new(StringComparer.Ordinal)).Add(name, (Vector(2, [xx, xy]), Vector(2, [yx, yy])));
        _vars.Add(name, new(2, ReadOnly: true));
    }

    // The common fragment interface returns diffuse illumination and
    // accumulates the highlight into a separately named vec3. Materialize
    // both as SSA values, so no reference parameters enter the worker.
    private int LightContribution()
    {
        int Arg(int width)
        {
            int x = Expression();
            Eat(",");
            Require(_width[x] == width, "light argument");
            return x;
        }
        int normal = Arg(3), delta = Arg(3), energy = Arg(3), radius = Arg(1), view = Arg(3);
        int power = Arg(1), strength = Arg(1), wrap = Arg(1), metal = Arg(1);
        string name = Name();
        Eat(")");
        Require(_vars.TryGetValue(name, out var sum) && sum is { Width: 3, Defined: 7, ReadOnly: false },
            "specular accumulator");

        int B(Op op, int x, int y) => Emit(new(op, x, y));
        int Mul(int x, int y) => B(Op.Multiply, x, y);
        int Add(int x, int y) => B(Op.Add, x, y);
        int positive = Num(1e-8f);
        int distance = Emit(new(Op.Length, delta));
        int light = B(Op.Divide, delta, B(Op.Max, distance, positive));
        // Missing array entries have zero radius and color. In particular
        // they must not contribute NaNs to the otherwise valid lights.
        int weight = Emit(new(Op.Saturate, B(Op.Divide, B(Op.Subtract, radius, distance),
            B(Op.Max, radius, positive))));
        int bisector = Add(view, light);
        int halfVector = B(Op.Divide, bisector, B(Op.Max, Emit(new(Op.Length, bisector)), positive));
        int highlight = B(Op.Pow, B(Op.Max, Num(0), B(Op.Dot, normal, halfVector)), power);
        _vars[name] = Variable.Full(3, Add(sum.Id, Mul(energy, Mul(weight, Mul(strength, highlight)))));

        int incidence = B(Op.Dot, normal, light);
        int half = Add(Mul(incidence, Num(.5f)), Num(.5f));
        int diffuse = Emit(new(Op.Saturate, Emit(new(Op.Mix, incidence, half, wrap))));
        int facing = B(Op.Subtract, Num(1), Emit(new(Op.Saturate, B(Op.Dot, normal, view))));
        int scale = Mul(Num(2), metal);
        int fresnel = Mul(facing, B(Op.Pow, B(Op.Max, Num(0), half), Num(.25f)));
        int edge = Mul(B(Op.Pow, fresnel, B(Op.Subtract, Num(6), scale)), scale);
        return Mul(Mul(Mul(energy, Add(diffuse, edge)), weight), weight);
    }
    private void MeshAttribute(string name, string type, int width)
    {
        Require(_vertex, "attribute stage");
        int id = (name, type) switch
        {
            ("a_Position", "vec3") => Emit(new(Op.MeshPosition)),
            ("a_Normal", "vec3") when (_meshLayout & 2) != 0 => Emit(new(Op.MeshNormal)),
            ("a_Tangent4", "vec4") when (_meshLayout & 4) != 0 => Emit(new(Op.MeshTangent)),
            ("a_TexCoord", "vec2") => Emit(new(Op.MeshUv)),
            ("a_TexCoordVec4", "vec4") when (_meshLayout & 32) != 0 =>
                Vector(4, [Emit(new(Op.MeshUv)), Emit(new(Op.MeshUv1))]),
            _ => -1
        };
        // Some vertex declarations contain an unused normal or tangent.
        // An absent stream may be declared but can never feed an expression.
        Require(id >= 0 || (name, type) is ("a_Normal", "vec3") or ("a_Tangent4", "vec4"),
            "unsupported mesh attribute");
        _vars.Add(name, id >= 0 ? Variable.Full(width, id, true) : new(width, ReadOnly: true));
    }

    private void ExportMesh()
    {
        var position = _vars["gl_Position"];
        Require(position.Defined == 15, "incomplete mesh position");
        int slot = 0;
        foreach (var name in _outputs.Keys)
        {
            var value = _vars[name];
            _links.Add(name, value);
            if (value.Defined == 0) continue;
            Require(slot < 8, "mesh interpolator budget");
            Emit(new(Op.MeshWrite, value.Id, Index: slot++));
        }
        // A dedicated root keeps gl_Position live across pruning even when
        // earlier than one or more writes in the source.
        Require(_code.Count < _width.Length, "mesh output budget");
        _code.Add(new(Op.Swizzle, position.Id, Index: 4 * 256 + 228));
    }

    private int MeshTransform(int value)
    {
        bool direction = Match("mat3") || Match("CAST3X3");
        if (direction) Eat("(");
        string name = Name();
        Require(_uniformTypes.TryGetValue(name, out string? type) && (type == "mat4" || type == "mat3" && !direction) &&
            !_vars.ContainsKey(name), "undeclared mesh transform");
        if (direction) Eat(")");
        Eat(")");
        if (direction || type == "mat3")
        {
            Require(name == "g_ModelMatrix", "unsupported direction transform");
            return Emit(new(Op.MeshDirection, value));
        }
        return Emit(new(name switch
        {
            "g_ModelViewProjectionMatrix" => Op.MeshMvp,
            "g_ModelMatrix" => Op.MeshWorld,
            "g_ViewProjectionMatrix" => Op.MeshViewProjection,
            _ => throw new InvalidDataException()
        }, value));
    }
}
