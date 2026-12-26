using System;
using System.Collections.Generic;
using System.IO;
using Vortice.Direct3D12;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private WallpaperTextureReader? _streamReader;
    private WallpaperStreamPlan? _streamPlan;
    private ID3D12Resource? _streamUpload;
    private byte* _streamMapped;
    private int _streamSlot;
    private int _streamFrame = -1;

    private int UploadStream(ID3D12Device device, Dictionary<WallpaperPixels, int> loaded, WallpaperPixels pixels)
    {
        if (_streamPlan != null) throw new InvalidDataException("Only one streaming texture is allowed per scene.");
        _streamPlan = pixels.Stream!;
        // Reuse the ordinary upload validation, pitch, descriptor and first-frame initialization.
        _streamSlot = Upload(device, loaded, pixels with { Stream = null });
        loaded.Add(pixels, _streamSlot);
        ref var image = ref _images[_streamSlot];
        _streamUpload = image.Upload;
        image.Upload = null;
        _streamMapped = _streamUpload!.Map<byte>(0);
        _streamReader = new WallpaperTextureReader(_streamPlan);
        return _streamSlot;
    }

    private void RecordStreams(ID3D12GraphicsCommandList commands)
    {
        if (_streamPlan is not { } plan) return;
        int frame = (int)((_seconds / plan.Interval) % plan.FrameCount);
        if (frame == _streamFrame) return;

        // GpuGraphics waits on the preceding frame fence for this non-buffered effect.
        // If a strip is late, keep the current texture and retry without waiting for I/O.
        var source = _streamReader!.TryGet(frame);
        ref readonly var image = ref _images[_streamSlot];
        if (source.IsEmpty)
        {
            if (_streamFrame >= 0) return;
            frame = 0;
        }
        else if (_streamFrame >= 0 || frame != 0)
        {
            var layout = image.Layout.Footprint;
            int stride = (int)layout.Width * 4;
            if (stride == layout.RowPitch)
                source.CopyTo(new Span<byte>(_streamMapped, source.Length));
            else
                for (int y = 0; y < layout.Height; y++)
                    source.Slice(y * stride, stride).CopyTo(new Span<byte>(_streamMapped + y * layout.RowPitch, stride));
        }
        if (_streamFrame >= 0)
            commands.ResourceBarrierTransition(image.Texture, ResourceStates.PixelShaderResource, ResourceStates.CopyDest);
        commands.CopyTextureRegion(new TextureCopyLocation(image.Texture, 0), 0, 0, 0,
            new TextureCopyLocation(_streamUpload!, image.Layout), null);
        commands.ResourceBarrierTransition(image.Texture, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
        _streamFrame = frame;
    }

    private void DisposeStreams()
    {
        _streamReader?.Dispose();
        _streamReader = null;
        _streamPlan = null;
        _streamFrame = -1;
        if (_streamMapped != null)
        {
            _streamUpload!.Unmap(0);
            _streamMapped = null;
        }
        GpuGraphics.DisposeResource(_streamUpload);
        _streamUpload = null;
    }
}
