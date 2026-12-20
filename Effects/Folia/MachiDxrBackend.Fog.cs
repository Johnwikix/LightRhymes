using System;
using System.Numerics;

namespace WinExSpectrumTest.Effects.Folia;

internal sealed unsafe partial class MachiDxrBackend
{
    // A cell can reuse stationary scattering only while its eye ray, depth,
    // density, sources and every potential shadow caster stay accounted for.
    // Hits on animated surfaces, lyrics and moving lights are always sampled.
    private const int GuardShift = 3;
    private const uint LiveFixture = 4, AnimatedFixture = 1u << 31;
    // Each cell stores a depth-keyed RGB sum, a 128-light mask and two
    // 24-bit masks per cached fixture.
    private const int FogCellBytes = 32 + MachiDxrShaders.FogCacheSlots * 8;
    private enum FogMode : uint { Full, Store, Reuse }

    private readonly record struct FogInputs(Matrix4x4 Rays, float Focus, float Density,
        float Artificial, float Headlights, int Beams, uint Patches, bool NoVacancy);

    private bool _canCacheFog, _hasFogStorage, _fogStored;
    private FogInputs _fogInputs;
    private uint _fogCellOffset;

    private void PrepareFogBounds(ReadOnlySpan<FoliaMachi.Vertex> vertices, ReadOnlySpan<uint> indices, bool cutouts)
    {
        // A cutout in the static mesh can change opacity on every frame.
        // Animated cutouts in their own instances are covered by the bounds.
        _canCacheFog = _hasPaneRange && !cutouts && _oceanVertexCount == 0 && _instances.Length - 1 <= 31 - GuardShift;
        _fogStored = false;
        if (!_canCacheFog) return;
        for (int i = 1; i < _instances.Length; i++)
        {
            var mesh = _instances[i];
            if (mesh.Kind == FoliaMachi.PaneActorKind) continue;
            int end = i + 1 < _instances.Length ? (int)_instances[i + 1].FirstIndex : indices.Length;
            Vector3 lower = new(float.PositiveInfinity), upper = new(float.NegativeInfinity);
            for (int j = (int)mesh.FirstIndex; j < end; j++)
            {
                Vector3 p = ToVector(vertices[(int)indices[j]].PositionMaterial);
                lower = Vector3.Min(lower, p);
                upper = Vector3.Max(upper, p);
            }
            mesh.Center = (lower + upper) * .5f;
            mesh.HalfExtent = (upper - lower) * .5f;
        }
    }

    // Transform a local box conservatively. Padding only affects how often
    // we rebuild. An escaping corner invalidates the cache before dispatch.
    private void TrackFogOccluder(Mesh mesh, in Matrix4x4 transform)
    {
        Vector3 center = Vector3.Transform(mesh.Center, transform);
        Vector3 half = mesh.HalfExtent;
        Vector3 extent = Vector3.Abs(new Vector3(transform.M11, transform.M12, transform.M13)) * half.X
            + Vector3.Abs(new Vector3(transform.M21, transform.M22, transform.M23)) * half.Y
            + Vector3.Abs(new Vector3(transform.M31, transform.M32, transform.M33)) * half.Z;
        Vector3 lo = center - extent - new Vector3(.002f);
        Vector3 hi = center + extent + new Vector3(.002f);
        if (Vector3.Min(lo, mesh.GuardMin) == mesh.GuardMin && Vector3.Max(hi, mesh.GuardMax) == mesh.GuardMax)
            return;

        // The broad movement envelopes below amortise changes of direction,
        // tyre rotation and door travel. Correctness depends only on containment.
        Vector3 pad = mesh.Kind switch
        {
            1 or 2 => new(1, .01f, .01f),
            FoliaMachi.TrafficActorKind or FoliaMachi.RollingAxleKind =>
                MathF.Abs(transform.M33) > .5f ? new(210, .4f, half.X > 4 ? 17 : .2f) : new(.2f, .4f, 210),
            4 => new(.27f, .27f, .27f),
            _ => new(.08f)
        };
        mesh.GuardMin = lo - pad;
        mesh.GuardMax = hi + pad;
        _fogStored = false;
    }

    // Bits 0 and 1 hold the profile. Bit 2 marks live or moving emission.
    // Bits 3 through 30 identify potential moving casters. Bit 31 marks
    // a stationary emitter with time-varying radiance, including live text.
    private uint FogGuardMask(Vector3 center, float reach)
    {
        uint guards = 0;
        for (int i = 1; i < _instances.Length; i++)
        {
            var mesh = _instances[i];
            if (mesh.Kind == FoliaMachi.PaneActorKind || !FoliaMachi.IsActorVisible(mesh.Kind, mesh.Current)) continue;
            Vector3 closest = Vector3.Clamp(center, mesh.GuardMin, mesh.GuardMax);
            if (Vector3.DistanceSquared(center, closest) <= reach * reach)
                guards |= 1u << (i - 1 + GuardShift);
        }
        return guards;
    }

    private FogMode SelectFogMode(in MachiDxrFrame frame, float headlights, bool reset)
    {
        if (!_canCacheFog || !_hasFogStorage || _primaryHits == null || frame.Fog <= 0 ||
            _analyticCount + _fogEmitterCount > FogTableCapacity)
        {
            _fogStored = false;
            return FogMode.Full;
        }

        var next = new FogInputs(frame.Camera.RayBasis, frame.Camera.FocusDistance, frame.Fog,
            frame.Artificial, headlights, _analyticCount, _fogEmitterCount, frame.NoVacancy);
        if (reset || next != _fogInputs)
        {
            _fogInputs = next;
            _fogStored = false;
            return FogMode.Full;
        }
        if (_fogStored) return FogMode.Reuse;
        _fogStored = true;
        return FogMode.Store;
    }
}
