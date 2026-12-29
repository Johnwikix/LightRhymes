using System;
using System.Numerics;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperDialectReader
{
    // Only change a native fallback when the complete live expression from
    // the authored parameters through the final color matches a known form.
    // The native path is still an approximation and keeps its diagnostic.
    internal WallpaperPass RefineMotion(WallpaperPass native, WallpaperDialect shader)
    {
        if (shader.HasDynamicInputs || shader.RepeatSource || shader.LitInput) return native;
        var pattern = new MotionPattern(this, shader);
        return native switch
        {
            WallpaperPulse pulse when pattern.Pulse(pulse) => pulse with { SinePhase = true },
            WallpaperWaves { Secondary: null, Exponent: 1, StrengthScript: null, StrengthTrack: null,
                TimeOffset: null } wave => pattern.Waves(wave),
            _ => native
        };
    }

    // Look up exact nodes in the pruned program, independent of source names,
    // declaration order and instruction numbering. -1 denotes an unused
    // operand, so use a distinct, impossible operand for a missing dependency.
    private readonly struct MotionPattern(WallpaperDialectReader reader, WallpaperDialect shader)
    {
        private const int Missing = -2;
        private const int X = 0x100, Y = 0x101, W = 0x103, XYZ = 0x324, ZW = 0x20E;

        private int Find(Op op, int a = -1, int b = -1, int c = -1, int d = -1, int index = 0, float value = 0)
        {
            int id = Array.IndexOf(shader.Instructions, new WallpaperInstruction(op, a, b, c, d, index, value));
            return id < 0 ? Missing : id;
        }

        private int Number(float value) => Find(Op.Literal, value: value);
        private int Lanes(int input, int mask) => Find(Op.Swizzle, input, index: mask);
        private int Add(int a, int b) => Find(Op.Add, a, b);
        private int Mul(int a, int b) => Find(Op.Multiply, a, b);
        private bool Output(int id) => id >= 0 && id == shader.Instructions.Length - 1;

        private int Parameter(string key, string legacy, int width, Vector4? expected)
        {
            foreach (var param in reader.Parameters)
                if (param.Width == width && (param.Key == key || param.Key == legacy) &&
                    (expected == null || shader.Constants[param.Slot] == expected.Value))
                    return Find(Op.Constant, index: param.Slot);
            return Missing;
        }

        private int Scalar(string key, string legacy, double? value = null) =>
            Lanes(Parameter(key, legacy, 1, value == null ? null : new Vector4((float)value.Value, 0, 0, 0)), X);

        // Two generations differ in the order of the mask UV scale and divide.
        private int Mask(int slot, int uv)
        {
            int size = Find(Op.Resolution, index: slot);
            int x = Lanes(uv, X), y = Lanes(uv, Y);
            int z = Lanes(size, X + 2), w = Lanes(size, W);
            int width = Lanes(size, X), height = Lanes(size, Y);
            int packed = Find(Op.Construct, x, y, Find(Op.Divide, Mul(x, z), width), Find(Op.Divide, Mul(y, w), height));
            if (packed < 0)
                packed = Find(Op.Construct, x, y, Mul(x, Find(Op.Divide, z, width)), Mul(y, Find(Op.Divide, w, height)));
            return Lanes(Find(Op.Sample, Lanes(packed, ZW), index: slot), X);
        }

        internal bool Pulse(WallpaperPulse pulse)
        {
            if (!pulse.Color && !pulse.Alpha || pulse.Color && pulse.Mode != 9 ||
                shader.TextureMask != (pulse.Mask == null ? 3 : 7) ||
                !ReferenceEquals(shader.Textures[2], pulse.Mask) ||
                pulse.NoiseAmount != 0 && !ReferenceEquals(shader.Textures[1], pulse.TimeOffset)) return false;
            int uv = Find(Op.UV), time = Find(Op.Time), half = Number(.5f);
            int speed = Scalar("speed", "ui_editor_properties_pulse_speed", pulse.Speed);
            int phase = Scalar("phase", "ui_editor_properties_pulse_phase", pulse.Phase);
            int bounds = Parameter("bounds", "ui_editor_properties_pulse_bounds", 2, new Vector4(pulse.Bounds, 0, 0));
            int amount = Scalar("amount", "ui_editor_properties_pulse_amount", pulse.Amount);
            int wave = Add(Mul(Find(Op.Sin, Add(Mul(time, speed), phase)), half), half);
            int signal = Mul(Find(Op.SmoothStep, Lanes(bounds, X), Lanes(bounds, Y), wave), amount);

            // Both noise scrolls accompany the same pulse. Match their time
            // inputs explicitly. Only the pulse phase is corrected here.
            int scroll = Find(Op.Construct, Mul(time, Number(.08333333f)), Mul(time, Number(.02777777f)));
            if (scroll < 0) scroll = Find(Op.Construct, time, Mul(time, Number(.333f)));
            int rate = Scalar("noisespeed", "ui_editor_properties_noise_speed", pulse.NoiseAmount == 0 ? null : pulse.NoiseSpeed);
            int noise = Lanes(Find(Op.Sample, Mul(scroll, rate), index: 1), X);
            int volume = Scalar("noiseamount", "ui_editor_properties_noise_amount", pulse.NoiseAmount);
            int intensity = Find(Op.Pow, Add(signal, Mul(noise, volume)), Scalar("power", "ui_editor_properties_power", pulse.Power));
            if (intensity < 0) return false;

            int source = Find(Op.Sample, uv);
            int color = source, alpha = Lanes(source, W);
            if (pulse.Color)
            {
                int rgb = Lanes(source, XYZ);
                int low = Mul(rgb, Lanes(Parameter("tintlow", "ui_editor_properties_tint_low", 3, new Vector4(pulse.Low, 0)), XYZ));
                int high = Mul(rgb, Lanes(Parameter("tinthigh", "ui_editor_properties_tint_high", 3, new Vector4(pulse.High, 0)), XYZ));
                color = Find(Op.Mix, low, Find(Op.Min, Add(low, high), Number(1)), intensity);
            }
            if (pulse.Alpha) alpha = Mul(alpha, intensity);
            int result = Find(Op.Construct, Lanes(color, X), Lanes(color, Y), Lanes(color, X + 2), alpha);
            if (pulse.Mask != null)
            {
                result = Find(Op.Mix, source, result, Mask(2, uv));
                if (result < 0) return false;
            }
            if (Output(Find(Op.Saturate, result))) return true;
            int rgbOut = result >= 0 ? Lanes(result, XYZ) : color;
            int alphaOut = result >= 0 ? Lanes(result, W) : alpha;
            int zero = Number(0);
            int positive = Find(Op.Max, Lanes(zero, 0x300), rgbOut);
            if (positive < 0) positive = Find(Op.Max, zero, rgbOut);
            return Output(Find(Op.Construct, positive, alphaOut));
        }

        internal WallpaperWaves Waves(WallpaperWaves wave)
        {
            if (shader.TextureMask != (wave.Mask == null ? 1 : 3) ||
                !ReferenceEquals(shader.Textures[1], wave.Mask)) return wave;
            int uv = Find(Op.UV);
            int angle = Scalar("direction", "ui_editor_properties_direction", wave.Direction);
            int sin = Find(Op.Sin, angle), cos = Find(Op.Cos, angle);
            int up = Number(1), zero = Number(0);
            int x = Find(Op.Subtract, Mul(zero, cos), Mul(up, sin));
            bool reverse = x < 0;
            if (reverse)
            {
                up = Number(-1);
                x = Find(Op.Subtract, Mul(zero, cos), Mul(up, sin));
            }
            int y = Add(Mul(zero, sin), Mul(up, cos));
            int axis = Find(Op.Construct, x, y);
            int normal = Find(Op.Construct, y, Find(Op.Negative, x));
            int perspective = Scalar("perspective", "ui_editor_properties_perspective");
            if (axis < 0 || normal < 0 || perspective < 0) return wave;
            int constant = shader.Instructions[perspective].A;
            float slope = shader.Constants[shader.Instructions[constant].Index].X;
            if (slope is < 0 or > .2f) return wave;

            // Both phase gradient and amplitude must use this exact distance
            // along the same axis as the final perpendicular displacement.
            int centered = Find(Op.Subtract, uv, Number(.5f));
            int bias = Mul(perspective, Find(Op.Abs, Find(Op.Dot, centered, axis)));
            int scale = Scalar("scale", "ui_editor_properties_scale", wave.Scale);
            int speed = Scalar("speed", "ui_editor_properties_speed", wave.Speed);
            int strength = Scalar("strength", "ui_editor_properties_strength", wave.Strength);
            int phase = Add(Mul(Find(Op.Time), speed), Mul(Find(Op.Dot, uv, axis), Add(scale, bias)));
            int displacement = Mul(Mul(Find(Op.Sin, phase), normal), Add(Mul(strength, strength), bias));
            int mask = wave.Mask == null ? Number(1) : Mask(1, uv);
            if (!Output(Find(Op.Sample, Add(uv, Mul(displacement, mask))))) return wave;
            return wave with { Direction = reverse ? wave.Direction + Math.PI : wave.Direction, LegacyPerspective = slope };
        }
    }
}
