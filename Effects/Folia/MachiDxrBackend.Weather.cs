using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

namespace WinExSpectrumTest.Effects.Folia;

internal sealed unsafe partial class MachiDxrBackend
{
    private ulong _weatherOffset;
    internal ulong WeatherGrid => _emitters.GPUVirtualAddress + _weatherOffset;
    internal ulong WeatherGeometry => _tlas.GPUVirtualAddress;

    internal const int WeatherBeamCount = 2;
    internal const int WeatherBeamStride = 3;

    internal int WriteWeatherHeadlights(Span<Vector4> destination)
    {
        // UpdateAnalyticLights appends the visible moving beams after the
        // stationary lights, with the pose used for this frame's TLAS.
        int count = 0;
        for (int i = _analyticCount - 1; i >= 0 && count < WeatherBeamCount; i--)
        {
            ref readonly var light = ref _activeLightsScratch[i];
            if ((light.Flags & LiveFixture) == 0) break;
            int slot = count * WeatherBeamStride;
            destination[slot] = light.PositionRange;
            destination[slot + 1] = new(ToVector(light.DirectionOuter), light.Flags & 3u);
            destination[slot + 2] = new(ToVector(light.RadianceInner), light.Aperture.Area);
            count++;
        }
        return count;
    }

    private sealed partial class FogSources(bool community)
    {
        // Paired with MachiWeather.hlsl. Use the complete connected-patch list,
        // before the fog pass limits itself to 64 sources. Reserve separate
        // slots for music so steady shop lights cannot displace a quiet meter.
        private const int Depth = 20, Slots = 8;
        private static readonly Vector3 GridOrigin = new(-20, -2, -20);
        private readonly record struct WeatherLight(Vector4 CenterArea, Vector4 NormalMaterial,
            Vector4 Color, Vector4 Controls);

