using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D12;
using Vortice.DXGI;
using WinExSpectrumTest.Rendering;

namespace WinExSpectrumTest.Effects.Folia;

internal sealed unsafe partial class MachiDxrBackend
{
    private const uint ModelMask = 1, OceanMask = 2, TidegateLyricMask = 4, DetailMask = 8, MovingMask = 16;
    private const int DetailInstanceId = 0x800000;

    private sealed class Mesh(uint firstIndex, uint kind, uint mask, ID3D12Resource blas, ID3D12Resource scratch,
        BuildRaytracingAccelerationStructureInputs inputs)
    {
        internal readonly uint FirstIndex = firstIndex;
        internal readonly uint Kind = kind;
        internal readonly uint Mask = mask;
        internal ID3D12Resource Blas = blas;
        internal readonly ID3D12Resource Scratch = scratch;
        internal readonly BuildRaytracingAccelerationStructureInputs Inputs = inputs;
        internal Matrix4x4 Current = Matrix4x4.Identity;
        internal Vector3 Center, HalfExtent;
        internal Vector3 GuardMin = new(float.MaxValue), GuardMax = new(float.MinValue);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InstanceData
    {
        public Matrix4x4 Current, Previous;
        public uint FirstIndex, Visible, Padding1, Padding2;
        public Vector4 GuardMin, GuardMax;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Emitter(uint Instance, uint Primitive, uint Alias, float Threshold, float AreaPdf);
    private readonly record struct AliasEntry(uint Alias, float Threshold);
    private uint _cabinInstance, _cabinLightCount;
    private float _cabinPdfScale;

    // Native D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC, triangle-array variant.
    [StructLayout(LayoutKind.Sequential)]
    private struct TriangleBuild
    {
        public ulong Destination;
        public RaytracingAccelerationStructureType Type;
        public RaytracingAccelerationStructureBuildFlags Flags;
        public uint GeometryCount;
        public ElementsLayout Layout;
        public RaytracingGeometryDescription* Geometry;
        public ulong Source, Scratch;
    }

    // Instances own actor, motion and lighting data. The optional last BLAS
    // holds the omitted detail and follows the same rigid transform.
    private Mesh[] _instances = [], _geometry = [];
    private int _proxyOwner = -1;
    private uint _proxyTriangleOffset;
    private uint _oceanVertexCount;
    private bool _hasOceanMaterial;
    private bool _hasAlphaGeometry, _hasPaneRange;
    private ID3D12RootSignature? _oceanRoot;
    private ID3D12PipelineState? _oceanPipeline;
    private readonly List<IDisposable> _sceneOwned = [];
    private ID3D12Resource _vertices = null!, _indices = null!, _verticesUpload = null!, _indicesUpload = null!;
    private ID3D12Resource _tlas = null!, _tlasScratch = null!, _instanceDescriptions = null!, _instanceData = null!;
    private ID3D12Resource _emitters = null!, _emitterPdf = null!;
    private ID3D12Resource _emittersUpload = null!, _emitterPdfUpload = null!;
    private ID3D12Resource _sign = null!, _signUpload = null!;
    private PlacedSubresourceFootPrint _signFootprint;
    private byte* _instanceDescriptionsMapped, _instanceDataMapped;
    private uint _emitterCount;
    private float _emitterWeight;
    private int _initialUploadSlot = -1;
    private BuildRaytracingAccelerationStructureInputs _tlasInputs = null!;

    /// <summary>Replaces static scene assets and invalidates history after the host completes prior submissions.</summary>
    internal void ReplaceScene(ReadOnlySpan<FoliaMachi.Vertex> vertices, ReadOnlySpan<uint> indices,
        ReadOnlySpan<byte> signPixels, int signWidth, int signHeight, int staticIndexCount,
        ReadOnlySpan<FoliaMachi.Actor> actors, ReadOnlySpan<FoliaMachi.Light> lights,
        ReadOnlySpan<FoliaMachi.DynamicLight> dynamicLights = default, FoliaMachi.ProxyMesh? proxy = null,
        FoliaMachi.VertexLayout? layout = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (vertices.IsEmpty || indices.IsEmpty || indices.Length % 3 != 0)
            throw new ArgumentException("Invalid Machi scene geometry.");
        if (signPixels.IsEmpty)
        {
            signPixels = [0, 0, 0, 0];
            signWidth = signHeight = 1;
        }
        if (signWidth <= 0 || signHeight <= 0 || (long)signWidth * signHeight * 4 != signPixels.Length)
            throw new ArgumentException("Invalid Machi sign atlas.");

        ReleaseScene();
        try
        {
            _staticLights = lights.ToArray();
            _dynamicLights = dynamicLights.ToArray();
            InitializeGeometry(vertices, indices, staticIndexCount, actors, proxy, layout ?? new(vertices, default));
            // ReplaceScene runs after the old submissions are retired. Reuse
            // the size-dependent buffers unless switching to/from a cached set.
            if (_primaryHits != null && _hasFogStorage != _canCacheFog)
            {
                var previous = _primaryHits;
                _primaryHits = CreatePrimaryHits();
                previous.Dispose();
            }
            InitializeAnalyticLights();
            _sign = KeepScene(_device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm_SRgb, (uint)signWidth, (uint)signHeight, 1, 1), ResourceStates.CopyDest));
            int pitch = checked((signWidth * 4 + 255) & ~255);
            _signFootprint = new PlacedSubresourceFootPrint
            {
                Footprint = new SubresourceFootPrint(Format.R8G8B8A8_UNorm_SRgb, (uint)signWidth, (uint)signHeight, 1, (uint)pitch)
            };
            _signUpload = SceneBuffer(checked((ulong)pitch * (uint)signHeight));
            var signData = _signUpload.Map<byte>(0);
            for (int y = 0; y < signHeight; y++)
                signPixels.Slice(y * signWidth * 4, signWidth * 4).CopyTo(new Span<byte>(signData + y * pitch, signWidth * 4));
            _signUpload.Unmap(0);
            for (int slot = 0; slot < FrameSlots; slot++)
                _device.CreateShaderResourceView(_sign, null, Cpu(slot, TraceOutputs + 1));
        }
        catch
        {
            ReleaseScene();
            throw;
        }
    }

