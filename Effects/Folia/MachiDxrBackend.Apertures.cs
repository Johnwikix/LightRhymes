using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;

namespace WinExSpectrumTest.Effects.Folia;

internal sealed unsafe partial class MachiDxrBackend
{
    // An aperture is a conditional distribution over the actual triangles in
    // the BLAS. Width, curvature, holes and the gaps between projectors survive
    // both the shadow test and reflection. No second copy of the mesh is needed.
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Aperture(uint First, uint Count, float Radius, float Area);

    // A beam samples its lens repeatedly at every hit point. Store its
    // exact triangle basis beside the alias data, in local space so a
    // moving headlamp can use the same records throughout the drive.
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct BeamFace(Vector3 Origin, uint Instance, Vector3 U, uint Alias, Vector3 V, float Threshold);

    private ulong _beamOffset;
    private Aperture[] _staticApertures = [];
    private Aperture[] _dynamicApertures = [];

    private void UploadLightSources(ReadOnlySpan<FoliaMachi.Vertex> vertices, ReadOnlySpan<uint> indices,
        List<Emitter> emitters, FogSources fogSources)
    {
        var beams = new List<BeamFace>();
        var builder = new ApertureBuilder(vertices, indices, emitters, (int)_emitterCount);
        _staticApertures = new Aperture[_staticLights.Length];
        for (int i = 0; i < _staticLights.Length; i++)
        {
            ref readonly var light = ref _staticLights[i];
            // Blender point and spot lights have no emitting triangle. A zero
            // count selects the analytic position without reading BeamFaces.
            if (light.LensFaces is { Length: 0 }) continue;
            ReadOnlySpan<int> faces = light.LensFaces is { } lens
                ? lens : builder.PanelAt(light.Position, light.Direction);
            _staticApertures[i] = builder.Add(0, 0, light.Position, faces, beams);
        }
        _dynamicApertures = new Aperture[_dynamicLights.Length];
        for (int i = 0; i < _dynamicLights.Length; i++)
        {
            ref readonly var light = ref _dynamicLights[i];
            int instance = light.ActorIndex + 1;
            _dynamicApertures[i] = builder.Add(instance, (int)_instances[instance].FirstIndex,
                light.LocalPosition, light.LensFaces, beams);
        }
        _fogFixtures = fogSources.Build(this, builder);

        // The weather grid also rides the emitter upload into GPU-local memory.
        var weather = fogSources.WeatherLights(this, vertices, indices);
        // Root SRVs refer to disjoint ranges of the same upload.
        // Bind a valid dummy range even when a scene has no beam sources.
        _beamOffset = ((ulong)emitters.Count * (uint)sizeof(Emitter) + 255) & ~255UL;
        _weatherOffset = _beamOffset + (ulong)Math.Max(1, beams.Count) * (uint)sizeof(BeamFace);
        _emitters = SceneBuffer(_weatherOffset + (ulong)weather.Length * sizeof(uint));
        byte* mapped = _emitters.Map<byte>(0);
        try
        {
            CollectionsMarshal.AsSpan(emitters).CopyTo(new Span<Emitter>(mapped, emitters.Count));
            CollectionsMarshal.AsSpan(beams).CopyTo(new Span<BeamFace>(mapped + _beamOffset, beams.Count));
            weather.CopyTo(new Span<uint>(mapped + _weatherOffset, weather.Length));
        }
        finally
        {
            _emitters.Unmap(0);
        }
    }

    // Rank complete light surfaces, not individual triangles. Shared corners
    // connect across UV seams. Disjoint windows never inherit a neighbour's
    // colour or its shadow, even if they share one draw call.
    private sealed partial class FogSources
    {
        private sealed class Patch(int instance, uint material)
        {
            public readonly int Instance = instance;
            public readonly bool Steady = instance == 0 && material is 3 or 5 or 10 or 11;
            public readonly List<int> Faces = [];
            public Vector3 FirstMoment;
            public float Area;
            public float Power;
            public Vector3 Center => FirstMoment / Area;
            public float Score => Power / (1 + Center.LengthSquared() * .012f);
            public Patch? Parent;
            public Patch Root => Parent is null ? this : Parent = Parent.Root;