        internal uint[] WeatherLights(MachiDxrBackend scene, ReadOnlySpan<FoliaMachi.Vertex> vertices,
            ReadOnlySpan<uint> indices)
        {
            // Use a finer grid along and up the hull so every deck and column
            // contributes without increasing the per-particle candidate budget.
            bool cruise = scene._oceanVertexCount != 0;
            int width = cruise ? 28 : 20, height = cruise ? 11 : 8;
            Vector3 pitch = cruise ? new(1.5f, 1.5f, 2) : new(2);
            int cellWords = width * height * Depth * Slots;
            var cells = new uint[cellWords];
            var scores = new float[cellWords];
            var lights = new List<WeatherLight>();
            var cabins = new Dictionary<int, (WeatherLight Opening, float Area)>();
            foreach (var patch in _patches)
            {
                // Kind 7 is rigid in hull space. Never bake passing vehicles at their rest pose.
                if (patch.Instance != 0 && scene._instances[patch.Instance].Kind != 7) continue;
                int index = patch.Faces[0];
                ref readonly var a = ref vertices[(int)indices[index]];
                int material = (int)a.PositionMaterial.W;
                if (material is not (3 or 11 or 12 or FoliaMachi.CruiseWindowMaterial or
                    FoliaMachi.SpectrumDisplayMaterial or FoliaMachi.KowloonWindowMaterial or FoliaMachi.TidegateLightMaterial))
                    continue;

                if (material == FoliaMachi.SpectrumDisplayMaterial)
                {
                    // Blender may triangulate or subdivide a screen arbitrarily.
                    if (community)
                    {
                        Add(new(new(patch.Center, patch.Area), new(ToVector(a.NormalUvX), material), a.Color,
                            new(a.UvY.Y, a.UvY.Z, 0, 0)), true, patch.Area * .24f, 7);
                        continue;
                    }
                    // The triangular tower shares corners across three display faces.
                    // SpectrumDisplay.WriteFace emits two triangles per face. Use
                    // the one with the horizontal bottom edge and its diagonal.
                    foreach (int face in patch.Faces)
                    {
                        if (vertices[(int)indices[face + 1]].UvY.X != 0) continue;
                        ref readonly var start = ref vertices[(int)indices[face]];
                        ref readonly var end = ref vertices[(int)indices[face + 2]];
                        Vector3 center = (ToVector(start.PositionMaterial) + ToVector(end.PositionMaterial)) * .5f;
                        float area = start.UvY.Y * start.UvY.Z;
                        Add(new(new(center, area), new(ToVector(start.NormalUvX), material), start.Color,
                            new(start.UvY.Y, start.UvY.Z, 0, 0)), true, area * .24f, 7);
                    }
                    continue;
                }

                var normal = ToVector(a.NormalUvX);
                var color = a.Color;
                if (community && material == 3)
                    color.W = FoliaMachi.CommunityEmissionGain(a, vertices[(int)indices[index + 1]], vertices[(int)indices[index + 2]]);
                float control = a.UvY.Z;
                if (material is 11 or FoliaMachi.CruiseWindowMaterial)
                    color = new(a.NormalUvX.W, a.UvY.X, a.UvY.Y, 1);
                if (material == 12) control = a.NormalUvX.W;
                if (material == FoliaMachi.CruiseWindowMaterial &&
                    control >= (1 << FoliaMachi.CruiseWindowIdBits))
                {
                    // One fixture ID covers the ceiling, reveals and wall panels of
                    // one suite. Their normals point indoors. Transfer their summed
                    // area to the balcony opening so the room cannot shadow itself.
                    int fixture = (int)control;
                    var cabin = cabins.GetValueOrDefault(fixture);
                    cabin.Area += patch.Area;
                    // The central ceiling diffuser is larger than the two pin lights.
                    // See marine.py _room_shell and cruise.py balconies. Its midpoint
                    // lies halfway between the glazing and the rear wall.
                    if (normal.Y < -.99f && patch.Area > .01f)
                    {
                        int cell = fixture >> FoliaMachi.CruiseWindowIdBits;
                        bool side = cell <= 5 * 19;
                        Vector3 outward = side
                            ? new(0, 0, MathF.Sign(patch.Center.Z))
                            : new(MathF.Sign(patch.Center.X), 0, 0);
                        float depth = side ? 1.06f : .69f;
                        Vector3 opening = patch.Center + outward * ((depth + .346f) * .5f)
                            + Vector3.UnitY * (.186f - .348f);
                        cabin.Opening = new(new(opening, 0), new(outward, material), color, new(0, control, 0, 0));
                    }
                    cabins[fixture] = cabin;
                    continue;
                }
                bool music = material switch
                {
                    FoliaMachi.TidegateLightMaterial => control > 0,
                    FoliaMachi.KowloonWindowMaterial => true,
                    _ => false
                };
                var controls = new Vector4(a.UvY.Y, control, 0, 0);
                Add(new(new(patch.Center, patch.Area), new(normal, material), color, controls),
                    music, patch.Power, 7);
            }
            foreach (var (opening, area) in cabins.Values)
            {
                if (opening.NormalMaterial.W == 0) continue;
                // Rank by emitting area. The live cabin color and spectrum boost
                // remain independent of selection, even for unlit rooms.
                Add(opening with { CenterArea = new(ToVector(opening.CenterArea), area) }, true, area, 7);
            }
            foreach (ref readonly var lamp in scene._staticLights.AsSpan())
            {
                Vector3 intensity = lamp.Color * lamp.Intensity;
                Add(new(new(lamp.Position, lamp.Range), new(lamp.Direction, 0), new(intensity, lamp.CosInner),
                    new(lamp.CosOuter, lamp.LensFaces is { Length: 0 } ? -1f : lamp.Profile, 0, 0)),
                    false, intensity.Length(), Math.Min(9, lamp.Range));
            }

            var words = MemoryMarshal.Cast<WeatherLight, uint>(CollectionsMarshal.AsSpan(lights));
            var result = new uint[cellWords + words.Length];
            cells.CopyTo(result, 0);
            words.CopyTo(result.AsSpan(cellWords));
            return result;

            void Add(WeatherLight light, bool music, float power, float range)
            {
                Vector3 center = ToVector(light.CenterArea) - GridOrigin;
                Vector3 reach = new(range + 1.74f);
                Vector3 lo = Vector3.Max(Vector3.Zero, (center - reach) / pitch);
                Vector3 hi = Vector3.Min(new(width - 1, height - 1, Depth - 1), (center + reach) / pitch);
                if (lo.X >= width || lo.Y >= height || lo.Z >= Depth || hi.X < 0 || hi.Y < 0 || hi.Z < 0) return;

                uint address = (uint)(cellWords * sizeof(uint) + lights.Count * sizeof(WeatherLight));
                lights.Add(light);
                for (int y = (int)lo.Y; y <= hi.Y; y++)
                for (int z = (int)lo.Z; z <= hi.Z; z++)
                for (int x = (int)lo.X; x <= hi.X; x++)
                {
                    Vector3 delta = new Vector3(x + .5f, y + .5f, z + .5f) * pitch - center;
                    float distance2 = delta.LengthSquared();
                    if (distance2 > reach.X * reach.X) continue;
                    if (light.NormalMaterial.W is not (3 or FoliaMachi.TidegateLightMaterial)
                        && !(light.NormalMaterial.W == 0 && light.Controls.Y < 0 && light.Controls.X < 0)
                        && Vector3.Dot(ToVector(light.NormalMaterial), delta) < -1.74f) continue;
                    float score = power / (.6f + distance2);
                    int first = ((y * Depth + z) * width + x) * Slots + (music ? 0 : Slots / 2);
                    int slot = first + Slots / 2 - 1;
                    if (score <= scores[slot]) continue;
                    while (slot > first && score > scores[slot - 1])
                    {
                        scores[slot] = scores[slot - 1];
                        cells[slot] = cells[slot - 1];
                        slot--;
                    }
                    cells[slot] = address;
                    scores[slot] = score;
                }
            }
        }
    }
}