    private ID3D12Resource KeepScene(ID3D12Resource resource)
    {
        _sceneOwned.Add(resource);
        return resource;
    }

    private ID3D12Resource SceneBuffer(ulong size, HeapType heap = HeapType.Upload, ResourceStates state = ResourceStates.GenericRead,
        ResourceFlags flags = ResourceFlags.None) => KeepScene(CreateBuffer(size, heap, state, flags));

    private ID3D12Resource Upload<T>(ReadOnlySpan<T> values) where T : unmanaged
    {
        ID3D12Resource buffer = SceneBuffer(checked((ulong)values.Length * (uint)sizeof(T)));
        values.CopyTo(new Span<T>(buffer.Map<T>(0), values.Length));
        buffer.Unmap(0);
        return buffer;
    }

    private (ID3D12Resource Structure, ID3D12Resource Scratch) Acceleration(BuildRaytracingAccelerationStructureInputs input)
    {
        var info = _device.GetRaytracingAccelerationStructurePrebuildInfo(input);
        return (SceneBuffer(info.ResultDataMaxSizeInBytes, HeapType.Default, ResourceStates.RaytracingAccelerationStructure,
                    ResourceFlags.AllowUnorderedAccess),
                SceneBuffer(Math.Max(info.ScratchDataSizeInBytes, info.UpdateScratchDataSizeInBytes), HeapType.Default, Write,
                    ResourceFlags.AllowUnorderedAccess));
    }

    private ID3D12Resource UploadVertices(ReadOnlySpan<FoliaMachi.Vertex> vertices, FoliaMachi.VertexLayout layout)
    {
        if (vertices.Length != layout.Tags.Length)
            throw new ArgumentException("Mismatched Machi vertex layout.", nameof(layout));

        int count = checked(vertices.Length + layout.WaterCount + layout.Shared.Length);
        var buffer = SceneBuffer((ulong)count * (uint)sizeof(FoliaMachi.PointData));
        var points = buffer.Map<FoliaMachi.PointData>(0);
        try
        {
            // Sequential writes only. The upload heap may use write-combined memory.
            for (int i = 0; i < vertices.Length; i++)
            {
                ref readonly var v = ref vertices[i];
                points[i] = new(ToVector(v.PositionMaterial), layout.Tags[i], v.NormalUvX);
            }
            var data = (FoliaMachi.FinishData*)(points + vertices.Length);
            for (int i = 0; i < layout.WaterCount; i++)
                data[i] = new(vertices[i].Color, vertices[i].UvY);
            layout.Shared.AsSpan().CopyTo(new Span<FoliaMachi.FinishData>(data + layout.WaterCount, layout.Shared.Length));
        }
        finally
        {
            buffer.Unmap(0);
        }
        return buffer;
    }

