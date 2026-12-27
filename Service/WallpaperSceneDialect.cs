using System;
using System.Numerics;

namespace WinExSpectrumTest.Service;

internal readonly record struct WallpaperMaterialBinding(int Slot, int Width, string Name,
    WallpaperAnimation?[]? Tracks, WallpaperScript? Script);
internal readonly record struct WallpaperAudioBinding(int Slot, int Resolution, int Start, bool Right, int FirstLane = 0);

internal sealed record WallpaperDialect(WallpaperInstruction[] Instructions, Vector4[] Constants,
    WallpaperPixels?[] Textures, int Samples, int TextureMask) : WallpaperPass(null, 0)
{
    internal WallpaperDialectCompiler.Program? Program { get; init; }
    internal WallpaperDialectCompiler.Program? CanvasProgram { get; set; }
    internal bool LitInput { get; init; }
    internal bool RepeatSource { get; init; }
    internal bool CanDrawBaseImage { get; init; }
    internal WallpaperPass? NativeFallback { get; init; }
    internal WallpaperMaterialBinding[] Bindings { get; init; } = [];
    internal WallpaperAudioBinding[] Audio { get; init; } = [];
    internal bool HasDynamicInputs => Bindings.Length != 0 || Audio.Length != 0;

    // The publication already contains independent linear FFT bins. Downsample
    // each channel separately without changing the host's mono/features path.
    internal static void SampleAudio(ReadOnlySpan<float> source, Span<float> destination)
    {
        if (destination.IsEmpty) return;
        int n = source.Length / destination.Length;
        if (n == 0 || source.Length % destination.Length != 0)
        {
            destination.Clear();
            return;
        }
        for (int i = 0; i < destination.Length; i++)
            destination[i] = Group(source, i * n, n);
    }

    private static float Group(ReadOnlySpan<float> bands, int first, int count)
    {
        double total = 0;
        for (int i = first; i < first + count; i++)
            if (float.IsFinite(bands[i])) total += bands[i];
        return (float)Math.Clamp(total / count, 0, 1);
    }

    // Called by one renderer while holding its frame's audio lease. Neither
    // shared defaults nor another renderer's upload buffer are mutated.
    internal void UpdateConstants(Span<Vector4> constants, double seconds, WallpaperScriptPlayer? player,
        ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        Constants.CopyTo(constants);
        foreach (var binding in Bindings)
        {
            Vector4 value = Constants[binding.Slot];
            if (binding.Script is { Index: >= 0 } script && player != null &&
                player[script].TryVector4(binding.Width, out var live))
                value = live;
            else if (binding.Script == null && binding.Tracks is { } tracks)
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
                    value[(i - input.FirstLane) & 3] = Group(channel, (input.Start + i) * count, count);
            constants[input.Slot] = value;
        }
    }
}

internal sealed partial record WallpaperScene
{
    internal bool NeedsMaterialAudio
    {
        get
        {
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
