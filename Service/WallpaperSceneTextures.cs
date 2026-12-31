using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WinExSpectrumTest.Service;

// Only the native picker supplies a source path. The persisted selection is
// opaque, and a copied selection cannot address another project, window or key.
internal sealed record WallpaperSceneTexture(WallpaperScriptStorage.Location Location, string Property)
{
    internal const int MaxBytes = 16 * 1024 * 1024;
    internal const int MaxPixels = 16 * 1024 * 1024;
    private const string Prefix = "image:";
    private static readonly SemaphoreSlim Imports = new(1, 1);

    internal static bool IsSelection(string value) => value.Length == Prefix.Length + 32 &&
        value.StartsWith(Prefix, StringComparison.Ordinal) && Guid.TryParseExact(value.AsSpan(Prefix.Length), "N", out _);

    private string FileName(string selection, bool create)
    {
        if (!IsSelection(selection)) throw new InvalidDataException();
        string scope = Path.GetFullPath(Location.Project).ToUpperInvariant() + '\0' + Location.Window.ToString("N") +
            '\0' + Property + '\0' + selection;
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
        string root = Path.Combine(Location.Root, "SceneTextures");
        if (create) Directory.CreateDirectory(root);
        CheckDirectories(new DirectoryInfo(root));
        return Path.Combine(root, key + ".image");
    }

    private static void CheckDirectories(DirectoryInfo? folder)
    {
        for (; folder != null; folder = folder.Parent)
            if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
    }

    private static WallpaperPixels ReadFile(string path, ref int bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException();
        using var stream = File.OpenRead(path);
        long length = stream.Length;
        if (length is <= 0 or > MaxBytes || length > bytes) throw new InvalidDataException();
        bytes -= (int)length;
        byte[] data = new byte[length];
        stream.ReadExactly(data);
        if (data[0] != 137 && !(length >= 2 && data[0] == 255 && data[1] == 216))
            throw new InvalidDataException();
        return WallpaperTexture.Decode(data, MaxPixels, token);
    }

    internal WallpaperPixels Read(string selection, ref int bytes, CancellationToken token) =>
        ReadFile(FileName(selection, create: false), ref bytes, token);