    private void InitializeGeometry(ReadOnlySpan<FoliaMachi.Vertex> vertices, ReadOnlySpan<uint> indices,
        int staticIndexCount, ReadOnlySpan<FoliaMachi.Actor> actors, FoliaMachi.ProxyMesh? proxy,
        FoliaMachi.VertexLayout layout)
    {
        if (actors.IsEmpty) staticIndexCount = indices.Length;
        if (staticIndexCount <= 0 || staticIndexCount > indices.Length || staticIndexCount % 3 != 0)
            throw new ArgumentException("Invalid static Machi triangle range.", nameof(staticIndexCount));

        if (proxy != null)
        {
            if ((uint)proxy.Instance > (uint)actors.Length)
                throw new ArgumentException("Invalid Machi proxy owner.", nameof(proxy));
            uint ownerCount = proxy.Instance == 0 ? (uint)staticIndexCount : actors[proxy.Instance - 1].IndexCount;
            if (proxy.IndexCount <= 0 || proxy.IndexCount % 3 != 0 || proxy.IndexCount >= ownerCount)
                throw new ArgumentException("Invalid Machi proxy range.", nameof(proxy));
            _proxyOwner = proxy.Instance;
            _proxyTriangleOffset = (uint)proxy.IndexCount / 3;
        }
        _verticesUpload = UploadVertices(vertices, layout);
        _indicesUpload = Upload(indices);
        _oceanVertexCount = (uint)layout.WaterCount;
        if (_oceanVertexCount > 0 && _oceanPipeline == null)
        {
            _oceanRoot = Keep(_device.CreateRootSignature(new RootSignatureDescription1(RootSignatureFlags.None,
                [new RootParameter1(new RootConstants(0, 0, 14), ShaderVisibility.All),
                 new RootParameter1(RootParameterType.UnorderedAccessView, new RootDescriptor1(0, 0), ShaderVisibility.All)])));
            _oceanPipeline = Keep(GpuPipelineCache.Create(_device, new ComputePipelineStateDescription
            {
                RootSignature = _oceanRoot,
                ComputeShader = ShaderCompiler.Compile(FoliaShaderLibrary.Load("MachiOcean"), "Displace", "cs_6_0")
            }, "Machi/Ocean/root-v4/wave-packets/v4"));
        }
        _vertices = SceneBuffer(_verticesUpload.Description.Width, HeapType.Default, ResourceStates.CopyDest,
            _oceanVertexCount > 0 ? ResourceFlags.AllowUnorderedAccess : ResourceFlags.None);
        _indices = SceneBuffer(_indicesUpload.Description.Width, HeapType.Default, ResourceStates.CopyDest);
        _instances = new Mesh[actors.Length + 1];
        _hasPaneRange = _oceanVertexCount == 0 && !actors.IsEmpty && actors[0].Kind == FoliaMachi.PaneActorKind;
        bool alphaGeometry = false;
        uint lastStaticVertex = 0;
        for (int i = 0; i < staticIndexCount; i += 3)
        {
            float material = vertices[(int)indices[i]].PositionMaterial.W;
            alphaGeometry |= material == 8;
            if (material is 1 or 18) _hasPaneRange = false;
            lastStaticVertex = Math.Max(lastStaticVertex, Math.Max(indices[i], Math.Max(indices[i + 1], indices[i + 2])));
        }
        uint staticCount = _proxyOwner == 0 ? _proxyTriangleOffset * 3 : (uint)staticIndexCount;
        _instances[0] = CreateMesh(0, staticCount, lastStaticVertex + 1, 0, alphaGeometry, deformable: _oceanVertexCount > 0);
        uint nextIndex = (uint)staticIndexCount;
        for (int i = 0; i < actors.Length; i++)
        {
            var actor = actors[i];
            if (actor.FirstIndex != nextIndex || actor.IndexCount == 0 || actor.IndexCount % 3 != 0 ||
                actor.IndexCount > indices.Length - (long)nextIndex)
                throw new ArgumentException("Invalid Machi actor triangle range.", nameof(actors));
            // Kowloon also has a kind-6 cutout. Only Tidegate material 8 gets
            // the out-of-UV-range tag from FoliaMachi.ReadVertices.
            ref readonly var first = ref vertices[(int)indices[(int)actor.FirstIndex]];
            bool tidegateLyrics = actor.Kind == 6 && first.PositionMaterial.W == 8 && first.UvY.Z == 6;
            // A moving car or door can carry both glazing and opaque trim.
            // Only ranges with panes or alpha tests need candidate callbacks.
            bool pane = false;
            if (_hasPaneRange)
            {
                for (uint j = actor.FirstIndex; j < actor.FirstIndex + actor.IndexCount; j += 3)
                {
                    if (vertices[(int)indices[(int)j]].PositionMaterial.W is not (1 or 18)) continue;
                    pane = true;
                    break;
                }
            }
            uint count = _proxyOwner == i + 1 ? _proxyTriangleOffset * 3 : actor.IndexCount;
            _instances[i + 1] = CreateMesh(actor.FirstIndex, count, (uint)vertices.Length, actor.Kind,
                actor.Kind == 6, tidegateLyrics: tidegateLyrics, pane: pane);
            nextIndex += actor.IndexCount;
        }
        if (nextIndex != indices.Length) throw new ArgumentException("Machi actor ranges do not cover the index buffer.", nameof(actors));

        _geometry = _instances;
        if (proxy != null)
        {
            var owner = _instances[_proxyOwner];
            if (owner.Mask != ModelMask || (_proxyOwner == 0 ? alphaGeometry : owner.Kind != 7))
                throw new ArgumentException("Only rigid opaque detail can be split off.", nameof(proxy));
            uint end = _proxyOwner + 1 < _instances.Length ? _instances[_proxyOwner + 1].FirstIndex : (uint)indices.Length;
            uint first = owner.FirstIndex + (uint)proxy.IndexCount;
            var detail = CreateMesh(first, end - first, (uint)vertices.Length, owner.Kind, alphaGeometry: false);
            _geometry = [.._instances, detail];
        }

        _instanceDescriptions = SceneBuffer(checked((ulong)_geometry.Length * 64 * FrameSlots));
        _instanceData = SceneBuffer(checked((ulong)_instances.Length * (uint)sizeof(InstanceData) * FrameSlots));
        _instanceDescriptionsMapped = _instanceDescriptions.Map<byte>(0);
        _instanceDataMapped = _instanceData.Map<byte>(0);
        _tlasInputs = new BuildRaytracingAccelerationStructureInputs
        {
            Type = RaytracingAccelerationStructureType.TopLevel,
            Flags = RaytracingAccelerationStructureBuildFlags.PreferFastTrace
                | (_instances.Length > 1 || _oceanVertexCount > 0 ? RaytracingAccelerationStructureBuildFlags.AllowUpdate : RaytracingAccelerationStructureBuildFlags.None),
            DescriptorsCount = (uint)_geometry.Length,
            Layout = ElementsLayout.Array,
            InstanceDescriptions = _instanceDescriptions.GPUVirtualAddress
        };
        (_tlas, _tlasScratch) = Acceleration(_tlasInputs);
        InitializeBlasCompaction();
        PrepareFogBounds(vertices, indices, alphaGeometry);
        InitializeEmitters(vertices, indices, layout.Tags);
    }