            public Patch Merge(Patch other)
            {
                if (this == other) return this;
                if (Faces.Count < other.Faces.Count) return other.Merge(this);
                other.Parent = this;
                Faces.AddRange(other.Faces);
                FirstMoment += other.FirstMoment;
                Area += other.Area;
                Power += other.Power;
                return this;
            }
        }

        private readonly Dictionary<(int Instance, uint Material, Vector3 Corner), Patch> _owners = [];
        private readonly List<Patch> _patches = [];

        public void Add(int instance, uint material, int index, Vector3 a, Vector3 b, Vector3 c,
            float area, float luminance)
        {
            var first = (instance, material, a);
            if (!_owners.TryGetValue(first, out Patch? owner))
            {
                owner = new Patch(instance, material);
                _owners.Add(first, owner);
                _patches.Add(owner);
            }
            Patch patch = owner.Root;
            if (!_owners.TryAdd((instance, material, b), patch))
                patch = patch.Merge(_owners[(instance, material, b)].Root);
            if (!_owners.TryAdd((instance, material, c), patch))
                patch = patch.Merge(_owners[(instance, material, c)].Root);

            patch.Faces.Add(index);
            patch.FirstMoment += (a + b + c) * (area / 3);
            patch.Area += area;
            patch.Power += area * luminance;
        }

        public FogFixture[] Build(MachiDxrBackend scene, ApertureBuilder builder)
        {
            _patches.RemoveAll(static item => item.Parent is not null);
            _patches.Sort(static (a, b) =>
            {
                int order = b.Score.CompareTo(a.Score);
                return order != 0 ? order : a.Faces[0].CompareTo(b.Faces[0]);
            });

            // Surface transport always accounts for the complete emitter set.
            // Integrate the highest-flux patches explicitly in the aerial pass.
            var selected = new FogFixture[Math.Min(64, _patches.Count)];
            for (int i = 0; i < selected.Length; i++)
            {
                Patch patch = _patches[i];
                int first = (int)scene._instances[patch.Instance].FirstIndex;
                var aperture = builder.Add(patch.Instance, first, patch.Center, CollectionsMarshal.AsSpan(patch.Faces));
                selected[i] = new(patch.Instance, patch.Center, aperture, patch.Steady);
            }
            return selected;
        }
    }

