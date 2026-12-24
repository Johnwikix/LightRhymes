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
    private ID3D12PipelineState? _bgPso;
    private ID3D12PipelineState? _postPso;
    private string _boundContentHash = "";
    private readonly ID3D12Resource?[] _userTextures = new ID3D12Resource?[4];
    private readonly ID3D12Resource?[] _userUploads = new ID3D12Resource?[4];
    private readonly bool[] _userPending = new bool[4];
    private readonly int[] _userWidths = new int[4];
    private readonly int[] _userHeights = new int[4];
    private readonly Format[] _userFormats = new Format[4];
    private bool _disposed;

    internal bool HasBackgroundShader => _bgPso is not null;
    internal bool HasPostShader => _postPso is not null;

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

    internal void PreparePlugin(FoliaPluginDefinition plugin, CancellationToken token)
    {
        if (string.Equals(_boundContentHash, plugin.ContentHash, StringComparison.Ordinal))
            return;

        ID3D12PipelineState? nextBg = null;
        ID3D12PipelineState? nextPost = null;
        try
        {
            if (plugin.BackgroundShader is { } bg)
            {
                byte[] ps = ShaderCompiler.CompilePluginPixelShader(bg, isPostPass: false, token);
                nextBg = CreatePso(ps, $"{bg.SourceCompileHash}/bg");
            }
            if (plugin.PostShader is { } post)
            {
                byte[] ps = ShaderCompiler.CompilePluginPixelShader(post, isPostPass: true, token);
                nextPost = CreatePso(ps, $"{post.SourceCompileHash}/post");
            }
        }
        catch
        {
            GpuGraphics.DisposeResource(nextBg);
            GpuGraphics.DisposeResource(nextPost);
            throw;
        }

        GpuGraphics.DisposeResource(_bgPso);
        GpuGraphics.DisposeResource(_postPso);
        _bgPso = nextBg;
        _postPso = nextPost;
        _boundContentHash = plugin.ContentHash;

        // Stage static RGBA8/SRGB textures (up to 4 slots).
        for (int i = 0; i < 4; i++)
        {
            GpuGraphics.DisposeResource(_userTextures[i]);
            GpuGraphics.DisposeResource(_userUploads[i]);
            _userTextures[i] = _userUploads[i] = null;
            _userPending[i] = false;
        }
        foreach (var tex in plugin.Textures)
        {
            if ((uint)tex.Slot >= 4u || tex.Decoded is null) continue;
            StageTexture(tex.Slot, tex.Decoded, tex.ColorSpace == FoliaPluginTextureColorSpace.Linear ? Format.R8G8B8A8_UNorm : Format.R8G8B8A8_UNorm_SRgb);
        }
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
        return GpuPipelineCache.CreateBackgroundGraphics(_device, desc, $"FoliaPlugin/{_rootLayoutKey}/v1/{key}", _pipelineGeneration);
    }

    private void StageTexture(int slot, FoliaPluginDecodedTexture decoded, Format format)
    {
        int rowBytes = decoded.Width * 4;
        uint pitch = (uint)((rowBytes + 255) & ~255);
        var upload = _device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
            ResourceDescription.Buffer(pitch * (ulong)decoded.Height), ResourceStates.GenericRead);
        byte* mapped = upload.Map<byte>(0);
        for (int y = 0; y < decoded.Height; y++)
            decoded.Pixels.AsSpan(y * rowBytes, rowBytes).CopyTo(new Span<byte>(mapped + y * pitch, rowBytes));
        upload.Unmap(0);
        var tex = _device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            ResourceDescription.Texture2D(format, (uint)decoded.Width, (uint)decoded.Height, 1, 1), ResourceStates.CopyDest);
        _userUploads[slot] = upload;
        _userTextures[slot] = tex;
        _userWidths[slot] = decoded.Width;
        _userHeights[slot] = decoded.Height;
        _userFormats[slot] = format;
        _userPending[slot] = true;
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

    internal void UploadPendingTextures(ID3D12GraphicsCommandList commands)
    {
        for (int i = 0; i < 4; i++)
        {
            if (!_userPending[i] || _userTextures[i] is null || _userUploads[i] is null) continue;
            uint pitch = (uint)((_userWidths[i] * 4 + 255) & ~255);
            commands.CopyTextureRegion(new TextureCopyLocation(_userTextures[i]!, 0), 0, 0, 0,
                new TextureCopyLocation(_userUploads[i]!, new PlacedSubresourceFootPrint
                {
                    Footprint = new SubresourceFootPrint(_userFormats[i], (uint)_userWidths[i], (uint)_userHeights[i], 1, pitch)
                }), null);
            commands.ResourceBarrierTransition(_userTextures[i]!, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
            _userPending[i] = false;
        }
    }

    internal void ReleaseCompletedUploads()
    {
        for (int i = 0; i < 4; i++)
        {
            if (!_userPending[i] && _userUploads[i] is not null)
            {
                GpuGraphics.DisposeResource(_userUploads[i]);
                _userUploads[i] = null;
            }
        }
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
            _frameMapped[4 + i] = i < palette.Length ? palette[i] : Vector4.Zero;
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
        if (_bgPso is null || _scratch is null) return;
        UploadPendingTextures(commands);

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

        WriteDescriptors(0, overlay ? _scratch : coverTex, coverTex, coverageTex);
        ExecutePass(commands, _bgPso, stageRtv, 0);
        commands.ResourceBarrierTransition(stageTex, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
    }

    internal void RecordPostPass(
        ID3D12GraphicsCommandList commands,
        ID3D12Resource stageTex,
        CpuDescriptorHandle stageRtv,
        ID3D12Resource coverTex,
        ID3D12Resource? coverageTex)
    {
        if (_postPso is null || _scratch is null) return;
        UploadPendingTextures(commands);

        commands.ResourceBarrierTransition(stageTex, ResourceStates.PixelShaderResource, ResourceStates.CopySource);
        commands.ResourceBarrierTransition(_scratch, ResourceStates.PixelShaderResource, ResourceStates.CopyDest);
        commands.CopyResource(_scratch, stageTex);
        commands.ResourceBarrierTransition(stageTex, ResourceStates.CopySource, ResourceStates.RenderTarget);
        commands.ResourceBarrierTransition(_scratch, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);

        WriteDescriptors(1, _scratch, coverTex, coverageTex);
        ExecutePass(commands, _postPso, stageRtv, 1);
        commands.ResourceBarrierTransition(stageTex, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
    }

    private void WriteDescriptors(int tableIndex, ID3D12Resource sourceTex, ID3D12Resource coverTex, ID3D12Resource? coverageTex)
    {
        var baseHandle = _srvHeap.GetCPUDescriptorHandleForHeapStart() + tableIndex * 8 * _srvStride;
        _device.CreateShaderResourceView(sourceTex, null, baseHandle + 0 * _srvStride);
        _device.CreateShaderResourceView(coverTex, null, baseHandle + 1 * _srvStride);
        _device.CreateShaderResourceView(coverageTex ?? coverTex, null, baseHandle + 2 * _srvStride);
        _device.CreateShaderResourceView(coverTex, null, baseHandle + 3 * _srvStride);
        for (int i = 0; i < 4; i++)
            _device.CreateShaderResourceView(_userTextures[i] ?? coverTex, null, baseHandle + (4 + i) * _srvStride);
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
        GpuGraphics.DisposeResource(_bgPso);
        GpuGraphics.DisposeResource(_postPso);
        GpuGraphics.DisposeResource(_scratch);
        for (int i = 0; i < 4; i++)
        {
            GpuGraphics.DisposeResource(_userTextures[i]);
            GpuGraphics.DisposeResource(_userUploads[i]);
        }
        GpuGraphics.DisposeResource(_frameCb);
        GpuGraphics.DisposeResource(_audioCb);
        GpuGraphics.DisposeResource(_srvHeap);
        GpuGraphics.DisposeResource(_rtvHeap);
        GpuGraphics.DisposeResource(_root);
    }
}
