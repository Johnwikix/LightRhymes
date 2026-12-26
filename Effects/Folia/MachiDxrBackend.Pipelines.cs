using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using SharpGen.Runtime;
using Vortice.Direct3D12;
using Vortice.DXGI;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Folia;

internal sealed unsafe partial class MachiDxrBackend
{
    internal static int[] PriorityInlinePasses(string? sceneId, MachiDenoisingMode denoising, int samplesPerPixel,
        bool superResolution, bool nvidiaAdapter)
    {
        var passes = new List<int>(12);
        void Add(int pass)
        {
            if (!passes.Contains(pass)) passes.Add(pass);
        }

        Add(0);
        Add(MachiDxrShaders.ResetOpticalPass);
        bool community = sceneId?.StartsWith("community.", StringComparison.Ordinal) == true;
        bool land = sceneId != "cruise";
        bool hasAlpha = sceneId is "kowloon" or FoliaMachi.CyberpunkSceneId;
        // The ID cannot tell us whether a community mesh contains glazing or
        // alpha-tested panels. Prepare both choices before recording its first frame.
        if (community) Add(MachiDxrShaders.FogPass);
        Add(land ? MachiDxrShaders.PaneFogPass : MachiDxrShaders.FogPass);
        if (land && !hasAlpha) Add(MachiDxrShaders.CachedFogPass);
        if (land && !community && sceneId != FoliaMachi.CyberpunkSceneId)
        {
            Add(MachiDxrShaders.PaneBeamFogPass);
            if (!hasAlpha) Add(MachiDxrShaders.CachedBeamFogPass);
        }

        bool useRr = denoising == MachiDenoisingMode.RayReconstruction && nvidiaAdapter;
        if (community)
        {
            // A failed RR dispatch can retrace the same frame with NRD, and SR
            // can fall back to native size. Do not wait for PSO creation there.
            Add(MachiDxrShaders.SolidPass);
            Add(MachiDxrShaders.OpticalPass);
            if (denoising != MachiDenoisingMode.None && samplesPerPixel <= 3)
                Add(MachiDxrShaders.ResampledPass);
        }
        if (samplesPerPixel == 1)
        {
            if (useRr)
            {
                var withDisks = MachiDxrShaders.RayReconstructionPasses(land, hasAlpha, noDisks: false);
                var withoutDisks = MachiDxrShaders.RayReconstructionPasses(land, hasAlpha, noDisks: true);
                Add(withDisks.Solid);
                Add(withDisks.Optical);
                if (!land) Add(withDisks.Ocean);
                Add(withoutDisks.Solid);
                Add(withoutDisks.Optical);
                if (!land) Add(withoutDisks.Ocean);
                if (community)
                {
                    var alpha = MachiDxrShaders.RayReconstructionPasses(land, hasAlpha: true, noDisks: false);
                    var alphaNoDisks = MachiDxrShaders.RayReconstructionPasses(land, hasAlpha: true, noDisks: true);
                    Add(alpha.Solid);
                    Add(alpha.Optical);
                    Add(alphaNoDisks.Solid);
                    Add(alphaNoDisks.Optical);
                }
            }
            if (denoising == MachiDenoisingMode.None)
            {
                if (superResolution)
                {
                    var withDisks = MachiDxrShaders.RawSrPasses(land, noDisks: false);
                    var withoutDisks = MachiDxrShaders.RawSrPasses(land, noDisks: true);
                    Add(withDisks.Solid);
                    Add(withDisks.Optical);
                    if (!land) Add(withDisks.Ocean);
                    Add(withoutDisks.Solid);
                    Add(withoutDisks.Optical);
                    if (!land) Add(withoutDisks.Ocean);
                }
                else
                {
                    Add(MachiDxrShaders.SolidPass);
                    Add(MachiDxrShaders.OpticalPass);
                    if (!land) Add(MachiDxrShaders.OceanPass);
                }
            }
            else if (!useRr || community && superResolution)
            {
                if (superResolution)
                {
                    var withDisks = MachiDxrShaders.NrdSrPasses(land, hasAlpha, noDisks: false, resample: true);
                    var withoutDisks = MachiDxrShaders.NrdSrPasses(land, hasAlpha, noDisks: true, resample: true);
                    if (community)
                    {
                        var alpha = MachiDxrShaders.NrdSrPasses(land, hasAlpha: true, noDisks: false, resample: true);
                        Add(alpha.Solid);
                        Add(alpha.Optical);
                    }
                    Add(withDisks.Solid);
                    Add(withDisks.Optical);
                    if (!land) Add(withDisks.Ocean);
                    Add(withoutDisks.Solid);
                    Add(withoutDisks.Optical);
                    if (!land) Add(withoutDisks.Ocean);
                }
                else
                {
                    Add(MachiDxrShaders.ResampledPass);
                    Add(MachiDxrShaders.SolidPass);
                    Add(MachiDxrShaders.OpticalPass);
                    if (!land) Add(MachiDxrShaders.OceanPass);
                }
            }
        }
        else
        {
            Add(MachiDxrShaders.SolidPass);
            Add(MachiDxrShaders.OpticalPass);
            if (!land) Add(MachiDxrShaders.OceanPass);
            if (!useRr && denoising != MachiDenoisingMode.None && samplesPerPixel <= 3)
                Add(MachiDxrShaders.ResampledPass);
        }
        return passes.ToArray();
    }