    private Mesh CreateMesh(uint firstIndex, uint count, uint vertexCount, uint kind, bool alphaGeometry,
        bool deformable = false, bool tidegateLyrics = false, bool pane = false)
    {
        // Use the BLAS flags for the whole scene, including any off-camera
        // cutouts that secondary paths and shadow rays can reach.
        _hasAlphaGeometry |= alphaGeometry;
        var inputs = new BuildRaytracingAccelerationStructureInputs
        {
            Type = RaytracingAccelerationStructureType.BottomLevel,
            Flags = RaytracingAccelerationStructureBuildFlags.PreferFastTrace
                | (deformable ? RaytracingAccelerationStructureBuildFlags.AllowUpdate : RigidBlasFlags(count)),
            DescriptorsCount = 1,
            Layout = ElementsLayout.Array,
            GeometryDescriptions = [new RaytracingGeometryDescription(new RaytracingGeometryTrianglesDescription(
                new GpuVirtualAddressAndStride(_vertices.GPUVirtualAddress, (ulong)sizeof(FoliaMachi.PointData)),
                Format.R32G32B32_Float, vertexCount, transform3x4: 0,
                indexBuffer: _indices.GPUVirtualAddress + firstIndex * sizeof(uint), indexFormat: Format.R32_UInt, indexCount: count),
                alphaGeometry || pane ? RaytracingGeometryFlags.None : RaytracingGeometryFlags.Opaque)]
        };
        var (blas, scratch) = Acceleration(inputs);
        uint mask = deformable ? OceanMask : tidegateLyrics ? TidegateLyricMask : ModelMask;
        return new(firstIndex, kind, mask, blas, scratch, inputs);
    }

    private static float TidegateMeanGain(int meter)
    {
        // Fixed sampling weights for TidegateLightEmission. Estimate fill from
        // the row centre and keep even the highest cells in the alias table.
        if (meter == 0) return .72f;
        if (meter is 33 or 34) return .55f + .85f * .35f;
        float fill = meter switch
        {
            <= 5 => (5.5f - meter) / 5,
            <= 25 => (4.5f - (meter - 6) % 5) / 5,
            _ => (32.5f - meter) / 7
        };
        return .018f + 1.20f * .70f * fill;
    }

