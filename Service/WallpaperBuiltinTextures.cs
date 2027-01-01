using System;
using System.IO;
using System.Security;
using System.Threading;

namespace WinExSpectrumTest.Service;

/// <summary>Optional maps below a local installation's materials directory.</summary>
internal static class WallpaperBuiltinTextures
{
    // This clamped single-channel map is an effect input, not a default
    // for model materials. Keep it out of the shared logical-name lookup.
    internal static byte[]? ReadBlendGradient(CancellationToken cancellation)
    {
        var bytes = ReadInstalled("assets/materials/gradient/blend_gradient.tex", cancellation);
        return bytes != null && WallpaperTexture.IsStaticMask(bytes) ? bytes : null;
    }

    internal static byte[]? Read(string key, CancellationToken cancellation)
    {
        string? relative = key switch
        {
            "util/noise" => "assets/materials/util/noise.tex",
            "gradient/gradient_toon_smooth" => "assets/materials/gradient/gradient_toon_smooth.tex",
            "gradient/gradient_iridescent" => "assets/materials/gradient/gradient_iridescent.tex",
            "util/black" => "assets/materials/util/black.tex",
            "util/noflow" => "assets/materials/util/noflow.tex",
            "util/white" => "assets/materials/util/white.tex",
            "util/flatnormal" => "assets/materials/util/flatnormal.tex",
            "util/clouds_256" => "assets/materials/util/clouds_256.tex",
            "util/perlin_256" => "assets/materials/util/perlin_256.tex",
            _ when IsSpriteMap(key) || key.StartsWith("cookie/", StringComparison.Ordinal) && ValidMapName(key)
                => "assets/materials/" + key + ".tex",
            _ => null
        };
        return relative == null ? null : ReadInstalled(relative, cancellation);
    }

    private static byte[]? ReadInstalled(string relative, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        foreach (string root in WallpaperLibrary.InstallationDirectories(cancellation))
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                if (!IsLocalInstallation(root) || WallpaperLibrary.ResolveAsset(root, relative) is not { } path) continue;
                using var file = File.OpenRead(path);
                if (file.Length is < 55 or > 4 * 1024 * 1024) continue;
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

    internal static bool IsSpriteMap(string key) =>
        (key.StartsWith("particle/", StringComparison.Ordinal) || key.StartsWith("sprites/", StringComparison.Ordinal)) &&
        ValidMapName(key);

    private static bool ValidMapName(string key)
    {
        if (key.Length > 128) return false;
        foreach (var range in key.AsSpan().Split('/'))
        {
            var segment = key.AsSpan(range);
            if (segment.IsEmpty || segment.ContainsAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789_-"))
                return false;
        }
        return true;
    }

    internal static bool IsLocalInstallation(string root)
    {
        if (!WallpaperLibrary.IsLocalPath(root) || new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable))
            return false;
        for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent)
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return WallpaperLibrary.ResolveAsset(root, "wallpaper64.exe") != null;
    }
}
