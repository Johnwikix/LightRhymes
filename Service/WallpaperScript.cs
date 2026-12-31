using System;
using System.Numerics;

namespace WinExSpectrumTest.Service;

internal enum WallpaperField
{
    Visible, Alpha, Color, Origin, Scale, Angles, Opacity, Rate, WaveStrength, Text, BlendMultiply,
    Material, AnimationLayer, TextureAnimation, ParticlePlayback, General,
    ParticleSize, ParticleCount, ParticleColor, ParticleBrightness
}

internal sealed record WallpaperMediaPalette(Vector3 Primary, Vector3 Secondary, Vector3 Tertiary,
    Vector3 Text, Vector3 HighContrast);

internal sealed record WallpaperMediaFrame(string Title, string Artist, string Album, int State,
    double Position, double Duration, int ThumbnailRevision = 0)
{
    internal WallpaperMediaPalette? Palette { get; init; }
    internal long Timestamp { get; init; }
    internal double Rate { get; init; } = 1;

    // Keep the immutable SMTC sample across frames. A synthetic frame without an
    // anchor supplies its exact position, even if the playback state is playing.
    internal double At(long timestamp)
    {
        double value = Position;
        if (State == 1 && Timestamp != 0)
            value += System.Diagnostics.Stopwatch.GetElapsedTime(Timestamp, timestamp).TotalSeconds * Rate;
        return Duration > 0 ? Math.Clamp(value, 0, Duration) : Math.Max(0, value);
    }
}

// Only declared names are addressable. Strings are UTF-16 snapshots, never
// mutable settings or references into the UI's property collection.
internal readonly record struct WallpaperUserProperty(string Name, WallpaperScript.Value Value, string? Text = null);

// A frame borrows the renderer's prepared spectrum until evaluation returns.
internal readonly ref struct WallpaperScriptFrame(double seconds, double delta, DateTime local,
    Vector2 canvas, Vector2 screen, Vector2 cursor, ReadOnlySpan<float> bands, bool inside = false, WallpaperCamera? camera = null,
    bool? leftButton = null, WallpaperMediaFrame? media = null, ReadOnlySpan<float> left = default,
    ReadOnlySpan<float> right = default, ReadOnlySpan<WallpaperUserProperty> changes = default, string? language = null,
    WallpaperScriptCapabilities? granted = null, object? inputEpoch = null, double projectionHeight = 0,
    WallpaperCameraTrack? cameraTrack = null, Vector2 cursorClip = default, WallpaperCameraFrame? view = null,
    Vector2 fullscreenUv = default, Vector2 textCrop = default)
{
    internal readonly double Seconds = seconds % (5 * 86400);
    internal readonly double PoseSeconds = seconds;
    internal readonly double Delta = delta;
    internal readonly DateTime Local = local;
    internal readonly Vector2 Canvas = canvas;
    internal readonly double ProjectionHeight = projectionHeight > 0 ? projectionHeight : canvas.Y;
    internal readonly WallpaperCameraTrack? CameraTrack = cameraTrack;
    internal readonly Vector2 CursorClip = cursorClip;
    internal readonly Vector2 FullscreenUv = fullscreenUv;
    internal readonly Vector2 TextCrop = textCrop;
    internal readonly WallpaperCameraFrame? View = view;
    internal readonly Vector2 Screen = screen;
    internal readonly Vector2 Cursor = cursor;
    internal readonly bool Inside = inside;
    internal readonly WallpaperCamera? Camera = camera;
    internal readonly bool? LeftButton = leftButton;
    internal readonly WallpaperMediaFrame? Media = media;
    internal readonly ReadOnlySpan<float> Left = left;
    internal readonly ReadOnlySpan<float> Right = right;
    internal readonly ReadOnlySpan<WallpaperUserProperty> Changes = changes;
    internal readonly string? Language = language;
    internal readonly WallpaperScriptCapabilities? Granted = granted;
    internal readonly object? InputEpoch = inputEpoch;
    private readonly ReadOnlySpan<float> _bands = bands;

    internal double Average(int resolution, double index) => Sample(_bands, resolution, index);
    internal double LeftBand(int resolution, double index) => Sample(Left.IsEmpty ? _bands : Left, resolution, index);
    internal double RightBand(int resolution, double index) => Sample(Right.IsEmpty ? _bands : Right, resolution, index);

    private static double Sample(ReadOnlySpan<float> bands, int resolution, double index)
    {
        if (!(index >= 0 && index < resolution) || index != Math.Truncate(index)) return double.NaN;
        if (bands.IsEmpty) return 0;
        int n = bands.Length / resolution;
        return WallpaperSceneSpectrum.Peak(bands, (int)index * n, n);
    }
}

