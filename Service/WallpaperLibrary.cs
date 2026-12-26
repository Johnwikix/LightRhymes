using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using System.Text.Json;
using System.Threading;
using Microsoft.Win32;

namespace WinExSpectrumTest.Service;

internal enum WallpaperKind { Video, Scene, Web, Preset, Application, Unknown }

internal sealed record WallpaperProject(string Title, string Directory, WallpaperKind Kind,
    string? MediaPath, string? PreviewPath);

internal sealed record WallpaperCatalog(string[] Roots, WallpaperProject[] Projects, int Unreadable);

/// <summary>Reads local Wallpaper Engine metadata only. No Steam client, scripts or project executables.</summary>
internal static class WallpaperLibrary
{
    private const int MaxManifestBytes = 4 * 1024 * 1024;

    internal static WallpaperCatalog Scan(CancellationToken cancellation) => Scan(
        [
            RegistryPath(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath"),
            RegistryPath(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
            RegistryPath(@"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam", "InstallPath"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam")
        ],
        RegistryPath(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 431960", "InstallLocation"),
        cancellation);

    private static string? RegistryPath(string key, string name)
    {
        try { return Registry.GetValue(key, name, null) as string; }
        catch (Exception ex) when (IsFileError(ex)) { return null; }
    }

    internal static WallpaperCatalog Scan(string?[] steamLocations, string? installation,
        CancellationToken cancellation)
    {
        var steam = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new List<WallpaperProject>();
        int unreadable = 0;
        cancellation.ThrowIfCancellationRequested();
        foreach (string? location in steamLocations)
            if (LocalDirectory(location) is { } directory) steam.Add(directory);

        foreach (string directory in steam)
        {
            libraries.Add(directory);
            foreach (string folder in new[] { "steamapps", "config" })
            {
                string vdf = Path.Combine(directory, folder, "libraryfolders.vdf");
                try
                {
                    if (!File.Exists(vdf) || new FileInfo(vdf).Length > MaxManifestBytes) continue;
                    foreach (string line in File.ReadLines(vdf))
                    {
                        cancellation.ThrowIfCancellationRequested();
                        // Current Steam stores "path" in a numbered block. Older files use "1" "D:\\Games".
                        string[] fields = line.Split('"', 5);
                        if (fields.Length != 5 || (!fields[1].Equals("path", StringComparison.OrdinalIgnoreCase)
                            && !int.TryParse(fields[1], out _))) continue;
                        if (LocalDirectory(fields[3].Replace(@"\\", @"\")) is { } library) libraries.Add(library);
                    }
                }
                catch (Exception ex) when (IsFileError(ex)) { unreadable++; }
            }
        }

        foreach (string library in libraries)
        {
            string apps = Path.Combine(library, "steamapps");
            AddRoot(Path.Combine(apps, "workshop", "content", "431960"));
            AddProjects(Path.Combine(apps, "common", "wallpaper_engine"));
        }
        if (LocalDirectory(installation) is { } installed) AddProjects(installed);

        foreach (string root in roots)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                foreach (string folder in Directory.EnumerateDirectories(root))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (ReadProject(folder) is { } project) items.Add(project);
                    else unreadable++;
                }
            }
            catch (Exception ex) when (IsFileError(ex)) { unreadable++; }
        }
        items.Sort(static (a, b) =>
        {
            int kind = a.Kind.CompareTo(b.Kind);
            return kind != 0 ? kind : StringComparer.CurrentCultureIgnoreCase.Compare(a.Title, b.Title);
        });
        return new([.. roots], [.. items], unreadable);

        void AddProjects(string home)
        {
            foreach (string group in new[] { "myprojects", "backup", "defaultprojects" })
                AddRoot(Path.Combine(home, "projects", group));
        }

        void AddRoot(string path)
        {
            if (Directory.Exists(path)) roots.Add(path);
        }
    }

    private static string? LocalDirectory(string? path)
    {
        if (!IsLocalPath(path)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path!)); }
        catch (Exception ex) when (IsFileError(ex)) { return null; }
    }

    internal static bool IsLocalPath(string? path) =>
        path is { Length: >= 3 and < 32768 } && char.IsAsciiLetter(path[0]) && path[1] == ':'
        && path[2] is '\\' or '/' && path.AsSpan(2).IndexOfAny(':', '\0') < 0;

    internal static bool IsImage(string path) => Path.GetExtension(path).ToLowerInvariant()
        is ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp";

    private static bool IsVideo(string path) => Path.GetExtension(path).ToLowerInvariant()
        is ".mp4" or ".m4v" or ".webm" or ".mkv" or ".mov" or ".avi" or ".wmv" or ".asf"
        or ".mpeg" or ".mpg" or ".ts" or ".m2ts" or ".mts" or ".3gp" or ".3g2" or ".ogv" or ".flv";

    internal static WallpaperProject? ReadProject(string folder)
    {
        try
        {
            if (!IsLocalPath(folder) || IsLink(folder)) return null;
            string manifest = Path.Combine(folder, "project.json");
            if (!File.Exists(manifest) || IsLink(manifest)) return null;
            using var file = File.OpenRead(manifest);
            if (file.Length is 0 or > MaxManifestBytes) return null;
            // Only inspect top-level fields. Workshop authors may use arbitrary shapes for properties.
            using var document = JsonDocument.Parse(file, new JsonDocumentOptions
            {
                AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            string Field(string name) => document.RootElement.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

            string title = Field("title").Trim().ReplaceLineEndings(" ");
            if (title.Length == 0) title = Path.GetFileName(folder);
            if (title.Length > 256) title = title[..256];
            string entry = Field("file");
            WallpaperKind kind = Field("type").Trim().ToLowerInvariant() switch
            {
                "video" => WallpaperKind.Video,
                "scene" => WallpaperKind.Scene,
                "web" => WallpaperKind.Web,
                "preset" => WallpaperKind.Preset,
                "application" => WallpaperKind.Application,
                // Older built-in scenes name their entry after the scene and omit the type.
                "" when document.RootElement.TryGetProperty("preset", out _) => WallpaperKind.Preset,
                "" when IsVideo(entry) => WallpaperKind.Video,
                "" when entry.EndsWith(".json", StringComparison.OrdinalIgnoreCase) => WallpaperKind.Scene,
                "" when entry.EndsWith(".html", StringComparison.OrdinalIgnoreCase) => WallpaperKind.Web,
                _ => WallpaperKind.Unknown
            };
            string preview = Field("preview");
            string? image = IsImage(preview) ? ResolveAsset(folder, preview) : null;
            string? media = kind switch
            {
                WallpaperKind.Video when IsVideo(entry) => ResolveAsset(folder, entry),
                WallpaperKind.Scene or WallpaperKind.Web or WallpaperKind.Preset => image,
                _ => null
            };
            return new(title, folder, kind, media, image);
        }
        catch (Exception ex) when (IsFileError(ex) || ex is JsonException or InvalidOperationException) { return null; }
    }

    private static string? ResolveAsset(string folder, string relative)
    {
        // A project must not direct even the thumbnail loader outside its own directory.
        if (relative.Length is 0 or >= 32768 || Path.IsPathRooted(relative) || relative.Contains(':')) return null;
        string path = folder;
        foreach (string part in relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == ".." || part.EndsWith(' ') || part.EndsWith('.')) return null;
            path = Path.Combine(path, part);
            if (!Path.Exists(path) || IsLink(path)) return null;
        }
        return File.Exists(path) ? path : null;
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException
        or SecurityException or ArgumentException or NotSupportedException;
}