    private void InitializeEmitters(ReadOnlySpan<FoliaMachi.Vertex> vertices, ReadOnlySpan<uint> indices,
        ReadOnlySpan<uint> tags)
    {
        var emitters = new List<Emitter>();
        var weights = new List<float>();
        var cabin = new List<int>();
        bool tidegate = false;
        _cabinInstance = _cabinLightCount = 0;
        _cabinPdfScale = 0;
        var fogSources = new FogSources();
        // A positive floating point PDF has a clear sign bit. Non-emissive
        // glass and water use that spare tag so visibility queries need
        // neither the triangle index buffer nor a material fetch.
        var triangleInfo = new uint[indices.Length / 3];
        ulong materials = 0;
        float total = 0;
        for (int instance = 0; instance < _instances.Length; instance++)
        {
            int first = (int)_instances[instance].FirstIndex;
            int end = instance + 1 < _instances.Length ? (int)_instances[instance + 1].FirstIndex : indices.Length;
            for (int index = first; index < end; index += 3)
            {
                ref readonly var a = ref vertices[(int)indices[index]];
                uint material = (uint)a.PositionMaterial.W;
                materials |= 1UL << (int)material;
                // Match TracePrimary's first indexed vertex across all instances, including non-deforming water.
                _hasOceanMaterial |= material == 17;
                if (instance == 0 && material == FoliaMachi.TidegateLightMaterial) tidegate = true;
                // The dynamic board remains sampleable when its current frame is black. The shader reads its actual radiance.
                float estimate = material switch
                {
                    // Estimate average lit coverage; actual text and color come from the live atlas.
                    2 => FoliaMachi.BoardWhiteRadiance * .08f,
                    8 when a.UvY.Z == 6 => .16f,
                    6 or 8 => 1.1f,
                    FoliaMachi.TidegateLightMaterial => a.Color.W * TidegateMeanGain((int)a.UvY.Z)
                        * (.2126f * a.Color.X + .7152f * a.Color.Y + .0722f * a.Color.Z),
                    // Only a fraction of the display is lit while music is playing.
                    FoliaMachi.SpectrumDisplayMaterial => .24f,
                    // Each meter segment has the same lit radiance. Color.W is its slot.
                    FoliaMachi.KowloonWindowMaterial => .24f,
                    // Keep the brighter active cabins sampleable without ignoring their base light.
                    FoliaMachi.CruiseWindowMaterial when a.UvY.Z >= (1 << FoliaMachi.CruiseWindowIdBits) =>
                        .28f + .2126f * a.NormalUvX.W + .7152f * a.UvY.X + .0722f * a.UvY.Y,
                    11 or FoliaMachi.CruiseWindowMaterial => .2126f * a.NormalUvX.W + .7152f * a.UvY.X + .0722f * a.UvY.Y,
                    // The bulb alternates between .18 and 1.9 at equal duty cycle.
                    12 => 1.04f * (.2126f * a.Color.X + .7152f * a.Color.Y + .0722f * a.Color.Z),
                    3 or 5 or 7 or 10 => a.Color.W * Math.Max(.15f, .2126f * a.Color.X + .7152f * a.Color.Y + .0722f * a.Color.Z),
                    _ => 0
                };
                if (estimate <= 0)
                {
                    triangleInfo[index / 3] = material switch
                    {
                        1 => 0x80000000u | (tags[(int)indices[index]] >> FoliaMachi.VertexLayout.MaterialBits),
                        18 => 0xc0000000u,
                        17 => 0xe0000000u,
                        _ => 0
                    };
                    continue;
                }
                Vector3 p = ToVector(a.PositionMaterial);
                Vector3 u = ToVector(vertices[(int)indices[index + 1]].PositionMaterial) - p;
                Vector3 v = ToVector(vertices[(int)indices[index + 2]].PositionMaterial) - p;
                Vector3 normal = Vector3.Cross(u, v);
                float area = .5f * normal.Length();
                if (area <= 1e-8f) continue;
                // Headlamps have dedicated moving beam profiles and lens tables.
                if (material != 11 || a.UvY.Z >= -1.5f)
                    fogSources.Add(instance, material, index, p,
                        ToVector(vertices[(int)indices[index + 1]].PositionMaterial),
                        ToVector(vertices[(int)indices[index + 2]].PositionMaterial), area, estimate);
                // Kind 5 is also used by passing cars. Only Tidegate has the
                // material-23 rail display in its static geometry.
                if (tidegate && _instances[instance].Kind == FoliaMachi.TrafficActorKind && material == 11)
                {
                    _cabinInstance = (uint)instance;
                    cabin.Add(emitters.Count);
                }
                // Hundreds of rooms line the distant streets. Keep their real
                // radiance, but weight the sampling PDF by solid angle at the
                // central set so they do not starve nearby lamps of samples.
                if (instance == 0 && material == 11)
                {
                    Vector3 center = p + (u + v) / 3;
                    estimate *= 144f / MathF.Max(144f, center.LengthSquared());
                }
                total += area * estimate;
                emitters.Add(new((uint)instance, (uint)((index - first) / 3), 0, 0, estimate));
                weights.Add(area * estimate);
            }
        }
        PrepareMaterialMaps(materials);
        _emitterCount = (uint)emitters.Count;
        _emitterWeight = total;
        if (emitters.Count == 0) emitters.Add(default);
        else
        {
            float reciprocal = 1 / total;
            AliasEntry[] entries = BuildAliasTable(CollectionsMarshal.AsSpan(weights), reciprocal);
            for (int i = 0; i < emitters.Count; i++)
                emitters[i] = emitters[i] with
                {
                    Alias = entries[i].Alias, Threshold = entries[i].Threshold, AreaPdf = emitters[i].AreaPdf * reciprocal
                };
            foreach (var emitter in emitters)
            {
                uint triangle = _instances[emitter.Instance].FirstIndex / 3 + emitter.Primitive;
                triangleInfo[triangle] = BitConverter.SingleToUInt32Bits(emitter.AreaPdf);
            }
            if (_cabinInstance != 0)
            {
                // Append a conditional alias table, preserving global area PDFs
                // for both sampling techniques and the reverse BSDF connection.
                var localWeights = new List<float>(cabin.Count);
                float localTotal = 0;
                foreach (int i in cabin)
                {
                    if (emitters[i].Instance != _cabinInstance) continue;
                    emitters.Add(emitters[i]);
                    localWeights.Add(weights[i]);
                    localTotal += weights[i];
                }
                _cabinLightCount = (uint)localWeights.Count;
                _cabinPdfScale = total / localTotal;
                AliasEntry[] local = BuildAliasTable(CollectionsMarshal.AsSpan(localWeights), 1 / localTotal);
                for (int i = 0; i < local.Length; i++)
                {
                    int index = (int)_emitterCount + i;
                    emitters[index] = emitters[index] with
                    {
                        Alias = _emitterCount + local[i].Alias, Threshold = local[i].Threshold
                    };
                }
            }
        }
        // Keep the global and cabin PDFs unchanged. Shaped beams have their
        // own conditional area distributions after those two tables.
        UploadLightSources(vertices, indices, emitters, fogSources);
        _emitterPdf = Upload<uint>(triangleInfo);
        if (_tracePipeline?.UsesInlineTraversal == true) CreateInlineEmitterBuffers();
    }

