using System;
using System.Numerics;
using Vortice.Direct3D12;
using Vortice.DXGI;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private sealed partial class MeshRenderer
    {
        private sealed class Billboard(uint index, float scale, int offset)
        {
            internal readonly uint Index = index;
            internal readonly int Offset = offset;
            internal readonly float Scale = scale;
            internal float Visibility;
            internal bool Pending;
            internal double Pixels;
            internal Matrix4x4 TestWorld;
            internal Coverage TestCoverage;
        }

        private Billboard[]? _sprites;
        private bool _hdrSprites;
        private int _spriteCount, _spriteBase;
        private ID3D12PipelineState? _testPipeline;
        private ID3D12QueryHeap? _queries;
        private ID3D12Resource? _results;
        private ulong* _samples;

        private void CreateQueries(WallpaperSceneGpuEffect owner, ID3D12Device device, int draws, int count, bool hdr)
        {
            owner.RequireDepth(device);
            _hdrSprites = hdr;
            _sprites = new Billboard[count];
            _spriteBase = ModelStart + draws * ModelBytes;
            _queries = device.CreateQueryHeap<ID3D12QueryHeap>(new QueryHeapDescription
                { Type = QueryHeapType.Occlusion, Count = (uint)count });
            _results = device.CreateCommittedResource(new HeapProperties(HeapType.Readback), HeapFlags.None,
                ResourceDescription.Buffer((ulong)count * sizeof(ulong)), ResourceStates.CopyDest);
            _samples = _results.Map<ulong>(0);
            _testPipeline = GpuPipelineCache.Create(device, new GraphicsPipelineStateDescription
            {
                RootSignature = _signature,
                VertexShader = ShaderCompiler.Compile(WallpaperMeshShaderSource.BillboardQuery, "BillboardQueryVS", "vs_5_0"),
                InputLayout = new InputLayoutDescription([
                    new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0)]),
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [],
                DepthStencilFormat = Format.D32_Float,
                SampleDescription = new(1, 0),
                SampleMask = uint.MaxValue,
                BlendState = BlendDescription.Opaque,
                RasterizerState = new() { CullMode = CullMode.None, FillMode = FillMode.Solid, DepthClipEnable = true },
                DepthStencilState = new()
                {
                    DepthEnable = true, DepthWriteMask = DepthWriteMask.Zero,
                    DepthFunc = ComparisonFunction.LessEqual, StencilEnable = false
                }
            }, "WallpaperScene/billboard-query-v4");
        }

        private Billboard AddBillboard(float scale)
        {
            int index = _spriteCount++;
            return _sprites![index] = new((uint)index, scale, _spriteBase + index * ModelBytes);
        }

        private void UpdateBillboard(Draw draw, Billboard sprite, in WallpaperSceneCamera camera, ref Model model)
        {
            // Translation is a world direction relative to the eye. Rotate the
            // inherited basis into the facing frame, retaining roll and scale.
            Matrix4x4 frame = Matrix4x4.Transpose(camera.View);
            frame.M14 = frame.M24 = frame.M34 = 0;
            var placement = model.World * frame;
            placement.Translation = camera.CameraPosition + model.World.Translation;
            // The stock query uses one tenth of the full sprite side. The
            // editor's test scale is applied only to this independent probe.
            float test = .1f * sprite.Scale;
            sprite.TestWorld = Matrix4x4.CreateScale(test, test, 1) * placement;
            *(Matrix4x4*)(_mapped + sprite.Offset) = sprite.TestWorld;
            float visibility = sprite.Visibility;
            draw.World = model.World = Matrix4x4.CreateScale(visibility, visibility, 1) * placement;
            model.Tint.W *= visibility * visibility;
            if (!_hdrSprites) model.Surface.W = 1;
        }

        private static double BillboardPixels(Draw draw, Billboard sprite, in Matrix4x4 vp, int width, int height)
        {
            var clip = sprite.TestWorld * vp;
            if (!(clip.M44 > 0 && clip.M43 >= 0 && clip.M43 <= clip.M44)) return 0;
            // Match the VS depth override for CPU clipping and fill accounting.
            clip.M13 = .999f * clip.M14;
            clip.M23 = .999f * clip.M24;
            clip.M33 = .999f * clip.M34;
            clip.M43 = .999f * clip.M44;
            double available = MaxMeshPixels;
            var test = draw.Geometry.Admit(draw.Start, draw.Count, clip, width, height,
                ref sprite.TestCoverage, ref available);
            if (test == Admission.Outside) return 0;
            if (test == Admission.OverBudget) return double.PositiveInfinity;
            if (sprite.Visibility == 0) return sprite.TestCoverage.Pixels;
            var result = draw.Geometry.Admit(draw.Start, draw.Count, draw.World * vp, width, height,
                ref draw.MainCoverage, ref available);
            if (result == Admission.Outside) return 0;
            return result == Admission.OverBudget ? double.PositiveInfinity :
                sprite.TestCoverage.Pixels + draw.MainCoverage.Pixels;
        }

        private void QueryBillboard(ID3D12GraphicsCommandList commands, CpuDescriptorHandle depth, Draw draw, Billboard sprite)
        {
            commands.OMSetRenderTargets(ReadOnlySpan<CpuDescriptorHandle>.Empty, depth);
            commands.SetPipelineState(_testPipeline!);
            commands.SetGraphicsRootConstantBufferView(1, _address + (ulong)sprite.Offset);
            commands.BeginQuery(_queries!, QueryType.Occlusion, sprite.Index);
            commands.DrawIndexedInstanced((uint)draw.Count, 1, (uint)draw.Start, 0, 0);
            commands.EndQuery(_queries!, QueryType.Occlusion, sprite.Index);
            commands.ResolveQueryData(_queries!, QueryType.Occlusion, sprite.Index, 1, _results!,
                sprite.Index * sizeof(ulong));
            sprite.Pending = true;
        }

        // The render worker has already observed this frame's fence. Never
        // poll a query, wait independently or read a skipped slot's old value.
        internal void CompleteQueries(int height)
        {
            if (_sprites == null) return;
            float factor = 512f / ((float)height * height);
            foreach (var sprite in _sprites)
            {
                sprite.Visibility = sprite.Pending ? Math.Min(1, (_samples[sprite.Index] >> 1) * factor) : 0;
                sprite.Pending = false;
            }
        }

        internal void ResetQueries()
        {
            if (_sprites == null) return;
            foreach (var sprite in _sprites)
            {
                sprite.Visibility = 0;
                sprite.Pending = false;
            }
        }

        private void DisposeQueries()
        {
            if (_samples != null)
            {
                _results!.Unmap(0);
                _samples = null;
            }
            GpuGraphics.DisposeResource(_results);
            GpuGraphics.DisposeResource(_queries);
            GpuGraphics.DisposeResource(_testPipeline);
            _sprites = null;
        }
    }
}
