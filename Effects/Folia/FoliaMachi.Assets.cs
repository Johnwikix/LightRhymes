using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using WinExSpectrumTest.Model;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Folia;

internal readonly record struct MachiCamera(Matrix4x4 ViewProjection, Matrix4x4 View,
    Matrix4x4 Projection, Matrix4x4 RayBasis, float VerticalFieldOfView, float FocusDistance);

internal sealed partial class FoliaMachi
{
    private const uint SceneMagic = 0x3448434D;
    internal const byte CruiseWindowMaterial = 19;
    internal const int CruiseWindowIdBits = 9;
    private const float HalfDiagonalMm = 21.633308f; // 0.5 * sqrt(36^2 + 24^2)

    private static float TanHalfVerticalFov(float focalLengthMm, float aspect) =>
        HalfDiagonalMm / (focalLengthMm * MathF.Sqrt(1 + aspect * aspect));
    private const float FullPortraitAspect = .62f;
    private static readonly ConcurrentDictionary<string, WeakReference<FoliaMachi>> DecodedScenes = new();
    private static readonly ConcurrentDictionary<string, Task<FoliaMachi?>> InFlightPreloads = new(StringComparer.Ordinal);
    private static readonly object PreloadGate = new();
    private static string? _requestedPreloadId;
    private static long _preloadGeneration;
    private static FoliaMachi? _preloadedScene;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private readonly record struct PackedVertex(
        float X, float Y, float Z,
        short Nx, short Ny, short Nz, ushort U, ushort V,
        byte Material, byte Gain, byte R, byte G, byte B, byte Surface, ushort OverlayU, ushort OverlayV);

    private readonly record struct FramingPoint(Vector3 World, Vector3 Authored);

    private readonly Vector3 _fitCenter;
    private readonly Vector3 _lyricBoardMin, _lyricBoardMax;
    private readonly Vector3 _translationMin, _translationMax;
    private readonly Vector3[] _billboardPoints;
    private readonly Vector3[] _coreDisplayPoints;
    private readonly FramingPoint[] _framingPoints;
    private readonly float _azimuth, _elevation, _zoom;
    private readonly uint _trafficSeed;

    internal readonly record struct Actor(uint FirstIndex, uint IndexCount, uint Kind, Vector3 Pivot, Vector3 Axis);
    internal readonly record struct Light(Vector3 Position, Vector3 Direction, Vector3 Color, float Intensity, float Range,
        float CosInner, float CosOuter, uint Profile = 0, int[]? LensFaces = null);
    internal readonly record struct DynamicLight(int ActorIndex, Vector3 LocalPosition, Vector3 LocalDirection, Vector3 Color,
        float Intensity, float Range, float CosInner, float CosOuter, uint Profile, int[] LensFaces);
    internal Actor[] Actors { get; } = [];
    internal Light[] Lights { get; private set; }
    internal DynamicLight[] DynamicLights { get; } = [];
    internal int StaticIndexCount { get; }
    internal uint[] Indices { get; private set; } = [];
    internal byte[] SignPixels { get; } = [];
    internal int SignWidth { get; }
    internal int SignHeight { get; }
    internal string SceneId { get; }
    internal WeatherLayout Weather { get; }
    internal SteamEmitter[] Steam { get; }