/// <summary>One property target with an optional fast local program and an isolated scene binding.</summary>
internal sealed partial class WallpaperScript
{
    internal readonly partial record struct Value(double X, double Y = 0, double Z = 0, double W = 0, int Size = 1)
    {
        internal static Value Vector(Vector2 v) => new(v.X, v.Y, Size: 2);
        internal bool TryVector4(int width, out Vector4 result)
        {
            result = new((float)X, (float)Y, (float)Z, (float)W);
            return width is >= 1 and <= 4 && Size == width && Valid;
        }
        internal static Value Scalar(double x, int size) => new(x, x, x, x, size);
        internal Value Degrees() => new(X * 180 / Math.PI, Y * 180 / Math.PI, Z * 180 / Math.PI, Size: 3);
        internal bool Truth => Size < 0 ? TextLength != 0 : X != 0 && !double.IsNaN(X);
        internal bool Valid => Math.Abs(X) <= 1e15 && Math.Abs(Y) <= 1e15 && Math.Abs(Z) <= 1e15 && Math.Abs(W) <= 1e15;
        internal double At(int i) => i >= Size ? double.NaN : i switch { 0 => X, 1 => Y, 2 => Z, _ => W };
        internal Value Set(int i, double n) => i >= Size || Size > 4 ? Invalid : i switch
        {
            0 => this with { X = n }, 1 => this with { Y = n }, 2 => this with { Z = n }, _ => this with { W = n }
        };
        internal static readonly Value Invalid = new(double.NaN);
    }

    private enum Op
    {
        Copy, Field, Set, Vec2, Vec3, Vec4, Broadcast, Negate, Not, IsNumber,
        Add, Subtract, Multiply, Divide, Modulo, Equal, Different, Less, Greater, AtMost, AtLeast, And, Or, Select,
        Sin, Cos, Abs, Floor, Ceil, Round, Sqrt, Pow, Min, Max, Clamp, Smooth, Mix,
        Clock, Runtime, Delta, Canvas, Screen, Cursor, Date, Hour, Minute, Second, Millisecond, Day, Weekday, Month, Year,
        Average, AudioLeft, AudioRight, VectorMath, ReadLayer, ReadShared, WriteShared, Now, LocalDate, CalendarDate, Slice, TextIndex, Branch, Jump, Return,
        Play, Pause, Stop
    }

    private readonly record struct Instruction(Op Code, int Result, int A, int B, int C, int D);
    private readonly record struct Section(int Start, int End);
    private readonly Value[] _registers;
    private readonly Instruction[] _code;
    private readonly Section _globals, _init, _apply, _update;
    private readonly WallpaperAnimation? _track;
    private readonly bool _startPaused;
    internal readonly WallpaperField Field;
    internal readonly bool Audio, Cursor, Clock;
    internal Value Initial => _registers[0];
    internal int Index { get; set; } = -1;
    internal int AnimationIndex { get; set; } = -1;
    internal readonly string[]? CompiledProperties;

    internal WallpaperScript(WallpaperField field, Value initial, WallpaperScriptHints hints, int? owner,
        WallpaperAnimation? track, bool paused)
    {
        Field = field;
        _owner = owner;
        _track = initial.Size == 1 ? track : null;
        _startPaused = paused;
        _references = [];
        _dependencies = [];
        _shared = [];
        _slots = [];
        _registers = [initial, initial];
        _code = [];
        Audio = (hints.Inputs & WallpaperScriptCapabilities.Audio) != 0;
        Cursor = (hints.Inputs & WallpaperScriptCapabilities.Cursor) != 0;
        Clock = hints.Clock;
    }

    private WallpaperScript(Compiler compiler)
    {
        Field = compiler.Field;
        _track = compiler.Track;
        _startPaused = compiler.StartPaused;
        _owner = compiler.OwnerId;
        _references = [.. compiler.References];
        _dependencies = new int[_references.Length];
        _registers = [.. compiler.Registers];
        if (compiler.UserNames.Count != 0) CompiledProperties = [.. compiler.UserNames];
        _code = [.. compiler.Code];
        _globals = compiler.Globals;
        _init = compiler.Init;
        _apply = compiler.Apply;
        _enter = compiler.Enter;
        _leave = compiler.Leave;
        _shared = [.. compiler.SharedNames];
        _slots = new int[_shared.Length];
        _update = compiler.Update;
        Audio = compiler.Audio;
        Clock = compiler.Clock;
        Cursor = compiler.Cursor;
    }