    private void CreateInlineEmitterBuffers()
    {
        // Keep frequently sampled lighting tables in GPU-local memory on discrete adapters.
        _emittersUpload = _emitters;
        _emitterPdfUpload = _emitterPdf;
        _emitters = SceneBuffer(_emittersUpload.Description.Width, HeapType.Default, ResourceStates.CopyDest);
        _emitterPdf = SceneBuffer(_emitterPdfUpload.Description.Width, HeapType.Default, ResourceStates.CopyDest);
    }

    private static AliasEntry[] BuildAliasTable(ReadOnlySpan<float> weights, float inverseWeight)
    {
        var entries = new AliasEntry[weights.Length];
        var low = new Stack<int>(weights.Length);
        var high = new Stack<int>(weights.Length);
        for (int i = 0; i < entries.Length; i++)
        {
            float normalized = weights[i] * inverseWeight * entries.Length;
            entries[i] = new((uint)i, normalized);
            (normalized < 1 ? low : high).Push(i);
        }
        while (low.Count > 0 && high.Count > 0)
        {
            int alias = high.Pop();
            int entry = low.Pop();
            entries[entry] = entries[entry] with { Alias = (uint)alias };
            float remaining = entries[alias].Threshold + entries[entry].Threshold - 1;
            entries[alias] = entries[alias] with { Threshold = remaining };
            (remaining < 1 ? low : high).Push(alias);
        }
        foreach (int entry in low) entries[entry] = entries[entry] with { Threshold = 1 };
        foreach (int entry in high) entries[entry] = entries[entry] with { Threshold = 1 };
        return entries;
    }

    private static Vector3 ToVector(Vector4 value) => new(value.X, value.Y, value.Z);

