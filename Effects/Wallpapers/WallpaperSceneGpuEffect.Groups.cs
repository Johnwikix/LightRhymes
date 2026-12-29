using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Vortice.Direct3D12;
using Vortice.Mathematics;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private sealed record CanvasDraw(WallpaperCanvas Group, WallpaperScriptLayout Layout,
        bool First, ID3D12PipelineState? AdditiveState);

    private int[]? _canvasOrder;
    private ID3D12DescriptorHeap? _canvasViews;
    private CpuDescriptorHandle _canvasView;
    private readonly Dictionary<Pipeline, ID3D12PipelineState> _coverageStates = [];

    private void PrepareGroups(ID3D12Device device, WallpaperScene source)
    {
        if (source.Groups.Length == 0) return;
        if (_order != null || source.Meshes.Length != 0) throw new InvalidDataException();
        _canvasViews = device.CreateDescriptorHeap(new(DescriptorHeapType.RenderTargetView, 1));
        _canvasView = _canvasViews.GetCPUDescriptorHandleForHeapStart();
        var parents = new WallpaperCanvas?[_layers.Length];
        foreach (var group in source.Groups)
        {
            if ((uint)group.Parent >= _layers.Length || !_layers[group.Parent].IsGroup ||
                _layers[group.Parent].Layout == null || parents[group.Parent] != null ||
                !(group.Width is >= 1 and <= 16384 && group.Height is >= 1 and <= 16384))
                throw new InvalidDataException();
            parents[group.Parent] = group;
            bool first = true;
            foreach (var member in group.Members)
            {
                if ((uint)member.Index >= _layers.Length) throw new InvalidDataException();
                ref var layer = ref _layers[member.Index];
                if (layer.IsGroup || layer.Canvas != null || layer.ImageDepth != null ||
                    layer.Draw.Depth || layer.Draw.Refract || layer.ColorBlendMode != 0)
                    throw new InvalidDataException();
                ID3D12PipelineState? coverage = null;
                if (source.Layers[member.Index].Particle is { } p && (p.Additive || p.Palette != null))
                {
                    // Additive draws normally keep destination alpha untouched.
                    // On a transparent surface this would erase every particle
                    // at the premultiplied linear-to-sRGB conversion boundary.
                    var pipeline = p.Palette != null ? Pipeline.DistanceSprite :
                        p.Rope != null ? Pipeline.RopeAdditive : Pipeline.ParticleAdditive;
                    if (!_coverageStates.TryGetValue(pipeline, out coverage))
                        _coverageStates.Add(pipeline, coverage = CreatePipeline(device, pipeline, additiveCoverage: true));
                }
                layer = layer with { Canvas = new(group, member.Layout, first, coverage) };
                first = false;
            }
        }
        // Move only complete layers. All ordinary scratch leases end within
        // one layer and no child reads or writes a shared history target.
        _canvasOrder = new int[_layers.Length];
        int next = 0;
        for (int i = 0; i < _layers.Length; i++)
        {
            if (_layers[i].Canvas != null) continue;
            if (parents[i] is { } group)
            {
                // Even with no drawable children, a procedural terminal may
                // produce pixels from its transparent initial value.
                if (group.Members.Length == 0)
                    _layers[i] = _layers[i] with { Canvas = new(group, _layers[i].Layout!, true, null) };
                foreach (var member in group.Members) _canvasOrder[next++] = member.Index;
            }
            _canvasOrder[next++] = i;
        }
        if (next != _layers.Length) throw new InvalidDataException();
    }

    private bool CanDrawGroup(int index)
    {
        ref readonly var parent = ref _layers[index];
        // If a device fallback lost the parent terminal, keep the original
        // child draws and particle blend states visible on the main canvas.
        return parent.Passes.Length > 0 &&
            parent.Filter is not { OverBudget: true, Fallback.Length: 0 };
    }

    private Vector2 CanvasCursor(WallpaperCanvas group)
    {
        ref readonly var layer = ref _layers[group.Parent];
        var layout = layer.Layout!;
        var pose = layout.Pose.Evaluate(_scripts, _seconds);
        if (!Matrix4x4.Invert(pose.World, out var inverse)) return default;
        var reference = pose.Reference(_height, true)!.Value;
        var shift = _camera?.Offset(reference.X, reference.Y, layer.Depth) ?? Vector2.Zero;
        var local = Vector3.Transform(new Vector3(_cursorWorld.X - shift.X, _cursorWorld.Y + shift.Y, 0), inverse);
        return new((float)(local.X - group.CenterX), (float)(local.Y - group.CenterY));
    }

    private void BeginCanvas(ID3D12GraphicsCommandList commands, Vortice.RawRect bounds)
    {
        commands.ResourceBarrierTransition(_refraction!, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
        commands.ClearRenderTargetView(_canvasView, new Color4());
        commands.OMSetRenderTargets(_canvasView);
        commands.RSSetViewport(0, 0, bounds.Right, bounds.Bottom, 0, 1);
        commands.RSSetScissorRect(bounds);
    }
}
