using System;
using System.Collections.Generic;
using System.IO;
using Vortice.Direct3D12;
using Vortice.Mathematics;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private readonly record struct Feedback(History History, Target? Snapshot);

    private static Dictionary<string, Feedback>? BindFeedback(TargetPool pool, WallpaperRenderGraph graph,
        int width, int height)
    {
        if (graph.Feedback.Length == 0) return null;
        var slots = new Dictionary<string, Feedback>(StringComparer.Ordinal);
        foreach (var item in graph.Feedback)
        {
            if (item.WrittenResource < 0 || item.WrittenResource >= graph.Steps.Length ||
                item.InitialSource != null && item.WrittenResource != 0 ||
                !slots.TryAdd(item.Initial.Name, pool.ReserveFeedback(item, width, height)))
                throw new InvalidDataException("Inconsistent graph history.");
        }
        return slots;
    }

    // First take all old-to-old snapshots. Then publish the final versions to
    // their stable SRVs. Thus cycles exchange simultaneously, and subsequent
    // graphs see all writes in command order without rewriting descriptors.
    private static void CommitFeedback(WallpaperRenderGraph graph, Dictionary<string, Feedback> slots,
        ReadOnlySpan<Input> resources, Span<Pass> draws, ref int offset)
    {
        foreach (var item in graph.Feedback)
        {
            if (item.InitialSource is not { } symbol) continue;
            var slot = slots[item.Initial.Name];
            if (!slots.TryGetValue(symbol, out var previous) || slot.Snapshot is not { } snapshot)
                throw new InvalidDataException("Missing previous texture.");
            var source = previous.History.Target;
            draws[offset++] = Transfer(new(source.Slot, source.Spec, Raw: true), snapshot, slot.History);
        }
        foreach (var item in graph.Feedback)
        {
            var slot = slots[item.Initial.Name];
            Input source;
            if (slot.Snapshot is { } snapshot) source = new(snapshot.Slot, snapshot.Spec, Raw: true);
            else if (item.WrittenResource > 0)
            {
                if (graph.Resources[item.WrittenResource].LastRead != graph.Steps.Length - 1)
                    throw new InvalidDataException("A committed texture was released too early.");
                source = resources[item.WrittenResource];
            }
            else continue;
            draws[offset++] = Transfer(source, slot.History.Target, slot.History);
        }

        static Pass Transfer(Input source, Target target, History history)
        {
            if (!source.Raw || source.Original || source.Slot == target.Slot || source.Spec != target.Spec)
                throw new InvalidDataException("Invalid persistent texture copy.");
            return default(Pass) with
            {
                Source = source.Slot, Output = target, Program = Pipeline.Copy, History = history
            };
        }
    }

    private void RecordHistoryClears(ID3D12GraphicsCommandList commands)
    {
        if (_histories == null) return;
        foreach (var history in _histories)
        {
            if (!history.Initialize || history.Valid) continue;
            var target = history.Target;
            var clear = history.Clear;
            // Shared feedback is a dialect data texture, including RGBA8.
            // Alpha is an independent channel just like the other three.
            commands.ResourceBarrierTransition(target.Texture, ResourceStates.PixelShaderResource,
                ResourceStates.RenderTarget);
            commands.ClearRenderTargetView(target.Handle, new Color4(clear.X, clear.Y, clear.Z, clear.W));
            commands.ResourceBarrierTransition(target.Texture, ResourceStates.RenderTarget,
                ResourceStates.PixelShaderResource);
            history.Pending = true;
        }
    }
}
