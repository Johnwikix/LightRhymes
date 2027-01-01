using System;
using System.Collections.Generic;
using System.Numerics;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private sealed partial class MeshRenderer
    {
        private const uint ShadowBuffer = 4 + MapCount, ShadowTexture = ShadowBuffer + 1, ShadowFace = ShadowBuffer + 2;
        private const uint ShadowLayers = ShadowBuffer + 3, ShadowOutput = ShadowBuffer + 4;
        private const int TileSize = 256, MaxFaces = 6;
        private const float PointProjectionFov = 94 * (MathF.PI / 180);
        private static readonly float PointProjectionScale = 1 / MathF.Tan(PointProjectionFov * .5f);
        private const int TransmissionOffset = (int)CullMode.Back + 1;
        private ShadowAtlas? _shadows;
        private HashSet<(PipelineKey, PipelineKey?)>? _unsupportedReceivers;
        private int _shadowLimitSkips;
        internal int ShadowDraws { get; private set; }
        internal int ShadowBudgetSkips { get; private set; }

        private enum ShadowMode { None, Depth, Translucent }

        private static bool CanProject(WallpaperMeshMaterial material) => material.ShadowCaster &&
            (material.Blend == WallpaperMeshBlend.Opaque || material.Alpha > 0 ||
                Array.Exists(material.Inputs, static input => input.Field == WallpaperSpatialField.Alpha));

        private ShadowMode ProjectionMode(in Model model)
        {
            if ((model.Features & MeshFeatures.Opaque) != 0) return ShadowMode.Depth;
            if (model.Tint.W <= 0) return ShadowMode.None;
            if (model.Cutoff > 0) return ShadowMode.Depth;
            return _shadows?.Layers != null ? ShadowMode.Translucent : ShadowMode.None;
        }

        // Only optional D3D resources may degrade. Device removal, cancellation
        // and other failures must still reach the renderer's recovery path.
        private static bool OptionalShadowFailure(ID3D12Device device, SharpGenException error) =>
            error.HResult is (unchecked((int)0x8007000E) or unchecked((int)0x80070057) or
                unchecked((int)0x80004001) or unchecked((int)0x887A0004) or unchecked((int)0x80004005)) &&
            !device.DeviceRemovedReason.Failure;

        private ProgramStates PrepareReceiver(WallpaperSceneGpuEffect owner, ID3D12Device device,
            ref PipelineKey key, PipelineKey? mirror, WallpaperMeshMaterial material)
        {
            // Keep mirrored draws consistent. Try the pre-existing shadow
            // variant first if a GPU rejects the indexed texture table.
            while (key.Cookies || key.Shadows)
            {
                if (_unsupportedReceivers?.Contains((key, mirror)) != true)
                {
                    try
                    {
                        return PrepareStates(owner, device, key, mirror, material);
                    }
                    catch (SharpGenException error) when (OptionalShadowFailure(device, error))
                    {
                        (_unsupportedReceivers ??= []).Add((key, mirror));
                        AppLog.Caught(error, "Projected model lighting pipeline unavailable. Trying a simpler material.");
                    }
                }
                key = key.Cookies ? key with { Cookies = false } : key with { Shadows = false };
                if (mirror is { } other) mirror = key with { Cull = other.Cull };
            }
            return PrepareStates(owner, device, key, mirror, material);
        }

        // Keep main draws, billboards and programmable vertex admission intact.
        // Count all faces of an admitted light, including those later culled.
        private void InitializeShadows(WallpaperSceneGpuEffect owner, ID3D12Device device, WallpaperScene scene,
            int slot, int draws, int indices, long vertexWork)
        {
            if (!Array.Exists(scene.Lights, static lamp => lamp.ShadowFaces != 0)) return;
            int casters = 0, vertices = 0;
            bool receiver = Array.Exists(scene.Lights, static l => l.ShadowFaces != 0 && l.Volume != null);
            bool translucent = false;
            foreach (var mesh in scene.Meshes)
                foreach (var part in mesh.Parts)
                {
                    receiver |= part.Material.ShadowReceiver;
                    if (!mesh.MayCastShadow || !CanProject(part.Material)) continue;
                    translucent |= part.Material.Blend == WallpaperMeshBlend.Alpha &&
                        (part.Material.AlphaCutoff <= 0 || Array.Exists(part.Material.Inputs,
                            static input => input.Field == WallpaperSpatialField.AlphaCutoff));
                    casters++;
                    vertices += part.IndexCount;
                }
            if (!receiver || casters == 0) return;
            // The stock rigid depth VS performs two matrix products plus UV
            // and alpha preparation. Budget 32 units per submitted index.
            long perView = 32L * vertices;
            int capacity = (int)Math.Min(MaxFaces, Math.Min(vertexWork / perView,
                Math.Min((WallpaperMesh.MaxDraws - draws) / casters, (WallpaperMesh.MaxIndices - indices) / vertices)));
            for (int i = 0; i < scene.Lights.Length; i++)
            {
                var light = scene.Lights[i];
                int faces = light.ShadowFaces;
                if (faces == 0) continue;
                if (faces > capacity)
                {
                    _shadowLimitSkips++;
                    continue;
                }
                _shadows ??= new(slot, scene.CameraTrack == null);
                // Keep a stable CPU projection cache per candidate. GPU tiles
                // are shared by mutually exclusive lights and assigned per frame.
                _shadows.Lamps[i] = new(light, _shadows.CoverageCount);
                _shadows.CoverageCount += faces;
                _shadows.FaceCapacity = Math.Min(capacity, _shadows.CoverageCount);
            }
            ShadowBudgetSkips = _shadowLimitSkips;
            if (_shadows == null) return;
            try
            {
                _shadows.Initialize(owner, device, _signature!, translucent);
            }
            catch (SharpGenException error) when (OptionalShadowFailure(device, error))
            {
                _shadows.Dispose();
                _shadows = null;
                AppLog.Caught(error, "Shadow atlas unavailable. Drawing the scene without model shadows.");
            }
        }

        private static Vector3 LightUp(in Matrix4x4 world, Vector3 direction)
        {
            var up = new Vector3(world.M21, world.M22, world.M23);
            if (Vector3.Cross(up, direction).LengthSquared() <= 1e-8f * Math.Max(1, up.LengthSquared()))
                return Math.Abs(direction.Y) > .99f ? Vector3.UnitZ : Vector3.UnitY;
            return up;
        }

        private sealed class ShadowLamp(WallpaperLight light, int coverageStart)
        {
            private readonly WallpaperLightKind _kind = light.Kind;
            internal readonly int CoverageStart = coverageStart;
            internal readonly int Faces = light.ShadowFaces;
            internal Vector3 Position, Direction, Up;
            internal float Outer, Radius, SourceSize;
            internal Vector3 Cascades;
            internal bool Visible;

            internal bool Project(Span<Matrix4x4> matrices, Span<float> scales, in WallpaperSceneCamera camera, bool canvas)
            {
                if (_kind == WallpaperLightKind.Directional)
                {
                    var spans = Cascades;
                    if (!(spans.X > 0 && spans.Y >= spans.X && spans.Z >= spans.Y)) return false;
                    for (int i = 0; i < Faces; i++)
                    {
                        float width = spans[i];
                        float depth = Math.Max(4 * spans.Y, 1.5f * width);
                        // Follow the camera while snapping the projected center to
                        // a texel. The canvas centers all levels on its plane.
                        var center = camera.CameraPosition;
                        if (!canvas)
                            center += (camera.Forward - Direction * (.5f * Vector3.Dot(Direction, camera.Forward)))
                                * (.5f * width);
                        var eye = center - Direction * (.5f * depth);
                        var vp = Matrix4x4.CreateLookTo(eye, Direction, Up) *
                            Matrix4x4.CreateOrthographic(width, width, 0, depth);
                        vp.M41 = MathF.Round(vp.M41 * (TileSize / 2)) / (TileSize / 2);
                        vp.M42 = MathF.Round(vp.M42 * (TileSize / 2)) / (TileSize / 2);
                        matrices[i] = vp;
                        scales[i] = -depth / width;
                    }
                    return true;
                }

                float near = canvas ? 1 : .05f;
                bool point = _kind == WallpaperLightKind.Point;
                if (!canvas && point) near = Math.Max(near, SourceSize);
                if (!(Radius > near)) return false;
                float fov = point ? PointProjectionFov : 2 * MathF.Acos(Outer);
                if (!(fov > 1e-4f && fov < MathF.PI)) return false;
                var projection = Matrix4x4.CreatePerspectiveFieldOfView(fov, 1, near, Math.Max(Radius, near + .01f));
                scales.Fill(-1 / projection.M43);
                if (!point)
                {
                    matrices[0] = Matrix4x4.CreateLookTo(Position, Direction, Up) * projection;
                    return true;
                }
                // Overlap the six faces so comparison taps stay inside their tile.
                for (int axis = 0; axis < 3; axis++)
                {
                    var forward = axis == 0 ? Vector3.UnitX : axis == 1 ? Vector3.UnitY : Vector3.UnitZ;
                    var up = axis == 1 ? Vector3.UnitZ : Vector3.UnitY;
                    matrices[axis * 2] = Matrix4x4.CreateLookTo(Position, forward, up) * projection;
                    matrices[axis * 2 + 1] = Matrix4x4.CreateLookTo(Position, -forward, axis == 1 ? -up : up) * projection;
                }
                return true;
            }
        }

        private sealed class ShadowAtlas(int slot, bool canvas) : IDisposable
        {
            internal readonly int Slot = slot;
            internal int FaceCapacity, CoverageCount;
            internal readonly ShadowLamp?[] Lamps = new ShadowLamp?[WallpaperMesh.MaxLights];
            internal readonly Matrix4x4[] Matrices = new Matrix4x4[MaxFaces];
            private readonly float[] _depthScales = new float[MaxFaces];
            internal readonly int[] Active = new int[WallpaperMesh.MaxLights];
            internal readonly ID3D12PipelineState?[] States = new ID3D12PipelineState?[2 * TransmissionOffset];
            internal ID3D12Resource? Depth, Constants, Layers;
            internal int LayerMask;
            internal int LayerTexels;
            internal CpuDescriptorHandle Dsv;
            private ID3D12DescriptorHeap? _heap, _clearHeap;
            private CpuDescriptorHandle _clearCpu;
            private GpuDescriptorHandle _clearGpu;
            private byte* _mapped;
            private const int ScaleOffset = MaxFaces * 64 + WallpaperMesh.MaxLights * sizeof(int);
            private const int AtlasOffset = ScaleOffset + 2 * 16;

            internal void Initialize(WallpaperSceneGpuEffect owner, ID3D12Device device, ID3D12RootSignature signature,
                bool translucent)
            {
                int columns = Math.Min(2, FaceCapacity), rows = (FaceCapacity + 1) / 2;
                int width = columns * TileSize, height = rows * TileSize;
                _heap = device.CreateDescriptorHeap(new(DescriptorHeapType.DepthStencilView, 1));
                Dsv = _heap.GetCPUDescriptorHandleForHeapStart();
                Depth = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                    ResourceDescription.Texture2D(Format.R32_Typeless, (uint)width, (uint)height, 1, 1, 1, 0,
                        ResourceFlags.AllowDepthStencil), ResourceStates.PixelShaderResource,
                    new ClearValue(Format.D32_Float, 1, 0));
                device.CreateDepthStencilView(Depth, new DepthStencilViewDescription
                {
                    Format = Format.D32_Float, ViewDimension = DepthStencilViewDimension.Texture2D
                }, Dsv);
                Constants = device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
                    ResourceDescription.Buffer(512), ResourceStates.GenericRead);
                _mapped = Constants.Map<byte>(0);
                *(int*)(_mapped + AtlasOffset) = width;
                *(int*)(_mapped + AtlasOffset + 4) = TileSize;
                var pipeline = new GraphicsPipelineStateDescription
                {
                    RootSignature = signature,
                    VertexShader = ShaderCompiler.Compile(WallpaperMeshShaderSource.Caster, "CasterVS", "vs_5_0"),
                    PixelShader = ShaderCompiler.Compile(WallpaperMeshShaderSource.Caster, "CasterPS", "ps_5_0"),
                    InputLayout = new InputLayoutDescription([
                        new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                        new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 40, 0),
                        new InputElementDescription("COLOR", 0, Format.R32G32B32A32_Float, 48, 0)]),
                    PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                    RenderTargetFormats = [],
                    DepthStencilFormat = Format.D32_Float,
                    SampleDescription = new(1, 0),
                    SampleMask = uint.MaxValue,
                    BlendState = BlendDescription.Opaque,
                    DepthStencilState = new()
                    {
                        DepthEnable = true, DepthWriteMask = DepthWriteMask.All,
                        DepthFunc = ComparisonFunction.LessEqual, StencilEnable = false
                    }
                };
                for (int cull = (int)CullMode.None; cull <= (int)CullMode.Back; cull++)
                {
                    pipeline.RasterizerState = new()
                    {
                        CullMode = (CullMode)cull, FillMode = FillMode.Solid, FrontCounterClockwise = true,
                        DepthClipEnable = true, DepthBias = 4, SlopeScaledDepthBias = 2
                    };
                    States[cull] = GpuPipelineCache.Create(device, pipeline, $"WallpaperScene/mesh-shadow-v3/{cull}");
                }
                int pixels = width * height;
                if (translucent)
                {
                    try
                    {
                        InitializeTransmission(owner, device, pixels, pipeline);
                    }
                    catch (SharpGenException error) when (OptionalShadowFailure(device, error))
                    {
                        DisposeTransmission();
                        AppLog.Caught(error, "Translucent shadow resources unavailable. Keeping opaque and cutout shadows.");
                    }
                }
                // Publish the depth SRV only once the atlas can be used.
                device.CreateShaderResourceView(Depth, new ShaderResourceViewDescription
                {
                    Format = Format.R32_Float,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Texture2D = new Texture2DShaderResourceView { MipLevels = 1 }
                }, owner._views.GetCPUDescriptorHandleForHeapStart() + Slot * owner._stride);
                // Every shadow receiver expects t7, including depth-only
                // scenes. Publish a null SRV if transmission was unavailable.
                var srv = owner._views.GetCPUDescriptorHandleForHeapStart() + (Slot + 1) * owner._stride;
                device.CreateShaderResourceView(Layers, new ShaderResourceViewDescription
                {
                    Format = Format.R32G32B32A32_UInt,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView { NumElements = (uint)pixels }
                }, srv);
            }

            private void InitializeTransmission(WallpaperSceneGpuEffect owner, ID3D12Device device, int pixels,
                GraphicsPipelineStateDescription pipeline)
            {
                // Keep the opaque depth buffer independent of translucent draw
                // order. The receiver rejects layers behind either surface.
                pipeline.DepthStencilState = new() { DepthEnable = false, DepthWriteMask = DepthWriteMask.Zero };
                pipeline.PixelShader = ShaderCompiler.Compile(WallpaperMeshShaderSource.Caster, "TranslucentCasterPS", "ps_5_0");
                for (int cull = (int)CullMode.None; cull <= (int)CullMode.Back; cull++)
                {
                    pipeline.RasterizerState = new()
                    {
                        CullMode = (CullMode)cull, FillMode = FillMode.Solid, FrontCounterClockwise = true,
                        DepthClipEnable = true
                    };
                    States[cull + TransmissionOffset] = GpuPipelineCache.Create(device, pipeline,
                        $"WallpaperScene/mesh-transmission-v2/{cull}");
                }
                // One packed uint per layer. Even a full six-face atlas adds
                // at most 6 MiB. No counter or per-fragment append storage.
                Layers = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                    ResourceDescription.Buffer((ulong)pixels * 16, ResourceFlags.AllowUnorderedAccess),
                    ResourceStates.PixelShaderResource);
                _clearHeap = device.CreateDescriptorHeap(new(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, 1));
                _clearCpu = _clearHeap.GetCPUDescriptorHandleForHeapStart();
                var visible = owner._views.GetCPUDescriptorHandleForHeapStart() + (Slot + 2) * owner._stride;
                _clearGpu = owner._views.GetGPUDescriptorHandleForHeapStart() + (Slot + 2) * owner._stride;
                var uav = new UnorderedAccessViewDescription
                {
                    Format = Format.R32_Typeless, ViewDimension = UnorderedAccessViewDimension.Buffer,
                    Buffer = new BufferUnorderedAccessView
                    {
                        NumElements = (uint)pixels * 4, Flags = BufferUnorderedAccessViewFlags.Raw
                    }
                };
                device.CreateUnorderedAccessView(Layers, null, uav, _clearCpu);
                device.CreateUnorderedAccessView(Layers, null, uav, visible);
                LayerTexels = pixels;
            }

            private void DisposeTransmission()
            {
                for (int i = TransmissionOffset; i < States.Length; i++)
                {
                    GpuGraphics.DisposeResource(States[i]);
                    States[i] = null;
                }
                GpuGraphics.DisposeResource(Layers);
                GpuGraphics.DisposeResource(_clearHeap);
                Layers = null;
                _clearHeap = null;
                LayerTexels = 0;
            }

            internal void BeginLayers(ID3D12GraphicsCommandList commands)
            {
                commands.ResourceBarrierTransition(Layers!, ResourceStates.PixelShaderResource, ResourceStates.UnorderedAccess);
                commands.ClearUnorderedAccessViewUint(_clearGpu, _clearCpu, Layers!, new(-1, -1, -1, -1));
                commands.ResourceBarrierUnorderedAccessView(Layers!);
                commands.SetGraphicsRootUnorderedAccessView(ShadowOutput, Layers!.GPUVirtualAddress);
            }

            internal void UpdateLight(int index, Vector3 position, Vector3 direction, in Matrix4x4 world,
                float outer, float radius, float size, Vector3 cascades, bool visible)
            {
                if (Lamps[index] is not { } lamp) return;
                lamp.Visible = visible;
                if (!visible) return;
                lamp.Position = position;
                lamp.Direction = direction;
                lamp.Up = LightUp(world, direction);
                lamp.Outer = outer;
                lamp.Radius = radius;
                lamp.SourceSize = size;
                lamp.Cascades = cascades;
            }

            internal bool Project(ShadowLamp lamp, int first, in WallpaperSceneCamera camera) =>
                lamp.Project(Matrices.AsSpan(first, lamp.Faces), _depthScales.AsSpan(first, lamp.Faces), camera, canvas);

            internal void Publish()
            {
                Matrices.AsSpan().CopyTo(new Span<Matrix4x4>(_mapped, MaxFaces));
                Active.AsSpan().CopyTo(new Span<int>(_mapped + MaxFaces * sizeof(Matrix4x4), WallpaperMesh.MaxLights));
                _depthScales.AsSpan().CopyTo(new Span<float>(_mapped + ScaleOffset, MaxFaces));
                *(int*)(_mapped + AtlasOffset + 8) = LayerMask;
            }

            public void Dispose()
            {
                if (_mapped != null)
                {
                    Constants!.Unmap(0);
                    _mapped = null;
                }
                DisposeTransmission();
                for (int i = 0; i < TransmissionOffset; i++) GpuGraphics.DisposeResource(States[i]);
                GpuGraphics.DisposeResource(Constants);
                GpuGraphics.DisposeResource(Depth);
                GpuGraphics.DisposeResource(_heap);
            }
        }

        // Preflight the same cached projections as Record, reserving room for
        // every ordinary draw, including unrelated objects and reflections.
        private double ReserveMainPixels(WallpaperSceneGpuEffect owner, ref double remaining, out double cookies)
        {
            cookies = 0;
            double receivers = 0;
            foreach (var draw in _draws)
            {
                if (draw.Uniforms != 0 || draw.Hidden) continue;
                if (draw.Sprite != null)
                {
                    if (Geometry.Charge(draw.Sprite.Pixels, ref remaining) == Admission.OverBudget)
                        return double.PositiveInfinity;
                    continue;
                }
                double start = remaining;
                ref readonly var camera = ref (draw.Perspective ? ref owner._overrideCamera : ref owner._sceneCamera);
                var matrix = draw.World * camera.ViewProjection;
                if (draw.Geometry.Admit(draw.Start, draw.Count, matrix, owner._size.Width, owner._size.Height,
                    ref draw.MainCoverage, ref remaining) == Admission.OverBudget) return double.PositiveInfinity;
                if (draw.Reflected)
                {
                    matrix = draw.World * (Matrix4x4.CreateScale(1, -1, 1) * camera.ViewProjection);
                    if (draw.Geometry.Admit(draw.Start, draw.Count, matrix, owner._size.Width, owner._size.Height,
                        ref draw.MirrorCoverage, ref remaining) == Admission.OverBudget) return double.PositiveInfinity;
                }
                if (draw.ReceiveShadows) receivers += start - remaining;
                if (draw.ReceiveCookies) cookies += start - remaining;
            }
            return receivers;
        }

        private bool PrepareShadows(ShadowAtlas? atlas, WallpaperSceneGpuEffect owner)
        {
            ShadowDraws = 0;
            ShadowBudgetSkips = _shadowLimitSkips;
            bool anyCaster = false, anyLight = false;
            if (atlas != null)
            {
                Array.Clear(atlas.Active);
                atlas.LayerMask = 0;
                foreach (var lamp in atlas.Lamps)
                    if (lamp is { Visible: true })
                    {
                        anyLight = true;
                        break;
                    }
            }
            if (anyLight)
            {
                foreach (var draw in _draws)
                {
                    if (draw.Hidden || draw.Shadow == ShadowMode.None) continue;
                    if (draw.ShadowInput != null)
                        draw.CastShadow = draw.ShadowInput.Read(owner._scripts, owner._seconds).X != 0;
                    anyCaster |= draw.CastShadow;
                }
            }
            int usedFaces = 0;
            int projectionIndices = WallpaperMesh.MaxIndices;
            // One depth and at most one uint4 read per tap. Charge the
            // entire layer clear once and all four atomic updates even on
            // pixels which leave the insertion network early.
            double remaining = _remaining;
            double cookies = 0;
            double receivers = anyCaster || _cookieReceivers && _activeCookies != 0
                ? ReserveMainPixels(owner, ref remaining, out cookies) : 0;
            double samples = MaxMeshSamples - _programSamples;
            double work = MaxMeshWork - _programWork;
            if (_cookieReceivers)
                ReserveCookies(double.IsFinite(receivers) ? cookies : double.PositiveInfinity, ref samples, ref work);
            if (atlas == null) return false;
            for (int i = 0; anyCaster && i < atlas.Lamps.Length; i++)
            {
                if (atlas.Lamps[i] is not { Visible: true } lamp) continue;
                bool volume = (VolumeMask & (1u << i)) != 0;
                if (!volume && receivers == 0) continue;
                if (lamp.Faces > atlas.FaceCapacity - usedFaces)
                {
                    ShadowBudgetSkips++;
                    continue;
                }
                // Only a complete, non-empty projection commits tiles. Keep
                // the shader lookup indexed by the original light slot.
                if (!atlas.Project(lamp, usedFaces, owner._sceneCamera)) continue;
                double available = remaining;
                if (9 * receivers > samples || 512 * receivers > work ||
                    !AdmitShadow(lamp, atlas.Matrices, usedFaces, ref available, ref projectionIndices, out double layers))
                {
                    ShadowBudgetSkips++;
                    continue;
                }
                double casters = remaining - available;
                if (casters == 0) continue;
                double clear = layers > 0 && atlas.LayerMask == 0 ? atlas.LayerTexels : 0;
                double cost = (layers > 0 ? 1024 : 512) * receivers + 32 * casters + 96 * layers + 4 * clear;
                double reads = (layers > 0 ? 18 : 9) * receivers + casters + 4 * layers + clear;
                if (volume)
                {
                    // A cascade edge may sample two tiles. Each tap reads the
                    // opaque atlas and optionally a packed transmission texel.
                    double taps = owner._volume!.ShadowSamples * (lamp.Faces == 3 ? 2 : 1);
                    reads += taps * (layers > 0 ? 2 : 1);
                    cost += taps * (layers > 0 ? 128 : 96);
                }
                if (cost > work || reads > samples)
                {
                    ShadowBudgetSkips++;
                    continue;
                }
                samples -= reads;
                work -= cost;
                _remaining -= casters;
                remaining = available;
                atlas.Active[i] = usedFaces + 1;
                if (layers > 0) atlas.LayerMask |= 1 << i;
                usedFaces += lamp.Faces;
            }
            atlas.Publish();
            return usedFaces != 0;
        }

        private void RecordShadows(WallpaperSceneGpuEffect owner, ID3D12GraphicsCommandList commands,
            CpuDescriptorHandle target, Vortice.RawRect canvas)
        {
            if (!PrepareShadows(_shadows, owner)) return;
            var atlas = _shadows!;

            commands.ResourceBarrierTransition(atlas.Depth!, ResourceStates.PixelShaderResource, ResourceStates.DepthWrite);
            commands.ClearDepthStencilView(atlas.Dsv, ClearFlags.Depth, 1, 0);
            commands.OMSetRenderTargets(ReadOnlySpan<CpuDescriptorHandle>.Empty, atlas.Dsv);
            commands.SetGraphicsRootSignature(_signature!);
            if (atlas.LayerMask != 0) atlas.BeginLayers(commands);
            commands.SetGraphicsRootConstantBufferView(0, _address);
            commands.SetGraphicsRootConstantBufferView(ShadowBuffer, atlas.Constants!.GPUVirtualAddress);
            commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            var views = owner._views.GetGPUDescriptorHandleForHeapStart();
            for (int i = 0; i < atlas.Active.Length; i++)
            {
                int first = atlas.Active[i] - 1;
                if (first < 0) continue;
                var lamp = atlas.Lamps[i]!;
                for (int local = 0; local < lamp.Faces; local++)
                {
                    int face = first + local;
                    int coverage = lamp.CoverageStart + local;
                    int x = (face & 1) * TileSize, y = (face >> 1) * TileSize;
                    commands.RSSetViewport(x, y, TileSize, TileSize, 0, 1);
                    commands.RSSetScissorRect(new Vortice.RawRect(x, y, x + TileSize, y + TileSize));
                    commands.SetGraphicsRoot32BitConstants(ShadowFace, 1, &face, 0);
                    foreach (var draw in _draws)
                    {
                        if (draw.Hidden || !draw.CastShadow || draw.Shadow == ShadowMode.None ||
                            draw.ShadowCoverage![coverage].Pixels == 0) continue;
                        CullMode cull = draw.Cull;
                        if (draw.Reverse && cull != CullMode.None)
                            cull = cull == CullMode.Back ? CullMode.Front : CullMode.Back;
                        int state = (int)cull + (draw.Shadow == ShadowMode.Translucent ? TransmissionOffset : 0);
                        commands.SetPipelineState(atlas.States[state]!);
                        commands.SetGraphicsRootConstantBufferView(1, draw.Constants);
                        commands.SetGraphicsRootDescriptorTable(2, views + owner._stride * draw.Slots[0]);
                        var vertices = draw.Geometry.Vertices;
                        var indices = draw.Geometry.Indices;
                        commands.IASetVertexBuffers(0, 1, &vertices);
                        commands.IASetIndexBuffer(&indices);
                        commands.DrawIndexedInstanced((uint)draw.Count, 1, (uint)draw.Start, 0, 0);
                        ShadowDraws++;
                    }
                }
            }
            commands.OMSetRenderTargets(target);
            commands.ResourceBarrierTransition(atlas.Depth!, ResourceStates.DepthWrite, ResourceStates.PixelShaderResource);
            if (atlas.LayerMask != 0)
                commands.ResourceBarrierTransition(atlas.Layers!, ResourceStates.UnorderedAccess, ResourceStates.PixelShaderResource);
            commands.RSSetViewport(0, 0, owner._size.Width, owner._size.Height, 0, 1);
            commands.RSSetScissorRect(canvas);
            commands.SetGraphicsRootSignature(owner._root);
            commands.SetPipelineState(owner._pipeline);
            commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        }

        // Never publish a partial cube, cascade set or list of occluders.
        private bool AdmitShadow(ShadowLamp lamp, Matrix4x4[] matrices, int first, ref double available,
            ref int projectionIndices, out double layers)
        {
            layers = 0;
            for (int local = 0; local < lamp.Faces; local++)
            {
                foreach (var draw in _draws)
                {
                    if (draw.Hidden || !draw.CastShadow || draw.Shadow == ShadowMode.None) continue;
                    ref var coverage = ref draw.ShadowCoverage![lamp.CoverageStart + local];
                    var transform = draw.World * matrices[first + local];
                    // Rejected lights can require fresh CPU triangle walks too.
                    // Bound those separately from the GPU submission budget.
                    if (coverage.Width == 0 || coverage.Transform != transform)
                    {
                        if (draw.Count > projectionIndices) return false;
                        projectionIndices -= draw.Count;
                    }
                    if (draw.Geometry.Admit(draw.Start, draw.Count, transform, TileSize, TileSize,
                        ref coverage, ref available) == Admission.OverBudget) return false;
                    if (draw.Shadow == ShadowMode.Translucent) layers += coverage.Pixels;
                }
            }
            return true;
        }
    }
}