    // Renderer-local storage keeps init state isolated even if a prepared scene is reused.
    internal sealed class Machine(WallpaperScript program, Machine[] bindings, Value[] shared)
    {
        private readonly Value[] _registers = (Value[])program._registers.Clone();
        private bool _hovered;
        private bool _playing = !program._startPaused;
        private double _position;
        internal Value Current { get; private set; } = program.Initial;

        internal void Initialize(in WallpaperScriptFrame frame)
        {
            if (!program.HasLocalPlan) return;
            Execute(program._globals, frame);
            Execute(program._init, frame);
        }
        internal void Apply(in WallpaperScriptFrame frame)
        {
            if (program.HasLocalPlan) Execute(program._apply, frame);
        }
        internal void Advance(in WallpaperScriptFrame frame)
        {
            if (program.HasLocalPlan) Execute(program._update, frame);
            if (program._track is not { } track) return;
            if (_playing && frame.Delta > 0)
            {
                _position += frame.Delta;
                if (!track.Loop && _position >= track.Duration.TotalSeconds)
                {
                    _position = track.Duration.TotalSeconds;
                    _playing = false;
                }
            }
            Current = new(track.SamplePosition(_position));
        }

        internal void Dispatch(WallpaperScriptPlayer player, in WallpaperScriptFrame frame)
        {
            if (!program.HasLocalPlan || !program.InitialSolid || program.HitRegion == null) return;
            bool over = program.HitRegion.Contains(player, frame);
            if (over == _hovered) return;
            _hovered = over;
            Execute(over ? program._enter : program._leave, frame);
        }

