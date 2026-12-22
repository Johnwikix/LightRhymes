using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace WinExSpectrumTest.Effects.Folia;

internal sealed partial class FoliaMachi
{
    internal const uint StandardLightProfile = 0;
    internal const uint CarHeadlightProfile = 1;
    internal const uint ScooterHeadlightProfile = 2;
    internal const int HeadlightEmitterTag = -2;

    private sealed class LampCluster
    {
        internal int ActorIndex;
        internal Vector3 PositionSum;
        internal Vector3 NormalSum;
        internal float Area;
        internal readonly List<int> Triangles = [];

        internal Vector3 Centroid => PositionSum / Area;
        internal Vector3 Normal => Vector3.Normalize(NormalSum);
    }

    private void BuildVehicleHeadlights(Light[] existingLights, out Light[] combinedLights, out DynamicLight[] dynamicLights)
    {
        var staticLights = new List<Light>(existingLights);
        var dynamicList = new List<DynamicLight>();

        var lampClusters = ExtractEmissiveHeadlightClusters();
        bool[] paired = new bool[lampClusters.Count];
        var upgradedVertices = new HashSet<uint>();

        for (int i = 0; i < lampClusters.Count; i++)
        {
            if (paired[i]) continue;
            var first = lampClusters[i];
            Vector3 firstPos = first.Centroid;
            Vector3 firstNormal = first.Normal;

            int partner = -1;
            for (int j = i + 1; j < lampClusters.Count; j++)
            {
                if (paired[j]) continue;
                var candidate = lampClusters[j];
                if (candidate.ActorIndex != first.ActorIndex) continue;
                Vector3 candidatePos = candidate.Centroid;
                if (MathF.Abs(firstPos.Y - candidatePos.Y) >= .10f) continue;
                float horizDist = Vector2.Distance(new(firstPos.X, firstPos.Z), new(candidatePos.X, candidatePos.Z));
                if (horizDist is < .70f or > 1.85f) continue;
                if (Vector3.Dot(firstNormal, candidate.Normal) <= .90f) continue;
                partner = j;
                break;
            }

            if (partner >= 0)
            {
                paired[i] = paired[partner] = true;
                var second = lampClusters[partner];
                EmitVehicleHeadlightPair(first, second, staticLights, dynamicList, upgradedVertices);
            }
            else
            {
                paired[i] = true;
                EmitUnpairedHeadlight(first, staticLights, dynamicList, upgradedVertices);
            }
        }

        combinedLights = staticLights.ToArray();
        dynamicLights = dynamicList.ToArray();
    }

    private List<LampCluster> ExtractEmissiveHeadlightClusters()
    {
        var clusters = new List<LampCluster>();
        ScanRange(-1, 0, StaticIndexCount, clusters);
        for (int actorIndex = 0; actorIndex < Actors.Length; actorIndex++)
        {
            ref readonly var actor = ref Actors[actorIndex];
            ScanRange(actorIndex, (int)actor.FirstIndex, (int)(actor.FirstIndex + actor.IndexCount), clusters);
        }
        foreach (var cluster in clusters)
        {
            // A closed emitter has zero vector area. Normalising its floating
            // point residual would send the beam in an arbitrary direction.
            float projected = .5f * cluster.NormalSum.Length();
            if (!float.IsFinite(projected) || projected <= .01f * cluster.Area)
                throw new InvalidDataException($"A headlamp at {cluster.Centroid} has no outward aperture.");
        }
        return clusters;
    }

    private void ScanRange(int actorIndex, int firstIndex, int endIndex, List<LampCluster> clusters)
    {
        for (int t = firstIndex; t < endIndex; t += 3)
        {
            ref readonly var a = ref Mesh[Indices[t]];
            if (a.PositionMaterial.W != 11 || a.UvY.Z != HeadlightEmitterTag) continue;

            Vector3 p0 = ToVector3(a.PositionMaterial);
            Vector3 p1 = ToVector3(Mesh[Indices[t + 1]].PositionMaterial);
            Vector3 p2 = ToVector3(Mesh[Indices[t + 2]].PositionMaterial);
            Vector3 cross = Vector3.Cross(p1 - p0, p2 - p0);
            float twiceArea = cross.Length();
            if (twiceArea <= 1e-10f) continue;

            float area = twiceArea * .5f;
            Vector3 triCenter = (p0 + p1 + p2) * (1f / 3f);

            LampCluster? target = null;
            for (int c = clusters.Count - 1; c >= 0; c--)
            {
                var existing = clusters[c];
                if (existing.ActorIndex != actorIndex) break;
                if (Vector3.DistanceSquared(existing.Centroid, triCenter) < .45f * .45f)
                {
                    target = existing;
                    break;
                }
            }
            if (target == null)
            {
                target = new LampCluster { ActorIndex = actorIndex };
                clusters.Add(target);
            }
            target.PositionSum += triCenter * area;
            target.NormalSum += cross;
            target.Area += area;
            target.Triangles.Add(t);
        }
    }