    private void RecordGeometry(ID3D12GraphicsCommandList4 commands, int slot, ReadOnlySpan<Matrix4x4> actorTransforms, in MachiDxrFrame frame)
    {
        bool inlineTraversal = _tracePipeline!.UsesInlineTraversal;
        if (!actorTransforms.IsEmpty && actorTransforms.Length != _instances.Length - 1)
            throw new ArgumentException("Machi requires one transform for each scene actor.", nameof(actorTransforms));
        bool compacted = RecordBlasCompaction(commands, slot);
        bool changed = !_sceneBuilt || _oceanVertexCount > 0 || compacted;
        bool continuousTraffic = false;
        int baseIndex = slot * _instances.Length;
        var data = new Span<InstanceData>(_instanceDataMapped, _instances.Length * FrameSlots)[baseIndex..];
        int descriptionBase = slot * _geometry.Length * 64;
        var descriptors = new Span<byte>(_instanceDescriptionsMapped + descriptionBase, _geometry.Length * 64);
        for (int i = 0; i < _instances.Length; i++)
        {
            var mesh = _instances[i];
            Matrix4x4 transform = i > 0 && !actorTransforms.IsEmpty ? actorTransforms[i - 1] : Matrix4x4.Identity;
            bool visible = FoliaMachi.IsActorVisible(mesh.Kind, transform);
            const float maxTrafficStep = FoliaMachi.TrafficSpeed * .25f + .001f;
            // A skipped gap can place the actor in the opposite lane near its last position.
            bool continuous = visible && FoliaMachi.IsActorVisible(mesh.Kind, mesh.Current) && !frame.ResetHistory
                && frame.DeltaSeconds is > 0 and <= .25f;
            bool usePrevious = _sceneBuilt && (mesh.Kind switch
            {
                FoliaMachi.TrafficActorKind => continuous && mesh.Current.M11 == transform.M11 && mesh.Current.M13 == transform.M13
                    && Vector3.DistanceSquared(mesh.Current.Translation, transform.Translation) <= maxTrafficStep * maxTrafficStep,
                // A rolling transform changes its basis every frame. Use its
                // chassis to distinguish normal rotation from a lane change.
                FoliaMachi.RollingAxleKind => continuousTraffic && continuous,
                // An anchor may jump to the opposite horizon between frames. The
                // same anchor's ordinary heave and translation must still reproject.
                FoliaMachi.CruiseBuoyActorKind => continuous
                    && MathF.Abs(mesh.Current.M41 - transform.M41) <= FoliaMachi.CruiseSea.ShipSpeed * .25f + .01f
                    && mesh.Current.M43 == transform.M43,
                _ => true
            });
            if (mesh.Kind == FoliaMachi.TrafficActorKind)
                continuousTraffic = usePrevious;
            changed |= mesh.Current != transform;
            if (visible != FoliaMachi.IsActorVisible(mesh.Kind, mesh.Current))
                _fogStored = false;
            if (mesh.Kind != FoliaMachi.PaneActorKind && visible && _canCacheFog)
                TrackFogOccluder(mesh, transform);
            data[i] = new InstanceData
            {
                Current = transform, Previous = usePrevious ? mesh.Current : transform,
                FirstIndex = mesh.FirstIndex, Visible = visible ? 1u : 0u,
                GuardMin = new(mesh.GuardMin, 0), GuardMax = new(mesh.GuardMax, 0)
            };
            mesh.Current = transform;
            // Unsplit geometry is shared. Both halves of a rigid mesh move together.
            uint mask = mesh.Mask;
            if (_canCacheFog && i > 0 && mesh.Kind != FoliaMachi.PaneActorKind)
                mask |= MovingMask;
            WriteInstance(descriptors.Slice(i * 64, 64), i, transform, mesh.Blas.GPUVirtualAddress, visible ? mask : 0u);
            if (i == _proxyOwner)
                WriteInstance(descriptors[^64..], DetailInstanceId, transform, _geometry[^1].Blas.GPUVirtualAddress, visible ? DetailMask : 0u);
        }
        if (!_sceneBuilt)
        {
            _surfaces.Record(commands);
            _setDressing.Record(commands);
            commands.CopyResource(_vertices, _verticesUpload);
            commands.CopyResource(_indices, _indicesUpload);
            commands.ResourceBarrierTransition(_vertices, ResourceStates.CopyDest, Read);
            commands.ResourceBarrierTransition(_indices, ResourceStates.CopyDest, Read);
            if (inlineTraversal)
            {
                commands.CopyResource(_emitters, _emittersUpload);
                commands.CopyResource(_emitterPdf, _emitterPdfUpload);
                commands.ResourceBarrierTransition(_emitters, ResourceStates.CopyDest, Read);
                commands.ResourceBarrierTransition(_emitterPdf, ResourceStates.CopyDest, Read);
            }
            commands.CopyTextureRegion(new TextureCopyLocation(_sign, 0), 0, 0, 0,
                new TextureCopyLocation(_signUpload, _signFootprint), null);
            commands.ResourceBarrierTransition(_sign, ResourceStates.CopyDest, Read);
        }
        if (_oceanVertexCount > 0)
            DisplaceOcean(commands, frame);

        if (!_sceneBuilt)
        {
            foreach (var mesh in _geometry)
            {
                commands.BuildRaytracingAccelerationStructure(new(mesh.Blas.GPUVirtualAddress, mesh.Inputs, 0, mesh.Scratch.GPUVirtualAddress));
                commands.ResourceBarrierUnorderedAccessView(mesh.Blas);
            }
            RecordBlasSizes(commands);
            _initialUploadSlot = slot;
            SceneBuildCount++;
        }
        else if (_initialUploadSlot == slot)
        {
            // Direct callers without a preparation step can retire staging
            // without allocating compacted resources during recording.
            RetireGeometryUploads(slot, prepareTargets: false);
        }
        if (changed)
        {
            var inputs = _tlasInputs;
            inputs.InstanceDescriptions = _instanceDescriptions.GPUVirtualAddress + (ulong)descriptionBase;
            if (_sceneBuilt) commands.ResourceBarrierUnorderedAccessView(_tlas);
            // A single rigid instance has no update allocation. Rebuild its
            // TLAS when the compact copy changes the only BLAS address.
            bool update = _sceneBuilt && (inputs.Flags & RaytracingAccelerationStructureBuildFlags.AllowUpdate) != 0;
            if (update) inputs.Flags |= RaytracingAccelerationStructureBuildFlags.PerformUpdate;
            else inputs.Flags &= ~RaytracingAccelerationStructureBuildFlags.PerformUpdate;
            commands.BuildRaytracingAccelerationStructure(new(_tlas.GPUVirtualAddress, inputs,
                update ? _tlas.GPUVirtualAddress : 0, _tlasScratch.GPUVirtualAddress));
            commands.ResourceBarrierUnorderedAccessView(_tlas);
            _sceneBuilt = true;
        }
    }

    internal uint SceneBuildCount { get; private set; }

