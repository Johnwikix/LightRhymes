using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

namespace WinExSpectrumTest.Effects.Folia;

internal sealed partial class FoliaMachi
{
    // The prefix is the transport proxy. Its complement still participates in
    // camera and specular rays. The two BLAS together contain each triangle once.
    internal sealed record ProxyMesh(int Instance, int IndexCount);

    internal ProxyMesh? Proxy { get; private set; }
    private FoliaMachi? _fullGeometry;

    // Called by scene preparation, never by the drawing loop. Keeping the source
    // alive while a variant is in use allows quality changes to share the decoded
    // vertex, texture, lighting and animation data with the weak scene cache.
    private FoliaMachi WithProxy(MachiDetail quality, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = (FoliaMachi)MemberwiseClone();
        result._fullGeometry = this;
        result.GeometryOptions = GeometryOptions with { Proxy = quality };

        // The ship is a rigid actor. Its displaced sea and all moving street
        // actors, including the wheel assemblies and glazing, stay unmodified.
        bool ship = SceneId == "cruise";
        if (ship && (Actors.Length == 0 || Actors[0].Kind != 7)) return result;
        int first = ship ? (int)Actors[0].FirstIndex : 0;
        int count = ship ? (int)Actors[0].IndexCount : StaticIndexCount;
        float limit = (ship ? .0038f : .005f) * (quality switch
        {
            MachiDetail.Fine => 1f,
            MachiDetail.Balanced => 2.5f,
            _ => 4.5f
        });

        // Stable front partition preserves the order of emitters and their
        // alias probabilities. Only passive, opaque detail goes into the tail.
        int front = first, back = first + count;
        var reordered = (uint[])Indices.Clone();
        Dictionary<int, int>? lenses = null;
        for (int i = first; i < first + count; i += 3)
        {
            if ((i & 0x3fff) == 0) token.ThrowIfCancellationRequested();
            uint a = Indices[i], b = Indices[i + 1], c = Indices[i + 2];
            if (Mesh[a].PositionMaterial.W == 8) return result;
            bool detail = IsFineDetail(in Mesh[a], in Mesh[b], in Mesh[c], limit);
            if (detail) back -= 3;
            int target = detail ? back : front;
            if (!ship && Mesh[a].PositionMaterial.W == 11 && Mesh[a].UvY.Z == HeadlightEmitterTag)
                (lenses ??= [])[i] = target;
            reordered[target] = a;
            reordered[target + 1] = b;
            reordered[target + 2] = c;
            if (!detail) front += 3;
        }
        if (front != first && front != first + count)
        {
            // Parked vehicles store absolute offsets into the static index
            // buffer. Their physical lens must follow this permutation too.
            if (lenses != null)
            {
                result.Lights = (Light[])Lights.Clone();
                for (int i = 0; i < Lights.Length; i++)
                {
                    if (Lights[i].LensFaces is not { } faces) continue;
                    var mapped = new int[faces.Length];
                    for (int j = 0; j < mapped.Length; j++)
                        mapped[j] = lenses[faces[j]];
                    result.Lights[i] = Lights[i] with { LensFaces = mapped };
                }
            }
            result.Indices = reordered;
            result.Proxy = new ProxyMesh(ship ? 1 : 0, front - first);
        }
        return result;
    }

    private static bool IsFineDetail(in Vertex a, in Vertex b, in Vertex c, float limit)
    {
        float material = a.PositionMaterial.W;
        if (material is not (0 or 13 or 14 or 15 or 16 or (>= 24 and <= 38))) return false;
        // The untextured green foliage in these sets is built from small
        // double-sided leaves. Keep their collective shadow and long thin trim.
        if (material == 0 && a.Color.Y > Math.Max(a.Color.X, a.Color.Z)) return false;
        Vector3 p = Position(a), x = Position(b) - p, y = Position(c) - p;
        float size = limit * limit;
        float span = Math.Max(x.LengthSquared(), Math.Max(y.LengthSquared(), Vector3.DistanceSquared(x, y)));
        return span < 16 * size && Vector3.Cross(x, y).LengthSquared() < size * size;

        static Vector3 Position(in Vertex v) =>
            new(v.PositionMaterial.X, v.PositionMaterial.Y, v.PositionMaterial.Z);
    }
}