    private static string TracePipelineKey(string pass, int index, bool community, bool sharc) =>
        $"Machi/Trace/root-v29/materials-v4/sharc-{sharc}/{(community ? "point-lights-v1" : "area-lights-v3")}/optical-queue-v2/triangle-info-v4/beam-fog-v1/reflection-sky-v2/{pass}/{index}";

    private static bool IsUnsupportedDriverError(SharpGenException error) =>
        error.HResult is unchecked((int)0x80070057) or unchecked((int)0x80004001) or unchecked((int)0x887A0004);

    internal static ID3D12RootSignature CreateTraceRootSignature(ID3D12Device device) =>
        device.CreateRootSignature(new RootSignatureDescription1(RootSignatureFlags.None,
            [
                Root(RootParameterType.ConstantBufferView, 0),
                Root(RootParameterType.ShaderResourceView, 0),
                Root(RootParameterType.ShaderResourceView, 1),
                Root(RootParameterType.ShaderResourceView, 2),
                Table(DescriptorRangeType.UnorderedAccessView, TraceOutputs, 0),
                Table(DescriptorRangeType.ShaderResourceView, 2, 3),
                Root(RootParameterType.ShaderResourceView, 5),
                Root(RootParameterType.ShaderResourceView, 6),
                Root(RootParameterType.ShaderResourceView, 7),
                Root(RootParameterType.ShaderResourceView, 8),
                Root(RootParameterType.UnorderedAccessView, TraceOutputs),
                Root(RootParameterType.UnorderedAccessView, TraceOutputs + 1),
                Root(RootParameterType.UnorderedAccessView, TraceOutputs + 2),
                Table(DescriptorRangeType.ShaderResourceView, 2, 9),
                Root(RootParameterType.ShaderResourceView, 11),
                Table(DescriptorRangeType.ShaderResourceView, 1, 12),
                Root(RootParameterType.UnorderedAccessView, 40),
                Root(RootParameterType.UnorderedAccessView, 41),
                Root(RootParameterType.UnorderedAccessView, 42)
            ],
            [new StaticSamplerDescription(0, Filter.MinMagMipLinear, TextureAddressMode.Clamp, TextureAddressMode.Clamp,
                TextureAddressMode.Clamp, 0, 1, ComparisonFunction.Never, StaticBorderColor.TransparentBlack,
                0, float.MaxValue, ShaderVisibility.All, 0),
             new StaticSamplerDescription(1, Filter.Anisotropic, TextureAddressMode.Wrap, TextureAddressMode.Wrap,
                TextureAddressMode.Clamp, 0, 8, ComparisonFunction.Never, StaticBorderColor.TransparentBlack,
                0, float.MaxValue, ShaderVisibility.All, 0),
             new StaticSamplerDescription(2, Filter.MinMagMipLinear, TextureAddressMode.Wrap, TextureAddressMode.Clamp,
                TextureAddressMode.Clamp, 0, 1, ComparisonFunction.Never, StaticBorderColor.TransparentBlack,
                0, float.MaxValue, ShaderVisibility.All, 0)]));