    // Runs once per scene on the render worker, before uploading the tables.
    private readonly ref struct ApertureBuilder(ReadOnlySpan<FoliaMachi.Vertex> vertices,
        ReadOnlySpan<uint> indices, List<Emitter> emitters, int emitterCount)
    {
        private readonly ReadOnlySpan<FoliaMachi.Vertex> _vertices = vertices;
        private readonly ReadOnlySpan<uint> _indices = indices;

        private Vector3 Corner(int i) => ToVector(_vertices[(int)_indices[i]].PositionMaterial);

        // A shaped spot is authored on a single planar panel. Start at the
        // emitting face under its optical centre and walk the coplanar edges.
        // Material seams and the metal rim delimit the aperture. Exported UV
        // splits can duplicate vertices, so compare positions, not indices.
        public int[] PanelAt(Vector3 center, Vector3 direction)
        {
            const float tolerance = .00025f;
            int seed = -1;
            Vector3 normal = default;
            for (int i = 0; i < emitterCount && emitters[i].Instance == 0; i++)
            {
                int face = (int)emitters[i].Primitive * 3;
                Vector3 a = Corner(face), b = Corner(face + 1), c = Corner(face + 2);
                Vector3 n = Vector3.Normalize(Vector3.Cross(b - a, c - a));
                if (Vector3.Dot(n, direction) <= 0 || MathF.Abs(Vector3.Dot(center - a, n)) > tolerance)
                    continue;
                if (Inside(a, b, center, n) && Inside(b, c, center, n) && Inside(c, a, center, n))
                {
                    seed = face;
                    normal = n;
                    break;
                }
            }
            if (seed < 0)
                throw new InvalidDataException($"No emitting panel at Machi light {center}.");

            var faces = new List<int> { seed };
            var corners = new HashSet<Vector3> { Corner(seed), Corner(seed + 1), Corner(seed + 2) };
            float material = _vertices[(int)_indices[seed]].PositionMaterial.W;
            var remaining = new List<int>();
            for (int i = 0; i < emitterCount && emitters[i].Instance == 0; i++)
            {
                int face = (int)emitters[i].Primitive * 3;
                if (face == seed || _vertices[(int)_indices[face]].PositionMaterial.W != material) continue;
                Vector3 a = Corner(face), b = Corner(face + 1), c = Corner(face + 2);
                if (MathF.Abs(Vector3.Dot(a - center, normal)) > tolerance ||
                    MathF.Abs(Vector3.Dot(b - center, normal)) > tolerance ||
                    MathF.Abs(Vector3.Dot(c - center, normal)) > tolerance ||
                    Vector3.Dot(Vector3.Cross(b - a, c - a), normal) <= 0) continue;
                remaining.Add(face);
            }
            int previous;
            do
            {
                previous = faces.Count;
                for (int i = remaining.Count - 1; i >= 0; i--)
                {
                    int face = remaining[i];
                    Vector3 a = Corner(face), b = Corner(face + 1), c = Corner(face + 2);
                    int shared = (corners.Contains(a) ? 1 : 0) + (corners.Contains(b) ? 1 : 0) + (corners.Contains(c) ? 1 : 0);
                    if (shared < 2) continue;
                    corners.Add(a);
                    corners.Add(b);
                    corners.Add(c);
                    faces.Add(face);
                    remaining.RemoveAt(i);
                }
            } while (faces.Count > previous);
            return faces.ToArray();

            static bool Inside(Vector3 a, Vector3 b, Vector3 p, Vector3 n) =>
                Vector3.Dot(Vector3.Cross(b - a, p - a), n) >= -tolerance * Vector3.Distance(a, b);
        }

        public Aperture Add(int instance, int firstIndex, Vector3 center, ReadOnlySpan<int> faces,
            List<BeamFace>? beams = null)
        {
            float total = 0, radiusSquared = 0;
            float[] areas = new float[faces.Length];
            for (int i = 0; i < faces.Length; i++)
            {
                int face = faces[i];
                Vector3 a = Corner(face), b = Corner(face + 1), c = Corner(face + 2);
                float area = .5f * Vector3.Cross(b - a, c - a).Length();
                areas[i] = area;
                total += area;
                float farthest = MathF.Max(Vector3.DistanceSquared(a, center),
                    MathF.Max(Vector3.DistanceSquared(b, center), Vector3.DistanceSquared(c, center)));
                radiusSquared = MathF.Max(radiusSquared, farthest);
            }
            if (total <= 0 || !float.IsFinite(total))
                throw new InvalidDataException($"Invalid Machi light surface at {center}.");

            float inverse = 1 / total;
            var entries = BuildAliasTable(areas, inverse);
            uint first = (uint)(beams?.Count ?? emitters.Count);
            for (int i = 0; i < faces.Length; i++)
            {
                uint alias = first + entries[i].Alias;
                if (beams != null)
                {
                    int face = faces[i];
                    Vector3 a = Corner(face);
                    beams.Add(new(a, (uint)instance, Corner(face + 1) - a, alias, Corner(face + 2) - a, entries[i].Threshold));
                }
                else
                {
                    uint primitive = (uint)((faces[i] - firstIndex) / 3);
                    emitters.Add(new((uint)instance, primitive, alias, entries[i].Threshold, inverse));
                }
            }
            return new(first, (uint)faces.Length, MathF.Sqrt(radiusSquared), total);
        }
    }
}
