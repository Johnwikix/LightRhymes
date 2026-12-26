using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using WinExSpectrumTest.Helper;

namespace WinExSpectrumTest.Canvas;

/// <summary>Sample only for an active pointer-dependent scene. NaN means outside or unavailable.</summary>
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
            return new(float.NaN);
        int x = point.X - origin.X, y = point.Y - origin.Y;
        if ((uint)x >= (uint)rect[2] || (uint)y >= (uint)rect[3] || width <= 0 || height <= 0 ||
            Math.Abs(2d * x - rect[2]) > width || Math.Abs(2d * y - rect[3]) > height)
            return new(float.NaN);
        // The render surface is centered inside the symmetric visualizer margin.
        // All coordinates are physical pixels, even on a secondary display at negative X.
        return Normalize(x, y, rect[2], rect[3], width, height);
    }

    internal static Vector2 Normalize(int x, int y, int clientWidth, int clientHeight, int width, int height)
    {
        if ((uint)x >= (uint)clientWidth || (uint)y >= (uint)clientHeight || width <= 0 || height <= 0)
            return new(.5f);
        return Vector2.Clamp(new((x - (clientWidth - width) * .5f) / width,
            (y - (clientHeight - height) * .5f) / height), Vector2.Zero, Vector2.One);
    }
}