    private static bool CanUseSharc(ID3D12Device device) =>
        device.CheckHighestShaderModel(ShaderModel.Model6_6) >= ShaderModel.Model6_6 &&
        device.CheckFeatureSupport<FeatureDataD3D12Options1>(Vortice.Direct3D12.Feature.Options1).Int64ShaderOps &&
        device.CheckFeatureSupport<FeatureDataD3D12Options4>(Vortice.Direct3D12.Feature.Options4).Native16BitShaderOpsSupported;

    private static RootParameter1 Root(RootParameterType type, uint register) =>
        new(type, new RootDescriptor1(register, 0), ShaderVisibility.All);

    internal static Task BeginStartupWarmup(ID3D12Device device, in MachiStartupHint hint, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return Task.CompletedTask;
        ID3D12Device5? dev5 = null;
        try
        {
            var options = device.CheckFeatureSupport<FeatureDataD3D12Options5>(Vortice.Direct3D12.Feature.Options5);
            if (options.RaytracingTier < RaytracingTier.Tier1_0 ||
                device.CheckHighestShaderModel(ShaderModel.Model6_3) < ShaderModel.Model6_3)
                return Task.CompletedTask;

            uint vendorId;
            using (var factory = DXGI.CreateDXGIFactory2<IDXGIFactory4>(false))
            using (var adapter = factory.EnumAdapterByLuid<IDXGIAdapter1>(
                Unsafe.BitCast<long, Vortice.Luid>(device.AdapterLuid)))
            {
                var description = adapter.Description1;
                if ((description.Flags & AdapterFlags.Software) != 0) return Task.CompletedTask;
                vendorId = description.VendorId;
            }

            Task accelTask = MachiAccelerationWarmup.Begin(device);
            dev5 = device.QueryInterfaceOrNull<ID3D12Device5>();
            if (dev5 == null) return accelTask;
            bool inlineSupported = options.RaytracingTier >= RaytracingTier.Tier1_1 &&
                dev5.CheckHighestShaderModel(ShaderModel.Model6_5) >= ShaderModel.Model6_5;
            long cacheGeneration = GpuPipelineCache.Generation;
            var startupHint = hint;
            var ownedDevice = dev5;
            dev5 = null;
            Task psoTask = Task.Run(() => RunStartupWarmup(ownedDevice, startupHint, vendorId, inlineSupported, cacheGeneration, cancellationToken),
                CancellationToken.None);
            return accelTask.IsCompleted ? psoTask : Task.WhenAll(accelTask, psoTask);
        }
        catch (Exception error)
        {
            AppLog.Caught(error, "Machi startup warmup could not start.");
            return Task.CompletedTask;
        }
        finally
        {
            dev5?.Dispose();
        }
    }

