using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using Vortice.Direct3D12;
using Vortice.DXGI;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private static RootParameter1 CookieBufferParameter() =>
        new(RootParameterType.ConstantBufferView, new RootDescriptor1(5, 0), ShaderVisibility.Pixel);

    private static RootParameter1 CookieTableParameter() =>
        new(new RootDescriptorTable1([new DescriptorRange1(DescriptorRangeType.ShaderResourceView,
            WallpaperMesh.MaxLights, 9)]), ShaderVisibility.Pixel);

    private sealed partial class MeshRenderer
    {
        private int _cookieSlot = -1;
        private bool _spotCookies, _cookieReceivers;
        private uint _cookieTextures, _clampedCookies, _activeCookies;
        internal int CookieBudgetSkips { get; private set; }
        internal int VolumeCookies { get; private set; }

        // SM 5.1 indexes a contiguous table by light slot. Descriptors alias
        // the uploader's immutable textures without another copy of the pixels.
        private void PrepareCookies(WallpaperSceneGpuEffect owner, ID3D12Device device, WallpaperLight[] lights,
            Dictionary<WallpaperPixels, int> loaded, int slot, CancellationToken cancellation)
        {
            _cookieSlot = slot;
            var start = owner._views.GetCPUDescriptorHandleForHeapStart() + slot * owner._stride;
            var view = new ShaderResourceViewDescription
            {
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1 }
            };
            for (int i = 0; i < WallpaperMesh.MaxLights; i++)
            {
                view.Format = Format.R8G8B8A8_UNorm;
                view.Shader4ComponentMapping = ShaderComponentMapping.Default;
                ID3D12Resource? texture = null;
                if (i < lights.Length && lights[i].Cookie is { } cookie)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var index = owner.Upload(device, loaded, cookie);
                    ref var image = ref owner._images[index];
                    texture = image.Texture;
                    view.Format = image.Layout.Footprint.Format;
                    if (view.Format == Format.R8_UNorm)
                        view.Shader4ComponentMapping = ShaderComponentMapping.Encode(0, 0, 0, ShaderComponentMappingSource.ForceValue1);
                    if (lights[i].Volume != null) VolumeCookies++;
                    _spotCookies |= lights[i].Kind == WallpaperLightKind.Spot;
                    _cookieTextures |= 1u << i;
                    if ((cookie.TextureFlags & 2) != 0) _clampedCookies |= 1u << i;
                }
                device.CreateShaderResourceView(texture, view, start + i * owner._stride);
            }
        }

        internal void BindCookies(ID3D12GraphicsCommandList commands, GpuDescriptorHandle views, int stride, uint root)
        {
            commands.SetGraphicsRootConstantBufferView(root, _address + CookieStart);
            commands.SetGraphicsRootDescriptorTable(root + 1, views + _cookieSlot * stride);
        }

        private void UpdateCookie(int index, WallpaperLight source, bool enabled, bool shadow,
            Vector3 direction, in Matrix4x4 world, float outer, float radius, float size)
        {
            uint mask = 1u << index;
            if ((_cookieTextures & mask) == 0) return;
            bool point = source.Kind == WallpaperLightKind.Point;
            bool active = enabled && (point ? shadow && radius > Math.Max(.05f, size) : outer is > 0 and < 1);
            _activeCookies = active && !point ? _activeCookies | mask : _activeCookies & ~mask;
            // Use the same roll and fallback axis as the spot shadow VP, even
            // if shadow casting is disabled or the depth pass has no casters.
            Vector4 projection = default;
            if (active)
            {
                var axis = point ? new Vector3(PointProjectionScale, 0, 0) :
                    Vector3.Normalize(Vector3.Cross(direction, LightUp(world, direction)));
                projection = new(axis, (_clampedCookies & mask) != 0 ? 1 : -1);
            }
            ((Vector4*)(_mapped + CookieStart))[index] = projection;
        }

        // Charge the worst case of a projected RGB lookup and one basis
        // transform per receiving fragment. Omit whole projections on overflow.
        private void ReserveCookies(double pixels, ref double samples, ref double work)
        {
            uint mask = 0;
            CookieBudgetSkips = 0;
            if (pixels > 0)
            {
                for (uint lamps = _activeCookies; lamps != 0; lamps &= lamps - 1)
                {
                    if (pixels > samples || pixels * 64 > work)
                    {
                        CookieBudgetSkips = BitOperations.PopCount(lamps);
                        break;
                    }
                    samples -= pixels;
                    work -= pixels * 64;
                    mask |= 1u << BitOperations.TrailingZeroCount(lamps);
                }
            }
            *(uint*)(_mapped + CookieStart + WallpaperMesh.MaxLights * sizeof(Vector4)) = mask;
        }
    }
}
