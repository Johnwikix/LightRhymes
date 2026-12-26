using System;
using System.IO;
using System.Security;
using System.Threading;

namespace WinExSpectrumTest.Service;

/// <summary>Optional shared maps. No installation path or filename comes from the scene.</summary>
internal static class WallpaperBuiltinTextures
{
    internal static byte[]? Read(string key, CancellationToken cancellation)
    {
        string? relative = key switch
        {
            "util/noise" => "assets/materials/util/noise.tex",
            "util/clouds_256" => "assets/materials/util/clouds_256.tex",
            "particle/fog/fog1" => "assets/materials/particle/fog/fog1.tex",
            "particle/fog/fog3" => "assets/materials/particle/fog/fog3.tex",
            _ => null
        };
        if (relative == null) return null;
        cancellation.ThrowIfCancellationRequested();
        foreach (string root in WallpaperLibrary.InstallationDirectories(cancellation))
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                if (!IsLocalInstallation(root) || WallpaperLibrary.ResolveAsset(root, relative) is not { } path) continue;
                using var file = File.OpenRead(path);
                if (file.Length is < 55 or > 1024 * 1024) continue;
                var bytes = new byte[(int)file.Length];
                file.ReadExactly(bytes);
                if (bytes.AsSpan().StartsWith("TEXV0005\0TEXI0001\0"u8)) return bytes;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException
                or ArgumentException or NotSupportedException)
            {
                // Steam libraries can be moved, disconnected or inaccessible.
            }
        }
        return null;
    }

    private static bool IsLocalInstallation(string root)
    {
        if (!WallpaperLibrary.IsLocalPath(root) || new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable))
            return false;
        for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent)
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return WallpaperLibrary.ResolveAsset(root, "wallpaper64.exe") != null;
    }
}
