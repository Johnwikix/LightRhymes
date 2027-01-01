using System;
using System.Numerics;
using WinExSpectrumTest.Audio;

namespace WinExSpectrumTest.Service;

// One transform per analyzer, irrespective of the number of scene windows.
// Only the PCM writer touches this state. Publication copies 64 peaks per ear.
internal sealed class WallpaperSceneAudioAnalysis : SpectrumAnalyzer.StereoAnalysis
{
    private const int Bands = WallpaperSceneSpectrum.Resolution;
    private const int Bins = 10 * Bands;
    internal const int MaxRate = 384000;
    private const int MaxLength = 16384;
    private readonly Vector2[] _pcm = new Vector2[MaxLength - Bins];
    private readonly Vector2[] _chirp = new Vector2[MaxLength - Bins];
    private readonly Vector2[] _kernel = new Vector2[MaxLength];
    private readonly Vector2[] _work = new Vector2[MaxLength];
    private readonly Vector2[] _roots = new Vector2[MaxLength / 2];
    private readonly int[] _reverse = new int[MaxLength];
    private readonly float[] _peaks = new float[Values];
    private readonly Tap[] _taps = new Tap[Bins - 1];
    private int _rate, _length, _required, _filled;
    private float _gain;

    internal readonly record struct Tap(int Band, float Weight);

    internal static int Window(int rate) => (int)(Math.Max(1f, rate / 44100f) * Bands * 30);

    internal static void CreateTaps(Span<Tap> taps)
    {
        int band = 0;
        for (int i = 0; i < taps.Length; i++)
        {
            float t = i / (float)taps.Length;
            band = Math.Min(band + 1, (int)(Bands * MathF.Pow(t, .25f)));
            taps[i] = new(band, MathF.Sqrt(.501f - .499f * MathF.Cos(MathF.PI * t)));
        }
    }

    internal WallpaperSceneAudioAnalysis() => CreateTaps(_taps);

    internal override bool Process(ReadOnlySpan<float> samples, int channels, int sampleRate,
        bool reset, Span<float> result)
    {
        if (sampleRate != _rate || reset)
        {
            _filled = 0;
            Array.Clear(_peaks);
            if (sampleRate is <= 0 or > MaxRate)
            {
                _rate = 0;
                return false;
            }
            if (sampleRate != _rate) Prepare(sampleRate);
        }
        if (_required == 0) return false;
        // The reference consumes only the part of each packet that fits the
        // current block. A full block ends here, even for oversized packets.
        int count = Math.Min(samples.Length / channels, _required - _filled);
        for (int i = 0; i < count; i++)
        {
            float l = samples[i * channels];
            float r = channels > 1 ? samples[i * channels + 1] : l;
            _pcm[_filled++] = new(float.IsFinite(l) ? l : 0, float.IsFinite(r) ? r : 0);
        }
        if (_filled == _required)
        {
            Transform(0, _peaks.AsSpan(0, Bands));
            Transform(1, _peaks.AsSpan(Bands));
            _filled = 0;
        }
        if (!result.IsEmpty) _peaks.CopyTo(result);
        return true;
    }

    // The source length need not be a power of two. Bluestein's convolution
    // needs only offsets -(K-1)..639 for K non-silent samples and 639 bins.
    private void Prepare(int rate)
    {
        _rate = rate;
        int n = Window(rate);
        _required = (int)(n - (10f / 30f) * n);
        _gain = .001f * Bins / (.5f * n);
        _length = (int)BitOperations.RoundUpToPowerOf2((uint)(_required + Bins - 1));
        _kernel.AsSpan(0, _length).Clear();
        for (int i = 0; i < _required; i++)
        {
            var (sin, cos) = Math.SinCos(Math.PI * i * (double)i / n);
            _chirp[i] = new((float)cos, -(float)sin);
            var value = new Vector2((float)cos, (float)sin);
            if (i < Bins) _kernel[i] = value;
            if (i > 0) _kernel[_length - i] = value;
        }
        for (int i = 0; i < _length / 2; i++)
        {
            var (sin, cos) = Math.SinCos(-Math.Tau * i / _length);
            _roots[i] = new((float)cos, (float)sin);
        }
        for (int i = 1; i < _length; i++)
            _reverse[i] = (_reverse[i >> 1] >> 1) | ((i & 1) * (_length >> 1));
        Fft(_kernel);
    }

    private void Transform(int ear, Span<float> peaks)
    {
        peaks.Clear();
        for (int i = 0; i < _required; i++)
        {
            // Subtract the constant complex silence from the entire window.
            // It contributes only to DC, which is not part of the output.
            float real = 127f + 127f * _pcm[i][ear];
            float imaginary = 1f / real;
            // A singular sample invalidates every Fourier bin on this ear.
            if (!float.IsFinite(imaginary) || !float.IsFinite(real)) return;
            _work[i] = Multiply(new(real - 127f, imaginary - 1f / 127f), _chirp[i]);
        }
        _work.AsSpan(_required, _length - _required).Clear();
        Fft(_work);
        for (int i = 0; i < _length; i++)
        {
            var z = Multiply(_work[i], _kernel[i]);
            _work[i] = new(z.X, -z.Y);
        }
        // Conjugation after the inverse and the final unit chirp do not
        // affect magnitudes. Fold the inverse normalization into the gain.
        Fft(_work);
        for (int i = 1; i < Bins; i++)
        {
            var tap = _taps[i - 1];
            float v = _work[i].Length() * (_gain / _length) * tap.Weight;
            if (float.IsFinite(v)) peaks[tap.Band] = MathF.Max(peaks[tap.Band], v);
        }
    }

    private static Vector2 Multiply(Vector2 a, Vector2 b) =>
        new(a.X * b.X - a.Y * b.Y, a.X * b.Y + a.Y * b.X);

    private void Fft(Vector2[] data)
    {
        for (int i = 1; i < _length; i++)
        {
            int j = _reverse[i];
            if (j > i) (data[i], data[j]) = (data[j], data[i]);
        }
        for (int half = 1; half < _length; half <<= 1)
        {
            int stride = _length / (2 * half);
            for (int first = 0; first < _length; first += 2 * half)
            for (int i = 0; i < half; i++)
            {
                var a = data[first + i];
                var b = Multiply(data[first + i + half], _roots[i * stride]);
                data[first + i] = a + b;
                data[first + i + half] = a - b;
            }
        }
    }
}