    private FoliaMachi(BinaryReader reader, CancellationToken cancellationToken, WeatherLayout weather, SteamEmitter[] steam,
        string sceneId)
    {
        SceneId = sceneId;
        // Keep the schedule stable across song changes and share it with the startup preview.
        _trafficSeed = Hash("car:", sceneId, "");
        Weather = weather;
        Steam = steam;
        if (reader.ReadUInt32() != SceneMagic)
            throw new InvalidDataException("Unsupported Machi scene format.");

        // The upload buffers are addressed by byte offsets. Validate their
        // representable sizes, including the geometry added by the loader.
        bool isCruise = sceneId == "cruise";
        var (spectrumVertices, spectrumIndices) = SpectrumDisplay.SizeForScene(sceneId);
        int extraVertices = isCruise ? CruiseBuoys.VertexCount : spectrumVertices;
        int extraIndices = isCruise ? CruiseBuoys.IndexCount : spectrumIndices;
        int vertexCount = ReadCount(reader, int.MaxValue / System.Runtime.CompilerServices.Unsafe.SizeOf<Vertex>() - extraVertices);
        int indexCount = ReadCount(reader, int.MaxValue / sizeof(uint) - extraIndices);
        if (indexCount % 3 != 0)
            throw new InvalidDataException("The Machi scene contains an incomplete triangle.");
        SignWidth = ReadCount(reader, 4096);
        SignHeight = ReadCount(reader, 4096);
        int points = ReadCount(reader, 128);
        _azimuth = reader.ReadSingle();
        _elevation = reader.ReadSingle();
        _zoom = reader.ReadSingle();
        _ = reader.ReadSingle(); // Legacy weather extent in the packed scene header.
        int actorCount = ReadCount(reader, 16, minimum: 0);
        StaticIndexCount = ReadCount(reader, indexCount);
        int lights = ReadCount(reader, 128, minimum: 0);

        Vector3 back = OrbitDirection(_azimuth, _elevation);
        Vector3 right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, back));
        Vector3 up = Vector3.Cross(back, right);
        Vector3 minimum = new(float.PositiveInfinity);
        Vector3 maximum = new(float.NegativeInfinity);
        _framingPoints = new FramingPoint[points];
        for (int i = 0; i < points; i++)
        {
            var point = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var local = new Vector3(Vector3.Dot(point, right), Vector3.Dot(point, up), Vector3.Dot(point, back));
            _framingPoints[i] = new(point, local);
            minimum = Vector3.Min(minimum, local);
            maximum = Vector3.Max(maximum, local);
        }
        Vector3 center = (maximum + minimum) * .5f;
        _fitCenter = right * center.X + up * center.Y + back * center.Z;
        for (int i = 0; i < points; i++)
            _framingPoints[i] = _framingPoints[i] with { Authored = _framingPoints[i].Authored - center };

        Actors = new Actor[actorCount + (isCruise ? CruiseBuoys.Count : 0)];
        uint nextIndex = (uint)StaticIndexCount;
        for (int i = 0; i < actorCount; i++)
        {
            uint kind = reader.ReadUInt32();
            uint first = reader.ReadUInt32();
            uint count = reader.ReadUInt32();
            if (kind is < 1 or CruiseBuoyActorKind or > RollingAxleKind || first != nextIndex || count == 0 || count % 3 != 0 || count > indexCount - (long)first)
                throw new InvalidDataException("Invalid Machi actor range.");
            var pivot = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var axis = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            if (kind == RollingAxleKind && (sceneId is not ("station" or "konbini") ||
                i == 0 || Actors[i - 1].Kind is not (TrafficActorKind or RollingAxleKind) ||
                axis.X != 0 || axis.Y != 0 || axis.Z is not (> .05f and < 2f) ||
                !float.IsFinite(pivot.X) || !float.IsFinite(pivot.Y) || !float.IsFinite(pivot.Z)))
                throw new InvalidDataException("Invalid vehicle axle or missing chassis.");
            Actors[i] = new(first, count, kind, pivot, axis);
            nextIndex += count;
        }
        if (nextIndex != indexCount || StaticIndexCount % 3 != 0)
            throw new InvalidDataException("Machi scene and actor ranges do not cover the triangle buffer.");
        Lights = new Light[lights];
        for (int i = 0; i < Lights.Length; i++)
        {
            var position = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var direction = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var color = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            Lights[i] = new Light(position, direction, color, reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        }

        Mesh = ReadVertices(reader.BaseStream, vertexCount, extraVertices, sceneId, cancellationToken,
            out var boardMin, out var boardMax, out _translationMin, out _translationMax,
            out var billboardPoints, out var coreDisplayPoints);
        _lyricBoardMin = float.IsFinite(boardMin.X) ? boardMin : _fitCenter;
        _lyricBoardMax = float.IsFinite(boardMax.X) ? boardMax : _fitCenter;
        if (!isCruise && sceneId != CyberpunkSceneId)
        {
            AddSpectrumDisplayCorners(sceneId, billboardPoints, coreDisplayPoints);
            _billboardPoints = DeduplicatePoints(billboardPoints);
            _coreDisplayPoints = DeduplicatePoints(coreDisplayPoints);
        }
        else
        {
            _billboardPoints = [];
            _coreDisplayPoints = [];
        }
        Indices = new uint[indexCount + extraIndices];
        reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(Indices.AsSpan(0, indexCount)));
        foreach (uint index in Indices.AsSpan(0, indexCount))
            if (index >= vertexCount)
                throw new InvalidDataException("A Machi scene index refers outside the vertex buffer.");
        if (spectrumIndices != 0)
        {
            // Insert the new display at the end of the authored static range.
            Indices.AsSpan(StaticIndexCount, indexCount - StaticIndexCount).CopyTo(Indices.AsSpan(StaticIndexCount + spectrumIndices));
            SpectrumDisplay.Write(sceneId, Mesh.AsSpan(vertexCount), Indices.AsSpan(StaticIndexCount, spectrumIndices), (uint)vertexCount);
            for (int i = 0; i < Actors.Length; i++)
                Actors[i] = Actors[i] with { FirstIndex = Actors[i].FirstIndex + (uint)spectrumIndices };
            StaticIndexCount += spectrumIndices;
        }
        if (isCruise)
            CruiseBuoys.WriteMesh(Mesh.AsSpan(vertexCount), Indices.AsSpan(indexCount), Actors.AsSpan(actorCount),
                (uint)vertexCount, (uint)indexCount);
        cancellationToken.ThrowIfCancellationRequested();
        // Keep the ocean's deforming prefix untouched. Do the stable partition
        // before collecting face references (notably the vehicle headlamps).
        int panes = isCruise ? 0 : SplitGlazing(cancellationToken);
        if (panes > 0)
        {
            StaticIndexCount -= panes;
            Actors = [new Actor((uint)StaticIndexCount, (uint)panes, PaneActorKind, default, default), ..Actors];
        }
        _boardFaces = sceneId == CyberpunkSceneId ? [] : BuildBoardFaces(cancellationToken);
        SignPixels = new byte[checked(SignWidth * SignHeight * 4)];
        reader.BaseStream.ReadExactly(SignPixels);
        cancellationToken.ThrowIfCancellationRequested();
        if (!isCruise && sceneId != CyberpunkSceneId)
        {
            BuildVehicleHeadlights(Lights, out var combinedLights, out var dynamicLights);
            Lights = combinedLights;
            DynamicLights = dynamicLights;
        }
        Layout = new VertexLayout(Mesh, cancellationToken);
    }

    // A runtime-only, stationary range. Zero is never a serialized actor kind.
    // This lets shadow queries identify glass without changing the primitive
    // numbers or hit lookup used by the other rays within each range.
    internal const uint PaneActorKind = 0;

    private int SplitGlazing(CancellationToken cancellationToken)
    {
        Span<uint> faces = Indices.AsSpan(0, StaticIndexCount);
        int tail = 0;
        for (int i = 0; i < faces.Length; i += 3)
        {
            if ((i & 0xffff) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (Mesh[faces[i]].PositionMaterial.W is 1 or 18) tail += 3;
        }
        if (tail == 0 || tail == faces.Length) return 0;
        uint[] panes = ArrayPool<uint>.Shared.Rent(tail);
        try
        {
            int solid = 0, glass = 0;
            for (int i = 0; i < faces.Length; i += 3)
            {
                if ((i & 0xffff) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (Mesh[faces[i]].PositionMaterial.W is 1 or 18)
                {
                    faces.Slice(i, 3).CopyTo(panes.AsSpan(glass));
                    glass += 3;
                }
                else
                {
                    if (i != solid) faces.Slice(i, 3).CopyTo(faces[solid..]);
                    solid += 3;
                }
            }
            panes.AsSpan(0, tail).CopyTo(faces[solid..]);
        }
        finally { ArrayPool<uint>.Shared.Return(panes); }
        return tail;
    }

    internal static void Preload(string sceneId)
    {
        sceneId = NormalizeSceneId(sceneId);
        if (DecodedScenes.TryGetValue(sceneId, out var cached) && cached.TryGetTarget(out var decoded))
        {
            lock (PreloadGate)
            {
                if (!string.Equals(_requestedPreloadId, sceneId, StringComparison.Ordinal))
                {
                    _preloadGeneration++;
                    _requestedPreloadId = sceneId;
                    _preloadedScene = decoded;
                }
            }
            return;
        }
        _ = StartOrGetLoadTask(sceneId, retainPreload: true);
    }

    private static Task<FoliaMachi?> StartOrGetLoadTask(string sceneId, bool retainPreload)
    {
        lock (PreloadGate)
        {
            if (retainPreload)
            {
                if (!string.Equals(_requestedPreloadId, sceneId, StringComparison.Ordinal))
                {
                    _preloadedScene = null;
                    _requestedPreloadId = sceneId;
                }
                _preloadGeneration++;
            }
            long generation = _preloadGeneration;
            if (InFlightPreloads.TryGetValue(sceneId, out var existing))
                return existing;
            var task = Task.Run(() =>
            {
                try
                {
                    var scene = LoadCore(sceneId, CancellationToken.None);
                    if (retainPreload)
                    {
                        lock (PreloadGate)
                        {
                            if (_preloadGeneration == generation && string.Equals(_requestedPreloadId, sceneId, StringComparison.Ordinal))
                                _preloadedScene = scene;
                        }
                    }
                    return (FoliaMachi?)scene;
                }
                catch (Exception error)
                {
                    AppLog.Caught(error);
                    return (FoliaMachi?)null;
                }
                finally
                {
                    InFlightPreloads.TryRemove(sceneId, out _);
                }
            });
            InFlightPreloads[sceneId] = task;
            return task;
        }
    }

    internal static void ClearPreload()
    {
        lock (PreloadGate)
        {
            _preloadGeneration++;
            _requestedPreloadId = null;
            _preloadedScene = null;
        }
    }

    private static void ClearPreloadFor(string sceneId, FoliaMachi scene)
    {
        lock (PreloadGate)
        {
            if (string.Equals(_requestedPreloadId, sceneId, StringComparison.Ordinal))
                _requestedPreloadId = null;
            if (ReferenceEquals(_preloadedScene, scene))
                _preloadedScene = null;
        }
    }

    internal static FoliaMachi Load(string sceneId, CancellationToken cancellationToken = default)
    {
        sceneId = NormalizeSceneId(sceneId);
        cancellationToken.ThrowIfCancellationRequested();
        if (DecodedScenes.TryGetValue(sceneId, out var cached) && cached.TryGetTarget(out var decoded))
        {
            ClearPreloadFor(sceneId, decoded);
            return decoded;
        }
        var shared = StartOrGetLoadTask(sceneId, retainPreload: false);
        var loaded = shared.WaitAsync(cancellationToken).GetAwaiter().GetResult();
        if (loaded != null)
        {
            ClearPreloadFor(sceneId, loaded);
            return loaded;
        }
        var fresh = LoadCore(sceneId, cancellationToken);
        ClearPreloadFor(sceneId, fresh);
        return fresh;
    }

    private static string NormalizeSceneId(string sceneId) =>
        sceneId is "station" or "kowloon" or "cruise" or CyberpunkSceneId ? sceneId : "konbini";

    internal static FileStream OpenMachiAssetStream(string fileName, bool randomAccess = false)
    {
        if (fileName is not ("konbini.machi.br" or "station.machi.br" or "kowloon.machi.br"
            or "cruise.machi.br" or "cyberpunk.machi.br" or "Surfaces.bc7" or "SetDressing.bc7"))
            throw new InvalidDataException($"Unexpected Machi asset '{fileName}'.");
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "Machi", fileName);
        if (!File.Exists(path))
            throw new InvalidDataException($"Missing Machi asset '{fileName}' at '{path}'.");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 65536, randomAccess ? FileOptions.RandomAccess : FileOptions.SequentialScan);
    }

    private static FoliaMachi LoadCore(string sceneId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (DecodedScenes.TryGetValue(sceneId, out var cached) && cached.TryGetTarget(out var decoded))
            return decoded;
        using Stream stream = OpenMachiAssetStream($"{sceneId}.machi.br", randomAccess: false);
        using var brotli = new BrotliStream(stream, CompressionMode.Decompress);
        using var reader = new BinaryReader(brotli);
        var (weather, steam) = sceneId switch
        {
            "station" => (StationWeather, Array.Empty<SteamEmitter>()),
            "kowloon" => (KowloonWeather, KowloonSteam),
            "cruise" => (CruiseWeather, CruiseSteam),
            CyberpunkSceneId => (TidegateWeather, TidegateSteam),
            _ => (KonbiniWeather, KonbiniSteam)
        };
        var scene = new FoliaMachi(reader, cancellationToken, weather, steam, sceneId);
        cancellationToken.ThrowIfCancellationRequested();
        // Decoded geometry is read-only after construction. Keep only a weak reference
        // so a scene can serve other windows without extending its memory lifetime.
        DecodedScenes[sceneId] = new(scene);
        return scene;
    }

    internal static string ResolveSceneId(string requested, FoliaSong song) =>
        ResolveSceneId(requested, song.Title, song.Artist);

    internal static string ResolveSceneId(string requested, string? title, string? artist)
    {
        if (requested is "konbini" or "station" or "kowloon" or "cruise" or CyberpunkSceneId)
            return requested;
        return (Hash("machi-scene:", title ?? "", artist ?? "") % 4) switch
        {
            1 => "station",
            2 => "kowloon",
            3 => "cruise",
            _ => "konbini"
        };
    }

    // Folia's visualizer seed hash uses UTF-16 code units with wrapping arithmetic.
    private static uint Hash(string prefix, string title, string artist)
    {
        uint hash = 2166136261;
        foreach (char code in prefix)
            hash = unchecked((hash ^ code) * 16777619u);
        foreach (char code in title)
            hash = unchecked((hash ^ code) * 16777619u);
        hash = unchecked((hash ^ '|') * 16777619u);
        foreach (char code in artist)
            hash = unchecked((hash ^ code) * 16777619u);
        return hash;
    }

    // The aim is in world metres. Horizontal travel is measured in degrees
    // about that point, independent of camera height and lens distance.
    private readonly record struct StreetView(Vector3 Aim, float Height, float Heading, float Sweep,
        float Seconds, float HalfHeight);

    private static float SmoothMax(float a, float b, float radius)
    {
        float d = MathF.Max(0, radius - MathF.Abs(a - b));
        return MathF.Max(a, b) + d * d / (4 * radius);
    }

    private float BillboardLateralMidpoint(Vector3 origin, Vector3 right)
    {
        if (_billboardPoints.Length == 0) return 0;
        float minimum = float.PositiveInfinity;
        float maximum = float.NegativeInfinity;
        foreach (ref readonly Vector3 point in _billboardPoints.AsSpan())
        {
            float lateral = Vector3.Dot(point - origin, right);
            minimum = MathF.Min(minimum, lateral);
            maximum = MathF.Max(maximum, lateral);
        }
        return (minimum + maximum) * .5f;
    }

    private static void AddSpectrumDisplayCorners(string sceneId, List<Vector3> billboardPoints, List<Vector3> coreDisplayPoints)
    {
        switch (sceneId)
        {
            case "konbini":
                Add(SpectrumDisplay.TowerA);
                Add(SpectrumDisplay.TowerB);
                Add(SpectrumDisplay.TowerC);
                Add(SpectrumDisplay.TowerA with { Y = SpectrumDisplay.TowerTop });
                Add(SpectrumDisplay.TowerB with { Y = SpectrumDisplay.TowerTop });
                Add(SpectrumDisplay.TowerC with { Y = SpectrumDisplay.TowerTop });
                break;
            case "station":
                AddRect(SpectrumDisplay.StationCenter, SpectrumDisplay.StationSize);
                break;
            case "kowloon":
                AddRect(SpectrumDisplay.KowloonCenter, SpectrumDisplay.KowloonSize);
                break;
        }

        void AddRect(Vector3 center, Vector3 size)
        {
            Vector3 half = size * .5f;
            for (int corner = 0; corner < 4; corner++)
                Add(center + new Vector3((corner & 1) == 0 ? -half.X : half.X,
                    (corner & 2) == 0 ? -half.Y : half.Y, 0));
        }

        void Add(Vector3 point)
        {
            billboardPoints.Add(point);
            coreDisplayPoints.Add(point);
        }
    }

    private static Vector3[] DeduplicatePoints(List<Vector3> source)
    {
        if (source.Count == 0) return [];
        var unique = new List<Vector3>(source.Count);
        foreach (Vector3 point in source)
        {
            bool duplicate = false;
            for (int i = 0; i < unique.Count; i++)
            {
                if (Vector3.DistanceSquared(unique[i], point) < 1e-4f)
                {
                    duplicate = true;
                    break;
                }
            }
            if (!duplicate) unique.Add(point);
        }
        return unique.ToArray();
    }

    internal MachiCamera CreateCamera(float aspect, double ambientTime = 0, float motionWeight = 0,
        int focalLengthMm = AppSettings.MachiDefaultFocalLengthMm, bool classic = false)
    {
        if (CommunityManifest is { } community)
            return CreateCommunityCamera(community.Camera, aspect, ambientTime, motionWeight, focalLengthMm);
        if (SceneId == "cruise") return CreateCruiseCamera(aspect, ambientTime, motionWeight, focalLengthMm, classic);
        if (SceneId == CyberpunkSceneId) return CreateTidegateCamera(aspect, ambientTime, motionWeight, focalLengthMm, classic);
        if (classic) return CreateClassicStreetCamera(aspect, ambientTime, motionWeight, focalLengthMm);

        // Each street has a clear sightline through the opposite block. A lateral
        // move across it produces parallax without circling behind the signs.
        float narrow = 1 - FoliaPainter.Ease((aspect - FullPortraitAspect) / (1.55f - FullPortraitAspect));
        (float wide, float tele) = LensWeights(focalLengthMm);
        StreetView shot = SceneId switch
        {
            "konbini" => new(new(-1.14f, 3.26f, -1.48f), 1.82f + .34f * wide, 39, 7, 64, 4.98f),
            "station" => new(new(-.48f, 2.72f, -1.75f), 4.12f, 17, 5, 72, 4.98f),
            _ => new(new(.63f, 3.27f, -.37f), 2.12f, 18, -6, 78, 4.95f)
        };
        float weight = motionWeight * motionWeight * (3 - 2 * motionWeight);
        float slide = weight * Wave(ambientTime, shot.Seconds, 0);
        float push = weight * Wave(ambientTime, shot.Seconds, Math.PI * .5);
        float azimuth = (shot.Heading + shot.Sweep * slide) * (MathF.PI / 180);
        Vector3 outward = OrbitDirection(azimuth, 0);
        Vector3 right = Vector3.Cross(Vector3.UnitY, outward);
        Vector3 board = (_lyricBoardMin + _lyricBoardMax) * .5f;
        Vector3 target = shot.Aim + right * (.24f * slide);
        float cameraHeight = shot.Height + .29f * slide - .24f * push;
        // Center narrow crops on the full billboard span using the static heading
        // so the lateral sweep stays smooth while preserving parallax.
        Vector3 baseRight = Vector3.Cross(Vector3.UnitY, OrbitDirection(shot.Heading * (MathF.PI / 180), 0));
        float signMid = BillboardLateralMidpoint(shot.Aim, baseRight);
        target += right * (signMid * narrow);
        if (SceneId == "station")
        {
            target.Y += .80f * narrow;
        }
        else
        {
            target += right * (Vector3.Dot(board - target, right) * (.15f * tele));
            target.Y += .52f * tele;
        }

        float tanHalfFov = TanHalfVerticalFov(focalLengthMm, aspect);
        float halfHeight = shot.HalfHeight + 1.05f * wide - .86f * tele;
        // Give the foreground crossing and pump island room in the street
        // composition. Keep the original wide-lens coverage.
        if (SceneId == "konbini") halfHeight += .33f * (1 - wide);
        if (SceneId == "station") halfHeight += .19f * (1 - wide);
        halfHeight *= 1 - .042f * push;
        float distance = halfHeight / tanHalfFov;
        // Fit billboards in 3D with lens-responsive margin so wide lenses genuinely
        // widen narrow viewports instead of magnifying foreground signs out of frame.
        float signFill = (.92f - .10f * wide + .14f * tele) * (1 + .042f * push);
        float invSignSlope = 1 / (aspect * tanHalfFov * signFill);
        float invCoreSlope = 1 / (aspect * tanHalfFov * .94f);
        float leftFit = Near, rightFit = Near;
        foreach (ref readonly Vector3 point in _billboardPoints.AsSpan())
        {
            Vector3 offset = point - target;
            float depth = Vector3.Dot(offset, outward);
            float lateral = Vector3.Dot(offset, right);
            leftFit = MathF.Max(leftFit, depth - lateral * invSignSlope);
            rightFit = MathF.Max(rightFit, depth + lateral * invSignSlope);
        }
        float coreFit = Near;
        foreach (ref readonly Vector3 point in _coreDisplayPoints.AsSpan())
        {
            Vector3 offset = point - target;
            float depth = Vector3.Dot(offset, outward);
            float lateral = MathF.Abs(Vector3.Dot(offset, right));
            coreFit = MathF.Max(coreFit, depth + lateral * invCoreSlope);
        }
        float widthFit = SmoothMax(SmoothMax(leftFit, rightFit, .5f), coreFit, .4f);
        distance = MathF.Min(Far - 20, SmoothMax(distance, widthFit, 1f));
        Vector3 eye = (target + outward * distance) with { Y = cameraHeight };
        Vector3 back = Vector3.Normalize(eye - target);
        return BuildCamera(eye, target, aspect, MathF.Atan(tanHalfFov), Vector3.Dot(eye - board, back));
    }

    private static (float Wide, float Tele) LensWeights(int focalLengthMm)
    {
        const int normal = AppSettings.MachiDefaultFocalLengthMm;
        float wide = (normal - focalLengthMm) / (float)(normal - AppSettings.MachiMinimumFocalLengthMm);
        float tele = (focalLengthMm - normal) / (float)(AppSettings.MachiMaximumFocalLengthMm - normal);
        return (FoliaPainter.Ease(wide), FoliaPainter.Ease(tele));
    }

    private static MachiCamera BuildCamera(Vector3 eye, Vector3 lookAt, float aspect, float halfFov, float focusDistance)
    {
        var view = Matrix4x4.CreateLookAt(eye, lookAt, Vector3.UnitY);
        float verticalFieldOfView = 2 * halfFov;
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(verticalFieldOfView, aspect, Near, Far);
        var viewProjection = view * projection;
        // Screen-space axes for a world-space ray with unit forward depth. The W
        // column supplies device-depth coefficients and the near clipping distance.
        float invProjectionX = 1 / projection.M11, invProjectionY = 1 / projection.M22;
        var rayBasis = new Matrix4x4(
            view.M11 * invProjectionX, view.M21 * invProjectionX, view.M31 * invProjectionX, projection.M33,
            view.M12 * invProjectionY, view.M22 * invProjectionY, view.M32 * invProjectionY, projection.M43,
            -view.M13, -view.M23, -view.M33, Near,
            eye.X, eye.Y, eye.Z, 0);
        return new(viewProjection, view, projection, rayBasis, verticalFieldOfView, focusDistance);
    }

    private MachiCamera CreateCruiseCamera(float aspect, double ambientTime, float motionWeight, int focalLengthMm, bool classic)
    {
        const float Degrees = MathF.PI / 180;
        const double OrbitSeconds = 88;
        float portrait = 1 - FoliaPainter.Ease((aspect - FullPortraitAspect) / (1 - FullPortraitAspect));
        float weight = motionWeight * motionWeight * (3 - 2 * motionWeight);
        float bowToStern = (1 - (float)Math.Cos(ambientTime % OrbitSeconds * (Math.Tau / OrbitSeconds))) * .5f;
        float azimuth = float.Lerp(_azimuth + (5 + 5 * portrait) * Degrees,
            float.Lerp(39, -46, bowToStern) * Degrees, weight);
        float lens = (focalLengthMm - AppSettings.MachiMinimumFocalLengthMm) /
            (float)(AppSettings.MachiMaximumFocalLengthMm - AppSettings.MachiMinimumFocalLengthMm);
        (float wide, float closeUp) = LensWeights(focalLengthMm);
        // Rise over the promenade on the outward pass and skim the waterline
        // on the return. The two views meet at each end of the orbit.
        float lift = weight * Wave(ambientTime, OrbitSeconds, 0);
        // Close to the bow a wide lens magnifies the near rail. Maintain
        // clearance over it even at the top of the rain-driven swell.
        float elevation = classic
            ? (float.Lerp(7.25f, 5.5f, closeUp) + lift * (3 - closeUp)) * Degrees
            : (float.Lerp(2.16f, 3.8f, closeUp) + 3.54f * wide + lift * (1.36f + .40f * closeUp)) * Degrees;
        Vector3 back = OrbitDirection(azimuth, elevation);
        Vector3 right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, back));
        Vector3 up = Vector3.Cross(back, right);
        float tanHalfFov = TanHalfVerticalFov(focalLengthMm, aspect);
        // The long end is allowed to crop both ends of the hull in tall viewports.
        float horizontalFill = classic
            ? .86f + .22f * lens + .22f * closeUp
            : .81f + .24f * lens + .21f * closeUp + (.05f + .45f * lens) * portrait;
        // Leave water beyond the stern and bow at 105 mm. Keep the tall
        // viewport close-up and the original 28–55 mm framing unchanged.
        float breathingRoom = 1 - .046f * closeUp * (1 - portrait);
        horizontalFill *= breathingRoom;
        float verticalFill = (.72f + .18f * lens) * breathingRoom;
        var frameSlope = new Vector2(aspect * horizontalFill, verticalFill) * tanHalfFov;

        Span<Vector3> localHull = stackalloc Vector3[_framingPoints.Length];
        Vector2 minimum = new(float.PositiveInfinity);
        Vector2 maximum = new(float.NegativeInfinity);
        for (int i = 0; i < _framingPoints.Length; i++)
        {
            Vector3 offset = _framingPoints[i].World - _fitCenter;
            var point = new Vector3(Vector3.Dot(offset, right), Vector3.Dot(offset, up), Vector3.Dot(offset, back));
            localHull[i] = point;
            var projected = new Vector2(point.X, point.Y);
            // At distance d a point requires |point.xy - shift| <= slope * (d - point.z).
            minimum = Vector2.Min(minimum, projected - frameSlope * point.Z);
            maximum = Vector2.Max(maximum, projected + frameSlope * point.Z);
        }
        Vector2 fitDistance = (maximum - minimum) / (2 * frameSlope);
        float distance = MathF.Max(classic ? 34 : 22, MathF.Max(fitDistance.X, fitDistance.Y));
        distance = MathF.Min(distance * (1 + .045f * bowToStern * weight), Far - 24);
        foreach (ref var point in localHull)
            point.Z = 1 / (distance - point.Z);

        // Center the perspective silhouette by translating in the view plane.
        // Refining the shift accounts for the defining projected vertices changing.
        Vector2 shift = Vector2.Zero;
        for (int pass = 0; pass < 3; pass++)
        {
            minimum = new(float.PositiveInfinity);
            maximum = new(float.NegativeInfinity);
            Vector2 minimumInvDepth = default;
            Vector2 maximumInvDepth = default;
            foreach (ref readonly var point in localHull)
            {
                var projected = (new Vector2(point.X, point.Y) - shift) * point.Z;
                if (projected.X < minimum.X)
                {
                    minimum.X = projected.X;
                    minimumInvDepth.X = point.Z;
                }
                if (projected.Y < minimum.Y)
                {
                    minimum.Y = projected.Y;
                    minimumInvDepth.Y = point.Z;
                }
                if (projected.X > maximum.X)
                {
                    maximum.X = projected.X;
                    maximumInvDepth.X = point.Z;
                }
                if (projected.Y > maximum.Y)
                {
                    maximum.Y = projected.Y;
                    maximumInvDepth.Y = point.Z;
                }
            }
            shift += (minimum + maximum) / (minimumInvDepth + maximumInvDepth);
        }

        Vector3 lookAt = _fitCenter + right * shift.X + up * shift.Y;
        Vector3 board = (_lyricBoardMin + _lyricBoardMax) * .5f;
        float focusDistance = distance - Vector3.Dot(board - _fitCenter, back) * portrait;
        return BuildCamera(lookAt + back * distance, lookAt, aspect, MathF.Atan(tanHalfFov), focusDistance);
    }

    private static Vector3 OrbitDirection(float azimuth, float elevation) =>
        new(MathF.Sin(azimuth) * MathF.Cos(elevation), MathF.Sin(elevation), MathF.Cos(azimuth) * MathF.Cos(elevation));

    private static float Wave(double time, double period, double phase) =>
        (float)Math.Sin(time * (2 * Math.PI / period) + phase);

    private static int ReadCount(BinaryReader reader, int limit, int minimum = 1)
    {
        int value = reader.ReadInt32();
        return value >= minimum && value <= limit ? value : throw new InvalidDataException("Invalid Machi scene size.");
    }

    private static Vertex[] ReadVertices(Stream stream, int count, int extraVertices, string sceneId, CancellationToken cancellationToken,
        out Vector3 boardMin, out Vector3 boardMax, out Vector3 translationMin, out Vector3 translationMax,
        out List<Vector3> billboardPoints, out List<Vector3> coreDisplayPoints)
    {
        const int BlockVertices = 2048;
        const int Stride = 32;
        var result = new Vertex[count + extraVertices];
        bool isKowloon = sceneId == "kowloon";
        bool isKonbini = sceneId == "konbini";
        bool isCruise = sceneId == "cruise";
        bool isTidegate = sceneId == CyberpunkSceneId;
        billboardPoints = !isCruise && !isTidegate ? new List<Vector3>(64) : [];
        coreDisplayPoints = !isCruise && !isTidegate ? new List<Vector3>(16) : [];
        boardMin = new(float.PositiveInfinity);
        boardMax = new(float.NegativeInfinity);
        translationMin = boardMin;
        translationMax = boardMax;
        Span<float> linear = stackalloc float[256];
        for (int i = 0; i < linear.Length; i++)
            linear[i] = ToLinear((byte)i);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BlockVertices * Stride);
        try
        {
            for (int start = 0, length; start < count; start += length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                length = Math.Min(BlockVertices, count - start);
                Span<byte> bytes = buffer.AsSpan(0, length * Stride);
                stream.ReadExactly(bytes);
                ReadOnlySpan<PackedVertex> vertices = MemoryMarshal.Cast<byte, PackedVertex>(bytes);
                for (int i = 0; i < vertices.Length; i++)
                {
                    ref readonly PackedVertex source = ref vertices[i];
                    // The triangular rooftop display has two additional faces
                    // pointing away from the crossing. Focus on the face we see.
                    if (source.Material == 2 && (!isKonbini || source.Nz > 0 && source.Nx > 0))
                    {
                        var point = new Vector3(source.X, source.Y, source.Z);
                        boardMin = Vector3.Min(boardMin, point);
                        boardMax = Vector3.Max(boardMax, point);
                    }
                    if (source.Material == 6)
                    {
                        var point = new Vector3(source.X, source.Y, source.Z);
                        translationMin = Vector3.Min(translationMin, point);
                        translationMax = Vector3.Max(translationMax, point);
                    }
                    if (isKowloon && IsKowloonLoudnessWindow(in source))
                    {
                        result[start + i] = KowloonMeterVertex(in source);
                        continue;
                    }
                    // Carry the original roof artwork and its atlas mapping onto the raised cap.
                    float y = isKonbini && IsKonbiniTowerLogo(in source)
                        ? source.Y + (SpectrumDisplay.TowerTop - SpectrumDisplay.TowerBase) : source.Y;
                    if (!isCruise && !isTidegate)
                    {
                        bool lyricFront = source.Material == 2 && (!isKonbini || source.Nz > 0 && source.Nx > 0);
                        if (lyricFront || source.Material is 5 or 6 or 7)
                        {
                            var point = new Vector3(source.X, y, source.Z);
                            billboardPoints.Add(point);
                            if (lyricFront) coreDisplayPoints.Add(point);
                        }
                    }
                    bool fixture = source.Material is 11 or CruiseWindowMaterial;
                    // MCH4 overlay UVs normally map to [-2, 2]. The tidegate lamps
                    // store the integer band plus one (zero for grouped or fixed
                    // lamps) and the raw meter cell or fixture type in OverlayV.
                    float auxiliaryU = source.Material switch
                    {
                        TidegateLightMaterial when isTidegate => source.OverlayU - 1,
                        _ when fixture => (float)BitConverter.UInt16BitsToHalf(source.OverlayU),
                        _ => source.OverlayU / 16383.75f - 2
                    };
                    float auxiliaryV = source.Material switch
                    {
                        8 when isTidegate => 6,
                        TidegateLightMaterial when isTidegate => source.OverlayV,
                        5 or 11 => FindNeonTag(sceneId, in source),
                        CruiseWindowMaterial => source.OverlayV,
                        _ => source.OverlayV / 16383.75f - 2
                    };
                    result[start + i] = new Vertex(
                        new(source.X, y, source.Z, source.Material),
                        new(linear[source.R], linear[source.G], linear[source.B], source.Gain / 16f),
                        new(source.Nx / 32767f, source.Ny / 32767f, source.Nz / 32767f,
                            fixture ? (float)BitConverter.UInt16BitsToHalf(source.U) :
                                source.Material == 12 ? source.U : source.U / 65535f),
                        new(fixture ? (float)BitConverter.UInt16BitsToHalf(source.V) : source.V / 65535f,
                            auxiliaryU, auxiliaryV, source.Surface));
                }
            }
            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static float ToLinear(byte source)
    {
        float srgb = source / 255f;
        return srgb <= .04045f ? srgb / 12.92f : MathF.Pow((srgb + .055f) / 1.055f, 2.4f);
    }
}
