using System;
using System.Collections.Generic;
using System.IO;
using Vortice.Direct3D12;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private sealed class StreamUpload(WallpaperStreamPlan plan, int slot, ID3D12Resource upload)
    {
        internal readonly WallpaperStreamPlan Plan = plan;
        internal readonly WallpaperTextureReader.Channel Reader = new(plan);
        internal readonly int Slot = slot;
        internal readonly ID3D12Resource Upload = upload;
        internal byte* Mapped;
        internal int Frame = -1;
    }

    private readonly List<StreamUpload> _streams = [];
    private WallpaperTextureReader? _streamReader;

    private int UploadStream(ID3D12Device device, Dictionary<WallpaperPixels, int> loaded, WallpaperPixels pixels)
    {
        if (_streams.Count >= WallpaperStreamPlan.MaxStreams) throw new InvalidDataException();
        // Reuse the ordinary upload validation, pitch, descriptor and first-frame initialization.
        int slot = Upload(device, loaded, pixels with { Stream = null });
        loaded.Add(pixels, slot);
        ref var image = ref _images[slot];
        var stream = new StreamUpload(pixels.Stream!, slot, image.Upload!);
        _streams.Add(stream);
        image.Upload = null;
        stream.Mapped = stream.Upload.Map<byte>(0);
        return slot;
    }

    private void StartStreams()
    {
        if (_streams.Count == 0) return;
        var channels = new WallpaperTextureReader.Channel[_streams.Count];
        for (int i = 0; i < channels.Length; i++) channels[i] = _streams[i].Reader;
        _streamReader = new(channels);
    }

    private void RecordStreams(ID3D12GraphicsCommandList commands)
    {
        foreach (var stream in _streams) RecordStream(commands, stream);
    }

    private void RecordStream(ID3D12GraphicsCommandList commands, StreamUpload stream)
    {
        var plan = stream.Plan;
        int frame = (int)((_seconds / plan.Interval) % plan.FrameCount);
        if (frame == stream.Frame) return;

        // GpuGraphics waits on the preceding frame fence for this non-buffered effect.
        // If a strip is late, keep the current texture and retry without waiting for I/O.
        var source = stream.Reader.TryGet(frame);
        ref readonly var image = ref _images[stream.Slot];
        if (source.IsEmpty)
        {
            if (stream.Frame >= 0) return;
            frame = 0;
        }
        else if (stream.Frame >= 0 || frame != 0)
        {
            var layout = image.Layout.Footprint;
            int stride = (int)layout.Width * 4;
            if (stride == layout.RowPitch)
                source.CopyTo(new Span<byte>(stream.Mapped, source.Length));
            else
                for (int y = 0; y < layout.Height; y++)
                    source.Slice(y * stride, stride).CopyTo(new Span<byte>(stream.Mapped + y * layout.RowPitch, stride));
        }
        if (stream.Frame >= 0)
            commands.ResourceBarrierTransition(image.Texture, ResourceStates.PixelShaderResource, ResourceStates.CopyDest);
        commands.CopyTextureRegion(new TextureCopyLocation(image.Texture, 0), 0, 0, 0,
            new TextureCopyLocation(stream.Upload, image.Layout), null);
        commands.ResourceBarrierTransition(image.Texture, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
        stream.Frame = frame;
    }

    private void DisposeStreams()
    {
        _streamReader?.Dispose();
        _streamReader = null;
        foreach (var stream in _streams)
        {
            if (stream.Mapped != null) stream.Upload.Unmap(0);
            GpuGraphics.DisposeResource(stream.Upload);
        }
        _streams.Clear();
    }
}