    private static void RunStartupWarmup(ID3D12Device5 device, MachiStartupHint hint, uint vendorId,
        bool inlineSupported, long cacheGeneration, CancellationToken cancellationToken)
    {
        try
        {
            using (device)
            {
                if (cancellationToken.IsCancellationRequested || GpuPipelineCache.Generation != cacheGeneration) return;
                using var traceRoot = inlineSupported ? CreateTraceRootSignature(device) : null;
                using var resolveRoot = CreateResolveRootSignature(device);
                using var oceanRoot = hint.SceneId == "cruise" ? CreateOceanRootSignature(device) : null;
                using var stageRoot = Rayscape.RayscapeGpuEffect.CreateStageRootSignature(device, out string stageLayoutKey);
                var work = new List<Action>(16);
                if (inlineSupported && traceRoot != null)
                {
                    bool community = hint.SceneId.StartsWith("community.", StringComparison.Ordinal);
                    var denoising = Rayscape.RayscapeGpuEffect.ResolveMachiDenoising(hint.Denoiser);
                    bool supportsSharc = CanUseSharc(device);
                    int[] passes = PriorityInlinePasses(
                        hint.SceneId, denoising, hint.SamplesPerPixel, hint.SuperResolution, vendorId == 0x10DE);
                    foreach (int index in passes)
                    {
                        int passIndex = index;
                        bool sharc = supportsSharc && MachiDxrShaders.QueriesSharc(index);
                        work.Add(() =>
                        {
                            try
                            {
                                if (GpuPipelineCache.Generation != cacheGeneration) return;
                                string pass = MachiDxrShaders.InlinePasses[passIndex].Entry;
                                using var pso = GpuPipelineCache.CreateBackgroundCompute(device,
                                    new ComputePipelineStateDescription
                                    {
                                        RootSignature = traceRoot,
                                        ComputeShader = ShaderCompiler.Compile(MachiDxrShaders.InlineSource(passIndex, community, sharc), pass, sharc ? "cs_6_6" : "cs_6_5")
                                    }, TracePipelineKey(pass, passIndex, community, sharc), cacheGeneration);
                            }
                            catch (SharpGenException error) when (IsUnsupportedDriverError(error))
                            {
                                AppLog.Caught(error);
                            }
                        });
                    }
                }

                string resolveSource = MachiDxrShaders.Resolve;
                foreach (string entry in new[] { "Resolve", "ResolveRaw", "ResolveScale", "BuildReflectionSky", "FilterReflectionSky" })
                {
                    string resolveEntry = entry;
                    work.Add(() =>
                    {
                        if (GpuPipelineCache.Generation != cacheGeneration) return;
                        using var pso = GpuPipelineCache.CreateBackgroundCompute(device,
                            new ComputePipelineStateDescription
                            {
                                RootSignature = resolveRoot,
                                ComputeShader = ShaderCompiler.Compile(resolveSource, resolveEntry, "cs_6_0")
                            }, ResolvePipelineKeyPrefix + resolveEntry, cacheGeneration);
                    });
                }

                if (oceanRoot != null)
                {
                    work.Add(() =>
                    {
                        if (GpuPipelineCache.Generation != cacheGeneration) return;
                        using var pso = GpuPipelineCache.CreateBackgroundCompute(device,
                            new ComputePipelineStateDescription
                            {
                                RootSignature = oceanRoot,
                                ComputeShader = ShaderCompiler.Compile(FoliaShaderLibrary.Load("MachiOcean"), "Displace", "cs_6_0")
                            }, OceanPipelineKey, cacheGeneration);
                    });
                }

                work.Add(() => Rayscape.RayscapeGpuEffect.WarmupGraphicsPipelines(
                    device, stageRoot, stageLayoutKey, hint, inlineSupported, cacheGeneration));

                if (hint.Bloom)
                {
                    work.Add(() =>
                    {
                        if (GpuPipelineCache.Generation != cacheGeneration) return;
                        using var _ = new FoliaBloom.Pipelines(device, cacheGeneration);
                    });
                }

                Parallel.ForEach(work, new ParallelOptions { MaxDegreeOfParallelism = 4 }, action =>
                {
                    if (cancellationToken.IsCancellationRequested || GpuPipelineCache.Generation != cacheGeneration) return;
                    try { action(); }
                    catch (Exception error) { AppLog.Caught(error, "Machi startup warmup item failed."); }
                });
            }
        }
        catch (Exception error)
        {
            AppLog.Caught(error, "Machi startup warmup failed.");
        }
    }