    // The settings editor only checks accessibility. Full frame validation
    // and resource admission belong to the scene loader.
    internal bool Available(string selection)
    {
        if (!IsSelection(selection)) return false;
        try
        {
            var file = new FileInfo(FileName(selection, create: false));
            return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
                file.Length is > 0 and <= MaxBytes;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    internal async Task<string> ImportAsync(string pickedPath, CancellationToken token)
    {
        if (!WallpaperLibrary.IsLocalPath(pickedPath) ||
            Path.GetExtension(pickedPath).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png"))
            throw new InvalidDataException();
        await Imports.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var file = new FileInfo(pickedPath);
            CheckDirectories(file.Directory);
            int budget = MaxBytes;
            var encoded = ReadFile(file.FullName, ref budget, token);
            // Validate the complete frame, including its decoded dimensions,
            // before changing the previous selection or making a file visible.
            await WallpaperBitmapDecoder.DecodeAsync(encoded, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            string selection = Prefix + Guid.NewGuid().ToString("N");
            string path = FileName(selection, create: true);
            string temp = path + ".tmp";
            var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (output) output.Write(encoded.Data);
                token.ThrowIfCancellationRequested();
                File.Move(temp, path);
                return selection;
            }
            catch
            {
                File.Delete(temp);
                throw;
            }
        }
        finally { Imports.Release(); }
    }

    internal void Delete(string selection)
    {
        if (!IsSelection(selection)) return;
        try { File.Delete(FileName(selection, create: false)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { AppLog.Caught(error); }
    }
}

internal sealed partial class WallpaperScenePackage
{
    internal bool MatchesProject(string path) => WallpaperLibrary.IsLocalPath(path) &&
        WallpaperLibrary.IsProjectPath(path) &&
        string.Equals(_folder, Path.GetDirectoryName(Path.GetFullPath(path)), StringComparison.OrdinalIgnoreCase);
}

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private int _remainingImportBytes = 64 * 1024 * 1024;

        // The VFS cache is case insensitive, while property names are ordinal.
        private static string ImportKey(string name) => "\0import\0" + Convert.ToHexString(Encoding.UTF8.GetBytes(name));
        private WallpaperPixels? ImportedTexture(string name) =>
            _textures.TryGetValue(ImportKey(name), out var pixels) ? pixels : null;

        private bool HasImportedTexture(string name)
        {
            if (properties.Plan?.TextureSelection(name) is not { Length: > 0 }) return false;
            string key = ImportKey(name);
            foreach (var path in _textures.Keys)
                if (path.StartsWith(key, StringComparison.Ordinal) &&
                    (path.Length == key.Length || path[key.Length] == '\0')) return true;
            return false;
        }

        // Null with no limitation means the authored empty default. The static
        // image is then the intended source, including its atlas or video.
        private WallpaperPixels? SelectedTexture(string name, out WallpaperSceneLimitations issue,
            double width = 0, double height = 0)
        {
            issue = WallpaperSceneLimitations.Material;
            var row = Field(properties.DeclaredProperties, name);
            if (Text(row, "type") != "scenetexture" ||
                Field(row, "value") is not { ValueKind: JsonValueKind.String } value) return null;
            string? selection = properties.Plan == null ? "" : properties.Plan.TextureSelection(name);
            if (selection == "")
            {
                if (value.ValueEquals("")) issue = WallpaperSceneLimitations.None;
                return null;
            }
            if (selection == null || properties.Plan?.Source.Storage is not { } location ||
                !assets.MatchesProject(location.Project)) return null;
            string key = ImportKey(name);
            bool bounded = decode != null && width is >= 1 and <= 16384 && height is >= 1 and <= 16384;
            if (bounded) key += FormattableString.Invariant($"\0{Math.Ceiling(width)}x{Math.Ceiling(height)}");
            if (_textures.TryGetValue(key, out var cached))
            {
                issue = WallpaperSceneLimitations.None;
                return cached;
            }
            if (_remainingTextureReads <= 0 || _textures.Count + _images.Count >= 1024 ||
                _remainingImportBytes <= 0 || _remainingLogical <= 0 || _remainingPixels <= 0)
            {
                issue = WallpaperSceneLimitations.Budget;
                return null;
            }
            _remainingTextureReads--;
            cancellation.ThrowIfCancellationRequested();
            try
            {
                var source = new WallpaperSceneTexture(location, name).Read(selection, ref _remainingImportBytes, cancellation);
                // A large replacement must not turn a small sprite's effects
                // into full-resolution passes. Never upscale, crop or stretch.
                double scale = bounded ? Math.Min(Math.Ceiling(width) / source.Width,
                    Math.Ceiling(height) / source.Height) : 1;
                int w = scale < 1 ? Math.Max(1, (int)Math.Round(source.Width * scale)) : source.Width;
                int h = scale < 1 ? Math.Max(1, (int)Math.Round(source.Height * scale)) : source.Height;
                int pixels = checked(source.Width * source.Height);
                if (w * h > _remainingPixels || pixels > _remainingLogical)
                {
                    issue = WallpaperSceneLimitations.Budget;
                    return null;
                }
                _remainingLogical -= pixels;
                if (scale < 1)
                    source = WallpaperBitmapDecoder.DecodeAsync(source, cancellation, (w, h)).GetAwaiter().GetResult();
                else if (decode != null) source = decode(source, cancellation);
                if (!ReserveTexture(source))
                {
                    issue = WallpaperSceneLimitations.Budget;
                    return null;
                }
                _newTextures.Add((key, false));
                issue = WallpaperSceneLimitations.None;
                return _textures[key] = source;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
                ArgumentException or NotSupportedException or System.Runtime.InteropServices.COMException)
            {
                cancellation.ThrowIfCancellationRequested();
                return null;
            }
        }
    }
}
