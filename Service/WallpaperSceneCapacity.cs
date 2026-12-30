namespace WinExSpectrumTest.Service;

// Bounds for a second, optional placement. The base scene and single texture
// limits are unchanged. The renderer bills projected and local additions
// together, even if the loader's local sample account has room left.
internal static class WallpaperSceneCapacity
{
    private const int Mi = 1024 * 1024;
    internal const int TargetPixels = 40 * Mi;
    internal const int TargetBytes = 4 * TargetPixels;
    internal const int Work = 96 * Mi;
    internal const int ExtraReads = 256 * Mi;
    internal const int VariableReads = 128 * Mi;
    internal const int LocalReads = WallpaperScene.LocalSampleLimit + VariableReads;
}