    // Immutable for a D3D12 device. Scene geometry, attachments and vendor contexts stay in the backend.
    internal sealed class TracePipeline : IDisposable
    {
        private readonly object _stateGate = new();
        private readonly List<IDisposable> _owned = [];
        internal readonly ID3D12RootSignature TraceRoot;
        internal readonly ID3D12StateObject? Trace;
        private readonly ID3D12PipelineState?[]? _inlinePasses;
        private ID3D12Device5? _inlineDevice;
        private readonly long _cacheGeneration;
        private readonly bool _community;
        private CancellationTokenSource? _backgroundCancel;
        private bool _disposed;
        internal readonly DispatchRaysDescription Dispatch;
        internal readonly DispatchRaysDescription FogDispatch;
        internal readonly DispatchRaysDescription BeamFogDispatch;
        internal bool UsesInlineTraversal => _inlinePasses != null;
        internal bool SupportsSharc => UsesInlineTraversal && ResolveSharc != null;
        internal readonly ID3D12PipelineState? ClearSharc, UpdateSharc, ResolveSharc;

        private ID3D12PipelineState CreateSharcPass(ID3D12Device5 device, string entry)
        {
            bool community = _community && entry == "UpdateSharc";
            string source = MachiDxrShaders.SharcUpdateSource(community);
            return Keep(GpuPipelineCache.CreateBackgroundCompute(device,
                new ComputePipelineStateDescription
                {
                    RootSignature = TraceRoot,
                    ComputeShader = ShaderCompiler.Compile(source, entry, "cs_6_6")
                }, TracePipelineKey(entry, -1, community, true), _cacheGeneration));
        }

        internal TracePipeline(ID3D12Device5 device, long? cacheGeneration = null, int[]? priorityPasses = null,
            bool community = false)
        {
            _community = community;
            _cacheGeneration = cacheGeneration ?? GpuPipelineCache.Generation;
            try
            {
                TraceRoot = Keep(CreateTraceRootSignature(device));
                var options = device.CheckFeatureSupport<FeatureDataD3D12Options5>(Vortice.Direct3D12.Feature.Options5);
                if (options.RaytracingTier >= RaytracingTier.Tier1_1 &&
                    device.CheckHighestShaderModel(ShaderModel.Model6_5) >= ShaderModel.Model6_5)
                {
                    if (CanUseSharc(device))
                    {
                        try
                        {
                            ClearSharc = CreateSharcPass(device, "ClearSharc");
                            UpdateSharc = CreateSharcPass(device, "UpdateSharc");
                            ResolveSharc = CreateSharcPass(device, "ResolveSharc");
                        }
                        catch (Exception error) when (error is SharpGenException or InvalidOperationException)
                        {
                            AppLog.Caught(error, "SHaRC unavailable, using ordinary path tracing");
                        }
                    }
                    _inlinePasses = TryCreateInlinePasses(device, _cacheGeneration, priorityPasses);
                    if (_inlinePasses == null && ResolveSharc != null)
                    {
                        // A driver may support the grid passes but reject 64-bit atomics in a tracing shader.
                        ResolveSharc = null;
                        _inlinePasses = TryCreateInlinePasses(device, _cacheGeneration, priorityPasses);
                    }
                    if (_inlinePasses != null)
                    {
                        _inlineDevice = device.QueryInterface<ID3D12Device5>();
                        StartRemainingInlinePasses(device);
                        return;
                    }
                }
                string source = community ? MachiDxrShaders.CommunityTrace : MachiDxrShaders.Trace;
                Trace = Keep(CreateStateObject(device, ShaderCompiler.Compile(source, "", "lib_6_3")));
                var shaderTable = Keep(device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
                        ResourceDescription.Buffer(320), ResourceStates.GenericRead));
                using (var properties = Trace.QueryInterface<ID3D12StateObjectProperties>())
                {
                    byte* table = shaderTable.Map<byte>(0);
                    try
                    {
                        new Span<byte>(table, 320).Clear();
                        CopyIdentifier(properties, "RayGen", table);
                        CopyIdentifier(properties, "Miss", table + 64);
                        CopyIdentifier(properties, "MachiTriangles", table + 128);
                        CopyIdentifier(properties, "FogRayGen", table + 192);
                        CopyIdentifier(properties, "BeamFogRayGen", table + 256);
                    }
                    finally { shaderTable.Unmap(0); }
                }
                ulong address = shaderTable.GPUVirtualAddress;
                Dispatch = new DispatchRaysDescription
                {
                    RayGenerationShaderRecord = new(address, 32),
                    MissShaderTable = new(address + 64, 32, 32),
                    HitGroupTable = new(address + 128, 32, 32),
                    Depth = 1
                };
                var fog = Dispatch;
                fog.RayGenerationShaderRecord = new(address + 192, 32);
                FogDispatch = fog;
                var beamFog = Dispatch;
                beamFog.RayGenerationShaderRecord = new(address + 256, 32);
                BeamFogDispatch = beamFog;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal ID3D12PipelineState GetInlinePass(int index)
        {
            var ready = Volatile.Read(ref _inlinePasses![index]);
            return ready ?? EnsureInlinePass(index);
        }

        private ID3D12PipelineState EnsureInlinePass(int index)
        {
            ID3D12Device5 device;
            ID3D12RootSignature root;
            lock (_stateGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_inlinePasses![index] is { } existing) return existing;
                device = _inlineDevice!.QueryInterface<ID3D12Device5>();
                try { root = TraceRoot.QueryInterface<ID3D12RootSignature>(); }
                catch
                {
                    device.Dispose();
                    throw;
                }
            }
            ID3D12PipelineState pipeline;
            int resolved;
            using (device)
            using (root)
            {
                (pipeline, resolved) = BuildInlinePassWithFallback(device, root, index, _cacheGeneration)
                    ?? throw new InvalidOperationException($"Machi inline shader pass {index} could not be created.");
            }
            lock (_stateGate)
            {
                if (_disposed)
                {
                    pipeline.Dispose();
                    throw new ObjectDisposedException(nameof(TracePipeline));
                }
                if (_inlinePasses![resolved] is { } existing)
                {
                    pipeline.Dispose();
                    if (_inlinePasses[index] == null)
                        Volatile.Write(ref _inlinePasses[index], existing);
                    return existing;
                }
                _owned.Add(pipeline);
                Volatile.Write(ref _inlinePasses[resolved], pipeline);
                if (resolved != index && _inlinePasses[index] == null)
                    Volatile.Write(ref _inlinePasses[index], pipeline);
                return pipeline;
            }
        }

