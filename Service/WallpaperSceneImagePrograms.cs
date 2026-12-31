using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using WinExSpectrumTest.Rendering;
using Inst = WinExSpectrumTest.Service.WallpaperInstruction;
using Limits = WinExSpectrumTest.Service.WallpaperDialectHlsl;

namespace WinExSpectrumTest.Service;

// A logical image draw keeps its own checked IR, resources, scripts and
// sample cost. Only the bytecode and PSO are shared. The loader resolves
// every reservation before publishing the scene, including cloned passes.
internal sealed class WallpaperImageProgram(WallpaperDialect shader)
{
    internal readonly Inst[] Code = shader.Instructions;
    internal readonly int Constants = shader.Constants.Length;
    internal readonly int Mask = shader.TextureMask;
    internal readonly int Reads = shader.Samples;
    internal readonly bool Selectable = shader.Constants.Length < Limits.MaxConstants &&
        shader.Samples <= Limits.MaxSamples && Limits.CanSelect(shader.Instructions);
    internal WallpaperDialectCompiler.Program? Compiled { get; private set; }
    internal int Selector { get; private set; } = -1;
    private Inst[]? _packet;
    private int _packetMask;
    private int _offset;
    private int _total;

    internal bool Matches(WallpaperDialect draw) =>
        Mask == draw.TextureMask && Reads == draw.Samples && Constants == draw.Constants.Length &&
        MemoryMarshal.AsBytes(Code.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(draw.Instructions.AsSpan()));

    internal string Source(WallpaperDialect draw)
    {
        if (!Matches(draw) || _packet == null || Selector < 0 ||
            !MemoryMarshal.AsBytes(_packet.AsSpan(_offset, Code.Length)).SequenceEqual(
                MemoryMarshal.AsBytes(draw.Instructions.AsSpan())))
            throw new InvalidDataException();
        return ShaderCompiler.DialectSource(_packet, Limits.MaxConstants, _packetMask, _total);
    }

    // A case label is part of the packet and consumes an instruction.
    internal sealed class Slot(WallpaperImageProgram first)
    {
        private readonly List<WallpaperImageProgram> _members = [first];
        private int _length = first.Code.Length + 1;
        private int _reads = first.Reads;

        internal bool Fits(WallpaperImageProgram other, bool subsets) => first.Selectable && other.Selectable &&
            _members.Count < Limits.MaxImageCases &&
            (first.Mask == other.Mask || subsets && (first.Mask & other.Mask) == other.Mask) &&
            _length + other.Code.Length + 1 <= Limits.MaxInstructions &&
            _reads + other.Reads <= Limits.MaxSamples;

        internal void Add(WallpaperImageProgram other)
        {
            _members.Add(other);
            _length += 1 + other.Code.Length;
            _reads += other.Reads;
        }

        internal void Compile(CancellationToken cancellation)
        {
            if (_members.Count == 1)
            {
                first.Compiled = WallpaperDialectCompiler.Compile(first.Code, first.Constants, first.Mask,
                    first.Reads, cancellation);
                return;
            }
            var packet = new Inst[_length];
            bool mixed = _members.Exists(item => item.Mask != first.Mask);
            int offset = 0;
            foreach (var member in _members)
            {
                // BuildDialect binds all four descriptors on every draw and
                // validates its own inputs, filling unused slots with source.
                // Prove that each body is valid on its own before compiling
                // the packet. A sibling cannot grant it another texture.
                if (mixed) Limits.Emit(member.Code, member.Constants, member.Mask, member.Reads);
                packet[offset++] = new(WallpaperOpcode.ImageCase, Index: member.Code.Length);
                member._offset = offset;
                member.Code.CopyTo(packet, offset);
                offset += member.Code.Length;
            }
            var program = WallpaperDialectCompiler.Compile(packet, Limits.MaxConstants, first.Mask,
                _reads, cancellation);
            for (int i = 0; i < _members.Count; i++)
            {
                var member = _members[i];
                member._packet = packet;
                member._packetMask = first.Mask;
                member._total = _reads;
                member.Selector = i;
                member.Compiled = program;
            }
        }
    }

