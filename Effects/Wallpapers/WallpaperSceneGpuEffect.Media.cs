using System;
using System.Collections.Generic;
using System.IO;
using Vortice.Direct3D12;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;
using Channels = WinExSpectrumTest.Service.WallpaperScriptCapabilities;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private sealed class MediaUpload(int slot, WallpaperPixels pixels, ID3D12Resource upload)
    {
        internal readonly int Slot = slot;
        internal readonly bool Previous = pixels.Media == WallpaperMediaSlot.Previous;
        internal readonly byte[] Fallback = pixels.Data;
        internal readonly ID3D12Resource Upload = upload;
        internal byte* Mapped;
        internal bool Initialized;
        internal WallpaperArtwork? Uploaded;
    }

    private List<MediaUpload>? _mediaUploads;
    private object? _mediaEpoch;
    private WallpaperArtwork? _currentArt, _previousArt;

    private void AttachArtwork(int slot, WallpaperPixels pixels, ref Image image)
    {
        if (pixels.Width != WallpaperArtwork.Side || pixels.Height != WallpaperArtwork.Side ||
            pixels.Data.Length != WallpaperArtwork.Length ||
            image.Layout.Footprint.RowPitch != WallpaperArtwork.Side * 4) throw new InvalidDataException();
        var upload = new MediaUpload(slot, pixels, image.Upload!);
        (_mediaUploads ??= []).Add(upload);
        image.Upload = null;
        upload.Mapped = upload.Upload.Map<byte>(0);
    }

    private void RecordArtwork(ID3D12GraphicsCommandList commands)
    {
        if (_mediaUploads == null) return;
        const Channels required = Channels.Media | Channels.Thumbnail;
        var access = _binding?.Granted;
        bool allowed = access != null && (access.Channels & required) == required;
        var art = allowed ? access!.ReadArtwork?.Invoke() : null;
        if (access != _binding?.Granted) art = null;
        if (art == null || _mediaEpoch != access?.Epoch)
        {
            _currentArt = _previousArt = null;
            _mediaEpoch = access?.Epoch;
        }
        // Pending marks a track replacement, not a missing thumbnail.
        // Keep the outgoing cover for the authored crossfade only.
        if (art == WallpaperArtwork.Pending)
        {
            if (_currentArt != null) _previousArt = _currentArt;
            _currentArt = null;
        }
        else if (_currentArt != art)
        {
            if (_currentArt != null) _previousArt = _currentArt;
            _currentArt = art;
        }
        foreach (var upload in _mediaUploads)
        {
            var next = upload.Previous ? _previousArt : _currentArt;
            if (upload.Initialized && upload.Uploaded == next) continue;
            // The non-buffered scene waits for the previous submission before
            // recording. Persistent staging is reused only after that fence.
            (next?.Pixels ?? upload.Fallback).AsSpan().CopyTo(new Span<byte>(upload.Mapped, WallpaperArtwork.Length));
            ref readonly var image = ref _images[upload.Slot];
            if (upload.Initialized)
                commands.ResourceBarrierTransition(image.Texture, ResourceStates.PixelShaderResource, ResourceStates.CopyDest);
            commands.CopyTextureRegion(new TextureCopyLocation(image.Texture, 0), 0, 0, 0,
                new TextureCopyLocation(upload.Upload, image.Layout), null);
            commands.ResourceBarrierTransition(image.Texture, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
            upload.Initialized = true;
            upload.Uploaded = next;
        }
    }

    private void DisposeArtwork()
    {
        if (_mediaUploads == null) return;
        foreach (var upload in _mediaUploads)
        {
            if (upload.Mapped != null) upload.Upload.Unmap(0);
            GpuGraphics.DisposeResource(upload.Upload);
        }
        _mediaUploads = null;
        _currentArt = _previousArt = null;
        _mediaEpoch = null;
    }
}
