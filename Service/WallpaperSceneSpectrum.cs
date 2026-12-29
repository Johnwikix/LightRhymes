using System;
using WinExSpectrumTest.Audio;

namespace WinExSpectrumTest.Service;

// One bank per renderer. Only the scene clock advances it. Each consumer
// reads the same snapshot, including when several passes share a material.
internal sealed class WallpaperSceneSpectrum
{
    internal const int Resolution = 64;
    private const int AnalysisBins = 10 * Resolution;
    private const int GroupSize = 8;
    private const float Silence = .0001f;

    private readonly record struct Tap(int Source, int Target, float Weight);
    private readonly Tap[] _map = new Tap[AnalysisBins - 1];
    private readonly float[] _peaks = new float[2 * Resolution];
    private readonly float[] _envelopes = new float[2 * Resolution / GroupSize];
    private readonly float[] _smoothed = new float[2 * Resolution];
    private readonly float[] _stereo = new float[2 * Resolution];
    private readonly float[] _average = new float[Resolution];
    private int _sampleRate;
    private object? _capture, _epoch;

    internal ReadOnlySpan<float> Left => _stereo.AsSpan(0, Resolution);
    internal ReadOnlySpan<float> Right => _stereo.AsSpan(Resolution);
    internal ReadOnlySpan<float> Average => _average;

    // Reproject the reference analysis grid onto the published linear
    // peaks. The original phase, sub-bin positions and unclipped amplitude
    // are unavailable. Keep the host's sensitivity and never open a device.
    private void Map(int rate)
    {
        int window = (int)(Math.Max(1f, rate / 44100f) * Resolution * 30);
        int target = 0;
        for (int i = 0; i < _map.Length; i++)
        {
            float position = i / (float)_map.Length;
            target = Math.Min(target + 1, (int)(Resolution * MathF.Sqrt(MathF.Sqrt(position))));
            float weight = MathF.Sqrt(.501f - .499f * MathF.Cos(MathF.PI * position));
            // Skip DC. A host band contains four consecutive FFT bins.
            int source = (i + 1) * (2 * SpectrumAnalyzer.BandCount) / window;
            _map[i] = new(source, target, weight);
        }
        _sampleRate = rate;
    }

    internal void Advance(in SpectrumAnalyzer.AudioFrame frame, object? epoch, double elapsedSeconds)
    {
        int rate = frame.GetCurrentStereo(out var left, out var right, out var capture);
        if (_sampleRate != rate || !ReferenceEquals(_capture, capture) || !ReferenceEquals(_epoch, epoch))
        {
            Array.Clear(_envelopes);
            Array.Clear(_smoothed);
            Array.Clear(_stereo);
            Array.Clear(_average);
            _capture = capture;
            _epoch = epoch;
            if (rate == 0) _sampleRate = 0;
            else if (_sampleRate != rate) Map(rate);
        }
        if (rate == 0 || !(elapsedSeconds > 0)) return;

        Array.Clear(_peaks);
        foreach (var tap in _map)
        {
            int i = tap.Target;
            _peaks[i] = MathF.Max(_peaks[i], left[tap.Source] * tap.Weight);
            _peaks[i + Resolution] = MathF.Max(_peaks[i + Resolution], right[tap.Source] * tap.Weight);
        }

        // Track the peak of each eight-band group, with a common floor
        // across both channels so weak frequencies do not become full-scale.
        Span<float> levels = stackalloc float[2 * Resolution / GroupSize];
        float peak = 0;
        for (int group = 0; group < levels.Length; group++)
        {
            levels[group] = Peak(_peaks, group * GroupSize, GroupSize);
            peak = MathF.Max(peak, levels[group]);
        }
        bool active = peak >= Silence;
        if (active && _envelopes[0] <= Silence) Array.Fill(_envelopes, 1f);
        float dt = Math.Clamp((float)elapsedSeconds, Silence, .25f);
        float follow = Math.Min(1, 20 * dt);
        float step = Math.Min(1, 40 * dt);
        for (int group = 0; group < levels.Length; group++)
        {
            float level = MathF.Max(levels[group], .333f * peak);
            ref float envelope = ref _envelopes[group];
            float delta = level - envelope;
            if (MathF.Abs(delta) <= Silence) envelope = level;
            else envelope += delta > 0 ? Math.Min(delta, dt) : .5f * Math.Max(delta, -dt);
            if (!active) continue;
            float gain = 1 / MathF.Max(.001f, envelope);
            int start = group * GroupSize;
            for (int i = start; i < start + GroupSize; i++)
            {
                _smoothed[i] += (_peaks[i] * gain - _smoothed[i]) * follow;
                _stereo[i] += Math.Clamp(_smoothed[i] - _stereo[i], -step, step);
            }
        }
        if (!active)
        {
            Array.Clear(_stereo);
            Array.Clear(_average);
            return;
        }
        // Average the channel magnitudes before reducing resolution. A
        // time-domain mono FFT can cancel two otherwise identical peaks.
        for (int i = 0; i < Resolution; i++)
            _average[i] = (_stereo[i] + _stereo[i + Resolution]) * .5f;
    }

    internal static float Peak(ReadOnlySpan<float> bands, int first, int count)
    {
        float peak = 0;
        for (int i = first; i < first + count; i++)
            peak = MathF.Max(peak, bands[i]);
        return peak;
    }
}
