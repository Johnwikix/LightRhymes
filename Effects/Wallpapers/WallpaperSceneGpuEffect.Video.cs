using System;
using Vortice.Direct3D12;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private bool _hasVideo;
    private long _videoFrame;

    private sealed class VideoUpload : IDisposable
    {
        private readonly int _slot;
        private readonly WallpaperVideo _clip;
        private readonly ID3D12Resource _upload;
        private readonly byte* _mapped;
        private readonly WallpaperVideoReader _reader;
        private long _frame;
        private bool _initialized;

        internal VideoUpload(int slot, WallpaperVideo clip, ID3D12Resource upload)
        {
            _slot = slot;
            _clip = clip;
            _upload = upload;
            _mapped = upload.Map<byte>(0);
            try { _reader = new(clip); }
            catch
            {
                upload.Unmap(0);
                throw;
            }
        }

        internal bool Record(WallpaperSceneGpuEffect scene, ID3D12GraphicsCommandList commands)
        {
            // Multiple draws can share a texture. The preceding frame fence
            // covers the persistent upload. Never rewrite it twice in a list.
            if (_reader.Failure != null) return false;
            if (_frame == scene._videoFrame) return _reader.Current;
            _frame = scene._videoFrame;
            double time = scene._seconds % _clip.Duration;
            int epoch = 0;
            if (_clip.Controller is { } script && scene._scripts?.HasResult(script) == true)
            {
                var value = scene._scripts[script];
                time = value.X;
                epoch = (int)value.Y;
            }
            var pixels = _reader.Request(time, epoch);
            if (pixels.IsEmpty) return _reader.Current;
            ref readonly var image = ref scene._images[_slot];
            int stride = _clip.Width * 4;
            int pitch = (int)image.Layout.Footprint.RowPitch;
            if (pitch == stride) pixels.CopyTo(new Span<byte>(_mapped, pixels.Length));
            else
                for (int y = 0; y < _clip.Height; y++)
                    pixels.Slice(y * stride, stride).CopyTo(new Span<byte>(_mapped + y * pitch, stride));
            if (_initialized)
                commands.ResourceBarrierTransition(image.Texture, ResourceStates.PixelShaderResource, ResourceStates.CopyDest);
            commands.CopyTextureRegion(new TextureCopyLocation(image.Texture, 0), 0, 0, 0,
                new TextureCopyLocation(_upload, image.Layout), null);
            commands.ResourceBarrierTransition(image.Texture, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
            _initialized = true;
            return true;
        }

        public void Dispose()
        {
            _reader.Dispose();
            _upload.Unmap(0);
            GpuGraphics.DisposeResource(_upload);
        }
    }
}
