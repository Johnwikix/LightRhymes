using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using WinExSpectrumTest.Helper;

namespace WinExSpectrumTest.Canvas;

/// <summary>Sample only for an active parallax scene, including click-through wallpaper windows.</summary>
internal sealed class WallpaperPointerSource(nint hwnd, CancellationToken lifetime)
{
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern unsafe int GetClientRect(nint window, int* rect);

    internal unsafe Vector2 Sample(int width, int height)
    {
        int* rect = stackalloc int[4];
        WindowHelper.POINT origin = default;
        if (lifetime.IsCancellationRequested || hwnd == 0 || GetClientRect(hwnd, rect) == 0 ||
            !WindowHelper.ClientToScreen(hwnd, ref origin) || !WindowHelper.GetCursorPos(out var point))
            return new(.5f);
        // The render surface is centered inside the symmetric visualizer margin.
        // All coordinates are physical pixels, even on a secondary display at negative X.
        return Normalize(point.X - origin.X, point.Y - origin.Y, rect[2], rect[3], width, height);
    }

    internal static Vector2 Normalize(int x, int y, int clientWidth, int clientHeight, int width, int height)
    {
        if ((uint)x >= (uint)clientWidth || (uint)y >= (uint)clientHeight || width <= 0 || height <= 0)
            return new(.5f);
        return Vector2.Clamp(new((x - (clientWidth - width) * .5f) / width,
            (y - (clientHeight - height) * .5f) / height), Vector2.Zero, Vector2.One);
    }
}