    private void DisplaceOcean(ID3D12GraphicsCommandList4 commands, in MachiDxrFrame frame)
    {
        commands.ResourceBarrierTransition(_vertices, Read, Write);
        commands.SetComputeRootSignature(_oceanRoot!);
        uint* constants = stackalloc uint[14];
        constants[0] = _oceanVertexCount;
        constants[1] = BitConverter.SingleToUInt32Bits(frame.OceanParams.W);
        constants[2] = BitConverter.SingleToUInt32Bits(frame.OceanParams.Z);
        constants[3] = BitConverter.SingleToUInt32Bits(frame.Sea.Strength);
        *(Vector4*)(constants + 4) = frame.Sea.Primary;
        *(Vector4*)(constants + 8) = frame.Sea.Secondary;
        constants[12] = _sceneBuilt ? 0u : 1u;
        constants[13] = BitConverter.SingleToUInt32Bits(FoliaMachi.CruiseSea.Gravity);
        commands.SetComputeRoot32BitConstants(0, 14, constants, 0);
        commands.SetComputeRootUnorderedAccessView(1, _vertices.GPUVirtualAddress);
        commands.SetPipelineState(_oceanPipeline!);
        uint groups = (_oceanVertexCount + 63) / 64;
        // A single row can dispatch at most 65,535 groups. Larger authored
        // seas use rows of 1,024 groups (65,536 vertices), as in Displace.
        if (groups <= 65535) commands.Dispatch(groups, 1, 1);
        else commands.Dispatch(1024, (groups + 1023) / 1024, 1);
        commands.ResourceBarrierTransition(_vertices, Write, Read);
        if (!_sceneBuilt) return;

        var water = _instances[0];
        commands.ResourceBarrierUnorderedAccessView(water.Blas);
        // Vortice 3.6 allocates a native geometry array when marshalling a BLAS build.
        // D3D12 consumes this single descriptor during recording, so it can live on the stack.
        var triangle = water.Inputs.GeometryDescriptions![0];
        var build = new TriangleBuild
        {
            Destination = water.Blas.GPUVirtualAddress, Source = water.Blas.GPUVirtualAddress,
            Type = RaytracingAccelerationStructureType.BottomLevel,
            Flags = water.Inputs.Flags | RaytracingAccelerationStructureBuildFlags.PerformUpdate,
            GeometryCount = 1, Layout = ElementsLayout.Array, Geometry = &triangle, Scratch = water.Scratch.GPUVirtualAddress
        };
        const int BuildRaytracingAccelerationStructureSlot = 72; // ID3D12GraphicsCommandList4
        nint native = commands.NativePointer;
        var buildAccelerationStructure = (delegate* unmanaged[Stdcall]<nint, TriangleBuild*, uint, void*, void>)
            (*(nint**)native)[BuildRaytracingAccelerationStructureSlot];
        buildAccelerationStructure(native, &build, 0, null);
        commands.ResourceBarrierUnorderedAccessView(water.Blas);
    }

    private void ReleaseInitialUploads()
    {
        ReleaseUpload(_verticesUpload);
        ReleaseUpload(_indicesUpload);
        if (_tracePipeline!.UsesInlineTraversal)
        {
            ReleaseUpload(_emittersUpload);
            ReleaseUpload(_emitterPdfUpload);
        }
        ReleaseUpload(_signUpload);
        _surfaces.ReleaseStaging();
        _setDressing.ReleaseStaging();
        for (int i = _oceanVertexCount > 0 ? 1 : 0; i < _geometry.Length; i++)
            ReleaseUpload(_geometry[i].Scratch);
        _initialUploadSlot = -1;
    }

    private void ReleaseUpload(ID3D12Resource resource)
    {
        _sceneOwned.Remove(resource);
        resource.Dispose();
    }

    private void ReleaseScene()
    {
        if (_instanceDescriptionsMapped != null) _instanceDescriptions.Unmap(0);
        _instanceDescriptionsMapped = null;
        if (_instanceDataMapped != null) _instanceData.Unmap(0);
        _instanceDataMapped = null;
        if (_analyticLightsMapped != null) _analyticLights.Unmap(0);
        _analyticLightsMapped = null;
        for (int i = _sceneOwned.Count - 1; i >= 0; i--) _sceneOwned[i].Dispose();
        _sceneOwned.Clear();
        _blasCompaction = null;
        _geometry = _instances = [];
        _proxyOwner = -1;
        _proxyTriangleOffset = 0;
        _oceanVertexCount = 0;
        _hasOceanMaterial = false;
        _hasAlphaGeometry = _hasPaneRange = false;
        _staticLights = [];
        _dynamicLights = [];
        _staticApertures = [];
        _dynamicApertures = [];
        _fogFixtures = [];
        _initialUploadSlot = -1;
        _sceneBuilt = _historyValid = false;
        _frameIndex = 0;
        _analyticCount = 0;
        _analyticFraction = 0;
    }

    private static void WriteInstance(Span<byte> destination, int index, Matrix4x4 transform, ulong acceleration, uint mask)
    {
        Matrix4x4 transposed = Matrix4x4.Transpose(transform);
        MemoryMarshal.CreateReadOnlySpan(ref transposed.M11, 12).CopyTo(MemoryMarshal.Cast<byte, float>(destination[..48]));
        MemoryMarshal.Write(destination[48..], (uint)index | (mask << 24));
        MemoryMarshal.Write(destination[52..], 0u);
        MemoryMarshal.Write(destination[56..], acceleration);
    }
}
