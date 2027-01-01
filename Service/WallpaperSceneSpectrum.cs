using System;
using WinExSpectrumTest.Audio;

namespace WinExSpectrumTest.Service;

// One bank per renderer. Only the scene clock advances it. Each consumer
// reads the same snapshot, including when several passes share a material.
internal sealed class WallpaperSceneSpectrum : IDisposable
{
    internal const int Resolution = 64;
    private const int AnalysisBins = 10 * Resolution;
    private const int GroupSize = 8;
    private const float Silence = .0001f;

    private readonly SpectrumAnalyzer.StereoAnalysis _analysis;
    private readonly float _gain;
    private readonly WallpaperSceneAudioAnalysis.Tap[] _map = new WallpaperSceneAudioAnalysis.Tap[AnalysisBins - 1];
    private readonly float[] _peaks = new float[2 * Resolution];
    private readonly float[] _envelopes = new float[2 * Resolution / GroupSize];
    private readonly float[] _smoothed = new float[2 * Resolution];
    private readonly float[] _previous = new float[2 * Resolution];
    private readonly float[] _stereo = new float[2 * Resolution];
    private readonly float[] _average = new float[Resolution];
    private int _sampleRate;
    private object? _capture, _epoch;
    private bool _enabled;

    internal WallpaperSceneSpectrum(SpectrumAnalyzer analyzer, float gain = 1)
    {
        _analysis = analyzer.GetStereoAnalysis(static () => new WallpaperSceneAudioAnalysis());
        _gain = gain;
        WallpaperSceneAudioAnalysis.CreateTaps(_map);
    }

    internal void SetEnabled(bool enabled)
    {
        if (enabled == _enabled) return;
        if (enabled) _analysis.Enable();
        else _analysis.Disable();
        _enabled = enabled;
    }

    public void Dispose() => SetEnabled(false);

    internal ReadOnlySpan<float> Left => _stereo.AsSpan(0, Resolution);
    internal ReadOnlySpan<float> Right => _stereo.AsSpan(Resolution);
    internal ReadOnlySpan<float> Average => _average;

    // A publication can predate the first grant. Keep the visualizer's
    // existing bands available until a scene analysis packet arrives.
    internal bool Estimated { get; private set; }
    internal bool UnsupportedRate => Estimated && _sampleRate > WallpaperSceneAudioAnalysis.MaxRate;
    private void Estimate(int rate, ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        int window = WallpaperSceneAudioAnalysis.Window(rate);
        Array.Clear(_peaks);
        for (int i = 0; i < _map.Length; i++)
        {
            var (target, weight) = _map[i];
            int source = (i + 1) * (2 * SpectrumAnalyzer.BandCount) / window;
            _peaks[target] = MathF.Max(_peaks[target], left[source] * weight);
            _peaks[target + Resolution] = MathF.Max(_peaks[target + Resolution], right[source] * weight);
        }
    }

    internal void Advance(in SpectrumAnalyzer.AudioFrame frame, object? epoch, double elapsedSeconds)
    {
        int rate = frame.GetCurrentStereo(out var left, out var right, out var capture);
        if (_sampleRate != rate || !ReferenceEquals(_capture, capture) || !ReferenceEquals(_epoch, epoch))
        {
            Array.Clear(_envelopes);
            Array.Clear(_smoothed);
            Array.Clear(_previous);
            Array.Clear(_stereo);
            Array.Clear(_average);
            _capture = capture;
            _epoch = epoch;
            _sampleRate = rate;
            Estimated = false;
        }
        if (rate == 0 || !(elapsedSeconds > 0)) return;

        var current = frame.AnalysisGeneration == _analysis.Generation ? frame.CurrentAnalysis : default;
        Estimated = current.IsEmpty;
        if (Estimated) Estimate(rate, left, right);
        else current.CopyTo(_peaks);
        if (_gain != 1)
            for (int i = 0; i < _peaks.Length; i++) _peaks[i] *= _gain;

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
        float dt = Math.Clamp((float)elapsedSeconds, Silence, .1f);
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
                _previous[i] += Math.Clamp(_smoothed[i] - _previous[i], -step, step);
                _stereo[i] = _previous[i];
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