    private void EmitVehicleHeadlightPair(LampCluster first, LampCluster second,
        List<Light> staticLights, List<DynamicLight> dynamicLights, HashSet<uint> upgradedVertices)
    {
        Vector3 n1 = first.Normal, n2 = second.Normal;
        Vector3 horiz = new(n1.X + n2.X, 0, n1.Z + n2.Z);
        if (horiz.LengthSquared() < 1e-8f) return;
        Vector3 forward = Vector3.Normalize(horiz);
        Vector3 right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, forward));
        Vector3 pairMid = (first.Centroid + second.Centroid) * .5f;

        bool isTraffic = first.ActorIndex >= 0 && Actors[first.ActorIndex].Kind == 5;
        bool isTruck = first.ActorIndex < 0 && MathF.Max(first.Area, second.Area) > .011f;

        float projectorGain, range, pitchDeg;
        Vector3 lensEmission;
        if (isTraffic)
        {
            projectorGain = 480;
            range = 24f;
            pitchDeg = -6.2f;
            lensEmission = new(24f, 22.0f, 19.0f);
        }
        else if (isTruck)
        {
            projectorGain = 260;
            range = 22f;
            pitchDeg = -8.2f;
            lensEmission = new(22f, 19.0f, 14.0f);
        }
        else
        {
            // Parked cars run dipped beams. The lower cutoff keeps the
            // foreground road markings readable in specular reflections.
            projectorGain = 360f;
            range = 13f;
            pitchDeg = -10.8f;
            lensEmission = new(13f, 11.6f, 8.7f);
        }

        float pitch = pitchDeg * (MathF.PI / 180f);
        float cosInner = MathF.Cos(16f * (MathF.PI / 180f));
        const float cosOuter = .90f;
        float tanToe = MathF.Tan(1.5f * (MathF.PI / 180f));

        // The visible diffuser supplies the broad lobe. The projector adds
        // directional radiance through that same aperture. Integrate over
        // the real lens area so a smaller projector casts less total light
        // at equal radiance. BeamProfile applies each sampled face's cosine.
        Vector3 color = lensEmission / lensEmission.X;
        Span<LampCluster> pair = [first, second];
        foreach (var lamp in pair)
        {
            float intensity = lamp.Area * lensEmission.X * projectorGain;
            Vector3 center = lamp.Centroid;
            float sideSign = Vector3.Dot(center - pairMid, right) >= 0 ? 1f : -1f;
            Vector3 yawDir = Vector3.Normalize(forward + right * (sideSign * tanToe));
            Vector3 aimDir = Vector3.Normalize(yawDir * MathF.Cos(pitch) + Vector3.UnitY * MathF.Sin(pitch));
            int[] faces = lamp.Triangles.ToArray();

            if (lamp.ActorIndex >= 0)
                dynamicLights.Add(new(lamp.ActorIndex, center, aimDir, color, intensity, range, cosInner, cosOuter, CarHeadlightProfile, faces));
            else
                staticLights.Add(new(center, aimDir, color, intensity, range, cosInner, cosOuter, CarHeadlightProfile, faces));

            UpgradeEmitterCluster(lamp, lensEmission, upgradedVertices);
        }
    }

    private void EmitUnpairedHeadlight(LampCluster lamp,
        List<Light> staticLights, List<DynamicLight> dynamicLights, HashSet<uint> upgradedVertices)
    {
        Vector3 n = lamp.Normal;
        Vector3 horiz = new(n.X, 0, n.Z);
        if (horiz.LengthSquared() < 1e-8f) return;
        Vector3 forward = Vector3.Normalize(horiz);
        float pitch = -9.0f * (MathF.PI / 180f);
        Vector3 aimDir = Vector3.Normalize(forward * MathF.Cos(pitch) + Vector3.UnitY * MathF.Sin(pitch));
        Vector3 pos = lamp.Centroid;
        int[] faces = lamp.Triangles.ToArray();
        Vector3 lensEmission = new(19f, 16f, 11f);
        Vector3 color = lensEmission / lensEmission.X;
        float intensity = lamp.Area * lensEmission.X * 760;
        float cosInner = MathF.Cos(14f * (MathF.PI / 180f));
        if (lamp.ActorIndex >= 0)
            dynamicLights.Add(new(lamp.ActorIndex, pos, aimDir, color, intensity, 16f, cosInner, .92f, ScooterHeadlightProfile, faces));
        else
            staticLights.Add(new(pos, aimDir, color, intensity, 16f, cosInner, .92f, ScooterHeadlightProfile, faces));
        UpgradeEmitterCluster(lamp, lensEmission, upgradedVertices);
    }

    private void UpgradeEmitterCluster(LampCluster cluster, Vector3 lensEmission, HashSet<uint> upgradedVertices)
    {
        foreach (int t in cluster.Triangles)
        {
            for (int k = 0; k < 3; k++)
            {
                uint vi = Indices[t + k];
                if (!upgradedVertices.Add(vi)) continue;
                ref var v = ref Mesh[vi];
                v = v with
                {
                    NormalUvX = new(v.NormalUvX.X, v.NormalUvX.Y, v.NormalUvX.Z, lensEmission.X),
                    UvY = new(lensEmission.Y, lensEmission.Z, HeadlightEmitterTag, v.UvY.W)
                };
            }
        }
    }

    private static Vector3 ToVector3(Vector4 value) => new(value.X, value.Y, value.Z);
}