        private ID3D12PipelineState CreateInlinePass(ID3D12Device5 device, ID3D12RootSignature root,
            int index, long cacheGeneration)
        {
            string pass = MachiDxrShaders.InlinePasses[index].Entry;
            bool sharc = ResolveSharc != null && MachiDxrShaders.QueriesSharc(index);
            var description = new ComputePipelineStateDescription
            {
                RootSignature = root,
                ComputeShader = ShaderCompiler.Compile(MachiDxrShaders.InlineSource(index, _community, sharc), pass, sharc ? "cs_6_6" : "cs_6_5")
            };
            return GpuPipelineCache.CreateBackgroundCompute(device, description, TracePipelineKey(pass, index, _community, sharc), cacheGeneration);
        }

        private (ID3D12PipelineState Pipeline, int Resolved)? BuildInlinePassWithFallback(
            ID3D12Device5 device, ID3D12RootSignature root, int startIndex, long cacheGeneration)
        {
            int current = startIndex;
            while (true)
            {
                string pass = MachiDxrShaders.InlinePasses[current].Entry;
                int fallback = MachiDxrShaders.FallbackPass(current);
                try
                {
                    return (CreateInlinePass(device, root, current, cacheGeneration), current);
                }
                catch (SharpGenException error) when (IsUnsupportedDriverError(error))
                {
                    if (fallback == current)
                    {
                        AppLog.Caught(error);
                        return null;
                    }
                    AppLog.Caught(error, "Using the general shader for " + pass);
                    current = fallback;
                }
            }
        }

