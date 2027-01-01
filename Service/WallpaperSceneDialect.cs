using System;
using System.Numerics;

namespace WinExSpectrumTest.Service;

internal readonly record struct WallpaperMaterialBinding(int Slot, int Width, string Name,
    WallpaperAnimation?[]? Tracks, WallpaperScript? Script);
internal readonly record struct WallpaperAudioBinding(int Slot, int Resolution, int Start, bool Right, int FirstLane = 0);
internal readonly record struct WallpaperQuadRotation(Vector2 Pivot, float Speed);

internal sealed record WallpaperDialect(WallpaperInstruction[] Instructions, Vector4[] Constants,
    WallpaperPixels?[] Textures, int Samples, int TextureMask) : WallpaperPass(null, 0)
{
    internal WallpaperImageProgram? Reservation { get; init; }
    internal WallpaperDialectCompiler.Program? Program
    {
        get => field ?? Reservation?.Compiled;
        init;
    }
    internal bool HasProgram => Program != null || Reservation != null;
    internal WallpaperDialectCompiler.Program? CanvasProgram { get; set; }
    internal bool LitInput { get; init; }
    internal WallpaperQuadRotation? Rotation { get; init; }
    internal bool RepeatSource { get; init; }
    internal bool CropCapture { get; init; }
    internal bool CanDrawBaseImage { get; init; }
    internal WallpaperPass? NativeFallback { get; init; }
    internal bool ReplacesNativeKernel { get; init; }
    // A late translation of an already placed, fixed-cost operation. The
    // graph keeps its original work charge and pays for any extra taps.
    internal bool UsesNativeAllowance { get; init; }
    internal bool HasNativeTerminalMask => ReplacesNativeKernel && TerminalMask && OpacityMask != null &&
        (TextureMask & 8) == 0 && NativeFallback is { TerminalMask: true } native &&
        ReferenceEquals(native.OpacityMask, OpacityMask);
    internal WallpaperMaterialBinding[] Bindings { get; init; } = [];
    internal WallpaperAudioBinding[] Audio { get; init; } = [];
    internal WallpaperBandMap? Bands { get; init; }
    internal bool HasDynamicInputs => Bindings.Length != 0 || Audio.Length != 0;

    // Called by one renderer with its prepared scene spectrum. Neither
    // shared defaults nor another renderer's upload buffer are mutated.
    internal void UpdateConstants(Span<Vector4> constants, double seconds, WallpaperScriptPlayer? player,
        ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        Constants.CopyTo(constants);
        foreach (var binding in Bindings)
        {
            Vector4 value = Constants[binding.Slot];
            // The local script machine advances scalar timelines only.
            // Until a vector result arrives (or if its worker stops), the
            // initial register is not an animated value. Sample each authored
            // lane on the scene clock and leave unkeyed lanes untouched.
            if (binding.Script is { Index: >= 0 } script && player != null &&
                (binding.Tracks == null || binding.Width == 1 || player.HasResult(script)) &&
                player[script].TryVector4(binding.Width, out var live))
                value = live;
            else if (binding.Tracks is { } tracks)
                for (int i = 0; i < binding.Width; i++)
                    if (tracks[i] is { } track) value[i] = (float)track.Sample(seconds);
            for (int i = 0; i < binding.Width; i++)
                if (!(Math.Abs(value[i]) <= 1e8f)) value[i] = Constants[binding.Slot][i];
            constants[binding.Slot] = value;
        }
        foreach (var input in Audio)
        {
            var channel = input.Right ? right : left;
            int count = channel.Length / input.Resolution;
            Vector4 value = default;
            if (count > 0 && channel.Length % input.Resolution == 0)
                for (int i = 0; i < 4; i++)
                    value[(i - input.FirstLane) & 3] = WallpaperSceneSpectrum.Peak(channel, (input.Start + i) * count, count);
            constants[input.Slot] = value;
        }
        Bands?.Apply(constants);
    }
}

internal sealed partial record WallpaperScene
{
    internal float AudioGain { get; private init; } = 1;
    internal bool NeedsMaterialAudio
    {
        get
        {
            if (NeedsParticleAudio) return true;
            foreach (var mesh in Meshes)
                foreach (var part in mesh.Parts)
                    if (part.Material.Program is { Bindings.Audio.Length: > 0 }) return true;
            if (DynamicPlan is { } plan)
                foreach (var template in plan.Templates)
                    if (template.Shader is { Audio.Length: > 0 }) return true;
            foreach (var layer in Layers)
                foreach (var pass in layer.Passes)
                {
                    if (pass is WallpaperDialect { Audio.Length: > 0 }) return true;
                    if (pass is WallpaperSequence sequence)
                        foreach (var op in sequence.Operators)
                            if (op is WallpaperDialect { Audio.Length: > 0 }) return true;
                }
            return false;
        }
    }
}
