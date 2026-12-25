using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading;

namespace WinExSpectrumTest.Effects.Folia;

internal sealed partial class FoliaMachi
{
    // The GPU buffer contains 32-byte points followed by 32-byte attributes.
    // DXR reads positions at stride 32. The shader interprets the fourth word
    // as six material bits and an absolute attribute index in the same buffer.
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct PointData(Vector3 Position, uint Tag, Vector4 NormalUvX);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct FinishData(Vector4 Color, Vector4 UvY);

    // Bitwise keys preserve signed zero.
    private readonly record struct FinishKey(Vector128<uint> Color, Vector128<uint> UvY);

    internal VertexLayout Layout { get; }

    internal sealed class VertexLayout
    {
        internal const int MaterialBits = 6;
        internal uint[] Tags { get; }
        internal int WaterCount { get; }
        internal bool IsCommunity { get; }
        internal FinishData[] Shared { get; }

        // Called on the scene preparation worker after all material overrides.
        internal VertexLayout(ReadOnlySpan<Vertex> source, CancellationToken token, bool community = false)
        {
            IsCommunity = community;
            int maxCachedFinishes = community ? 65_536 : int.MaxValue;
            token.ThrowIfCancellationRequested();
            // Even if every point is unique, both tables must fit the upper tag bits.
            if (source.Length >= 1 << (31 - MaterialBits))
                throw new InvalidDataException("Machi vertex data exceeds the addressable size.");

            // Only the displaced ocean prefix needs per-vertex writable storage.
            int water = 0;
            while (water < source.Length && source[water].PositionMaterial.W == 17)
            {
                if ((water & 0x3fff) == 0) token.ThrowIfCancellationRequested();
                water++;
            }
            WaterCount = water;
            Tags = new uint[source.Length];
            for (int i = 0; i < water; i++)
                Tags[i] = ((uint)(source.Length + i) << MaterialBits) | 17;

            var slots = new Dictionary<FinishKey, uint>(8192);
            var shared = new List<FinishData>(8192);
            uint slot = 0;
            FinishKey previous = default;
            for (int i = water; i < source.Length; i++)
            {
                if ((i & 0x3fff) == 0) token.ThrowIfCancellationRequested();
                ref readonly var v = ref source[i];
                var key = new FinishKey(v.Color.AsVector128().AsUInt32(), v.UvY.AsVector128().AsUInt32());
                if (i == water || key != previous)
                {
                    // Package authors can give every vertex a different UV or
                    // tint. Bound the scratch dictionary without invalidating
                    // any existing tag in the append-only finish buffer.
                    if (slots.Count >= maxCachedFinishes) slots.Clear();
                    ref uint id = ref CollectionsMarshal.GetValueRefOrAddDefault(slots, key, out bool found);
                    if (!found)
                    {
                        id = (uint)(source.Length + water + shared.Count);
                        shared.Add(new(v.Color, v.UvY));
                    }
                    slot = id;
                    previous = key;
                }

                float material = v.PositionMaterial.W;
                if ((uint)material >= (1u << MaterialBits) || (uint)material != material)
                    throw new InvalidDataException("Invalid Machi material number.");
                Tags[i] = (slot << MaterialBits) | (uint)material;
            }
            Shared = shared.ToArray();
        }
    }
}
