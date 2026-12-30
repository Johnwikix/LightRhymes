using System;
using System.Collections.Generic;
using System.Text.Json;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperDialectReader
{
    // Aggregate types are local to image fragments. Each field is a separate
    // ordinary variable with its own definite-assignment mask. A negative
    // width is a type tag only and must never reach the register emitter.
    private readonly record struct Field(string Name, int Width);
    private readonly List<Field[]> _records = [[new("0", 2), new("1", 2)]];
    private readonly Dictionary<string, int> _types = new(StringComparer.Ordinal) { ["mat2"] = -1 };

    private int Aggregate(string type) => _mesh || _vertex ? 0 : _types.GetValueOrDefault(type);

    private bool _scalarModulo;

    // At the function limit try replacing an existing overload by the
    // identical intrinsic. Do not alter the layout of smaller programs.
    private bool FoldModulo()
    {
        if (_vertex || _mesh || _scalarModulo || !_functions.TryGetValue("mod", out var functions) ||
            functions is not [{ Result: 1, Parameters: [{ Width: 1, Count: 0 }, { Width: 1, Count: 0 }] } fn])
            return false;
        // Use fresh symbolic inputs. Equality of the interned expressions
        // proves the implementation is the built-in floating point modulo.
        int x = _code.Count, y = x + 1;
        Require(y < _width.Length, "alias budget");
        _width[x] = _width[y] = 1;
        _code.Add(new(Op.Time));
        _code.Add(new(Op.Time));
        int body = Inline(fn, [x, y], []);
        if (body != FloatModulo(x, y)) return false;
        _functions.Remove("mod");
        _scalarModulo = true;
        return true;
    }

    private int FloatModulo(int x, int y)
    {
        int quotient = Emit(new(Op.Floor, Emit(new(Op.Divide, x, y))));
        return Emit(new(Op.Subtract, x, Emit(new(Op.Multiply, y, quotient))));
    }

    private void Record(string name)
    {
        Require(!_mesh && !_vertex && Size(name) == 0 && name is not ("void" or "mat3" or "mat4" or "int") &&
            _types.TryAdd(name, -1 - _records.Count), "invalid record type");
        Eat("{");
        List<Field> fields = [];
        while (!Match("}"))
        {
            int width = Size(Name());
            string field = Name();
            Require(width is >= 1 and <= 4 && fields.Count < 8 &&
                !fields.Exists(f => f.Name == field), "record field");
            fields.Add(new(field, width));
            Eat(";");
        }
        Eat(";");
        Require(fields.Count > 0, "empty record");
        _records.Add([.. fields]);
    }

    private string FieldName(string name)
    {
        if (!_vars.TryGetValue(name, out var variable) || variable.Width >= 0) return name;
        Require(variable.Width < -1, "matrix outside multiplication");
        Eat(".");
        return name + "." + Name();
    }

    private void RecordStatement(int type, string name, bool declare, bool constant)
    {
        var fields = _records[-type - 1];
        if (declare)
        {
            Require(_vars.Count + fields.Length < 96 && !_types.ContainsKey(name) &&
                !_uniformTypes.ContainsKey(name) && !_functions.ContainsKey(name) &&
                !_arrays.ContainsKey(name) && !name.StartsWith("gl_", StringComparison.Ordinal) &&
                _vars.TryAdd(name, new(type, ReadOnly: constant)), "record collision");
            foreach (var field in fields) _vars.Add(name + "." + field.Name, new(field.Width));
            if (!constant && Match(";")) return;
        }
        else Require(!_vars[name].ReadOnly, "immutable record");
        Eat("=");
        Span<int> ids = stackalloc int[8];
        ReadRecord(type, ids);
        Eat(";");
        for (int i = 0; i < fields.Length; i++)
            _vars[name + "." + fields[i].Name] = Variable.Full(fields[i].Width, ids[i], constant);
    }

    private void ReadRecord(int type, Span<int> ids)
    {
        string symbol = Name();
        var fields = _records[-type - 1];
        if (!Match("("))
        {
            Require(_vars.TryGetValue(symbol, out var record) && record.Width == type, "record type mismatch");
            for (int i = 0; i < fields.Length; i++)
            {
                var value = _vars[symbol + "." + fields[i].Name];
                Require(value.Defined == (1 << value.Width) - 1, "incomplete record");
                ids[i] = value.Id;
            }
            return;
        }
        if (symbol == "mat2" && type == -1)
        {
            // Desktop constructors specify row-major coefficients.
            int a = Expression();
            Eat(",");
            int b = Expression();
            Eat(",");
            int c = Expression();
            Eat(",");
            int d = Expression();
            Eat(")");
            ids[0] = Vector(2, [a, b]);
            ids[1] = Vector(2, [c, d]);
            return;
        }
        Require(_functions.TryGetValue(symbol, out var candidates) && candidates.Count == 1 &&
            candidates[0].Result == type && candidates[0].Start < _at, "record function");
        Span<int> args = stackalloc int[4];
        var fn = candidates![0];
        for (int i = 0; i < fn.Parameters.Count; i++)
        {
            Require(fn.Parameters[i].Count == 0, "record argument");
            if (i > 0) Eat(",");
            args[i] = Expression();
        }
        Eat(")");
        Inline(fn, args[..fn.Parameters.Count], [], result: ids);
    }

    private bool IsMatrix2 => !_mesh && !_vertex && (Peek == "mat2" ||
        _vars.TryGetValue(Peek, out var value) && value.Width == -1 ||
        _functions.TryGetValue(Peek, out var candidates) && candidates[0].Result == -1);

    private int MatrixProduct(int vector = -1)
    {
        Span<int> rows = stackalloc int[2];
        ReadRecord(-1, rows);
        bool transpose = vector >= 0;
        if (!transpose)
        {
            Eat(",");
            vector = Expression();
        }
        Eat(")");
        Require(_width[vector] == 2, "mat2 operand");
        if (transpose)
        {
            int x = rows[0], y = rows[1];
            rows[0] = Vector(2, [Part(x, 0), Part(y, 0)]);
            rows[1] = Vector(2, [Part(x, 1), Part(y, 1)]);
        }
        return Vector(2, [Emit(new(Op.Dot, vector, rows[0])), Emit(new(Op.Dot, vector, rows[1]))]);
    }

    // Comparisons on frozen scalar uniforms can select one of several
    // initializers. Both branches still consume the normal parse budgets.
    private bool Scalar(int id, out float value)
    {
        var op = _code[id];
        if (op.Op == Op.Literal)
        {
            value = op.Value;
            return true;
        }
        if (op.Op == Op.Swizzle && _width[id] == 1 && _code[op.A] is { Op: Op.Constant } source &&
            !_dynamicSlots.Contains(source.Index))
        {
            value = _constants[source.Index][op.Index & 3];
            return true;
        }
        value = 0;
        return false;
    }

    private bool FrozenCondition(int condition, out bool taken)
    {
        var op = _code[condition];
        taken = false;
        if (op.Op is not (Op.Equal or Op.Unequal) || !Scalar(op.A, out float a) || !Scalar(op.B, out float b)) return false;
        taken = (a == b) == (op.Op == Op.Equal);
        return true;
    }

    // A stale integral material selector can coexist with its renamed
    // lower-case uniform. Accept only a declared, immutable, exact match.
    private bool MirrorsUniform(string option)
    {
        string key = option.ToLowerInvariant();
        return !_vertex && !_mesh && key != option && key.ToUpperInvariant() == option &&
            _uniforms.TryGetValue(key, out var uniform) && uniform.Size == 1 &&
            Property(uniform.Annotation, "int").ValueKind == JsonValueKind.True &&
            _parameters.TryGetValue(key, out int id) && Scalar(id, out float value) && value == _options[option];
    }
}
