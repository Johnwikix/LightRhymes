using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private MeshRenderer? _meshes;
    internal int MeshDraws => _meshes?.Draws ?? 0;
    internal int MeshBudgetSkips => _meshes?.BudgetSkips ?? 0;
    internal int MeshPrograms => _meshes?.Programs ?? 0;
    internal int MeshProgramFallbacks => _meshes?.Fallbacks ?? 0;
    internal bool MeshCoverageExceeded => _meshes?.CoverageExceeded == true;
    internal int ShadowDraws => _meshes?.ShadowDraws ?? 0;
    internal int ShadowBudgetSkips => _meshes?.ShadowBudgetSkips ?? 0;
    internal int CookieBudgetSkips => _meshes?.CookieBudgetSkips ?? 0;

    private sealed partial class MeshRenderer : IDisposable
    {
        // Both the canvas and perspective camera can render mirrored objects.
        // Each b1 slice is independently addressable.
        // 73 camera vectors, 16 volume parameters and zero padding
        // for the coverage reset. Each view must stay 256-byte aligned.
        private const int CameraBytes = 1536;
        private const int CameraCount = 4;
        private const int ModelBytes = 256;
        private const int CookieStart = CameraBytes * CameraCount;
        private const int ModelStart = CookieStart + 512;
        private const int MapCount = 6;

        [Flags]
        private enum MeshFeatures : uint
        {
            Opaque = 1, Albedo = 2, Lit = 4, NormalMap = 8, NormalRG = 16, NormalBC = 32,
            Lightmap = 64, AlphaDetail = 128, Pbr = 256, MaskTint = 512, VertexColor = 1024,
            DoubleLighting = 2048, Chroma = 4096, MetallicMap = 8192, RoughMap = 16384,
            GlowMap = 32768, Rim = 65536, Reflection = 131072, ReflectionMap = 262144,
            Gradient = 524288, GrayGradient = 1048576, PigmentNoise = 2097152, LegacyPbr = 4194304
        }

        private struct Model
        {
            public Matrix4x4 World, NormalMatrix;
            public Vector4 Tint, Surface;
            public MeshFeatures Features;
            public uint AddressMask;
            public float DeterminantSign, Cutoff;
            public Vector4 Emissive, FrontTint, BackTint, Specular, RimScroll;
        }

        private readonly record struct PipelineKey(WallpaperMeshBlend Blend, bool Test, bool Write,
            CullMode Cull, bool Canvas, bool Shadows, bool Cookies);

        private sealed class Draw
        {
            internal required Geometry Geometry;
            internal required ID3D12PipelineState Pipeline;
            internal ID3D12PipelineState? Mirror;
            internal required int Order, Start, Count;
            internal required bool Perspective, Sort, Depth;
            internal bool Reflected, Reverse, Hidden;
            internal required ulong Constants;
            internal ulong Uniforms;
            internal int PixelCost, Samples;
            internal int ReflectionSlot;
            internal required Matrix4x4 World;
            internal required Vector3 Center;
            internal Coverage MainCoverage, MirrorCoverage;
            internal Coverage[]? ShadowCoverage;
            internal WallpaperSpatialInput? ShadowInput;
            internal bool CastShadow;
            internal ShadowMode Shadow;
            internal bool ReceiveShadows;
            internal bool ReceiveCookies;
            internal CullMode Cull;
            internal Billboard? Sprite;
            internal readonly int[] Slots = new int[MapCount];
        }

        private ID3D12RootSignature? _signature;
        private ID3D12Resource? _geometry, _upload, _constants;
        private readonly Dictionary<(PipelineKey Key, string? Vertex, string? Pixel), ID3D12PipelineState> _states = [];
        private byte* _mapped;
        private ulong _address;
        internal ulong CameraAddress(bool alternate) => _address + (alternate ? (ulong)CameraBytes : 0);
        private int _bytes, _next;
        private int[] _order = [];
        private Draw[] _draws = [];
        private int[] _queue = [];
        private float[] _distance = [];
        private bool _mirror;
        private double _remaining;
        internal int Draws { get; private set; }
        internal int BudgetSkips { get; private set; }

        internal void Initialize(WallpaperSceneGpuEffect owner, ID3D12Device device, WallpaperScene scene,
            Dictionary<WallpaperPixels, int> loaded, int emptySlot, int cookieSlot, CancellationToken cancellation)
        {
            if (sizeof(Model) != ModelBytes || sizeof(WallpaperMeshVertex) != 72 ||
                scene.Lights.Length > WallpaperMesh.MaxLights || scene.Meshes.Length > WallpaperMesh.MaxInstances)
                throw new InvalidDataException("Unsupported model layout.");
            owner._volume?.PrepareNullAtlas(owner, device);
            if (cookieSlot >= 0) PrepareCookies(owner, device, scene.Lights, loaded, cookieSlot, cancellation);
            if (scene.Meshes.Length == 0)
            {
                // Lit image-only scenes need the shared view and lamps, but no
                // mesh-specific descriptors, root signature, PSOs or staging.
                CreateConstants(device, scene, 0);
                return;
            }
            var buffers = new Dictionary<WallpaperGeometry, Geometry>(ReferenceEqualityComparer.Instance);
            int count = 0, billboards = 0;
            int vertices = 0, indices = 0, emitted = 0;
            long vertexWork = WallpaperMesh.MaxVertexWork;
            bool reflected = false, receiver = false;
            foreach (var mesh in scene.Meshes)
            {
                cancellation.ThrowIfCancellationRequested();
                if (mesh.Parts.Length > WallpaperMesh.MaxDraws - count) throw new InvalidDataException("Mesh draw count exceeded.");
                count += mesh.Parts.Length;
                if (mesh.OcclusionTestScale is float scale)
                {
                    if (!(scale > 0 && scale <= 10) || mesh.Reflected || scene.CameraTrack == null ||
                        mesh.Parts is not [{ IndexCount: 6, Material: { Program: null, DepthTest: false, DepthWrite: false } }] ||
                        ++billboards > WallpaperMesh.MaxBillboards)
                        throw new InvalidDataException("Invalid sprite geometry or material.");
                    emitted += 6;
                }
                if (count + billboards > WallpaperMesh.MaxDraws)
                    throw new InvalidDataException("Mesh draw count exceeded.");
                reflected |= mesh.Reflected;
                foreach (var part in mesh.Parts)
                {
                    if (part.Material.ReflectionSlot is < -1 or >= 4 || part.Material.Textures.Length > MapCount)
                        throw new InvalidDataException("Invalid number or index of model maps.");
                    receiver |= part.Material.ReflectionSlot >= 0;
                    if (part.IndexCount < 3 || part.IndexCount > WallpaperMesh.MaxIndices - emitted)
                        throw new InvalidDataException("Mesh triangle budget exceeded.");
                    emitted += part.IndexCount;
                    if (part.Material.Program is { } program)
                    {
                        vertexWork -= (long)part.IndexCount * program.VertexCost * (mesh.Reflected ? 2 : 1);
                        if (vertexWork < 0) throw new InvalidDataException("Model vertex work limit exceeded.");
                    }
                }
                if (buffers.ContainsKey(mesh.Geometry)) continue;
                if (mesh.Geometry.Vertices.Length > WallpaperMesh.MaxVertices - vertices ||
                    mesh.Geometry.Indices.Length > WallpaperMesh.MaxIndices - indices)
                    throw new InvalidDataException("Mesh buffer budget exceeded.");
                vertices += mesh.Geometry.Vertices.Length;
                indices += mesh.Geometry.Indices.Length;
                var buffer = new Geometry(mesh.Geometry, ref _bytes);
                buffers.Add(mesh.Geometry, buffer);
            }
            if (_bytes <= 0 || count == 0) throw new InvalidDataException("Missing mesh data.");
            _mirror = reflected && receiver;
            // MeshGuard's overflow proof includes one extra pass for every
            // reflected submesh. Keep this invariant even if import limits grow.
            if (emitted > 3 * (1 << 20)) throw new InvalidDataException("Mesh guard triangle limit exceeded.");
            if (_mirror)
            {
                owner._reflectionSlot = emptySlot + 1;
                owner._targetDevice = device;
            }

            _order = new int[scene.Layers.Length];
            for (int i = 0; i < _order.Length; i++) _order[i] = scene.Layers[i].SourceIndex;
            _draws = new Draw[count];
            _queue = new int[count];
            _distance = new float[count];
            _signature = CreateSignature(device);
            InitializeShadows(owner, device, scene, emptySlot + 2, count + billboards, emitted, vertexWork);
            _geometry = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                ResourceDescription.Buffer((ulong)_bytes), ResourceStates.CopyDest);
            _upload = device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
                ResourceDescription.Buffer((ulong)_bytes), ResourceStates.GenericRead);
            byte* staging = _upload.Map<byte>(0);
            try
            {
                foreach (var pair in buffers)
                {
                    cancellation.ThrowIfCancellationRequested();
                    pair.Value.Bind(pair.Key, staging, _geometry.GPUVirtualAddress);
                }
            }
            finally { _upload.Unmap(0); }

            CreateConstants(device, scene, count + billboards);
            if (billboards != 0) CreateQueries(owner, device, count, billboards, scene.Hdr);

            // Bind a valid null SRV even to unused samplers on entirely untextured models.
            var nullView = new ShaderResourceViewDescription
            {
                Format = Format.R8G8B8A8_UNorm,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1 }
            };
            device.CreateShaderResourceView(null, nullView,
                owner._views.GetCPUDescriptorHandleForHeapStart() + emptySlot * owner._stride);

            int next = 0;
            foreach (var mesh in scene.Meshes)
            {
                var instance = mesh.Pose != null || mesh.PerspectiveInput != null
                    ? new Instance(mesh.Pose, mesh.PerspectiveInput, mesh.World, mesh.Perspective) : null;
                foreach (var part in mesh.Parts)
                {
                    cancellation.ThrowIfCancellationRequested();
                    _draws[next] = Prepare(owner, device, loaded, buffers[mesh.Geometry], mesh,
                        part, ModelStart + next * ModelBytes, emptySlot, instance);
                    next++;
                }
            }
            if (Fallbacks > 0)
            {
                owner.NativeSubstitutions += Fallbacks;
                AppLog.Info($"Wallpaper model shader unavailable on this device. {Fallbacks} draws use base materials.");
            }
            // One stable ordering for the static graph. Per-frame changes only
            // reorder transparent ranges between these 2D and particle barriers.
            for (int i = 1; i < count; i++)
            {
                Draw value = _draws[i];
                int j = i;
                while (j > 0 && _draws[j - 1].Order > value.Order)
                {
                    _draws[j] = _draws[j - 1];
                    j--;
                }
                _draws[j] = value;
            }
        }

        private Draw Prepare(WallpaperSceneGpuEffect owner, ID3D12Device device,
            Dictionary<WallpaperPixels, int> loaded, Geometry geometry, WallpaperMesh mesh, WallpaperSubmesh part,
            int offset, int emptySlot, Instance? instance)
        {
            var m = part.Material;
            bool mirrored = mesh.World.GetDeterminant() < 0;
            CullMode cull = m.DoubleSided ? CullMode.None : mirrored ? CullMode.Front : CullMode.Back;
            PipelineKey key = new(m.Blend, m.DepthTest, m.DepthWrite, cull,
                owner._mixedDepth && (m.DepthTest || m.DepthWrite), _shadows != null && m.ShadowReceiver,
                _spotCookies && m.ProjectedLighting);
            if (key.Test || key.Write) owner.RequireDepth(device);
            var center = geometry.Center(part.IndexOffset, part.IndexCount);
            bool reflected = _mirror && mesh.Reflected && m.ReflectionSlot < 0;
            PipelineKey? mirror = reflected || mesh.Pose != null ? key with
            {
                Cull = cull == CullMode.None ? CullMode.None : mirrored ? CullMode.Back : CullMode.Front
            } : null;
            var programs = key.Shadows || key.Cookies
                ? PrepareReceiver(owner, device, ref key, mirror, m)
                : PrepareStates(owner, device, key, mirror, m);
            var draw = new Draw
            {
                Order = mesh.Order,
                Geometry = geometry,
                Pipeline = programs.Main,
                Mirror = programs.Mirror,
                Reflected = reflected,
                Uniforms = programs.Uniforms,
                PixelCost = m.Program?.PixelCost ?? 0,
                Samples = m.Program?.Samples ?? 0,
                ReflectionSlot = _mirror ? m.ReflectionSlot : -1,
                Start = part.IndexOffset,
                Count = part.IndexCount,
                World = mesh.World,
                Center = Vector3.Transform(center, mesh.World),
                Perspective = mesh.Perspective,
                Sort = m.Blend != WallpaperMeshBlend.Opaque,
                Depth = key.Test || key.Write,
                Hidden = mesh.InitiallyCollapsed,
                Cull = cull,
                ReceiveShadows = key.Shadows,
                ReceiveCookies = key.Cookies,
                ShadowInput = mesh.ShadowInput,
                CastShadow = mesh.CastShadow,
                ShadowCoverage = _shadows != null && mesh.MayCastShadow && CanProject(m)
                    ? new Coverage[_shadows.CoverageCount] : null,
                Constants = _address + (ulong)offset
            };
            _cookieReceivers |= key.Cookies;
            Array.Fill(draw.Slots, emptySlot);
            for (int i = 0; i < m.Textures.Length; i++)
            {
                if (m.Textures[i] is not { } pixels) continue;
                if (pixels.Stream != null || pixels.Atlas != null || pixels.StoredWidth != pixels.Width ||
                    pixels.StoredHeight != pixels.Height) throw new InvalidDataException("Expected a single model texture.");
                draw.Slots[i] = owner.Upload(device, loaded, pixels);
            }
            if (_mirror && m.ReflectionSlot is >= 0 and < MapCount)
            {
                draw.Slots[m.ReflectionSlot] = owner._reflectionSlot;
                if (m.Reflection && draw.Uniforms == 0) draw.Slots[3] = owner._reflectionSlot;
            }
            var model = PrepareModel(m, mesh.World, mirrored, mesh.InitiallyCollapsed);
            if (draw.ShadowCoverage != null) draw.Shadow = ProjectionMode(model);
            if (mesh.OcclusionTestScale is float scale)
                draw.Sprite = AddBillboard(scale);
            *(Model*)(_mapped + offset) = model;
            if (instance != null || m.Inputs.Length != 0 || draw.Sprite != null)
                (_changes ??= []).Add(new(instance, draw, model, m.Inputs, center, offset));
            return draw;
        }

        private Model PrepareModel(WallpaperMeshMaterial m, Matrix4x4 world, bool mirrored, bool collapsed)
        {
            // A collapsed draw starts hidden. Instance.Update must supply a
            // valid world and normal matrix before this draw can be submitted.
            Matrix4x4 inverse = default;
            if (!collapsed && !Matrix4x4.Invert(world, out inverse))
                throw new InvalidDataException("Invalid model matrix.");
            MeshFeatures features = 0;
            if (m.Blend == WallpaperMeshBlend.Opaque) features |= MeshFeatures.Opaque;
            if (m.Textures is [not null, ..]) features |= MeshFeatures.Albedo;
            if (m.Lighting) features |= MeshFeatures.Lit;
            if (m.NormalMap)
            {
                features |= MeshFeatures.NormalMap;
                if (m.NormalFormat == 8) features |= MeshFeatures.NormalRG;
                if (m.NormalFormat is >= 3 and <= 7 or 12) features |= MeshFeatures.NormalBC;
            }
            if (m.Lightmap) features |= MeshFeatures.Lightmap;
            if (m.DetailInAlpha) features |= MeshFeatures.AlphaDetail;
            if (m.Shader is "generic3" or "generic4" or "chroma4") features |= MeshFeatures.Pbr;
            if (m.Shader == "generic3") features |= MeshFeatures.LegacyPbr;
            if (m.Shader == "chroma4") features |= MeshFeatures.Chroma;
            if (m.TintMaskAlpha) features |= MeshFeatures.MaskTint;
            if (m.VertexColor) features |= MeshFeatures.VertexColor;
            if (m.DoubleSidedLighting) features |= MeshFeatures.DoubleLighting;
            if (m.MetallicMap) features |= MeshFeatures.MetallicMap;
            if (m.RoughnessMap) features |= MeshFeatures.RoughMap;
            if (m.EmissiveMap) features |= MeshFeatures.GlowMap;
            if (m.RimLighting) features |= MeshFeatures.Rim;
            if (_mirror && m.Reflection) features |= MeshFeatures.Reflection;
            if (m.ReflectionMap) features |= MeshFeatures.ReflectionMap;
            if (m.Program == null && m.Textures.Length > 4 && m.Textures[4] is { } gradient)
            {
                features |= MeshFeatures.Gradient;
                if (gradient.TextureFormat is 8 or 9) features |= MeshFeatures.GrayGradient;
            }
            if (m.Shader == "chroma4" && m.Textures.Length > 5 && m.Textures[5] != null)
                features |= MeshFeatures.PigmentNoise;

            return new()
            {
                World = world,
                NormalMatrix = Matrix4x4.Transpose(inverse),
                Tint = new(m.Color, m.Alpha),
                Surface = new(m.Metallic, m.Roughness, m.Light, m.Brightness),
                Features = features,
                AddressMask = m.ClampMask | (_mirror && m.ReflectionSlot >= 0 ? 1u << (8 + m.ReflectionSlot) : 0),
                DeterminantSign = mirrored ? -1 : 1,
                Cutoff = m.AlphaCutoff,
                Emissive = new(m.EmissiveColor, m.EmissiveBrightness),
                FrontTint = new(m.TintFront, m.TintExponent),
                BackTint = new(m.TintBack, m.TintPigmentation),
                Specular = new(m.SpecularTint, m.Reflectivity),
                RimScroll = new(m.RimAmount, m.RimExponent, m.UvScrollSpeed.X, m.UvScrollSpeed.Y)
            };
        }

        private static ID3D12RootSignature CreateSignature(ID3D12Device device)
        {
            return device.CreateRootSignature(new RootSignatureDescription1(
                RootSignatureFlags.AllowInputAssemblerInputLayout,
                [new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(0, 0), ShaderVisibility.All),
                 new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(1, 0), ShaderVisibility.All),
                 TextureRegister(0), TextureRegister(1), TextureRegister(2), TextureRegister(3),
                 TextureRegister(4), TextureRegister(8),
                 new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(2, 0), ShaderVisibility.All),
                 new RootParameter1(RootParameterType.UnorderedAccessView, new RootDescriptor1(0, 0), ShaderVisibility.Geometry),
                 new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(3, 0), ShaderVisibility.All),
                 TextureRegister(6),
                 new RootParameter1(new RootConstants(4, 0, 1), ShaderVisibility.Vertex),
                 TextureRegister(7),
                 new RootParameter1(RootParameterType.UnorderedAccessView, new RootDescriptor1(1, 0), ShaderVisibility.Pixel),
                 CookieBufferParameter(), CookieTableParameter()],
                [Sampler(0, TextureAddressMode.Clamp), Sampler(1, TextureAddressMode.Wrap)]));

            static StaticSamplerDescription Sampler(uint register, TextureAddressMode mode) =>
                new(register, Filter.MinMagMipLinear, mode, mode, mode, 0, 0, ComparisonFunction.Never,
                    StaticBorderColor.TransparentBlack, 0, float.MaxValue, ShaderVisibility.Pixel, 0);
        }

        private ID3D12PipelineState State(ID3D12Device device, PipelineKey key, ShaderPair? pair = null)
        {
            var identity = (key, pair?.Vertex.Key, pair?.Pixel.Key);
            if (_states.TryGetValue(identity, out var state)) return state;
            var pipeline = new GraphicsPipelineStateDescription
            {
                RootSignature = _signature,
                VertexShader = pair?.Vertex.Bytecode ?? ShaderCompiler.Compile(WallpaperMeshShaderSource.Code, "MeshVS", "vs_5_0"),
                PixelShader = pair?.Pixel.Bytecode ?? ShaderCompiler.Compile(
                    WallpaperMeshShaderSource.Surface(key.Canvas, key.Shadows, key.Cookies),
                    key.Canvas ? "CanvasMeshPS" : "MeshPS", key.Cookies ? "ps_5_1" : "ps_5_0"),
                GeometryShader = pair == null ? default : ShaderCompiler.Compile(WallpaperMeshShaderSource.Guard, "MeshGuard", "gs_6_0"),
                InputLayout = new InputLayoutDescription([
                    new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                    new InputElementDescription("NORMAL", 0, Format.R32G32B32_Float, 12, 0),
                    new InputElementDescription("TANGENT", 0, Format.R32G32B32A32_Float, 24, 0),
                    new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 40, 0),
                    new InputElementDescription("COLOR", 0, Format.R32G32B32A32_Float, 48, 0),
                    new InputElementDescription("TEXCOORD", 1, Format.R32G32_Float, 64, 0)]),
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [Format.R16G16B16A16_Float],
                DepthStencilFormat = key.Test || key.Write ? Format.D32_Float : Format.Unknown,
                SampleDescription = new(1, 0),
                SampleMask = uint.MaxValue,
                BlendState = key.Blend switch
                {
                    WallpaperMeshBlend.Opaque => BlendDescription.Opaque,
                    WallpaperMeshBlend.Alpha => new(Blend.One, Blend.InverseSourceAlpha, Blend.One, Blend.InverseSourceAlpha),
                    WallpaperMeshBlend.Additive => new(Blend.One, Blend.One, Blend.Zero, Blend.One),
                    _ => throw new InvalidDataException("Unrecognized model blend mode.")
                },
                RasterizerState = new()
                {
                    CullMode = key.Cull, FillMode = FillMode.Solid, FrontCounterClockwise = true, DepthClipEnable = true
                },
                DepthStencilState = new()
                {
                    DepthEnable = key.Test || key.Write,
                    DepthWriteMask = key.Write ? DepthWriteMask.All : DepthWriteMask.Zero,
                    DepthFunc = key.Test ? ComparisonFunction.LessEqual : ComparisonFunction.Always,
                    StencilEnable = false
                }
            };
            // Third-party programs have scene-local PSOs. Neither their source
            // nor any driver blob derived from them enters the persistent cache.
            state = pair != null ? device.CreateGraphicsPipelineState(pipeline) :
                GpuPipelineCache.Create(device, pipeline,
                    $"WallpaperScene/mesh-v10/{(int)key.Blend}/{key.Test}/{key.Write}/{(int)key.Cull}/{key.Canvas}/{key.Shadows}/{key.Cookies}");
            _states.Add(identity, state);
            return state;
        }

        private void CreateConstants(ID3D12Device device, WallpaperScene scene, int count)
        {
            _uniformOffset = ModelStart + count * ModelBytes;
            _constants = device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
                ResourceDescription.Buffer((ulong)(_uniformOffset + count * ShaderCompiler.DialectUniformSize)),
                ResourceStates.GenericRead);
            _address = _constants.GPUVirtualAddress;
            _mapped = _constants.Map<byte>(0);
            new Span<byte>(_mapped, ModelStart).Clear();
            for (int view = 0; view < CameraCount; view++)
            {
                Vector4* data = (Vector4*)(_mapped + view * CameraBytes);
                data[6] = new(scene.AmbientColor, scene.Hdr ? 1 : 0);
                data[7] = new(scene.SkyLightColor, scene.Lights.Length);
            }
            for (int i = 0; i < scene.Lights.Length; i++)
            {
                var source = scene.Lights[i];
                // The uploader owns the texture from this point on. Retain
                // only runtime inputs when a lamp must be evaluated again.
                if (source.Pose != null || source.Inputs.Length != 0 || source.ShadowInput != null)
                    (_lights ??= []).Add((i, source.Cookie == null ? source : source with { Cookie = null }));
                UpdateLight(i, source, null, 0);
            }
        }

        private void SetCamera(int index, in Matrix4x4 projection, Vector3 eye, float canvasDistance,
            float seconds, float delta, int width, int height)
        {
            Vector4* data = (Vector4*)(_mapped + index * CameraBytes);
            *(Matrix4x4*)data = projection;
            data[4] = new(eye, seconds);
            data[5] = new(width, height, 1f / width, 1f / height);
            data[72] = new(BitConverter.UInt32BitsToSingle(_coverageLimit), delta, CoverageScale, canvasDistance);
        }

        internal void Resize(int width, int height)
        {
            ResetQueries();
            if (!_mirror) return;
            foreach (var draw in _draws)
            {
                if (draw.ReflectionSlot < 0 || draw.Uniforms == 0) continue;
                var uniforms = (Vector4*)(_mapped + (draw.Uniforms - _address));
                uniforms[ResolutionStart + draw.ReflectionSlot] = new(width, height, width, height);
            }
        }

        internal void Upload(ID3D12GraphicsCommandList commands)
        {
            if (_geometry == null) return;
            commands.CopyBufferRegion(_geometry!, 0, _upload!, 0, (ulong)_bytes);
            commands.ResourceBarrierTransition(_geometry!, ResourceStates.CopyDest, ResourceStates.GenericRead);
        }

        internal void BeginFrame(WallpaperSceneGpuEffect owner, ID3D12GraphicsCommandList commands,
            CpuDescriptorHandle target, ID3D12Resource? sceneColor, Vortice.RawRect canvas)
        {
            _next = 0;
            Draws = 0;
            BudgetSkips = 0;
            int width = owner._size.Width, height = owner._size.Height;
            _remaining = Math.Min((double)width * height * MaxScreens, MaxMeshPixels);
            float seconds = (float)(owner._seconds % (5 * 86400));
            ref readonly var view = ref owner._sceneCamera;
            ref readonly var alternate = ref owner._overrideCamera;
            UpdateSceneInputs(owner._scripts, owner._seconds, view);
            BeginCoverage(commands, width, height, view.ViewProjection);
            SetCamera(0, view.ViewProjection, view.CameraPosition, view.CanvasDistance,
                seconds, owner._frameTime, width, height);
            SetCamera(1, alternate.ViewProjection, alternate.CameraPosition, alternate.CanvasDistance,
                seconds, owner._frameTime, width, height);
            if (_shadows != null || _cookieReceivers) RecordShadows(owner, commands, target, canvas);
            if (!_mirror) return;

            // The legacy planar reflection is a separate draw of only the marked
            // objects. Reuse scene color/depth before any ordinary pass has begun.
            var eye = view.CameraPosition;
            eye.Y = -eye.Y;
            var reflection = Matrix4x4.CreateScale(1, -1, 1);
            var matrix = reflection * view.ViewProjection;
            var alternateMatrix = reflection * alternate.ViewProjection;
            SetCamera(2, matrix, eye, view.CanvasDistance, seconds, owner._frameTime, width, height);
            SetCamera(3, alternateMatrix, Vector3.Transform(alternate.CameraPosition, reflection),
                alternate.CanvasDistance, seconds, owner._frameTime, width, height);
            Record(owner, commands, target, _draws.Length, true, matrix, alternateMatrix);
            owner.CopySceneColor(commands, sceneColor, reflection: true);
            owner.ClearCanvas(commands, target, canvas);
            if (owner._sceneDepth != null) commands.ClearDepthStencilView(owner._dsv, ClearFlags.Depth, 1, 0);
        }

        internal void BeforeLayer(WallpaperSceneGpuEffect owner, ID3D12GraphicsCommandList commands,
            CpuDescriptorHandle target, int layer, int dynamicOrder = int.MaxValue)
        {
            if (_draws.Length == 0) return;
            var scripts = owner._order == null ? null : owner._scripts;
            int order = layer < 0 ? dynamicOrder : scripts?.LayerOrderAt(_order[layer]) ?? _order[layer];
            int end = _next;
            // Dynamic image insertions can change the order numbers, while
            // model declarations retain their validated relative ordering.
            while (end < _draws.Length)
            {
                int index = _draws[end].Order;
                if ((scripts?.LayerOrderAt(index) ?? index) >= order) break;
                end++;
            }
            if (end == _next) return;
            Record(owner, commands, target, end, false, default, default);
            _next = end;
        }

        private void Record(WallpaperSceneGpuEffect owner, ID3D12GraphicsCommandList commands,
            CpuDescriptorHandle target, int end, bool mirror, in Matrix4x4 reflected, in Matrix4x4 alternate)
        {
            int count = 0;
            int firstSortable = 0;
            // Depth-disabled draws are authored composites and keep their exact
            // relative order. Within each depth-aware region, write solid faces
            // first and blend transparent surfaces from far to near.
            for (int i = _next; i < end; i++)
            {
                var draw = _draws[i];
                if (draw.Hidden || mirror && !draw.Reflected) continue;
                ref readonly var camera = ref (draw.Perspective ? ref owner._overrideCamera : ref owner._sceneCamera);
                var vp = mirror ? (draw.Perspective ? alternate : reflected) : camera.ViewProjection;
                ref var coverage = ref (mirror ? ref draw.MirrorCoverage : ref draw.MainCoverage);
                var admitted = draw.Sprite != null ? Geometry.Charge(draw.Sprite.Pixels, ref _remaining) :
                    draw.Uniforms != 0 ? Admission.Visible :
                    draw.Geometry.Admit(draw.Start, draw.Count, draw.World * vp, owner._size.Width, owner._size.Height,
                        ref coverage, ref _remaining);
                if (admitted == Admission.Outside) continue;
                if (admitted == Admission.OverBudget)
                {
                    BudgetSkips++;
                    continue;
                }

                float depth = float.PositiveInfinity;
                if (draw.Sort && draw.Depth)
                {
                    // Transparent centers share the same signed distance from
                    // the canvas even when the two eyes have different offsets.
                    var center = draw.Center;
                    if (mirror) center.Y = -center.Y;
                    var origin = camera.CameraPosition + camera.Forward * camera.CanvasDistance;
                    depth = Vector3.Dot(camera.Forward, center - origin);
                }
                int index = count++;
                if (!draw.Depth) firstSortable = count;
                while (index > firstSortable && depth > _distance[index - 1])
                {
                    _distance[index] = _distance[index - 1];
                    _queue[index] = _queue[index - 1];
                    index--;
                }
                _distance[index] = depth;
                _queue[index] = i;
            }
            if (count == 0) return;
            var views = owner._views.GetGPUDescriptorHandleForHeapStart();
            commands.SetGraphicsRootSignature(_signature!);
            if (_cookieReceivers) BindCookies(commands, views, owner._stride, ShadowOutput + 1);
            if (_shadows != null)
            {
                commands.SetGraphicsRootConstantBufferView(ShadowBuffer, _shadows.Constants!.GPUVirtualAddress);
                commands.SetGraphicsRootDescriptorTable(ShadowTexture, views + owner._stride * _shadows.Slot);
                commands.SetGraphicsRootDescriptorTable(ShadowLayers, views + owner._stride * (_shadows.Slot + 1));
            }
            commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            bool depthBound = false;
            for (int i = 0; i < count; i++)
            {
                var draw = _draws[_queue[i]];
                if (depthBound != draw.Depth)
                {
                    depthBound = draw.Depth;
                    if (depthBound) commands.OMSetRenderTargets(target, owner._dsv);
                    else commands.OMSetRenderTargets(target);
                }
                commands.SetPipelineState((mirror ^ draw.Reverse) ? draw.Mirror! : draw.Pipeline);
                int view = (mirror ? 2 : 0) + (draw.Perspective ? 1 : 0);
                commands.SetGraphicsRootConstantBufferView(0, _address + (ulong)(view * CameraBytes));
                commands.SetGraphicsRootConstantBufferView(1, draw.Constants);
                if (draw.Uniforms != 0)
                {
                    commands.SetGraphicsRootConstantBufferView(2 + MapCount, draw.Uniforms);
                    commands.SetGraphicsRootUnorderedAccessView(3 + MapCount, _coverage!.GPUVirtualAddress);
                }
                for (int slot = 0; slot < MapCount; slot++)
                    commands.SetGraphicsRootDescriptorTable((uint)slot + 2, views + owner._stride * draw.Slots[slot]);
                var vertices = draw.Geometry.Vertices;
                var indices = draw.Geometry.Indices;
                commands.IASetVertexBuffers(0, 1, &vertices);
                commands.IASetIndexBuffer(&indices);
                if (draw.Sprite == null || draw.Sprite.Visibility > 0)
                {
                    commands.DrawIndexedInstanced((uint)draw.Count, 1, (uint)draw.Start, 0, 0);
                    if (!mirror) Draws++;
                }
                if (draw.Sprite != null)
                {
                    QueryBillboard(commands, owner._dsv, draw, draw.Sprite);
                    commands.OMSetRenderTargets(target);
                }
            }
            if (depthBound) commands.OMSetRenderTargets(target);
            commands.SetGraphicsRootSignature(owner._root);
            commands.SetPipelineState(owner._pipeline);
            commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        }

        internal void ReleaseUpload()
        {
            GpuGraphics.DisposeResource(_upload);
            _upload = null;
        }

        public void Dispose()
        {
            if (_mapped != null)
            {
                _constants!.Unmap(0);
                _mapped = null;
            }
            ReleaseUpload();
            DisposeCoverage();
            DisposeQueries();
            _shadows?.Dispose();
            _shadows = null;
            GpuGraphics.DisposeResource(_constants);
            GpuGraphics.DisposeResource(_geometry);
            GpuGraphics.DisposeResource(_signature);
            foreach (var state in _states.Values) GpuGraphics.DisposeResource(state);
            _states.Clear();
            _draws = [];
            _lights = null;
            _changes = null;
        }
    }
}