        private void Execute(Section section, in WallpaperScriptFrame frame)
        {
            var r = _registers;
            r[0] = r[1] = Current;
            for (int i = section.Start; i < section.End; i++)
            {
                ref readonly var op = ref program._code[i];
                if (op.Code is Op.Play or Op.Pause or Op.Stop)
                {
                    if (op.Code == Op.Stop || op.Code == Op.Play && program._track is { Loop: false } once &&
                        _position >= once.Duration.TotalSeconds) _position = 0;
                    _playing = op.Code == Op.Play;
                    continue;
                }
                Value a = r[op.A];
                if (op.Code == Op.WriteShared)
                {
                    if (a.Valid) shared[program._slots[op.D]] = a;
                    continue;
                }
                if (op.Code == Op.Return)
                {
                    if (program.Field == WallpaperField.Text)
                    {
                        Current = a.AsText();
                        return;
                    }
                    int size = program.Initial.Size;
                    if (a.Valid && (a.Size == size || a.Size == 1))
                        Current = a.Size == size ? a : Value.Scalar(a.X, size);
                    return;
                }
                if (op.Code is Op.Branch or Op.Jump)
                {
                    if (op.Code == Op.Jump || !a.Truth) i = op.Result - 1;
                    continue;
                }
                var b = r[op.B];
                var c = r[op.C];
                double x = a.X, y = b.X, z = c.X;
                r[op.Result] = op.Code switch
                {
                    Op.Copy => a,
                    Op.Slice => a.Slice(b, c),
                    Op.TextIndex => a.Index(b, program._registers),
                    Op.Add when a.Size < 0 || b.Size < 0 => Value.Concat(a, b),
                    Op.Equal when a.Size < 0 && b.Size < 0 => new(a == b ? 1 : 0),
                    Op.Different when a.Size < 0 && b.Size < 0 => new(a == b ? 0 : 1),
                    Op.ReadLayer => bindings[program._dependencies[op.D]].Current,
                    Op.ReadShared => shared[program._slots[op.D]],
                    Op.Field => new(a.At(op.D)),
                    Op.Set => a.Set(op.D, y),
                    Op.Vec2 => new(x, y, Size: 2),
                    Op.Vec3 => new(x, y, z, Size: 3),
                    Op.Vec4 => new(x, y, z, r[op.D].X, 4),
                    Op.Broadcast => a.Size == 1 ? Value.Scalar(x, op.D) : a with { Size = op.D },
                    Op.Select => a.Truth ? b : c,
                    Op.And => a.Truth ? b : a,
                    Op.Or => a.Truth ? a : b,
                    Op.Not => new(a.Truth ? 0 : 1),
                    Op.IsNumber => new(a.Size == 1 ? 1 : 0),
                    Op.VectorMath => VectorMath((Op)op.D, a, b),
                    Op.Canvas => Value.Vector(frame.Canvas),
                    Op.Screen => Value.Vector(frame.Screen),
                    Op.Cursor => new(frame.Cursor.X, frame.Cursor.Y, 0, Size: 3),
                    Op.Runtime => new(frame.Seconds),
                    Op.Delta => new(frame.Delta),
                    Op.Clock => new(frame.Local.TimeOfDay.TotalDays),
                    Op.Average => new(frame.Average(op.D, x)),
                    Op.AudioLeft => new(frame.LeftBand(op.D, x)),
                    Op.AudioRight => new(frame.RightBand(op.D, x)),
                    Op.Date => new(frame.Local.Ticks / TimeSpan.TicksPerMillisecond),
                    Op.Now => new((frame.Local.ToUniversalTime().Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMillisecond),
                    Op.LocalDate => new(LocalDate(x)),
                    Op.CalendarDate => new(CalendarDate(x, y, z)),
                    >= Op.Hour and <= Op.Year => new(Calendar(op.Code, x)),
                    _ => a.Size == 1 && (op.B == 0 || b.Size == 1) && (op.C == 0 || c.Size == 1)
                        ? new(Numeric(op.Code, x, y, z)) : Value.Invalid
                };
            }
            if (r[1].Valid && r[1].Size == program.Initial.Size) Current = r[1];
        }

        private static double LocalDate(double epoch)
        {
            if (!(epoch >= -62135596800000 && epoch <= 253402300799999)) return double.NaN;
            return DateTimeOffset.FromUnixTimeMilliseconds((long)epoch).LocalDateTime.Ticks / TimeSpan.TicksPerMillisecond;
        }

        private static double CalendarDate(double year, double month, double day)
        {
            if (!(year >= 0 && year <= 9999 && month >= -120000 && month <= 120000 &&
                day >= -3652059 && day <= 3652059)) return double.NaN;
            int y = (int)year;
            if (y < 100) y += 1900;
            int months = (y - 1) * 12 + (int)month;
            if (months < 0 || months >= 9999 * 12) return double.NaN;
            var first = new DateTime(months / 12 + 1, months % 12 + 1, 1);
            return first.Ticks / TimeSpan.TicksPerMillisecond + ((int)day - 1) * 86400000d;
        }

        private static Value VectorMath(Op code, Value a, Value b)
        {
            if (a.Size < 2 || b.Size < 1 || b.Size > a.Size) return Value.Invalid;
            if (b.Size == 1) b = Value.Scalar(b.X, a.Size);
            return new(Numeric(code, a.X, b.X, 0), Numeric(code, a.Y, b.Y, 0),
                b.Size >= 3 ? Numeric(code, a.Z, b.Z, 0) : a.Z, b.Size == 4 ? Numeric(code, a.W, b.W, 0) : a.W, a.Size);
        }

        private static double Calendar(Op op, double millis)
        {
            if (!(millis >= 0 && millis <= DateTime.MaxValue.Ticks / TimeSpan.TicksPerMillisecond)) return double.NaN;
            var date = new DateTime((long)millis * TimeSpan.TicksPerMillisecond);
            return op switch
            {
                Op.Hour => date.Hour, Op.Minute => date.Minute, Op.Second => date.Second,
                Op.Millisecond => date.Millisecond, Op.Day => date.Day, Op.Weekday => (int)date.DayOfWeek,
                Op.Month => date.Month - 1, _ => date.Year
            };
        }

        private static double Numeric(Op op, double x, double y, double z) => op switch
        {
            Op.Negate => -x, Op.Add => x + y, Op.Subtract => x - y, Op.Multiply => x * y,
            Op.Divide => x / y, Op.Modulo => x % y, Op.Equal => x == y ? 1 : 0,
            Op.Different => x != y ? 1 : 0, Op.Less => x < y ? 1 : 0, Op.Greater => x > y ? 1 : 0,
            Op.AtMost => x <= y ? 1 : 0, Op.AtLeast => x >= y ? 1 : 0,
            Op.Sin => Math.Sin(x), Op.Cos => Math.Cos(x), Op.Abs => Math.Abs(x), Op.Floor => Math.Floor(x),
            Op.Ceil => Math.Ceiling(x), Op.Round => Math.Floor(x + .5), Op.Sqrt => Math.Sqrt(x),
            Op.Pow => Math.Pow(x, y), Op.Min => Math.Min(x, y), Op.Max => Math.Max(x, y),
            Op.Clamp => Math.Max(y, Math.Min(z, x)), Op.Smooth => Smooth(x, y, z), Op.Mix => x + (y - x) * z,
            _ => double.NaN
        };

        private static double Smooth(double min, double max, double value)
        {
            double t = Math.Clamp((value - min) / (max - min), 0, 1);
            return t * t * (3 - 2 * t);
        }
    }
}
