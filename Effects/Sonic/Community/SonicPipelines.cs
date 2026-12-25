using System;
using System.Threading;
using Vortice.Direct3D12;
using Vortice.DXGI;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service.SonicModes;

namespace WinExSpectrumTest.Effects.Sonic.Community;

internal sealed class SonicPipelines : IDisposable
{
    internal ID3D12RootSignature Root { get; }
    internal ID3D12PipelineState[] States { get; private set; }
    private readonly ID3D12PipelineState[] _plain;
    private readonly ID3D12PipelineState[] _temporal;

    internal SonicPipelines(ID3D12Device device, SonicPackage package, CancellationToken token)
    {
        // A mutable package can produce unlimited PSO versions. Only cache its bounded bytecode,
        // and keep each driver object scoped to the owning program and its retirement fence.
        var passes = package.Manifest.Passes;
        States = _plain = new ID3D12PipelineState[passes.Length];
        _temporal = new ID3D12PipelineState[passes.Length];
        Root = GpuPipelineCache.CreateRootSignature(device, new RootSignatureDescription1(RootSignatureFlags.None,
        [
            new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(0, 0), ShaderVisibility.All),
            new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(1, 0), ShaderVisibility.All),
            new RootParameter1(new RootDescriptorTable1([new DescriptorRange1(DescriptorRangeType.ShaderResourceView, 10, 0)]), ShaderVisibility.All),
            new RootParameter1(new RootDescriptorTable1([new DescriptorRange1(DescriptorRangeType.UnorderedAccessView, 1, 0)]), ShaderVisibility.All)
        ],
        [
            Sampler(0, Filter.MinMagMipLinear, TextureAddressMode.Clamp),
            Sampler(1, Filter.MinMagMipLinear, TextureAddressMode.Wrap),
            Sampler(2, Filter.MinMagMipPoint, TextureAddressMode.Clamp)
        ]), out _);
        try
        {
            for (int i = 0; i < passes.Length; ++i)
            {
                SonicPass pass = passes[i];
                if (pass.Kind == "compute")
                {
                    var compute = new ComputePipelineStateDescription
                    {
                        RootSignature = Root,
                        ComputeShader = ShaderCompiler.CompileSonic(package, pass, "cs_5_0", false, token)
                    };
                    _plain[i] = device.CreateComputePipelineState(compute);
                }
                else
                {
                    _plain[i] = CreateDraw(device, package, pass, false, token);
                    if (package.Manifest.Temporal && pass.DepthWrite)
                        _temporal[i] = CreateDraw(device, package, pass, true, token);
                }
                _temporal[i] ??= _plain[i];
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static StaticSamplerDescription Sampler(uint register, Filter filter, TextureAddressMode mode) =>
        new(register, filter, mode, mode, mode, 0, 0, ComparisonFunction.Never, StaticBorderColor.TransparentBlack, 0, float.MaxValue, ShaderVisibility.All, 0);

    internal void Configure(bool temporal) => States = temporal ? _temporal : _plain;

    private ID3D12PipelineState CreateDraw(ID3D12Device device, SonicPackage package, SonicPass pass,
        bool temporal, CancellationToken token)
    {
        var draw = new GraphicsPipelineStateDescription
        {
            RootSignature = Root,
            VertexShader = ShaderCompiler.CompileSonic(package, pass, "vs_5_0", temporal, token),
            PixelShader = ShaderCompiler.CompileSonic(package, pass, "ps_5_0", temporal, token),
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RenderTargetFormats = temporal ? [Format.R16G16B16A16_Float, Format.R16G16_Float, Format.R8_UNorm] : [Format.R16G16B16A16_Float],
            DepthStencilFormat = pass.DepthTest ? Format.D32_Float : Format.Unknown,
            SampleDescription = new(1, 0),
            SampleMask = uint.MaxValue,
            BlendState = pass.Blend switch
            {
                "alpha" => new BlendDescription(Blend.SourceAlpha, Blend.InverseSourceAlpha, Blend.One, Blend.InverseSourceAlpha),
                "add" => new BlendDescription(Blend.One, Blend.One, Blend.Zero, Blend.One),
                _ => BlendDescription.Opaque
            },
            RasterizerState = new() { CullMode = CullMode.None, FillMode = FillMode.Solid, DepthClipEnable = true },
            DepthStencilState = new()
            {
                DepthEnable = pass.DepthTest,
                DepthWriteMask = pass.DepthWrite ? DepthWriteMask.All : DepthWriteMask.Zero,
                DepthFunc = ComparisonFunction.LessEqual
            }
        };
        return device.CreateGraphicsPipelineState(draw);
    }

    public void Dispose()
    {
        for (int i = 0; i < _plain.Length; ++i)
        {
            if (!ReferenceEquals(_plain[i], _temporal[i])) GpuGraphics.DisposeResource(_temporal[i]);
            GpuGraphics.DisposeResource(_plain[i]);
        }
        GpuGraphics.DisposeResource(Root);
    }
}
