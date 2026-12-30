using System;
using System.Collections.Generic;
using Op = WinExSpectrumTest.Service.WallpaperOpcode;

namespace WinExSpectrumTest.Service;

// Audio arrays have fixed extents and immutable storage. Specialize the
// validated static index at load time or reserve an entire read-only array
// for a per-pixel bounded index. Each float4 holds four neighboring bands.
internal sealed partial class WallpaperDialectReader
{
    private readonly record struct Spectrum(int Count, bool Right);
    private readonly Dictionary<string, Spectrum> _spectra = new(StringComparer.Ordinal);
    private Dictionary<string, Spectrum> _spectrumArguments = new(StringComparer.Ordinal);
    private readonly List<WallpaperAudioBinding> _audioBindings = [];
    private readonly Dictionary<Spectrum, int> _spectrumBases = [];

    private void AddSpectrum(string name, int extent)
    {
        Require(extent is 16 or 32 or 64 &&
            (name == "g_AudioSpectrum" + extent + "Left" || name == "g_AudioSpectrum" + extent + "Right"),
            "unsupported spectrum declaration");
        _spectra.Add(name, new(extent, name.EndsWith("Right", StringComparison.Ordinal)));
    }

    private bool SpectrumOf(string name, out Spectrum channel) =>
        _spectrumArguments.TryGetValue(name, out channel) || _spectra.TryGetValue(name, out channel);

    // The only supported run-time unsigned values are bounded, immutable
    // indices. A modulo may be applied to a scalar or to an offset from an
    // earlier index. Never interpret arbitrary integer arithmetic as float.
    private void UnsignedIndex()
    {
        string name = Name();
        Require(_vars.Count < 96 && !SpectrumOf(name, out _) && !_uniforms.ContainsKey(name) &&
            !_slots.ContainsKey(name) && !_vars.ContainsKey(name), "index name collision");
        Eat("=");
        int value;
        if (Peek == "(" && _vars.TryGetValue(_tokens[_at + 1].Text, out var prior) && prior.IndexBound > 0)
        {
            Eat("(");
            Take();
            Eat("+");
            int offset = ConstantIndex();
            Require(offset is >= 0 and <= 256, "index offset");
            Eat(")");
            value = Emit(new(Op.Add, prior.Id, Num(offset)));
        }
        else value = Expression(out _, 7);
        Require(_width[value] == 1, "scalar index");
        Eat("%");
        int limit = ConstantIndex();
        Require(limit is >= 1 and <= 256, "index divisor");
        Eat(";");
        int id = Emit(new(Op.Floor, Emit(new(Op.Fmod, value, Num(limit)))));
        _vars.Add(name, new(1, id, 1, ReadOnly: true, IndexBound: limit));
    }

    private int SpectrumValue(Spectrum channel)
    {
        Eat("[");
        if (_bandCounter != null)
        {
            Require(channel.Count == _bandCount && _calling.Count == 0 && Take() == _bandCounter &&
                _vars[_bandCounter].Id == _bandIndex, "band address");
            Eat("]");
            return channel.Right ? _rightBand : _leftBand;
        }
        int source = -1;
        bool cast = _mesh && Peek is "int" or "CASTI" || !_vertex && Peek == "int";
        if (cast)
        {
            Take();
            Eat("(");
            source = Expression();
            Require(_width[source] == 1, "scalar spectrum index");
            Eat(")");
        }
        else if (_vars.TryGetValue(Peek, out var dynamic) && dynamic.IndexBound > 0)
        {
            Require(dynamic.IndexBound <= channel.Count || _mesh && dynamic.IndexBound == int.MaxValue,
                "spectrum index bound");
            Take();
            source = dynamic.Id;
        }
        if (source >= 0)
        {
            Eat("]");
            if (!_spectrumBases.TryGetValue(channel, out int start))
            {
                start = _constants.Count;
                Require(start + channel.Count / 4 <= WallpaperDialectHlsl.MaxConstants, "spectrum constant budget");
                for (int firstBand = 0; firstBand < channel.Count; firstBand += 4)
                    ReserveSpectrum(channel, firstBand);
                _spectrumBases.Add(channel, start);
            }
            Op op = channel.Count switch { 16 => Op.Spectrum16, 32 => Op.Spectrum32, _ => Op.Spectrum64 };
            int sample = Emit(new(op, source, Index: start));
            if (!cast || _mesh) return sample;
            // The worker independently bounds every index before the load.
            // Reject non-finite and out-of-channel casts as silence, instead
            // of leaking the amplitude of band zero into an invalid lane.
            int valid = Emit(new(Op.And, Emit(new(Op.Greater, source, Num(-1))),
                Emit(new(Op.Less, source, Num(channel.Count)))));
            return Emit(new(Op.Select, valid, sample, Num(0)));
        }
        int index = ConstantIndex();
        Eat("]");
        Require((uint)index < (uint)channel.Count, "spectrum index out of range");
        int first = index & ~3;
        int lane = index & 3;
        foreach (var item in _audioBindings)
            if (item.Resolution == channel.Count && item.Right == channel.Right && item.Start == first)
                return Part(Emit(new(Op.Constant, Index: item.Slot)), (lane - item.FirstLane) & 3);
        // Rotate a static group so its first referenced band always uses X.
        // The upload owns the rotation, so different EQ settings can share
        // one program. Dynamic arrays retain their independent ordered slots.
        int shift = _mesh ? 0 : lane;
        int slot = ReserveSpectrum(channel, first, shift);
        return Part(Emit(new(Op.Constant, Index: slot)), lane - shift);
    }

    private int ReserveSpectrum(Spectrum channel, int first, int firstLane = 0)
    {
        Require(_constants.Count < WallpaperDialectHlsl.MaxConstants, "spectrum constant budget");
        int slot = _constants.Count;
        _constants.Add(default);
        _audioBindings.Add(new(slot, channel.Count, first, channel.Right, firstLane));
        _dynamicSlots.Add(slot);
        return slot;
    }
}
