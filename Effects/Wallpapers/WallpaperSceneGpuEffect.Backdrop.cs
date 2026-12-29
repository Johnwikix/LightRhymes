using Vortice.Direct3D12;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private int _backdropSlot = -1;
    private ID3D12Resource? _backdrop;
    internal int BackdropSkips { get; private set; }

    // The host owns this resource and drains the previous submission before
    // rebinding, including same-size rebuilds. Never reuse a stale descriptor.
    private void BindBackdrop(ID3D12Resource? sceneColor)
    {
        if (_backdropSlot < 0) return;
        _backdrop = null;
        if (sceneColor == null) return;
        _targetDevice!.CreateShaderResourceView(sceneColor, null,
            _views.GetCPUDescriptorHandleForHeapStart() + _backdropSlot * _stride);
        _backdrop = sceneColor;
    }

    private static void DrawBackdrop(ID3D12GraphicsCommandList commands, ID3D12Resource scene)
    {
        // The local RGBA8 target is already bound. Only this draw reads
        // the host surface. Its successor samples the local result alone.
        commands.ResourceBarrierTransition(scene, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
        try
        {
            commands.DrawInstanced(4, 1, 0, 0);
        }
        finally
        {
            commands.ResourceBarrierTransition(scene, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
        }
    }
}