        private ID3D12PipelineState?[]? TryCreateInlinePasses(ID3D12Device5 device, long cacheGeneration, int[]? priorityPasses)
        {
            int total = MachiDxrShaders.InlinePasses.Length;
            var passes = new ID3D12PipelineState?[total];
            var created = new ID3D12PipelineState?[total];
            int[] targets = priorityPasses is { Length: > 0 } ? priorityPasses : Enumerable.Range(0, total).ToArray();
            bool complete = false;
            try
            {
                // On a bytecode cache miss each pass starts a DXC process.
                // Bound peak memory independently of the number of variants.
                var options = new ParallelOptions { MaxDegreeOfParallelism = 4 };
                Parallel.ForEach(targets, options, i =>
                {
                    if (Volatile.Read(ref created[i]) != null) return;
                    try
                    {
                        var built = CreateInlinePass(device, TraceRoot, i, cacheGeneration);
                        if (Interlocked.CompareExchange(ref created[i], built, null) != null)
                            built.Dispose();
                    }
                    catch (SharpGenException error) when (MachiDxrShaders.FallbackPass(i) != i && IsUnsupportedDriverError(error))
                    {
                        AppLog.Caught(error, "Using the general shader for " + MachiDxrShaders.InlinePasses[i].Entry);
                    }
                });
                // Resolve fallbacks synchronously after parallel compilation to avoid slot races.
                foreach (int i in targets)
                {
                    if (created[i] != null)
                    {
                        passes[i] = created[i];
                        continue;
                    }
                    int fallback = MachiDxrShaders.FallbackPass(i);
                    while (true)
                    {
                        if (created[fallback] != null)
                        {
                            passes[fallback] ??= created[fallback];
                            passes[i] = created[fallback];
                            break;
                        }
                        int nextFallback = MachiDxrShaders.FallbackPass(fallback);
                        try
                        {
                            var built = CreateInlinePass(device, TraceRoot, fallback, cacheGeneration);
                            created[fallback] = built;
                            passes[fallback] = built;
                            passes[i] = built;
                            break;
                        }
                        catch (SharpGenException error) when (nextFallback != fallback && IsUnsupportedDriverError(error))
                        {
                            AppLog.Caught(error, "Using the general shader for " + MachiDxrShaders.InlinePasses[fallback].Entry);
                            fallback = nextFallback;
                        }
                    }
                }
                // Only own the PSOs that were actually created, before aliasing fallbacks.
                foreach (var pass in created)
                    if (pass != null) _owned.Add(pass);
                complete = true;
                return passes;
            }
            catch (SharpGenException error) when (IsUnsupportedDriverError(error))
            {
                AppLog.Caught(error);
                return null;
            }
            catch (AggregateException error) when (error.Flatten().InnerExceptions.All(static e =>
                e is SharpGenException sharp && IsUnsupportedDriverError(sharp)))
            {
                AppLog.Caught(error);
                return null;
            }
            finally
            {
                // Parallel.ForEach joins every worker even when only some PSOs succeeded.
                if (!complete)
                    foreach (var pass in created) pass?.Dispose();
            }
        }

