using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Text.Json;
using System.Threading;
using Microsoft.Win32;

namespace WinExSpectrumTest.Service;

internal enum WallpaperKind { Video, Scene }

internal sealed record WallpaperProject(string Title, string Directory, WallpaperKind Kind,
    string? MediaPath, string? PreviewPath);

internal sealed record WallpaperCatalog(string[] Roots, WallpaperProject[] Projects, int Unreadable);

/// <summary>Reads local Wallpaper Engine metadata only. No Steam client, scripts or project executables.</summary>
internal static class WallpaperLibrary
{
    private const int MaxManifestBytes = 4 * 1024 * 1024;

    private static string?[] SteamLocations() =>
    [
        RegistryPath(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath"),
        RegistryPath(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
        RegistryPath(@"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam", "InstallPath"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam")
    ];

    private static string? InstalledPath() =>
        RegistryPath(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 431960", "InstallLocation");

    internal static WallpaperCatalog Scan(CancellationToken cancellation) =>
        Scan(SteamLocations(), InstalledPath(), cancellation);

    internal static IEnumerable<string> InstallationDirectories(CancellationToken cancellation)
    {
        if (LocalDirectory(InstalledPath()) is { } installed) yield return installed;
        foreach (string library in SteamLibraries(SteamLocations(), cancellation, out _))
        {
            string apps = Path.Combine(library, "steamapps");
            if (File.Exists(Path.Combine(apps, "appmanifest_431960.acf")))
                yield return Path.Combine(apps, "common", "wallpaper_engine");
        }
    }

    private static string? RegistryPath(string key, string name)
    {
        try { return Registry.GetValue(key, name, null) as string; }
        catch (Exception ex) when (IsFileError(ex)) { return null; }
    }

    private static HashSet<string> SteamLibraries(string?[] steamLocations, CancellationToken cancellation,
        out int unreadable)
    {
        var steam = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        unreadable = 0;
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

        return libraries;
    }

    internal static WallpaperCatalog Scan(string?[] steamLocations, string? installation,
        CancellationToken cancellation)
    {
        var libraries = SteamLibraries(steamLocations, cancellation, out int unreadable);
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new List<WallpaperProject>();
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
                    try
                    {
                        // A well-formed project of another type is deliberately excluded.
                        if (ReadProjectCore(folder) is { } project) items.Add(project);
                    }
                    catch (Exception ex) when (IsProjectError(ex)) { unreadable++; }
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

    private static bool IsImage(string path) => Path.GetExtension(path).ToLowerInvariant()
        is ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp";

    private static readonly string[] VideoExtensions =
    [
        ".mp4", ".m4v", ".webm", ".mkv", ".mov", ".avi", ".wmv", ".asf", ".mpeg", ".mpg", ".ts",
        ".m2ts", ".mts", ".3gp", ".3g2", ".ogv", ".flv", ".m2v", ".mpv", ".mp4v", ".3gpp", ".3gpp2",
        ".m2t", ".mpe", ".vob", ".divx", ".wtv", ".dvr-ms", ".f4v", ".mxf", ".hevc", ".h264", ".h265"
    ];

    internal static string[] PickerExtensions => [.. VideoExtensions, ".json"];

    private static bool IsVideo(string path) =>
        VideoExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    internal static bool IsProjectPath(string path) =>
        Path.GetFileName(path).Equals("project.json", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSourcePath(string? path) =>
        IsLocalPath(path) && (IsProjectPath(path!) || IsVideo(path!));

    internal static JsonDocument ReadManifest(string folder)
    {
        if (!IsLocalPath(folder) || IsLink(folder)) throw new InvalidDataException();
        string manifest = Path.Combine(folder, "project.json");
        if (IsLink(manifest)) throw new InvalidDataException();
        using var file = File.OpenRead(manifest);
        if (file.Length is 0 or > MaxManifestBytes) throw new InvalidDataException();
        return JsonDocument.Parse(file, new JsonDocumentOptions
        {
            AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip
        });
    }

    private static string Field(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    internal static WallpaperKind? ReadKind(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
        if (root.TryGetProperty("preset", out _)) return null;
        if (root.TryGetProperty("type", out var type) && type.ValueKind != JsonValueKind.String) return null;
        string entry = Field(root, "file");
        return Field(root, "type").Trim().ToLowerInvariant() switch
        {
            "video" => WallpaperKind.Video,
            "scene" => WallpaperKind.Scene,
            // Older built-in scenes omit their type.
            "" when IsVideo(entry) => WallpaperKind.Video,
            "" when entry.EndsWith(".json", StringComparison.OrdinalIgnoreCase) => WallpaperKind.Scene,
            _ => null
        };
    }

    internal static WallpaperProject? ReadProject(string folder)
    {
        try { return ReadProjectCore(folder); }
        catch (Exception ex) when (IsProjectError(ex)) { return null; }
    }

    private static WallpaperProject? ReadProjectCore(string folder)
    {
        using var document = ReadManifest(folder);
        JsonElement root = document.RootElement;
        if (ReadKind(root) is not { } kind) return null;
        string title = Field(root, "title").Trim().ReplaceLineEndings(" ");
        if (title.Length == 0) title = Path.GetFileName(folder);
        if (title.Length > 256) title = title[..256];
        string entry = Field(root, "file");
        string? media = kind == WallpaperKind.Scene ? Path.Combine(folder, "project.json")
            : IsVideo(entry) ? ResolveAsset(folder, entry) : null;
        string preview = Field(root, "preview");
        string? image = IsImage(preview) ? ResolveAsset(folder, preview) : null;
        return new(title, folder, kind, media, image);
    }

    internal static string? ResolveAsset(string folder, string relative)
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

    private static bool IsProjectError(Exception ex) => IsFileError(ex)
        || ex is JsonException or InvalidOperationException or InvalidDataException;

    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException
        or SecurityException or ArgumentException or NotSupportedException;
}
