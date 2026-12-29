using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperRig
{
    // Oversampled planar tracks can contain hundreds of thousands of
    // distinct keys per bone. Keep the original sampling grid and IEEE bits.
    // Each group has an independent baseline so a seek decodes two keys
    // directly, without replaying deltas, allocating or touching the file.
    private const int BlockFrames = 256;
    private const int KeyBytes = 9 * sizeof(float);

    internal sealed class PackedKeys
    {
        private readonly byte[] _bytes;
        private readonly Block[] _blocks;
        private readonly int _framesPerBone, _blocksPerBone;

        internal PackedKeys(byte[] bytes, int framesPerBone, int bones, ref int blockBudget)
        {
            _bytes = bytes;
            _framesPerBone = framesPerBone;
            _blocksPerBone = (framesPerBone + BlockFrames - 1) / BlockFrames;
            int count = bones * _blocksPerBone;
            if (count > blockBudget) throw new InvalidDataException();
            blockBudget -= count;
            _blocks = new Block[count];
        }

        private readonly record struct Field(uint Minimum, int Shift, uint Mask)
        {
            internal static Field Create(ReadOnlySpan<uint> values, int channel, ref int bits)
            {
                uint min = uint.MaxValue, max = 0;
                for (int i = channel; i < values.Length; i += 9)
                {
                    min = Math.Min(min, values[i]);
                    max = Math.Max(max, values[i]);
                }
                int shift = bits;
                int width = 32 - BitOperations.LeadingZeroCount(max - min);
                bits += width;
                if (bits > 64) throw new InvalidDataException();
                return new(min, shift, (uint)((1UL << width) - 1));
            }

            internal ulong Encode(uint value) => (ulong)(value - Minimum) << Shift;
            internal float Decode(ulong value) =>
                BitConverter.UInt32BitsToSingle(Minimum + (uint)((value >> Shift) & Mask));
        }

        private readonly record struct Block(int Offset, int Stride, Field X, Field Y, Field Angle, Field ScaleX, Field ScaleY);

        internal void Pack(int bone, int frame, ReadOnlySpan<byte> source, ref int position)
        {
            var values = MemoryMarshal.Cast<byte, float>(source);
            for (int i = 0; i < values.Length; i += 9)
            {
                if (!(Math.Abs(values[i]) <= 65536 && Math.Abs(values[i + 1]) <= 65536 &&
                    values[i + 2] == 0 && values[i + 3] == 0 && values[i + 4] == 0 &&
                    Math.Abs(values[i + 5]) <= 1000 && Math.Abs(values[i + 6]) <= 1.5f &&
                    Math.Abs(values[i + 7]) <= 1.5f && Math.Abs(values[i + 8] - 1) < .0001f))
                    throw new InvalidDataException();
            }
            var raw = MemoryMarshal.Cast<byte, uint>(source);
            int bits = 0;
            var x = Field.Create(raw, 0, ref bits);
            var y = Field.Create(raw, 1, ref bits);
            var angle = Field.Create(raw, 5, ref bits);
            var sx = Field.Create(raw, 6, ref bits);
            var sy = Field.Create(raw, 7, ref bits);
            int stride = (bits + 7) / 8;
            _blocks[bone * _blocksPerBone + frame / BlockFrames] = new(position, stride, x, y, angle, sx, sy);
            // Store whole words, overlapping only the as-yet unwritten tail.
            // A constant block consumes no payload. The masks exclude all
            // bytes of the next record when reading a shorter word.
            if (position + stride * (raw.Length / 9) > _bytes.Length - sizeof(ulong))
                throw new InvalidDataException();
            if (stride == 0) return;
            for (int i = 0; i < raw.Length; i += 9)
            {
                ulong word = x.Encode(raw[i]) | y.Encode(raw[i + 1]) | angle.Encode(raw[i + 5]) |
                    sx.Encode(raw[i + 6]) | sy.Encode(raw[i + 7]);
                BinaryPrimitives.WriteUInt64LittleEndian(_bytes.AsSpan(position), word);
                position += stride;
            }
        }

        internal WallpaperBoneKey At(int index)
        {
            int bone = Math.DivRem(index, _framesPerBone, out int frame);
            ref readonly var block = ref _blocks[bone * _blocksPerBone + frame / BlockFrames];
            int offset = block.Offset + frame % BlockFrames * block.Stride;
            ulong word = BinaryPrimitives.ReadUInt64LittleEndian(_bytes.AsSpan(offset));
            return new(new(block.X.Decode(word), block.Y.Decode(word), block.Angle.Decode(word)),
                new(block.ScaleX.Decode(word), block.ScaleY.Decode(word)));
        }
    }

    // One bounded sequential window for both the normal mesh reader and
    // the packed animation. The mesh must be owned before advancing the window.
    internal sealed class DenseInput(FileStream stream, int length, CancellationToken cancellation)
    {
        private readonly byte[] _window = new byte[512 * 1024];
        private int _start, _end;
        private readonly int _length = length;
        private int _remaining = length;
        internal ReadOnlySpan<byte> Header => Peek(_window.Length);

        private ReadOnlySpan<byte> Peek(int count)
        {
            if ((uint)count > (uint)_remaining || count > _window.Length) throw new InvalidDataException();
            if (_end - _start < count)
            {
                cancellation.ThrowIfCancellationRequested();
                int retained = _end - _start;
                _window.AsSpan(_start, retained).CopyTo(_window);
                _start = 0;
                _end = Math.Min(_remaining, _window.Length);
                stream.ReadExactly(_window.AsSpan(retained, _end - retained));
            }
            return _window.AsSpan(_start, count);
        }

        internal void Skip(int count)
        {
            if ((uint)count > (uint)(_end - _start)) throw new InvalidDataException();
            _start += count;
            _remaining -= count;
        }

        internal WallpaperRigClip[] ReadClips(int bones)
        {
            var header = new Reader(Peek(17));
            header.Match("MDLA0001\0"u8);
            int end = header.Int(), count = header.Int();
            if (count is < 1 or > 32 || end != _length - 1) throw new InvalidDataException();
            Skip(17);
            var ids = new HashSet<int>();
            var clips = new WallpaperRigClip[count];
            // 3 MiB of packed data, at most 476 KiB of block descriptors
            // and a 512 KiB input window fit the 4 MiB model reservation.
            var bytes = new byte[3 * 1024 * 1024];
            int blockBudget = 7168, position = 0;
            for (int i = 0; i < count; i++)
            {
                int size = Math.Min(512, _remaining);
                var clip = new Reader(Peek(size));
                int id = clip.Int();
                if (id < 0 || !ids.Add(id) || clip.Int() != 0) throw new InvalidDataException();
                string name = clip.Text(256), mode = clip.Text(32);
                float fps = BitConverter.Int32BitsToSingle(clip.Int());
                int frames = clip.Int();
                if (mode is not ("loop" or "single" or "mirror") || !(fps is >= .01f and <= 65536) ||
                    frames is < 1 or > 1048576 || frames / (double)fps > 86400 ||
                    clip.Int() != 0 || clip.Int() != bones) throw new InvalidDataException();
                Skip(size - clip.Remaining);
                var packed = new PackedKeys(bytes, frames + 1, bones, ref blockBudget);
                for (int bone = 0; bone < bones; bone++)
                {
                    var track = new Reader(Peek(8));
                    if (track.Int() != 0 || track.Int() != (frames + 1) * KeyBytes) throw new InvalidDataException();
                    Skip(8);
                    for (int frame = 0; frame <= frames; frame += BlockFrames)
                    {
                        int block = Math.Min(BlockFrames, frames + 1 - frame) * KeyBytes;
                        packed.Pack(bone, frame, Peek(block), ref position);
                        Skip(block);
                    }
                }
                if (BinaryPrimitives.ReadInt32LittleEndian(Peek(4)) != 0) throw new InvalidDataException();
                Skip(4);
                clips[i] = new(id, fps, frames, mode, []) { Name = name, Packed = packed };
            }
            if (_remaining != 1 || Peek(1)[0] != 0) throw new InvalidDataException();
            return clips;
        }
    }
}
