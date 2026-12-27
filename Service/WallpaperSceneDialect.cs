using System.Numerics;

namespace WinExSpectrumTest.Service;

internal sealed record WallpaperDialect(WallpaperInstruction[] Instructions, Vector4[] Constants,
    WallpaperPixels?[] Textures, int Samples, int TextureMask) : WallpaperPass(null, 0)
{
    internal WallpaperDialectCompiler.Program? Program { get; init; }
    internal WallpaperPass? NativeFallback { get; init; }
}