    internal static List<Slot>? Pack(List<WallpaperImageProgram> entries, int limit)
    {
        if (entries.Count > limit * Limits.MaxImageCases) return null;
        var ordered = entries.ToArray();
        // Prefer small cases with identical fetch counts. A sequence with
        // several expensive kernels may instead need largest-first packing.
        Array.Sort(ordered, static (a, b) => a.Reads != b.Reads ? a.Reads.CompareTo(b.Reads) :
            a.Code.Length.CompareTo(b.Code.Length));
        if (Place() is { } slots) return slots;
        Array.Reverse(ordered);
        var reversed = Place();
        if (reversed != null) return reversed;

        // The last replay may mix long inexpensive programs with short,
        // high-tap kernels. Try one more ordering, never a combinatorial
        // search. Fits still accounts for every selector, fetch and case.
        Array.Sort(ordered, static (a, b) => a.Mask != b.Mask ? b.Mask.CompareTo(a.Mask) :
            a.Code.Length != b.Code.Length ? b.Code.Length.CompareTo(a.Code.Length) :
            b.Reads.CompareTo(a.Reads));
        return Place(subsets: true);

        List<Slot>? Place(bool subsets = false)
        {
            var result = new List<Slot>(Limits.MaxPrograms);
            int needed = ordered.Length - limit;
            foreach (var item in ordered)
            {
                if (needed > 0)
                {
                    var slot = result.Find(candidate => candidate.Fits(item, subsets));
                    if (slot != null)
                    {
                        slot.Add(item);
                        needed--;
                        continue;
                    }
                }
                if (result.Count == limit) return null;
                result.Add(new(item));
            }
            return result;
        }
    }
}

internal sealed partial record WallpaperScene
{
    internal bool SharedImagePrograms { get; init; }
    private sealed class ImageCompilationException(Exception error) : Exception(null, error);

    private sealed partial class Loader
    {
        private List<WallpaperImageProgram>? _imagePrograms;
        private List<WallpaperObjectIr>? _programRetries;
        private bool _retryingPrograms;

        // A stack of ordinary image filters can also exhaust the physical
        // slots without a single composition. Keep small scenes on the
        // direct path and leave the separate lighting programs untouched.
        private static bool NeedsImagePackets(WallpaperObjectIr[] objects)
        {
            int draws = 0;
            foreach (var node in objects)
            {
                if (node.Model is { Lighting: true }) return false;
                if (node.Model is not { Source: WallpaperLayerSource.Image }) continue;
                foreach (var effect in node.Effects)
                    draws += effect.Graph?.Steps.Length ?? 0;
            }
            return draws > Limits.MaxPrograms;
        }

        private bool RegisterImageProgram(WallpaperDialect program)
        {
            if (_candidateTargets.Register(program, ProgramLimit)) return true;
            // Replay may encounter a different ninth draw in paint order.
            // Only reservations already covered by the physical slot plan
            // may bypass the independent, pre-merge logical count.
            if (program.Reservation is { } entry && _imagePrograms != null &&
                _imagePrograms.Count > ProgramLimit && _imagePrograms.Contains(entry) && entry.Matches(program))
                return true;
            return FitsImagePrograms([program]);
        }

        private bool FitsImagePrograms(ReadOnlySpan<WallpaperPass> operators)
        {
            if (!_retryingPrograms || _imagePrograms == null) return false;
            var trial = new List<WallpaperImageProgram>(_imagePrograms);
            foreach (var op in operators)
                if (op is WallpaperDialect shader && !trial.Exists(item => item.Matches(shader)))
                    trial.Add(new(shader));
            return WallpaperImageProgram.Pack(trial, ProgramLimit - _litPrograms.Count) != null;
        }

        private bool CompleteImagePrograms(bool expanded)
        {
            if (_imagePrograms is not { Count: > 0 }) return false;
            try
            {
                if (_compilerUnavailable) throw new NotSupportedException();
                int available = (expanded ? capacity!.Programs : Limits.MaxPrograms) - _litPrograms.Count;
                if (_imagePrograms.Count <= available)
                {
                    foreach (var item in _imagePrograms)
                        new WallpaperImageProgram.Slot(item).Compile(cancellation);
                    return false;
                }
                var slots = WallpaperImageProgram.Pack(_imagePrograms, available) ?? throw new InvalidDataException();
                foreach (var slot in slots) slot.Compile(cancellation);
                return true;
            }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException)
            {
                throw new ImageCompilationException(error);
            }
        }
    }
}
