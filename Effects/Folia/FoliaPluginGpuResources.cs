using System;
using System.Numerics;
using System.Threading;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service.FoliaPlugins;

namespace WinExSpectrumTest.Effects.Folia;

/// <summary>Immutable per-plugin compiled shaders and staged static textures created off-thread and committed on the render thread.</summary>
internal sealed class FoliaPluginGpuPackage : IDisposable
{
    private int _disposed;

    internal string ContentHash { get; }
    internal ID3D12PipelineState? BgPso { get; set; }
    internal ID3D12PipelineState? PostPso { get; set; }
    internal readonly ID3D12Resource?[] UserTextures = new ID3D12Resource?[4];
    internal readonly ID3D12Resource?[] UserUploads = new ID3D12Resource?[4];
    internal readonly bool[] UserPending = new bool[4];
    internal readonly int[] UserWidths = new int[4];
    internal readonly int[] UserHeights = new int[4];
    internal readonly Format[] UserFormats = new Format[4];

    internal bool HasBackgroundShader => BgPso is not null;
    internal bool HasPostShader => PostPso is not null;

    internal FoliaPluginGpuPackage(string contentHash)
    {
        ContentHash = contentHash;
    }

    internal void UploadPendingTextures(ID3D12GraphicsCommandList commands)
    {
        for (int i = 0; i < 4; i++)
        {
            if (!UserPending[i] || UserTextures[i] is null || UserUploads[i] is null) continue;
            uint pitch = (uint)((UserWidths[i] * 4 + 255) & ~255);
            commands.CopyTextureRegion(new TextureCopyLocation(UserTextures[i]!, 0), 0, 0, 0,
                new TextureCopyLocation(UserUploads[i]!, new PlacedSubresourceFootPrint
                {
                    Footprint = new SubresourceFootPrint(UserFormats[i], (uint)UserWidths[i], (uint)UserHeights[i], 1, pitch)
                }), null);
            commands.ResourceBarrierTransition(UserTextures[i]!, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
            UserPending[i] = false;
        }
    }

    internal void ReleaseCompletedUploads()
    {
        for (int i = 0; i < 4; i++)
        {
            if (!UserPending[i] && UserUploads[i] is not null)
            {
                GpuGraphics.DisposeResource(UserUploads[i]);
                UserUploads[i] = null;
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        GpuGraphics.DisposeResource(BgPso);
        GpuGraphics.DisposeResource(PostPso);
        BgPso = null;
        PostPso = null;
        for (int i = 0; i < 4; i++)
        {
            GpuGraphics.DisposeResource(UserTextures[i]);
            GpuGraphics.DisposeResource(UserUploads[i]);
            UserTextures[i] = null;
            UserUploads[i] = null;
            UserPending[i] = false;
        }
    }
}

/// <summary>Isolated D3D12 root signature, 16-entry SRV heap, scratch target, and PSO cache for community plugin shaders.
/// Never modifies FoliaGpuEffect's built-in _root or 36-slot _srv heap.</summary>
internal sealed unsafe class FoliaPluginGpuResources : IDisposable
{
    private const int FrameBufferBytes = 1024; // 46 float4 = 736B, aligned to 256B -> 1024B
    private const int AudioBufferBytes = 2304; // 133 float4 = 2128B, aligned to 256B -> 2304B

    private readonly ID3D12Device _device;
    private readonly long _pipelineGeneration;
    private readonly int _srvStride;
    private readonly int _rtvStride;
    private readonly ID3D12RootSignature _root;
    private readonly string _rootLayoutKey;
    private readonly ID3D12DescriptorHeap _srvHeap; // 16 descriptors: table 0 (t0..t7) + table 1 (t0..t7)
    private readonly ID3D12DescriptorHeap _rtvHeap;
    private readonly ID3D12Resource _frameCb;
    private readonly ID3D12Resource _audioCb;
    private readonly Vector4* _frameMapped;
    private readonly Vector4* _audioMapped;
    private readonly byte[] _fullscreenVs;

    private ID3D12Resource? _scratch;
    private int _width, _height;
    private FoliaPluginGpuPackage? _activePackage;
    private volatile string _activeContentHash = "";
    private bool _disposed;

    internal string ActiveContentHash => _activeContentHash;
    internal bool HasBackgroundShader => _activePackage is { HasBackgroundShader: true };
    internal bool HasPostShader => _activePackage is { HasPostShader: true };

    internal FoliaPluginGpuResources(ID3D12Device device, long pipelineGeneration)
    {
        _device = device;
        _pipelineGeneration = pipelineGeneration;
        _srvStride = (int)device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
        _rtvStride = (int)device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);

        _srvHeap = device.CreateDescriptorHeap(new(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, 16, DescriptorHeapFlags.ShaderVisible));
        _rtvHeap = device.CreateDescriptorHeap(new(DescriptorHeapType.RenderTargetView, 1));
        _frameCb = device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
            ResourceDescription.Buffer(FrameBufferBytes), ResourceStates.GenericRead);
        _audioCb = device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
            ResourceDescription.Buffer(AudioBufferBytes), ResourceStates.GenericRead);
        _frameMapped = _frameCb.Map<Vector4>(0);
        _audioMapped = _audioCb.Map<Vector4>(0);

        _fullscreenVs = ShaderCompiler.Compile(FoliaShaderLibrary.Load("PluginFullscreen"), "VS", "vs_5_0");

        _root = GpuPipelineCache.CreateRootSignature(device, new RootSignatureDescription1(RootSignatureFlags.None,
            [
                new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(0, 0), ShaderVisibility.Pixel),
                new RootParameter1(new RootDescriptorTable1([new DescriptorRange1(DescriptorRangeType.ShaderResourceView, 8, 0)]), ShaderVisibility.Pixel),
                new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(1, 0), ShaderVisibility.Pixel)
            ],
            [
                new StaticSamplerDescription(0, Filter.MinMagMipLinear, TextureAddressMode.Clamp, TextureAddressMode.Clamp, TextureAddressMode.Clamp, 0, 0, ComparisonFunction.Never, StaticBorderColor.TransparentBlack, 0, float.MaxValue, ShaderVisibility.Pixel, 0),
                new StaticSamplerDescription(1, Filter.MinMagMipLinear, TextureAddressMode.Wrap, TextureAddressMode.Wrap, TextureAddressMode.Wrap, 0, 0, ComparisonFunction.Never, StaticBorderColor.TransparentBlack, 0, float.MaxValue, ShaderVisibility.Pixel, 0),
                new StaticSamplerDescription(2, Filter.MinMagMipPoint, TextureAddressMode.Clamp, TextureAddressMode.Clamp, TextureAddressMode.Clamp, 0, 0, ComparisonFunction.Never, StaticBorderColor.TransparentBlack, 0, float.MaxValue, ShaderVisibility.Pixel, 0),
                new StaticSamplerDescription(3, Filter.MinMagMipPoint, TextureAddressMode.Wrap, TextureAddressMode.Wrap, TextureAddressMode.Wrap, 0, 0, ComparisonFunction.Never, StaticBorderColor.TransparentBlack, 0, float.MaxValue, ShaderVisibility.Pixel, 0)
            ]), out _rootLayoutKey);
    }

    /// <summary>Creates an isolated package of compiled shaders and staged static textures off-thread. Never mutates or disposes the active package.</summary>
    internal FoliaPluginGpuPackage? CreatePackage(
        FoliaPluginDefinition plugin,
        System.Collections.Generic.IReadOnlyList<FoliaPluginDecodedTexture?>? decodedTextures,
        CancellationToken token)
    {
        if (plugin.BackgroundShader == null && plugin.PostShader == null && plugin.Textures.Count == 0)
            return null;

        var package = new FoliaPluginGpuPackage(plugin.ContentHash);
        try
        {
            if (plugin.BackgroundShader is { } bg)
            {
                byte[] ps = ShaderCompiler.CompilePluginPixelShader(bg, isPostPass: false, token);
                package.BgPso = CreatePso(ps, $"{bg.SourceCompileHash}/bg");
            }
            if (plugin.PostShader is { } post)
            {
                byte[] ps = ShaderCompiler.CompilePluginPixelShader(post, isPostPass: true, token);
                package.PostPso = CreatePso(ps, $"{post.SourceCompileHash}/post");
            }
            for (int i = 0; i < plugin.Textures.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var tex = plugin.Textures[i];
                if ((uint)tex.Slot >= 4u)
                    throw new System.IO.InvalidDataException($"Plugin texture slot {tex.Slot} is out of range (0..3).");
                var decoded = decodedTextures != null && i < decodedTextures.Count ? decodedTextures[i] : tex.Decoded;
                if (decoded is null)
                    throw new System.IO.InvalidDataException($"Plugin texture '{tex.RelativePath}' failed to decode.");
                StageTexture(package, tex.Slot, decoded,
                    tex.ColorSpace == FoliaPluginTextureColorSpace.Linear ? Format.R8G8B8A8_UNorm : Format.R8G8B8A8_UNorm_SRgb);
            }
            return package;
        }
        catch
        {
            package.Dispose();
            throw;
        }
    }

    /// <summary>Commits a prepared package on the render thread after the preceding-frame GPU fence (or during Dispose).</summary>
    internal void SetActivePackage(FoliaPluginGpuPackage? next)
    {
        var previous = _activePackage;
        if (ReferenceEquals(previous, next)) return;
        _activePackage = next;
        _activeContentHash = next?.ContentHash ?? "";
        previous?.Dispose();
    }

    private ID3D12PipelineState CreatePso(byte[] psBytecode, string key)
    {
        var desc = new GraphicsPipelineStateDescription
        {
            RootSignature = _root,
            VertexShader = _fullscreenVs,
            PixelShader = psBytecode,
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RenderTargetFormats = [Format.R16G16B16A16_Float],
            SampleDescription = new(1, 0),
            SampleMask = uint.MaxValue,
            BlendState = BlendDescription.Opaque,
            RasterizerState = new() { CullMode = CullMode.None, FillMode = FillMode.Solid },
            DepthStencilState = new() { DepthEnable = false, StencilEnable = false }
        };
        return GpuPipelineCache.CreateBackgroundGraphics(_device, desc, $"FoliaPlugin/{_rootLayoutKey}/v2/{key}", _pipelineGeneration);
    }

    private void StageTexture(FoliaPluginGpuPackage package, int slot, FoliaPluginDecodedTexture decoded, Format format)
    {
        int rowBytes = decoded.Width * 4;
        uint pitch = (uint)((rowBytes + 255) & ~255);
        ID3D12Resource? upload = null;
        ID3D12Resource? tex = null;
        try
        {
            upload = _device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
                ResourceDescription.Buffer(pitch * (ulong)decoded.Height), ResourceStates.GenericRead);
            byte* mapped = upload.Map<byte>(0);
            try
            {
                for (int y = 0; y < decoded.Height; y++)
                    decoded.Pixels.AsSpan(y * rowBytes, rowBytes).CopyTo(new Span<byte>(mapped + y * pitch, rowBytes));
            }
            finally
            {
                upload.Unmap(0);
            }
            tex = _device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
                ResourceDescription.Texture2D(format, (uint)decoded.Width, (uint)decoded.Height, 1, 1), ResourceStates.CopyDest);
            package.UserUploads[slot] = upload;
            package.UserTextures[slot] = tex;
            package.UserWidths[slot] = decoded.Width;
            package.UserHeights[slot] = decoded.Height;
            package.UserFormats[slot] = format;
            package.UserPending[slot] = true;
            upload = null;
            tex = null;
        }
        finally
        {
            GpuGraphics.DisposeResource(upload);
            GpuGraphics.DisposeResource(tex);
        }
    }

    internal void Resize(int width, int height)
    {
        if (width == _width && height == _height && _scratch != null) return;
        _width = Math.Max(1, width);
        _height = Math.Max(1, height);
        GpuGraphics.DisposeResource(_scratch);
        _scratch = _device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            ResourceDescription.Texture2D(Format.R16G16B16A16_Float, (uint)_width, (uint)_height, 1, 1, 1, 0, ResourceFlags.AllowRenderTarget),
            ResourceStates.PixelShaderResource, new ClearValue(Format.R16G16B16A16_Float, new Color4(0, 0, 0, 1)));
        _device.CreateRenderTargetView(_scratch, null, _rtvHeap.GetCPUDescriptorHandleForHeapStart());
    }

    internal void ReleaseCompletedUploads() => _activePackage?.ReleaseCompletedUploads();

    private static float SrgbToLinear(float c)
    {
        float v = MathF.Max(c, 0f);
        return v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
    }

    internal void UpdateConstants(
        in Vector4 size,
        in Vector4 time,
        in Vector4 flags,
        in Vector4 media,
        ReadOnlySpan<Vector4> palette,
        ReadOnlySpan<Vector4> parameters,
        ReadOnlySpan<float> bands,
        ReadOnlySpan<float> features)
    {
        _frameMapped[0] = size;
        _frameMapped[1] = time;
        _frameMapped[2] = flags;
        _frameMapped[3] = media;
        for (int i = 0; i < 10; i++)
        {
            if (i < palette.Length)
            {
                var p = palette[i];
                _frameMapped[4 + i] = new Vector4(SrgbToLinear(p.X), SrgbToLinear(p.Y), SrgbToLinear(p.Z), p.W);
            }
            else
            {
                _frameMapped[4 + i] = Vector4.Zero;
            }
        }
        for (int i = 0; i < 32; i++)
            _frameMapped[14 + i] = i < parameters.Length ? parameters[i] : Vector4.Zero;

        float* ab = (float*)_audioMapped;
        int nb = Math.Min(bands.Length, 512);
        if (nb > 0) bands[..nb].CopyTo(new Span<float>(ab, 512));
        if (nb < 512) new Span<float>(ab + nb, 512 - nb).Clear();

        float* af = ab + 512;
        int nf = Math.Min(features.Length, 18);
        if (nf > 0) features[..nf].CopyTo(new Span<float>(af, 20));
        if (nf < 20) new Span<float>(af + nf, 20 - nf).Clear();
    }

    internal void RecordBackgroundPass(
        ID3D12GraphicsCommandList commands,
        ID3D12Resource stageTex,
        CpuDescriptorHandle stageRtv,
        ID3D12Resource coverTex,
        ID3D12Resource? coverageTex,
        bool overlay)
    {
        if (_activePackage is not { BgPso: { } bgPso } pkg || _scratch is null) return;
        pkg.UploadPendingTextures(commands);

        if (overlay)
        {
            commands.ResourceBarrierTransition(stageTex, ResourceStates.PixelShaderResource, ResourceStates.CopySource);
            commands.ResourceBarrierTransition(_scratch, ResourceStates.PixelShaderResource, ResourceStates.CopyDest);
            commands.CopyResource(_scratch, stageTex);
            commands.ResourceBarrierTransition(stageTex, ResourceStates.CopySource, ResourceStates.RenderTarget);
            commands.ResourceBarrierTransition(_scratch, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
        }
        else
        {
            commands.ResourceBarrierTransition(stageTex, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
        }

        WriteDescriptors(0, pkg, overlay ? _scratch : coverTex, coverTex, coverageTex);
        ExecutePass(commands, bgPso, stageRtv, 0);
        commands.ResourceBarrierTransition(stageTex, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
    }

    internal void RecordPostPass(
        ID3D12GraphicsCommandList commands,
        ID3D12Resource stageTex,
        CpuDescriptorHandle stageRtv,
        ID3D12Resource coverTex,
        ID3D12Resource? coverageTex)
    {
        if (_activePackage is not { PostPso: { } postPso } pkg || _scratch is null) return;
        pkg.UploadPendingTextures(commands);

        commands.ResourceBarrierTransition(stageTex, ResourceStates.PixelShaderResource, ResourceStates.CopySource);
        commands.ResourceBarrierTransition(_scratch, ResourceStates.PixelShaderResource, ResourceStates.CopyDest);
        commands.CopyResource(_scratch, stageTex);
        commands.ResourceBarrierTransition(stageTex, ResourceStates.CopySource, ResourceStates.RenderTarget);
        commands.ResourceBarrierTransition(_scratch, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);

        WriteDescriptors(1, pkg, _scratch, coverTex, coverageTex);
        ExecutePass(commands, postPso, stageRtv, 1);
        commands.ResourceBarrierTransition(stageTex, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
    }

    private void WriteDescriptors(int tableIndex, FoliaPluginGpuPackage pkg, ID3D12Resource sourceTex, ID3D12Resource coverTex, ID3D12Resource? coverageTex)
    {
        var baseHandle = _srvHeap.GetCPUDescriptorHandleForHeapStart() + tableIndex * 8 * _srvStride;
        _device.CreateShaderResourceView(sourceTex, null, baseHandle + 0 * _srvStride);
        _device.CreateShaderResourceView(coverTex, null, baseHandle + 1 * _srvStride);
        _device.CreateShaderResourceView(coverageTex ?? coverTex, null, baseHandle + 2 * _srvStride);
        _device.CreateShaderResourceView(coverTex, null, baseHandle + 3 * _srvStride);
        for (int i = 0; i < 4; i++)
            _device.CreateShaderResourceView(pkg.UserTextures[i] ?? coverTex, null, baseHandle + (4 + i) * _srvStride);
    }

    private void ExecutePass(ID3D12GraphicsCommandList commands, ID3D12PipelineState pso, CpuDescriptorHandle target, int tableIndex)
    {
        commands.SetDescriptorHeaps(_srvHeap);
        commands.SetGraphicsRootSignature(_root);
        commands.SetGraphicsRootConstantBufferView(0, _frameCb.GPUVirtualAddress);
        commands.SetGraphicsRootDescriptorTable(1, _srvHeap.GetGPUDescriptorHandleForHeapStart() + tableIndex * 8 * _srvStride);
        commands.SetGraphicsRootConstantBufferView(2, _audioCb.GPUVirtualAddress);
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.OMSetRenderTargets(target);
        commands.RSSetViewport(0, 0, _width, _height, 0, 1);
        commands.RSSetScissorRect(_width, _height);
        commands.SetPipelineState(pso);
        commands.DrawInstanced(3, 1, 0, 0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SetActivePackage(null);
        GpuGraphics.DisposeResource(_scratch);
        GpuGraphics.DisposeResource(_frameCb);
        GpuGraphics.DisposeResource(_audioCb);
        GpuGraphics.DisposeResource(_srvHeap);
        GpuGraphics.DisposeResource(_rtvHeap);
        GpuGraphics.DisposeResource(_root);
    }
}
