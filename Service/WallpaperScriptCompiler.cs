using System;
using System.Collections.Generic;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperScript
{
    // Parse an entire binding or reject it. Names resolve only to numeric registers,
    // whitelisted intrinsic operations or literal project properties.
    private sealed partial class Compiler
    {
        private readonly string[] _tokens;
        private readonly HashSet<int> _lineBreaks = [];
        private readonly JsonElement _properties, _owner, _defaults;
        private readonly IReadOnlyDictionary<string, JsonElement> _layers;
        private readonly Dictionary<string, int> _globals = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _locals = new(StringComparer.Ordinal);
        private readonly HashSet<int> _variables = [];
        private readonly HashSet<string> _events = new(StringComparer.Ordinal);
        private readonly HashSet<int> _constants = [];
        private readonly Dictionary<string, string> _strings = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _resolutionNames = new(StringComparer.Ordinal);
        private string? _math, _color, _settings, _changed, _audio;
        private int _resolution, _position, _depth;
        private bool _function;
        internal readonly WallpaperField Field;
        internal WallpaperAnimation? Track { get; init; }
        internal bool StartPaused { get; init; }
        internal readonly List<Value> Registers = [];
        internal readonly HashSet<string> UserNames = new(StringComparer.Ordinal);
        internal readonly List<Instruction> Code = [];
        internal Section Globals, Init, Apply, Update;
        internal bool Audio, Cursor, Clock;
        private string Token => _position < _tokens.Length ? _tokens[_position] : "";

        internal Compiler(string source, WallpaperField field, Value initial, JsonElement owner, JsonElement properties,
            JsonElement defaults, IReadOnlyDictionary<string, JsonElement> layers)
        {
            Field = field;
            _tokens = Tokenize(source);
            _properties = properties;
            _owner = owner;
            _defaults = defaults;
            _layers = layers;
            // Argument and property start equal, but assigning the argument alone doesn't change thisLayer.
            Registers.Add(initial);
            Registers.Add(initial);
        }

        private string[] Tokenize(string text)
        {
            List<string> tokens = [];
            int i = 0;
            while (i < text.Length)
            {
                if (tokens.Count >= 1536) throw Unsupported();
                int begin = i;
                char ch = text[i++];
                if (char.IsWhiteSpace(ch))
                {
                    if (ch is '\n' or '\r') _lineBreaks.Add(tokens.Count);
                    continue;
                }
                if (ch == '/' && i < text.Length && text[i] == '/')
                {
                    while (i < text.Length && text[i] is not ('\n' or '\r')) i++;
                    continue;
                }
                if (ch == '/' && i < text.Length && text[i] == '*')
                {
                    int end = text.IndexOf("*/", i + 1, StringComparison.Ordinal);
                    if (end < 0) throw Unsupported();
                    if (text.AsSpan(i, end - i).IndexOfAny('\r', '\n') >= 0) _lineBreaks.Add(tokens.Count);
                    i = end + 2;
                    continue;
                }
                if (ch is '"' or '\'')
                {
                    while (i < text.Length && text[i] != ch)
                    {
                        if (Field == WallpaperField.Text && text[i] == '\\' && i + 1 < text.Length && text[i + 1] == 'n')
                        {
                            i += 2;
                            continue;
                        }
                        if (text[i++] is '\\' or '\n' or '\r') throw Unsupported();
                    }
                    if (++i > text.Length) throw Unsupported();
                }
                else if (IdentifierStart(ch))
                {
                    while (i < text.Length && (IdentifierStart(text[i]) || char.IsAsciiDigit(text[i]))) i++;
                }
                else if (char.IsAsciiDigit(ch) || ch == '.' && i < text.Length && char.IsAsciiDigit(text[i]))
                {
                    while (i < text.Length && (char.IsAsciiDigit(text[i]) || text[i] == '.')) i++;
                    if (i < text.Length && text[i] is 'e' or 'E')
                    {
                        i++;
                        if (i < text.Length && text[i] is '+' or '-') i++;
                        while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
                    }
                }
                else if (i < text.Length && text[i] == '=' && ch is '=' or '!' or '+' or '-' or '*' or '/' or '%' or '<' or '>')
                {
                    i++;
                    if (ch is '=' or '!' && i < text.Length && text[i] == '=') i++;
                }
                else if (ch is '&' or '|' or '+' or '-' && i < text.Length && text[i] == ch) i++;
                tokens.Add(text[begin..i]);
            }
            return [.. tokens];
        }

        private static NotSupportedException Unsupported() => new("Unsupported SceneScript binding.");
        private static bool IdentifierStart(char ch) => char.IsLetter(ch) || ch is '_' or '$';
        private string Pop() => _position < _tokens.Length ? _tokens[_position++] : throw Unsupported();
        private bool Match(string expected)
        {
            if (Token != expected) return false;
            _position++;
            return true;
        }
        private void Need(string expected) { if (!Match(expected)) throw Unsupported(); }
        private void EndStatement()
        {
            if (!Match(";") && Token is not ("" or "}") && !_lineBreaks.Contains(_position)) throw Unsupported();
        }
        private string Name() => Token.Length > 0 && IdentifierStart(Token[0]) ? Pop() : throw Unsupported();
        private string Literal() => Token.Length >= 2 && Token[0] is '"' or '\'' ? Pop()[1..^1] : throw Unsupported();
        private int Slot(Value value)
        {
            if (Registers.Count >= 384) throw Unsupported();
            Registers.Add(value);
            return Registers.Count - 1;
        }
        private int Number(double value) => Slot(new(value));
        private int Emit(Op op, int a = 0, int b = 0, int c = 0, int d = 0, int destination = -1)
        {
            if (Code.Count >= 256) throw Unsupported();
            if (destination < 0) destination = Slot(default);
            Code.Add(new(op, destination, a, b, c, d));
            return destination;
        }
        private void Patch(int index) => Code[index] = Code[index] with { Result = Code.Count };
        private int Lookup(string name) => _locals.TryGetValue(name, out var slot) || _globals.TryGetValue(name, out slot)
            ? slot : throw Unsupported();

        internal WallpaperScript Parse()
        {
            if (Token is "'use strict'" or "\"use strict\"") { Pop(); EndStatement(); }
            while (Token != "")
            {
                if (Match(";")) continue;
                if (Match("import"))
                {
                    Need("*"); Need("as");
                    string module = Name();
                    Need("from");
                    if (module == _math || module == _color) throw Unsupported();
                    switch (Literal())
                    {
                        case "WEMath" when _math == null: _math = module; break;
                        case "WEColor" when _color == null: _color = module; break;
                        default: throw Unsupported();
                    }
                    EndStatement();
                    continue;
                }
                bool exported = Match("export");
                if (Token is "let" or "var" or "const")
                {
                    Declare();
                    continue;
                }
                if (!exported) throw Unsupported();
                Need("function");
                string eventName = Name();
                _inCursor = eventName is "cursorEnter" or "cursorLeave";
                if (!_events.Add(eventName) || !_inCursor && eventName is not ("init" or "update" or "applyUserProperties"))
                    throw Unsupported();
                if (_inCursor)
                {
                    if (Get(_owner, "image").ValueKind != JsonValueKind.String ||
                        Get(_owner, "clickable").ValueKind == JsonValueKind.False) throw Unsupported();
                    Cursor = true;
                }
                _function = true;
                _locals.Clear();
                _changed = null;
                Need("(");
                if (!Match(")"))
                {
                    var argument = Name();
                    if (_inCursor) _event = argument;
                    else if (eventName == "applyUserProperties") _changed = argument;
                    else _locals.Add(argument, 0);
                    Need(")");
                }
                // The module may declare globals between event definitions. Skip each body
                // in the one-shot initializer while retaining its own callback entry point.
                int skip = Code.Count;
                Emit(Op.Jump, destination: 0);
                int start = Code.Count;
                Block();
                Patch(skip);
                var section = new Section(start, Code.Count);
                if (eventName == "init") Init = section;
                else if (eventName == "update") Update = section;
                else if (eventName == "cursorEnter") Enter = section;
                else if (eventName == "cursorLeave") Leave = section;
                else Apply = section;
                _function = false;
                _event = null;
                _inCursor = false;
                _locals.Clear();
                _changed = null;
            }
            Globals = new(0, Code.Count);
            if (Field == WallpaperField.Text && (!Clock || Audio || Cursor || References.Count != 0 ||
                SharedNames.Count != 0 || !Code.Exists(i => i.Code == Op.Return))) throw Unsupported();
            bool writesValue = Code.Exists(i => i.Code == Op.Return || i.Result == 1 && i.Code is Op.Copy or Op.Set);
            if (Track != null)
            {
                // An animation controller owns the scalar. Mixing it with direct
                // writes needs a separate precedence contract.
                if (writesValue || !Code.Exists(i => i.Code is Op.Play or Op.Pause or Op.Stop)) throw Unsupported();
            }
            else if (!writesValue && !Code.Exists(i => i.Code == Op.WriteShared)) throw Unsupported();
            return new(this);
        }

        private void Declare()
        {
            var kind = Pop();
            do { Declarator(kind); } while (Match(","));
            EndStatement();
        }

        private void Declarator(string kind)
        {
            bool immutable = kind == "const";
            string name = Name();
            if (_strings.ContainsKey(name) || name == _settings || name == _audio || name == _math || name == _color)
                throw Unsupported();
            bool initialized = Match("=");
            if (Field != WallpaperField.Text && !_function && initialized && (Token.StartsWith('"') || Token.StartsWith('\'')))
            {
                if (_globals.ContainsKey(name)) throw Unsupported();
                _strings.Add(name, Literal());
            }
            else if (!_function && initialized && Match("createScriptProperties"))
            {
                if (_settings != null) throw Unsupported();
                _settings = name;
                ScriptProperties();
            }
            else if (!_function && initialized && Token == "engine" &&
                _position + 2 < _tokens.Length && _tokens[_position + 2] == "registerAudioBuffers")
            {
                if (_audio != null) throw Unsupported();
                _audio = name;
                Need("engine"); Need("."); Need("registerAudioBuffers"); Need("(");
                if (Match(")"))
                {
                    _resolution = 16;
                    return;
                }
                bool engine = Match("engine");
                if (engine) Need(".");
                string token = Pop();
                if (!engine && _resolutionNames.TryGetValue(token, out int resolution))
                {
                    _constants.Add(Lookup(token));
                    _resolution = resolution;
                }
                else _resolution = (engine, token) switch
                {
                    (true, "AUDIO_RESOLUTION_16") or (false, "16") => 16,
                    (true, "AUDIO_RESOLUTION_32") or (false, "32") => 32,
                    (true, "AUDIO_RESOLUTION_64") or (false, "64") => 64, _ => throw Unsupported()
                };
                Need(")");
            }
            else
            {
                if (!initialized && immutable) throw Unsupported();
                var scope = _function ? _locals : _globals;
                bool existing = scope.TryGetValue(name, out int slot);
                if (existing)
                {
                    // Repeated var declarations in mutually exclusive branches name one slot.
                    if (kind != "var" || (slot != 0 && !_variables.Contains(slot))) throw Unsupported();
                }
                else
                {
                    slot = Slot(Value.Invalid);
                    if (kind == "var") _variables.Add(slot);
                }
                if (initialized && Match("{")) ObjectLiteral(slot, immutable);
                else if (initialized)
                {
                    int start = _position;
                    int value = Expression();
                    if (!_function && start + 1 == _position && _tokens[start] is "16" or "32" or "64")
                        _resolutionNames[name] = (int)Registers[value].X;
                    Assign(slot, value);
                }
                if (!existing) scope.Add(name, slot);
                if (immutable) _constants.Add(slot);
            }
        }

        private void Block()
        {
            Need("{");
            while (!Match("}")) Statement();
        }

        private void Statement()
        {
            if (++_depth > 24) throw Unsupported();
            if (Token == "{") Block();
            else if (Match("if"))
            {
                Need("(");
                int condition = Expression();
                Need(")");
                int branch = Code.Count;
                Emit(Op.Branch, condition, destination: 0);
                Statement();
                if (Match("else"))
                {
                    int jump = Code.Count;
                    Emit(Op.Jump, destination: 0);
                    Patch(branch);
                    Statement();
                    Patch(jump);
                }
                else Patch(branch);
            }
            else if (Token is "let" or "const" or "var") Declare();
            else if (Track != null && Match("thisObject"))
            {
                if (_inCursor || _locals.ContainsKey("thisObject") || _globals.ContainsKey("thisObject") ||
                    _changed == "thisObject") throw Unsupported();
                Need("."); Need("getAnimation"); Need("("); Need(")"); Need(".");
                var command = Name() switch
                {
                    "play" => Op.Play,
                    "pause" => Op.Pause,
                    "stop" => Op.Stop,
                    _ => throw Unsupported()
                };
                Need("("); Need(")");
                Emit(command, destination: 0);
                EndStatement();
            }
            else if (Match("return"))
            {
                if (_inCursor || _changed != null || _lineBreaks.Contains(_position)) throw Unsupported();
                // Returning the assignment to the bound property is equivalent to returning its RHS.
                if (Token == "thisLayer" && _position + 3 < _tokens.Length && _tokens[_position + 1] == "." &&
                    IsSelf(_tokens[_position + 2]) && _tokens[_position + 3] == "=") _position += 4;
                int value = Expression();
                if (_aliases.ContainsKey(value) || _objects.ContainsKey(value)) throw Unsupported();
                Emit(Op.Return, value, destination: 0);
                EndStatement();
            }
            else if (Match("shared"))
            {
                int slot = SharedSlot(true);
                Need("=");
                Emit(Op.WriteShared, Expression(), d: slot, destination: 0);
                EndStatement();
            }
            else
            {
                string name = Name();
                int target;
                if (name == "thisLayer")
                {
                    Need(".");
                    if (!IsSelf(Name())) throw Unsupported();
                    target = 1;
                }
                else target = Lookup(name);
                int component = Match(".") ? Component(Name()) : -1;
                if (component < 0 && _constants.Contains(target)) throw Unsupported();
                string assignment = Pop();
                int result;
                if (assignment is "++" or "--")
                {
                    result = Number(1);
                    assignment = assignment == "++" ? "+=" : "-=";
                }
                else result = Expression();
                if (assignment != "=")
                {
                    if (assignment is not ("+=" or "-=" or "*=" or "/=" or "%=")) throw Unsupported();
                    int source = component < 0 ? target : Emit(Op.Field, target, d: component);
                    result = Emit(Binary(assignment[..1]).Code, source, result);
                }
                if (component < 0) Assign(target, result);
                else Emit(Op.Set, target, result, d: component, destination: target);
                EndStatement();
            }
            _depth--;
        }

        private static (int Priority, Op Code) Binary(string token) => token switch
        {
            "||" => (1, Op.Or), "&&" => (2, Op.And),
            "==" or "===" => (3, Op.Equal), "!=" or "!==" => (3, Op.Different),
            "<" => (4, Op.Less), ">" => (4, Op.Greater), "<=" => (4, Op.AtMost), ">=" => (4, Op.AtLeast),
            "+" => (5, Op.Add), "-" => (5, Op.Subtract),
            "*" => (6, Op.Multiply), "/" => (6, Op.Divide), "%" => (6, Op.Modulo),
            _ => (0, default)
        };

        private int Expression(int minimum = 1)
        {
            if (++_depth > 32) throw Unsupported();
            int result;
            if (minimum <= 3 && Match("typeof"))
            {
                int source = Expression(7);
                string op = Pop();
                if (op is not ("==" or "===" or "!=" or "!==") || Literal() != "number") throw Unsupported();
                result = Emit(Op.IsNumber, source);
                if (op[0] == '!') result = Emit(Op.Not, result);
            }
            else if (Match("-")) result = Emit(Op.Negate, Expression(7));
            else if (Match("!")) result = Emit(Op.Not, Expression(7));
            else if (Match("+")) result = Expression(7);
            else
            {
                if (Match("(")) { result = Expression(); Need(")"); }
                else result = Primary();
                while (true)
                {
                    if (Match(".")) result = Member(result, Name());
                    else if (Field == WallpaperField.Text && Match("["))
                    {
                        result = Emit(Op.TextIndex, result, Expression());
                        Need("]");
                    }
                    else break;
                }
            }
            while (Binary(Token) is var op && op.Priority >= minimum)
            {
                Pop();
                result = Emit(op.Code, result, Expression(op.Priority + 1));
            }
            if (minimum == 1 && Match("?"))
            {
                int yes = Expression();
                Need(":");
                result = Emit(Op.Select, result, yes, Expression());
            }
            _depth--;
            return result;
        }
    }
}