        private void StartRemainingInlinePasses(ID3D12Device5 device)
        {
            var remaining = new List<int>(_inlinePasses!.Length);
            for (int i = 0; i < _inlinePasses.Length; i++)
                if (_inlinePasses[i] == null) remaining.Add(i);
            if (remaining.Count == 0) return;

            ID3D12Device5? bgDevice = null;
            ID3D12RootSignature? bgRoot = null;
            CancellationTokenSource? cts = null;
            try
            {
                bgDevice = device.QueryInterface<ID3D12Device5>();
                bgRoot = TraceRoot.QueryInterface<ID3D12RootSignature>();
                cts = new CancellationTokenSource();
                lock (_stateGate)
                {
                    if (_disposed) return;
                    _backgroundCancel = cts;
                }
                var ownedDevice = bgDevice;
                var ownedRoot = bgRoot;
                var ownedCts = cts;
                _ = Task.Run(() =>
                {
                    try
                    {
                        var options = new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ownedCts.Token };
                        Parallel.ForEach(remaining, options, i =>
                        {
                            ownedCts.Token.ThrowIfCancellationRequested();
                            lock (_stateGate)
                            {
                                if (_disposed || _inlinePasses![i] != null) return;
                            }
                            var built = BuildInlinePassWithFallback(ownedDevice, ownedRoot, i, _cacheGeneration);
                            if (built is not { } result) return;
                            lock (_stateGate)
                            {
                                if (_disposed || ownedCts.IsCancellationRequested)
                                {
                                    result.Pipeline.Dispose();
                                    return;
                                }
                                if (_inlinePasses![result.Resolved] is { } existing)
                                {
                                    result.Pipeline.Dispose();
                                    if (_inlinePasses[i] == null)
                                        Volatile.Write(ref _inlinePasses[i], existing);
                                    return;
                                }
                                _owned.Add(result.Pipeline);
                                Volatile.Write(ref _inlinePasses[result.Resolved], result.Pipeline);
                                if (result.Resolved != i && _inlinePasses[i] == null)
                                    Volatile.Write(ref _inlinePasses[i], result.Pipeline);
                            }
                        });
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception error) { AppLog.Caught(error, "Background Machi inline pass preparation failed."); }
                    finally
                    {
                        lock (_stateGate)
                        {
                            if (ReferenceEquals(_backgroundCancel, ownedCts))
                                _backgroundCancel = null;
                        }
                        ownedCts.Dispose();
                        ownedRoot.Dispose();
                        ownedDevice.Dispose();
                    }
                });
                // Transfer ownership only once scheduling succeeds.
                bgDevice = null;
                bgRoot = null;
                cts = null;
            }
            catch (Exception error)
            {
                AppLog.Caught(error, "Could not start background Machi inline pass preparation.");
                lock (_stateGate)
                {
                    if (ReferenceEquals(_backgroundCancel, cts))
                        _backgroundCancel = null;
                }
            }
            finally
            {
                cts?.Dispose();
                bgRoot?.Dispose();
                bgDevice?.Dispose();
            }
        }

        private ID3D12StateObject CreateStateObject(ID3D12Device5 device, byte[] library) =>
            device.CreateStateObject<ID3D12StateObject>(new StateObjectDescription(StateObjectType.RaytracingPipeline,
            [
                new(new DxilLibraryDescription(library, [new("RayGen"), new("FogRayGen"), new("BeamFogRayGen"), new("Miss"), new("ClosestHit"), new("AnyHit")])),
                new(new HitGroupDescription("MachiTriangles", HitGroupType.Triangles,
                    anyHitShaderImport: "AnyHit", closestHitShaderImport: "ClosestHit")),
                new(new GlobalRootSignature(TraceRoot)),
                new(new RaytracingPipelineConfig(1)),
                new(new RaytracingShaderConfig(20, 8))
            ]));

        private T Keep<T>(T item) where T : IDisposable
        {
            _owned.Add(item);
            return item;
        }

        public void Dispose()
        {
            lock (_stateGate)
            {
                if (_disposed) return;
                _disposed = true;
                var cts = _backgroundCancel;
                _backgroundCancel = null;
                cts?.Cancel();
                for (int i = _owned.Count - 1; i >= 0; i--)
                    GpuGraphics.DisposeResource(_owned[i]);
                _owned.Clear();
                GpuGraphics.DisposeResource(_inlineDevice);
                _inlineDevice = null;
            }
        }

        private static void CopyIdentifier(ID3D12StateObjectProperties properties, string name, byte* target)
        {
            nint identifier = properties.GetShaderIdentifier(name);
            if (identifier == 0) throw new InvalidOperationException("Machi ray tracing shader export is missing.");
            NativeMemory.Copy((void*)identifier, target, 32);
        }
    }

    private static RootParameter1 Table(DescriptorRangeType type, uint count, uint register) =>
        new(new RootDescriptorTable1(new DescriptorRange1(type, count, register)), ShaderVisibility.All);
}
