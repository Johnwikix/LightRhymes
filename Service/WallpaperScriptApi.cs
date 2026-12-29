using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperScript
{
    private sealed partial class Compiler
    {
        private readonly Dictionary<string, int> _options = new(StringComparer.Ordinal);
        private readonly Dictionary<int, Dictionary<string, int>> _objects = [];

        private void ObjectLiteral(int target, bool immutable)
        {
            Dictionary<string, int> fields = new(StringComparer.Ordinal);
            while (!Match("}"))
            {
                var name = Name();
                if (fields.Count >= 32 || name is "__proto__" or "prototype" or "constructor") throw Unsupported();
                Need(":");
                // Copy each value at declaration time, even when it refers to a mutable register.
                if (!fields.TryAdd(name, Emit(Op.Copy, Expression()))) throw Unsupported();
                if (Token != "}") Need(",");
            }
            if (fields.Count == 3 && fields.TryGetValue("x", out int x) && fields.TryGetValue("y", out int y) &&
                fields.TryGetValue("z", out int z))
                Emit(Op.Vec3, x, y, z, destination: target);
            else if (immutable && fields.Count != 0) _objects.Add(target, fields);
            else throw Unsupported();
        }

        private string ConstantString()
        {
            if (!_strings.TryGetValue(Token, out var text)) return Literal();
            Pop();
            return text;
        }

        private string PropertyName()
        {
            if (Match(".")) return Name();
            Need("[");
            var name = ConstantString();
            Need("]");
            return name;
        }

        private bool IsSelf(string name) => Field switch
        {
            WallpaperField.Visible => name == "visible",
            WallpaperField.Origin => name == "origin",
            WallpaperField.Scale => name == "scale",
            WallpaperField.Color => name == "color",
            WallpaperField.Angles => name == "angles",
            WallpaperField.Alpha => name == "alpha" && Get(_owner, "particle").ValueKind == JsonValueKind.Undefined,
            _ => false
        };

        private static JsonElement Get(JsonElement obj, string key) =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) ? v : default;

        private static Value ParseValue(JsonElement node)
        {
            if (node.ValueKind == JsonValueKind.Object) node = Get(node, "value");
            if (node.ValueKind == JsonValueKind.True) return new(1);
            if (node.ValueKind == JsonValueKind.False) return new(0);
            if (node.ValueKind == JsonValueKind.Number && node.TryGetDouble(out double scalar) && double.IsFinite(scalar))
                return new(scalar);
            if (node.ValueKind != JsonValueKind.String || node.GetString() is not { Length: < 256 } text) throw Unsupported();
            Span<double> channels = stackalloc double[4];
            channels.Clear();
            int count = 0;
            foreach (var range in text.AsSpan().Split(' '))
            {
                var part = text.AsSpan()[range];
                if (part.IsEmpty) continue;
                if (count == 4 || !double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double component)
                    || !double.IsFinite(component)) throw Unsupported();
                channels[count++] = component;
            }
            if (count == 0) throw Unsupported();
            return new(channels[0], channels[1], channels[2], channels[3], count);
        }

        private Value User(string name)
        {
            var property = Get(_defaults, name);
            if (Get(property, "type") is not { ValueKind: JsonValueKind.String } type ||
                type.GetString() is not ("slider" or "bool" or "color")) throw Unsupported();
            return ParseValue(property);
        }

        // Compare combo labels while compiling. Runtime registers carry only numbers and vectors.
        private int UserSlot(string name)
        {
            UserNames.Add(name);
            var property = Get(_defaults, name);
            if (Get(property, "type") is not { ValueKind: JsonValueKind.String } type ||
                type.GetString() != "combo") return Slot(User(name));
            if (Get(property, "value") is not { ValueKind: JsonValueKind.String } value) throw Unsupported();
            string operation = Pop();
            if (operation is not ("==" or "===" or "!=" or "!==")) throw Unsupported();
            bool equal;
            if (Token.StartsWith('"') || Token.StartsWith('\'') || _strings.ContainsKey(Token))
                equal = value.GetString() == ConstantString();
            else
            {
                double number = LiteralNumber(Pop());
                equal = operation.Length == 2 && LiteralNumber(value.GetString()!) == number;
            }
            return Number(equal == (operation[0] == '=') ? 1 : 0);
        }

        internal static Value InitialValue(JsonElement node) => ParseValue(node);

        private Value ShortText(string text)
        {
            var result = Value.Text(text.Replace("\\n", "\n", StringComparison.Ordinal));
            return result.Valid ? result : throw Unsupported();
        }

        private int TextTable()
        {
            int first = Registers.Count;
            while (!Match("]"))
            {
                if (Registers.Count - first >= 32) throw Unsupported();
                Slot(ShortText(Literal()));
                if (Token != "]") Need(",");
            }
            int count = Registers.Count - first;
            if (count == 0) throw Unsupported();
            // Singleton delimiter arrays concatenate as the contained string.
            return count == 1 ? first : Slot(new(first, count, Size: 5));
        }

        private void ComboOptions()
        {
            Need("[");
            while (!Match("]"))
            {
                Need("{");
                while (!Match("}"))
                {
                    var field = Token.StartsWith('"') || Token.StartsWith('\'') ? Literal() : Name();
                    if (field is not ("label" or "value")) throw Unsupported();
                    Need(":");
                    if (Token.StartsWith('"') || Token.StartsWith('\'')) Literal();
                    else LiteralNumber(Pop());
                    if (Token != "}") Need(",");
                }
                if (Token != "]") Need(",");
            }
        }

        private void ScriptProperties()
        {
            Need("("); Need(")");
            while (Match("."))
            {
                if (Match("finish")) { Need("("); Need(")"); return; }
                string option = Name();
                bool textOption = option == "addText" && Field == WallpaperField.Text;
                bool combo = option == "addCombo" && Field == WallpaperField.Text;
                if (!textOption && !combo && option is not ("addSlider" or "addCheckbox" or "addColor")) throw Unsupported();
                Need("("); Need("{");
                string? name = null;
                string? fallbackText = null;
                double? fallback = null;
                while (!Match("}"))
                {
                    string key = Token.StartsWith('"') || Token.StartsWith('\'') ? Literal() : Name();
                    Need(":");
                    if (combo && key == "options") ComboOptions();
                    else if (Token.StartsWith('"') || Token.StartsWith('\''))
                    {
                        var text = Literal();
                        while (Match("+"))
                        {
                            if (key is "name" or "value") throw Unsupported();
                            Literal(); // Labels may span several string literals.
                        }
                        if (key == "name") name = text;
                        if (key == "value") fallbackText = text;
                    }
                    else
                    {
                        bool invert = Match("!");
                        double sign = Match("-") ? -1 : 1;
                        double n = Match("true") ? 1 : Match("false") ? 0 : LiteralNumber(Pop()) * sign;
                        if (invert) n = n == 0 ? 1 : 0;
                        if (key == "value") fallback = n;
                    }
                    if (Token != "}") Need(",");
                }
                Need(")");
                if (name == null) throw Unsupported();
                var configured = Get(_properties, name);
                if (option == "addCheckbox" && Get(configured, "user") is { ValueKind: JsonValueKind.Object } condition &&
                    Get(condition, "name") is { ValueKind: JsonValueKind.String } nameValue &&
                    Get(condition, "condition") is { ValueKind: JsonValueKind.String } expected &&
                    Get(_defaults, nameValue.GetString()!) is { ValueKind: JsonValueKind.Object } comboDefinition &&
                    Get(comboDefinition, "type") is { ValueKind: JsonValueKind.String } comboType &&
                    comboType.ValueEquals("combo") && Get(comboDefinition, "value") is { ValueKind: JsonValueKind.String } selected)
                {
                    UserNames.Add(nameValue.GetString()!);
                    if (!_options.TryAdd(name, Number(selected.ValueEquals(expected.GetString()) ? 1 : 0)))
                        throw Unsupported();
                    continue;
                }
                if (Get(configured, "user") is { ValueKind: JsonValueKind.String } user &&
                    Get(_defaults, user.GetString()!) is { ValueKind: JsonValueKind.Object } linked)
                {
                    UserNames.Add(user.GetString()!);
                    // Orphaned links in older projects still carry the saved property
                    // value. Use it only when no corresponding definition exists.
                    if (!textOption)
                    {
                        if (!_options.TryAdd(name, Slot(User(user.GetString()!)))) throw Unsupported();
                        continue;
                    }
                    configured = linked;
                }
                if (textOption)
                {
                    if (configured.ValueKind == JsonValueKind.Object) configured = Get(configured, "value");
                    string chosen = configured.ValueKind switch
                    {
                        JsonValueKind.String => configured.GetString()!,
                        JsonValueKind.Undefined when fallbackText != null => fallbackText,
                        _ => throw Unsupported()
                    };
                    if (!_options.TryAdd(name, Slot(ShortText(chosen)))) throw Unsupported();
                    continue;
                }
                var value = configured.ValueKind != JsonValueKind.Undefined
                    ? ParseValue(configured) : new Value(fallback ?? throw Unsupported());
                if (!_options.TryAdd(name, Slot(value))) throw Unsupported();
            }
            throw Unsupported();
        }

        private static double LiteralNumber(string text) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number)
            && double.IsFinite(number) ? number : throw Unsupported();

        private int Primary()
        {
            if (Match("true")) return Number(1);
            if (Match("false")) return Number(0);
            if (Field == WallpaperField.Text && Match("[")) return TextTable();
            if (Field == WallpaperField.Text && (Token.StartsWith('"') || Token.StartsWith('\'')))
                return Slot(ShortText(Literal()));
            if (Token.Length != 0 && !IdentifierStart(Token[0])) return Number(LiteralNumber(Pop()));
            bool construct = Match("new");
            string name = Name();
            if (!construct && name == "Boolean")
            {
                Need("(");
                int input = Expression();
                Need(")");
                return Emit(Op.Not, Emit(Op.Not, input));
            }
            if (name == "shared" && _function) return Emit(Op.ReadShared, d: SharedSlot(false));
            if (name == _event)
            {
                Need("."); Need("worldPosition");
                return Emit(Op.Cursor);
            }
            if (name is "Vec2" or "Vec3" or "Vec4")
            {
                int count = name[3] - '0';
                if (construct && Token != "(") return Slot(Value.Scalar(0, count));
                Need("(");
                if (Match(")")) return Slot(Value.Scalar(0, count));
                int a = Expression();
                if (Match(")")) return Emit(Op.Broadcast, a, d: count);
                Need(",");
                int b = Expression(), c = 0, d = 0;
                if (count == 3 && Match(")")) return Emit(Op.Vec3, a, b, Number(0));
                if (count >= 3) { Need(","); c = Expression(); }
                if (count == 4) { Need(","); d = Expression(); }
                Match(",");
                Need(")");
                return Emit(count == 2 ? Op.Vec2 : count == 3 ? Op.Vec3 : Op.Vec4, a, b, c, d);
            }
            if (construct)
            {
                if (name != "Date") throw Unsupported();
                Need("(");
                Clock = true;
                if (Match(")")) return Emit(Op.Date);
                int time = Expression();
                if (Match(","))
                {
                    int month = Expression();
                    Need(",");
                    int day = Expression();
                    Need(")");
                    return Emit(Op.CalendarDate, time, month, day);
                }
                Need(")");
                return Emit(Op.LocalDate, time);
            }
            if (name == "Date")
            {
                Need("."); Need("now"); Need("("); Need(")");
                Clock = true;
                return Emit(Op.Now);
            }
            if (name == _settings)
            {
                return _options.TryGetValue(PropertyName(), out int slot) ? slot : throw Unsupported();
            }
            if (name == _changed)
            {
                Need(".");
                if (!Match("hasOwnProperty")) return UserSlot(Name());
                Need("(");
                string key = ConstantString();
                UserNames.Add(key);
                var property = Get(_defaults, key);
                Need(")");
                return Number(property.ValueKind == JsonValueKind.Object ? 1 : 0);
            }
            if (name == _audio)
            {
                Need(".");
                var channel = Name() switch
                {
                    "average" => Op.Average,
                    "left" => Op.AudioLeft,
                    "right" => Op.AudioRight,
                    _ => throw Unsupported()
                };
                Need("[");
                int index = Expression();
                Need("]");
                Audio = true;
                return Emit(channel, index, d: _resolution);
            }
            if (name == "Math" || name == _math)
            {
                Need(".");
                return MathCall(Name(), name == _math);
            }
            if (name == _color)
            {
                Need(".");
                var operation = Name() switch
                {
                    "normalizeColor" => Op.Divide, "expandColor" => Op.Multiply, _ => throw Unsupported()
                };
                Need("(");
                int color = Expression();
                Need(")");
                return Emit(Op.VectorMath, color, Number(255), d: (int)operation);
            }
            if (name == "engine" && _function)
            {
                Need(".");
                if (Match("userProperties")) return UserSlot(PropertyName());
                var source = Name() switch
                {
                    "frametime" => Op.Delta, "runtime" => Op.Runtime, "canvasSize" => Op.Canvas,
                    "screenResolution" => Op.Screen, "timeOfDay" => Op.Clock, _ => throw Unsupported()
                };
                Clock |= source == Op.Clock;
                return Emit(source);
            }
            if (name == "input" && _function)
            {
                Need("."); Need("cursorWorldPosition");
                Cursor = true;
                return Emit(Op.Cursor);
            }
            if (_function && name == "thisScene") return LookupLayer();
            if (_function && name is "thisLayer" or "thisObject") return Layer(_owner);
            return Lookup(name);
        }

        private int MathCall(string name, bool module)
        {
            if (module && name == "deg2rad") return Number(Math.PI / 180);
            if (module && name == "rad2deg") return Number(180 / Math.PI);
            if (module != (name is "smoothStep" or "mix")) throw Unsupported();
            if (name == "PI") return Number(Math.PI);
            var (op, count) = name switch
            {
                "sin" => (Op.Sin, 1), "cos" => (Op.Cos, 1), "abs" => (Op.Abs, 1),
                "floor" => (Op.Floor, 1), "ceil" => (Op.Ceil, 1), "round" => (Op.Round, 1),
                "sqrt" => (Op.Sqrt, 1), "pow" => (Op.Pow, 2), "min" => (Op.Min, 2),
                "max" => (Op.Max, 2), "smoothStep" => (Op.Smooth, 3),
                "mix" => (Op.Mix, 3), "clamp" => (Op.Clamp, 3), _ => throw Unsupported()
            };
            Need("(");
            int a = Expression(), b = 0, c = 0;
            if (count >= 2) { Need(","); b = Expression(); }
            if (count == 3) { Need(","); c = Expression(); }
            while (op is Op.Min or Op.Max && Token == "," && _position + 1 < _tokens.Length && _tokens[_position + 1] != ")")
            {
                Pop();
                a = Emit(op, a, b);
                b = Expression();
            }
            Match(",");
            Need(")");
            return Emit(op, a, b, c);
        }

        private static int Component(string name) => name switch
        {
            "x" => 0, "y" => 1, "z" => 2, "w" => 3, _ => throw Unsupported()
        };

        private int Member(int source, string name)
        {
            if (_aliases.TryGetValue(source, out var layer)) return LayerMember(layer, name);
            if (_objects.TryGetValue(source, out var fields))
                return fields.TryGetValue(name, out int slot) ? slot : throw Unsupported();
            if (Token != "(") return Emit(Op.Field, source, d: Component(name));
            if (name == "slice" && Field == WallpaperField.Text)
            {
                Need("(");
                int start = Expression();
                int end = Match(",") ? Expression() : Number(Value.TextLimit);
                Need(")");
                return Emit(Op.Slice, source, start, end);
            }
            if (name is "add" or "subtract" or "multiply" or "divide")
            {
                Need("(");
                int other = Expression();
                Match(",");
                Need(")");
                var operation = name switch
                {
                    "add" => Op.Add, "subtract" => Op.Subtract, "multiply" => Op.Multiply, _ => Op.Divide
                };
                return Emit(Op.VectorMath, source, other, d: (int)operation);
            }
            Need("("); Need(")");
            var op = name switch
            {
                "getHours" => Op.Hour, "getMinutes" => Op.Minute, "getSeconds" => Op.Second,
                "getMilliseconds" => Op.Millisecond, "getDate" => Op.Day, "getDay" => Op.Weekday,
                "getMonth" => Op.Month, "getFullYear" => Op.Year, "copy" => Op.Copy,
                _ => throw Unsupported()
            };
            return Emit(op, source);
        }
    }
}
