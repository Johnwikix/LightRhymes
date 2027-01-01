using System;
using System.Collections.Generic;
using Vortice.Direct3D12;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    // Only the adapter lease holder can acquire this scratch. A capture and
    // its only consumer are adjacent, even after a script reorders the layers.
    private const int CaptureSlots = 4;
    private sealed record CapturePlan(Pass[] Draws, int Reads);
    internal bool AllowCaptureTargets { private get; set; }

    private void PrepareCaptureTargets(ID3D12Device device, Dictionary<WallpaperPixels, int> loaded, int firstSlot)
    {
        int pixels = 8 * 1024 * 1024;
        var targets = new Dictionary<WallpaperTargetSpec, Target>();
        for (int i = 0; i < _layers.Length; i++)
        {
            var layer = _source!.Layers[i];
            ref readonly var bound = ref _layers[i];
            if (!layer.ProjectedCapture || bound.Filter is not { } filter || bound.Skin != null ||
                bound.IsGroup || bound.Option != null || bound.ImageDepth != null || bound.Link != 0 ||
                bound.QuadOffset >= 0 || bound.Passes.Length == 0) continue;
            var terminal = bound.Passes[^1];
            if (terminal.Output != null || terminal.Gate != null) continue;
            bool inline = layer.InlineCapture && bound.Passes.Length == 1 && terminal.Source == RefractionSlot;
            bool cropped = terminal.Dialect is { Cropped: true, Original: 0 } &&
                bound.Passes is [{ Program: Pipeline.Capture, Output: not null }, _];
            if (!inline && !cropped) continue;
            int width = layer.EffectWidth, height = layer.EffectHeight;
            if (width <= 0 || height <= 0 || (long)width * height > pixels) continue;
            var spec = new WallpaperTargetSpec(width, height);
            try
            {
                if (!targets.TryGetValue(spec, out var target))
                {
                    if (targets.Count >= CaptureSlots) continue;
                    target = CreateCaptureTarget(device, spec, targets.Count, firstSlot);
                    targets.Add(spec, target);
                }
                var capture = cropped ? bound.Passes[0] with { Output = target } :
                    BuildPass(device, loaded, RefractionSlot, null, target, (float)width / height) with
                        { Program = Pipeline.Capture };
                terminal = terminal with { Source = target.Slot };
                if (terminal.Dialect is { } shader)
                {
                    // The crop plan uses the frame rectangle instead of the
                    // oversize allocation's UV scale. Its frame is the full target.
                    terminal = terminal with { Dialect = cropped
                        ? shader with { Cropped = false, Original = 1 }
                        : shader with { Raw = shader.Raw | 16u } };
                }
                else if (terminal.Program == Pipeline.CaptureBlend)
                    terminal = terminal with { Program = Pipeline.Intermediate, Low = new(terminal.Low.X, 0, 0, 0) };
                else continue;
                Pass[] draws = [capture, terminal];
                BindImagePipelines(device, draws, default, false);
                // A cropped source already pays for one full capture. Keep
                // the original terminal reservation for either alternative.
                filter.LocalCapture = new(draws, cropped ? 0 : width * height);
                pixels -= width * height;
            }
            catch (Exception error) when (WallpaperSceneGpuHost.Recoverable(error, device))
            {
                AppLog.Caught(error, "Optional local scene capture unavailable.");
                break;
            }
        }
    }

    private Target CreateCaptureTarget(ID3D12Device device, WallpaperTargetSpec spec, int index, int firstSlot)
    {
        _rtvs ??= device.CreateDescriptorHeap(new(DescriptorHeapType.RenderTargetView, TargetPool.Capacity + CaptureSlots));
        int stride = (int)device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
        var handle = _rtvs.GetCPUDescriptorHandleForHeapStart() + (TargetPool.Capacity + index) * stride;
        var texture = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None,
            TargetDescription(spec), ResourceStates.PixelShaderResource);
        _scratch.Add(texture);
        int slot = firstSlot + index;
        device.CreateRenderTargetView(texture, null, handle);
        device.CreateShaderResourceView(texture, null, _views.GetCPUDescriptorHandleForHeapStart() + slot * _stride);
        return new(texture, slot, handle, spec, null);
    }
}
