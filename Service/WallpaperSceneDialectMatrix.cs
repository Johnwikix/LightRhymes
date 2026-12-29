using System;
using System.Collections.Generic;
using System.Numerics;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperDialectReader
{
    private readonly Dictionary<string, (int X, int Y, int Z, int At)> _matrices = new(StringComparer.Ordinal);
    private readonly HashSet<string> _directions = new(StringComparer.Ordinal);

    // A constant matrix has three coefficient uniforms. The original identifier never
    // reaches HLSL. The vertex stage may carry homogeneous coordinates across
    // the rasterizer; division by a varying w must stay in the fragment stage.
    private void Matrix()
    {
        Require(_calling.Count == 0 && _blockDepth == 1 && _loopDepth == 0, "matrix scope");
        string symbol = Name();
        Require(!_vars.ContainsKey(symbol) && !_uniforms.ContainsKey(symbol) && !_matrices.ContainsKey(symbol) &&
            !_directions.Contains(symbol),
            "matrix name");
        Eat("=");
        if (_mesh && _vertex && _meshHeader && Match("BuildTangentSpace"))
        {
            TangentSpace(symbol);
            return;
        }
        if (Match("CAST3X3"))
        {
            const string inverse = "g_EffectTextureProjectionMatrixInverse";
            Require(_vertex && _uniformTypes.TryGetValue(inverse, out string? type) && type == "mat4",
                "inverse plane projection");
            Eat("(");
            Eat(inverse);
            Eat(")");
            Eat(";");
            _directions.Add(symbol);
            return;
        }
        var matrix = MatrixExpression(0);
        Eat(";");
        ConstantMatrix(symbol, matrix);
    }

    private void ConstantMatrix(string symbol, Matrix4x4 matrix)
    {
        Require(_constants.Count <= WallpaperDialectHlsl.MaxConstants - 3, "matrix budget");
        _matrices.Add(symbol, (Row(matrix.M11, matrix.M12, matrix.M13),
            Row(matrix.M21, matrix.M22, matrix.M23), Row(matrix.M31, matrix.M32, matrix.M33), _at));

        int Row(float x, float y, float z)
        {
            Require(Math.Abs(x) <= 1e6f && Math.Abs(y) <= 1e6f && Math.Abs(z) <= 1e6f, "unstable matrix");
            _constants.Add(new(x, y, z, 0));
            return Vector(3, [Emit(new(Op.Constant, Index: _constants.Count - 1))]);
        }
    }

    private Matrix4x4 MatrixExpression(int depth)
    {
        Require(depth <= 5, "matrix expression depth");
        if (Match("("))
        {
            var inner = MatrixExpression(depth + 1);
            Eat(")");
            return inner;
        }
        if (Match("inverse"))
        {
            Eat("(");
            var source = MatrixExpression(depth + 1);
            Eat(")");
            bool valid = Matrix4x4.Invert(source, out var inverse);
            Require(valid && Math.Abs(source.GetDeterminant()) >= 1e-7f, "singular matrix");
            return inverse;
        }
        if (Match("mat3"))
        {
            Eat("(");
            if (!_vertex && !_mesh && Size(Peek) != 3 && !_uniforms.ContainsKey(Peek))
            {
                // Desktop mat3 takes rows in constructor order. Store the
                // transpose for mul(vector, matrix), as in the vec3 form.
                Span<float> m = stackalloc float[9];
                for (int k = 0; k < m.Length; k++)
                {
                    if (k != 0) Eat(",");
                    m[k] = FixedComponent();
                }
                Eat(")");
                return new(m[0], m[3], m[6], 0, m[1], m[4], m[7], 0, m[2], m[5], m[8], 0, 0, 0, 0, 1);
            }
            var a = FixedVector(3);
            Eat(",");
            var b = FixedVector(3);
            Eat(",");
            var c = FixedVector(3);
            Eat(")");
            return new(a.X, b.X, c.X, 0, a.Y, b.Y, c.Y, 0, a.Z, b.Z, c.Z, 0, 0, 0, 0, 1);
        }
        Require(_perspective && Match("squareToQuad"), "unknown matrix operation");
        Eat("(");
        Span<Vector2> corners = stackalloc Vector2[4];
        for (int i = 0; i < 4; i++)
        {
            if (i != 0) Eat(",");
            var v = FixedVector(2);
            corners[i] = new(v.X, v.Y);
        }
        Eat(")");
        return Homography(corners);
    }

    private float FixedComponent()
    {
        var component = _code[Expression()];
        bool negative = component.Op == Op.Negative;
        if (negative) component = _code[component.A];
        Require(component.Op == Op.Literal, "constant matrix component");
        return negative ? -component.Value : component.Value;
    }

    private Vector4 FixedVector(int size)
    {
        if (Size(Peek) == size)
        {
            Take();
            Eat("(");
            Vector4 value = default;
            for (int i = 0; i < size; i++)
            {
                if (i != 0) Eat(",");
                value[i] = FixedComponent();
            }
            Eat(")");
            return value;
        }
        string name = Name();
        Require(_uniforms.TryGetValue(name, out var type) && type.Size == size &&
            Label(type.Annotation, "material") != null, "matrix parameter");
        int id = Uniform(name);
        var node = _code[id];
        Require(node.Op == Op.Swizzle && _code[node.A].Op == Op.Constant, "dynamic matrix");
        Require(!_dynamicSlots.Contains(_code[node.A].Index), "animated matrix");
        return _constants[_code[node.A].Index];
    }

    // Solve the eight linear equations q.xy = (H * p).xy / (H * p).z
    // with H33 fixed to 1. Reject singular or horizon-crossing transforms.
    private Matrix4x4 Homography(ReadOnlySpan<Vector2> corners)
    {
        Span<double> a = stackalloc double[8 * 9];
        a.Clear();
        for (int i = 0; i < 4; i++)
        {
            int x = i is 1 or 2 ? 1 : 0;
            int y = i >= 2 ? 1 : 0;
            for (int axis = 0; axis < 2; axis++)
            {
                int row = (2 * i + axis) * 9;
                double target = corners[i][axis];
                a[row + axis * 3] = x;
                a[row + axis * 3 + 1] = y;
                a[row + axis * 3 + 2] = 1;
                a[row + 6] = -x * target;
                a[row + 7] = -y * target;
                a[row + 8] = target;
            }
        }
        for (int i = 0; i < 8; i++)
        {
            int pivot = i;
            for (int j = i + 1; j < 8; j++)
                if (Math.Abs(a[j * 9 + i]) > Math.Abs(a[pivot * 9 + i])) pivot = j;
            double divisor = a[pivot * 9 + i];
            Require(Math.Abs(divisor) > 1e-8, "degenerate quad");
            for (int j = i; j < 9; j++)
            {
                (a[i * 9 + j], a[pivot * 9 + j]) = (a[pivot * 9 + j], a[i * 9 + j]);
                a[i * 9 + j] /= divisor;
            }
            for (int row = 0; row < 8; row++)
            {
                if (row == i) continue;
                double factor = a[row * 9 + i];
                for (int j = i; j < 9; j++) a[row * 9 + j] -= factor * a[i * 9 + j];
            }
        }
        var result = new Matrix4x4((float)a[8], (float)a[17], (float)a[26], 0,
            (float)a[35], (float)a[44], (float)a[53], 0,
            (float)a[62], (float)a[71], 1, 0, 0, 0, 0, 1);
        Require(result.M31 > -.99999f && result.M32 > -.99999f && result.M31 + result.M32 > -.99999f &&
            Math.Abs(result.GetDeterminant()) > 1e-7f, "invalid projected quad");
        return result;
    }
}
