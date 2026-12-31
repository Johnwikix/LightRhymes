using System;
using System.Collections.Generic;
using System.Globalization;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperDialectReader
{
    internal bool EffectQuad { get; init; }
    internal bool TerminalQuad { get; init; }
    internal bool TerminalTextQuad { get; init; }
    private string? _mutablePosition;
    private WallpaperQuadRotation? _rotation;
    internal System.Numerics.Vector2 EffectSize { get; init; }
    private bool[]? _cornerValues;
    private enum PositionSpace { Homogeneous, Clip }
    private Dictionary<string, PositionSpace>? _positions;

    // The quad's position cannot become an ordinary fragment expression.
    // Accept one closed rigid transform immediately consumed by the MVP.
    // Keep both the UV and any mask varyings in the original vertex space.
    private void RotatePosition()
    {
        string position = Take();
        Require(_common && !_written && _rotation == null && _blockDepth == 1 && _calling.Count == 0 &&
            position == _mutablePosition && !_functions.ContainsKey("rotateVec2"), "position rotation");
        Eat(".");
        Eat("xy");
        Eat("=");
        Eat("rotateVec2");
        Eat("(");
        Eat(position);
        Eat(".");
        Eat("xy");
        Eat("-");
        string pivot = Peek;
        Require(_uniforms.ContainsKey(pivot) && !_vars.ContainsKey(pivot), "rotation pivot uniform");
        var center = FixedVector(2);
        Eat(",");
        bool timeFirst = Match("g_Time");
        if (timeFirst) Eat("*");
        float speed = FixedVector(1).X;
        if (!timeFirst)
        {
            Eat("*");
            Eat("g_Time");
        }
        Require(_uniforms.TryGetValue("g_Time", out var time) && time.Size == 1 && !_vars.ContainsKey("g_Time") &&
            Math.Abs(speed) <= 1e4f && Math.Abs(center.X) <= 16384 && Math.Abs(center.Y) <= 16384,
            "rotation parameters");
        Eat(")");
        Eat("+");
        Eat(pivot);
        Eat(";");
        Eat("gl_Position");
        // Reuse the ordinary homogeneous W and MVP validation, but require
        // the matrix input to be this exact modified alias.
        Require(_at + 5 < _tokens.Count && _tokens[_at + 1].Text == "mul" &&
            _tokens[_at + 3].Text == "vec4" && _tokens[_at + 5].Text == position, "rotation projection");
        Position();
        _rotation = new(new(center.X, center.Y), speed);
    }

    private bool HomogeneousInput(int at) => at < _tokens.Count &&
        (_positions?.TryGetValue(_tokens[at].Text, out var space) == true && space == PositionSpace.Homogeneous ||
        at + 2 < _tokens.Count && _tokens[at].Text == "vec4" && _tokens[at + 1].Text == "(" &&
        (_tokens[at + 2].Text == "a_Position" || _positionAliases.Contains(_tokens[at + 2].Text)));

    private bool StorePosition(string name)
    {
        if (!HomogeneousInput(_at) &&
            !(Peek == "mul" && _tokens[_at + 1].Text == "(" && HomogeneousInput(_at + 2))) return false;
        var space = ReadPosition() ? PositionSpace.Clip : PositionSpace.Homogeneous;
        (_positions ??= new(StringComparer.Ordinal)).Add(name, space);
        _vars[name] = new(4, ReadOnly: true);
        return true;
    }

    private void HomogeneousPosition()
    {
        if (_positions?.TryGetValue(Peek, out var space) == true && space == PositionSpace.Homogeneous)
        {
            Take();
            return;
        }
        Eat("vec4");
        Eat("(");
        Require(Match("a_Position") || _positionAliases.Contains(Name()), "modified vertex position");
        Eat(",");
        Require(float.TryParse(Take(), NumberStyles.Float, CultureInfo.InvariantCulture, out float w) && w == 1,
            "position w");
        Eat(")");
    }

    private bool ReadPosition()
    {
        if (_positions?.GetValueOrDefault(Peek) == PositionSpace.Clip)
        {
            Take();
            return true;
        }
        bool matrix = Match("mul");
        if (matrix) { Require(_matrix, "missing projection"); Eat("("); }
        HomogeneousPosition();
        if (matrix)
        {
            Eat(",");
            Require(!_vars.ContainsKey(Peek), "shadowed projection");
            Eat("g_ModelViewProjectionMatrix");
            Eat(")");
        }
        return matrix;
    }

    private int EffectPosition()
    {
        HomogeneousPosition();
        Eat(",");
        const string matrix = "g_EffectModelViewProjectionMatrix";
        Eat(matrix);
        Eat(")");
        Eat(".");
        string lanes = Take();
        Require(EffectQuad && lanes is "xy" or "xyw" && !_vars.ContainsKey(matrix) &&
            _uniformTypes.GetValueOrDefault(matrix) == "mat4", "effect position");

        // ProjectLayer holds the inverse of the layer transform even on
        // intermediate targets, where the draw's own MVP is a unit quad.
        // Its three columns map clip XYW back to centered, Y-up layer XYW.
        int zero = Num(0), one = Num(1);
        int x = Column(one, zero, zero);
        int y = Column(zero, one, zero);
        int w = Column(zero, zero, one);
        int a = Emit(new(Op.Cross, y, w)), b = Emit(new(Op.Cross, w, x));
        int det = Emit(new(Op.Dot, x, a));
        int uv = Emit(new(Op.Subtract, Emit(new(Op.UV)), Num(.5f)));
        int local = Vector(3, [Emit(new(Op.Multiply, uv, Vector(2, [Num(2), Num(-2)]))), one]);
        int cx = Emit(new(Op.Dot, local, a)), cy = Emit(new(Op.Dot, local, b));
        int clip = lanes == "xy" ? Vector(2, [cx, cy]) :
            Vector(3, [cx, cy, Emit(new(Op.Dot, local, Emit(new(Op.Cross, x, y))))]);
        return Emit(new(Op.Divide, clip, det));

        int Column(int u, int v, int t)
        {
            int projected = Emit(new(Op.ProjectLayer, Vector(4, [u, v, zero, t])));
            return Emit(new(Op.Swizzle, projected, Index: Mask("xyw", 4, false)));
        }
    }

    // Nonlinear expressions must run at the strip vertices before interpolation.
    // Specialize only their UV-dependent subgraph, in topological order. The
    // ordinary SSA interner, temporary limit and final worker budgets apply.
    private void InterpolateCorners()
    {
        int count = _code.Count;
        var used = new bool[count];
        foreach (var value in _links.Values)
            if (value.Id >= 0 && _cornerValues![value.Id]) used[value.Id] = true;
        for (int i = count - 1; i >= 0; i--)
        {
            if (!used[i]) continue;
            var op = _code[i];
            Require(op.Op is Op.UV or Op.Construct or Op.Swizzle or Op.Negative or Op.Step or Op.Mix or
                Op.Add or Op.Subtract or Op.Multiply or Op.Divide or Op.Dot, "unsupported corner operation");
            Mark(op.A);
            Mark(op.B);
            Mark(op.C);
            Mark(op.D);
        }

        int uv = Emit(new(Op.UV));
        var values = new int[count * 4];
        for (int corner = 0; corner < 4; corner++)
        {
            int offset = corner * count;
            for (int i = 0; i < count; i++)
            {
                if (!used[i]) continue;
                var op = _code[i];
                values[offset + i] = op.Op == Op.UV
                    ? Vector(2, [Num(corner & 1), Num(corner >> 1)])
                    : Emit(op with { A = Id(op.A), B = Id(op.B), C = Id(op.C), D = Id(op.D) });
            }
            int Id(int id) => id < 0 || !used[id] ? id : values[offset + id];
        }

        // DialectVS emits 00,10,01,11. The shared edge is u+v=1.
        // The PS receives perspective-correct UV, so these are already
        // barycentric weights in object space, including on a tilted layer.
        int x = Part(uv, 0), y = Part(uv, 1);
        int upper = Emit(new(Op.Greater, Emit(new(Op.Add, x, y)), Num(1)));
        int wx = Emit(new(Op.Select, upper, Emit(new(Op.Subtract, Num(1), y)), x));
        int wy = Emit(new(Op.Select, upper, Emit(new(Op.Subtract, Num(1), x)), y));
        foreach (var (name, value) in _links)
        {
            int id = value.Id;
            if (id < 0 || !_cornerValues![id]) continue;
            int origin = Emit(new(Op.Select, upper, values[3 * count + id], values[id]));
            int dx = Emit(new(Op.Subtract, values[count + id], origin));
            int dy = Emit(new(Op.Subtract, values[2 * count + id], origin));
            int first = Emit(new(Op.Add, origin, Emit(new(Op.Multiply, wx, dx))));
            int result = Emit(new(Op.Add, first, Emit(new(Op.Multiply, wy, dy))));
            _links[name] = value with { Id = result };
        }

        void Mark(int id)
        {
            if (id >= 0 && _varying[id]) used[id] = true;
        }
    }
}
