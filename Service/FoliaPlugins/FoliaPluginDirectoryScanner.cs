using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WinExSpectrumTest.Manager;
using WinExSpectrumTest.Model;

namespace WinExSpectrumTest.Service.FoliaPlugins;

internal sealed record FoliaPluginScanResult(
    IReadOnlyList<FoliaPluginDefinition> Plugins,
    IReadOnlyList<FoliaPluginDiagnostic> GlobalDiagnostics,
    bool DirectoryUnavailable,
    bool HasRetryableIoErrors);

/// <summary>Safe, lock-free directory scanner for Folia mode plugins with strict limits and content hashing.</summary>
internal sealed class FoliaPluginDirectoryScanner
{
    internal const int MaxPluginDirectories = 128;
    internal const int MaxFilesPerPlugin = 64;
    internal const int MaxSubdirectoriesPerPlugin = 64;
    internal const long MaxPluginTotalBytes = 16L * 1024 * 1024;
    internal const int MaxManifestBytes = 64 * 1024;
    internal const int MaxScriptBytes = 512 * 1024;
    internal const int MaxShaderBytes = 256 * 1024;
    internal const int MaxTextureBytes = 4 * 1024 * 1024;
    internal const int MaxPrecompiledBytes = 2 * 1024 * 1024;

    private static readonly HashSet<string> IgnoredDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".state", ".git", ".vs", "__MACOSX", "node_modules"
    };

    private readonly Version _hostVersion;
    private readonly FoliaPluginQuarantineStore _quarantine;
    private readonly FoliaPluginTextureDecoder _textureDecoder;
    private long _revisionCounter;

    internal FoliaPluginDirectoryScanner(
        Version hostVersion,
        FoliaPluginQuarantineStore quarantine,
        FoliaPluginTextureDecoder textureDecoder)
    {
        _hostVersion = hostVersion;
        _quarantine = quarantine;
        _textureDecoder = textureDecoder;
    }

    internal async Task<FoliaPluginScanResult> ScanAsync(
        string rootDirectory,
        IReadOnlyDictionary<string, FoliaPluginDefinition>? previousById,
        CancellationToken token)
    {
        var globalDiagnostics = new List<FoliaPluginDiagnostic>();
        var discovered = new List<FoliaPluginDefinition>();
        bool retryableIo = false;

        if (!Directory.Exists(rootDirectory))
        {
            return new([], [], DirectoryUnavailable: false, HasRetryableIoErrors: false);
        }

        string[] topDirs;
        try
        {
            if (Directory.GetParent(rootDirectory) is not { } parent
                || (parent.Attributes & FileAttributes.ReparsePoint) != 0 || IsReparsePoint(rootDirectory))
            {
                globalDiagnostics.Add(new("ReparsePointRoot", rootDirectory, 0, 0, "Plugin directories cannot be symlinks or junctions."));
                return new([], globalDiagnostics, DirectoryUnavailable: true, HasRetryableIoErrors: false);
            }
            topDirs = Directory.GetDirectories(rootDirectory);
            Array.Sort(topDirs, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            globalDiagnostics.Add(new("DirectoryUnavailable", rootDirectory, 0, 0, ex.Message));
            return new([], globalDiagnostics, DirectoryUnavailable: true, HasRetryableIoErrors: true);
        }

        int processed = 0;
        foreach (string dir in topDirs)
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(name) || name.StartsWith('.') || IgnoredDirectoryNames.Contains(name))
                continue;
            if (processed++ >= MaxPluginDirectories)
            {
                globalDiagnostics.Add(new("TooManyPlugins", rootDirectory, 0, 0, $"Exceeded maximum plugin directory limit ({MaxPluginDirectories})."));
                break;
            }
            if (IsReparsePoint(dir))
            {
                globalDiagnostics.Add(new("ReparsePoint", name, 0, 0, "Symbolic links and junctions are not permitted."));
                continue;
            }

            var resolved = ResolvePluginDirectory(dir, out string? resolveError);
            if (resolved is null)
            {
                if (resolveError is not null)
                    globalDiagnostics.Add(new("AmbiguousFolder", name, 0, 0, resolveError));
                continue;
            }

            var (def, hadIo) = await LoadPluginAsync(resolved, name, token).ConfigureAwait(false);
            if (hadIo) retryableIo = true;
            if (def is not null) discovered.Add(def);
        }

        // Duplicate ID resolution: preserve already-active folder if present; on initial conflict block both.
        var grouped = discovered.GroupBy(p => p.Id, StringComparer.Ordinal).ToList();
        var finalList = new List<FoliaPluginDefinition>(discovered.Count);

        foreach (var group in grouped)
        {
            var items = group.ToList();
            if (items.Count == 1)
            {
                finalList.Add(items[0]);
                continue;
            }

            string? preferredPath = previousById != null && previousById.TryGetValue(group.Key, out var prev)
                ? prev.DirectoryPath : null;
            bool hasPreferred = preferredPath != null && items.Any(p => PathsEqual(p.DirectoryPath, preferredPath));

            foreach (var item in items)
            {
                bool keep = hasPreferred && PathsEqual(item.DirectoryPath, preferredPath!);
                if (keep)
                {
                    finalList.Add(item);
                }
                else
                {
                    var diags = new List<FoliaPluginDiagnostic>(item.Diagnostics)
                    {
                        new("DuplicateId", item.FolderName, 0, 0, $"Duplicate plugin id '{item.Id}'.")
                    };
                    finalList.Add(item with { Status = FoliaPluginStatus.DuplicateId, Diagnostics = diags });
                }
            }
        }

        finalList.Sort((a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        return new(finalList, globalDiagnostics, DirectoryUnavailable: false, HasRetryableIoErrors: retryableIo);
    }

    private static string? ResolvePluginDirectory(string topDir, out string? error)
    {
        error = null;
        string directManifest = Path.Combine(topDir, "manifest.json");
        if (File.Exists(directManifest))
            return topDir;

        // Allow 1-level nested archive extraction folder.
        string[] children;
        try { children = Directory.GetDirectories(topDir); }
        catch { return null; }

        var candidates = new List<string>();
        foreach (string child in children)
        {
            string cname = Path.GetFileName(child);
            if (string.IsNullOrEmpty(cname) || cname.StartsWith('.') || IgnoredDirectoryNames.Contains(cname))
                continue;
            if (IsReparsePoint(child)) continue;
            if (File.Exists(Path.Combine(child, "manifest.json")))
                candidates.Add(child);
        }

        if (candidates.Count == 1) return candidates[0];
        if (candidates.Count > 1)
            error = $"Multiple nested manifest.json files found under '{Path.GetFileName(topDir)}'.";
        return null;
    }

    private async Task<(FoliaPluginDefinition? Definition, bool RetryableIo)> LoadPluginAsync(
        string pluginDir,
        string displayFolder,
        CancellationToken token)
    {
        bool retryableIo = false;
        var diagnostics = new List<FoliaPluginDiagnostic>();
        string fullRoot = Path.GetFullPath(pluginDir);
        string rootPrefix = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        if (!CheckDirectoryBounds(fullRoot, out string? boundErr, out bool boundIo))
        {
            if (boundIo) retryableIo = true;
            diagnostics.Add(new("LimitExceeded", displayFolder, 0, 0, boundErr!));
            return (CreateInvalid($"community.invalid.{SanitizeFolderId(displayFolder)}", fullRoot, displayFolder, diagnostics), retryableIo);
        }

        string manifestPath = Path.Combine(fullRoot, "manifest.json");
        byte[]? manifestBytes = TryReadFileBounded(manifestPath, rootPrefix, MaxManifestBytes, out bool manifestIo, out string? readErr);
        if (manifestIo) retryableIo = true;
        if (manifestBytes is null)
        {
            diagnostics.Add(new("ManifestReadFailed", "manifest.json", 0, 0, readErr ?? "Unable to read manifest.json."));
            return (CreateInvalid($"community.invalid.{SanitizeFolderId(displayFolder)}", fullRoot, displayFolder, diagnostics), retryableIo);
        }

        if (!FoliaPluginManifestValidator.CheckDuplicateJsonKeys(manifestBytes, out string? jsonErr))
        {
            diagnostics.Add(new("ManifestInvalidJson", "manifest.json", 0, 0, jsonErr ?? "Invalid manifest JSON."));
            return (CreateInvalid($"community.invalid.{SanitizeFolderId(displayFolder)}", fullRoot, displayFolder, diagnostics), retryableIo);
        }

        FoliaPluginManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(manifestBytes, SettingsJsonContext.Default.FoliaPluginManifest);
        }
        catch (JsonException ex)
        {
            diagnostics.Add(new("ManifestInvalidJson", "manifest.json", (int)(ex.LineNumber ?? 0), (int)(ex.BytePositionInLine ?? 0), ex.Message));
            return (CreateInvalid($"community.invalid.{SanitizeFolderId(displayFolder)}", fullRoot, displayFolder, diagnostics), retryableIo);
        }
        if (manifest is null)
        {
            diagnostics.Add(new("ManifestEmpty", "manifest.json", 0, 0, "manifest.json is empty."));
            return (CreateInvalid($"community.invalid.{SanitizeFolderId(displayFolder)}", fullRoot, displayFolder, diagnostics), retryableIo);
        }

        var validation = FoliaPluginManifestValidator.Validate(manifest, _hostVersion);
        string pluginId = FoliaSettings.IsValidCommunityId(manifest.Id)
            ? manifest.Id!
            : $"community.invalid.{SanitizeFolderId(displayFolder)}";

        var names = manifest.Name ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["default"] = displayFolder };
        var descs = manifest.Description;

        if (!validation.Ok)
        {
            diagnostics.Add(new(validation.Status.ToString(), "manifest.json", 0, 0, validation.ErrorMessage ?? "Invalid manifest."));
            return (new FoliaPluginDefinition(
                pluginId, manifest.Version ?? "0.0.0", fullRoot, displayFolder, "", Interlocked.Increment(ref _revisionCounter),
                names, descs, manifest.Author, manifest.License, manifest.Entry ?? "mode.js", [],
                validation.Capabilities, validation.BackgroundMode, validation.BloomStrength,
                [], validation.Parameters, null, null, validation.Status, diagnostics), retryableIo);
        }

        // Read script entry.
        FoliaPluginManifestValidator.IsSafeRelativePath(manifest.Entry, out string entryRel);
        string entryFull = Path.Combine(fullRoot, entryRel.Replace('/', Path.DirectorySeparatorChar));
        byte[]? scriptBytes = TryReadFileBounded(entryFull, rootPrefix, MaxScriptBytes, out bool scriptIo, out string? scriptErr);
        if (scriptIo) retryableIo = true;
        if (scriptBytes is null)
        {
            diagnostics.Add(new("MissingEntry", entryRel, 0, 0, scriptErr ?? "Unable to read script entry."));
            return (new FoliaPluginDefinition(
                pluginId, manifest.Version!, fullRoot, displayFolder, "", Interlocked.Increment(ref _revisionCounter),
                names, descs, manifest.Author, manifest.License, entryRel, [],
                validation.Capabilities, validation.BackgroundMode, validation.BloomStrength,
                [], validation.Parameters, null, null, FoliaPluginStatus.MissingEntry, diagnostics), retryableIo);
        }

        // Load optional shaders into immutable memory snapshots.
        var bgShader = LoadShaderSource(fullRoot, rootPrefix, manifest.BackgroundShader, "background", diagnostics, ref retryableIo);
        var postShader = LoadShaderSource(fullRoot, rootPrefix, manifest.PostShader, "post", diagnostics, ref retryableIo);

        // Validate optional static texture headers off the UI thread; full RGBA8 decode is deferred until scene prep.
        var textures = new List<FoliaPluginTextureBinding>();
        long decodedTotal = 0;
        if (manifest.Textures is { Count: > 0 })
        {
            foreach (var tm in manifest.Textures.OrderBy(t => t.Slot))
            {
                FoliaPluginManifestValidator.IsSafeRelativePath(tm.File, out string texRel);
                string texFull = Path.Combine(fullRoot, texRel.Replace('/', Path.DirectorySeparatorChar));
                byte[]? texRaw = TryReadFileBounded(texFull, rootPrefix, MaxTextureBytes, out bool texIo, out string? texErr);
                if (texIo) retryableIo = true;
                if (texRaw is null)
                {
                    diagnostics.Add(new("TextureReadFailed", texRel, 0, 0, texErr ?? "Unable to read texture."));
                    continue;
                }
                string rawHash = Convert.ToHexStringLower(SHA256.HashData(texRaw));
                int texWidth = 0, texHeight = 0;
                try
                {
                    var header = await _textureDecoder.ValidateHeaderAsync(texRaw, token).ConfigureAwait(false);
                    texWidth = header.Width;
                    texHeight = header.Height;
                    decodedTotal += header.DecodedBytes;
                    if (decodedTotal > FoliaPluginTextureDecoder.MaxPerPluginDecodedBytes)
                        diagnostics.Add(new("TextureMemoryLimit", texRel, 0, 0, "Plugin decoded textures exceed 64 MiB limit."));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    diagnostics.Add(new("TextureDecodeFailed", texRel, 0, 0, ex.Message));
                }

                textures.Add(new FoliaPluginTextureBinding(
                    tm.Slot,
                    texRel,
                    tm.ColorSpace == "linear" ? FoliaPluginTextureColorSpace.Linear : FoliaPluginTextureColorSpace.Srgb,
                    tm.Filter == "point" ? FoliaPluginTextureFilter.Point : FoliaPluginTextureFilter.Linear,
                    tm.Address == "wrap" ? FoliaPluginTextureAddress.Wrap : FoliaPluginTextureAddress.Clamp,
                    texRaw,
                    rawHash,
                    Decoded: null,
                    Width: texWidth,
                    Height: texHeight));
            }
        }

        // Compute length-prefixed ContentHash over manifest, script, shaders, and raw texture bytes.
        string contentHash = ComputeContentHash(manifestBytes, entryRel, scriptBytes, bgShader, postShader, textures);

        var status = diagnostics.Any(d => d.Code is "ShaderReadFailed" or "TextureReadFailed" or "TextureDecodeFailed" or "TextureMemoryLimit")
            ? FoliaPluginStatus.Invalid
            : FoliaPluginStatus.Ready;

        if (status == FoliaPluginStatus.Ready && _quarantine.IsQuarantined(pluginId, contentHash, out var qEntry))
        {
            status = FoliaPluginStatus.Quarantined;
            diagnostics.Add(new("Quarantined", entryRel, 0, 0, $"Quarantined: {qEntry?.Reason} ({qEntry?.Phase})"));
        }

        return (new FoliaPluginDefinition(
            pluginId,
            manifest.Version!,
            fullRoot,
            displayFolder,
            contentHash,
            Interlocked.Increment(ref _revisionCounter),
            names,
            descs,
            manifest.Author,
            manifest.License,
            entryRel,
            scriptBytes,
            validation.Capabilities,
            validation.BackgroundMode,
            validation.BloomStrength,
            textures,
            validation.Parameters,
            bgShader,
            postShader,
            status,
            diagnostics), retryableIo);
    }

    private FoliaPluginShaderSource? LoadShaderSource(
        string fullRoot,
        string rootPrefix,
        FoliaPluginShaderManifest? shaderManifest,
        string stageName,
        List<FoliaPluginDiagnostic> diagnostics,
        ref bool retryableIo)
    {
        if (shaderManifest is null) return null;
        FoliaPluginManifestValidator.IsSafeRelativePath(shaderManifest.Entry, out string entryRel);
        string entryFull = Path.Combine(fullRoot, entryRel.Replace('/', Path.DirectorySeparatorChar));
        byte[]? entryBytes = TryReadFileBounded(entryFull, rootPrefix, MaxShaderBytes, out bool io, out string? err);
        if (io) retryableIo = true;
        if (entryBytes is null)
        {
            diagnostics.Add(new("ShaderReadFailed", entryRel, 0, 0, err ?? $"Unable to read {stageName} shader."));
            return null;
        }

        string entrySource = NormalizeShaderText(entryBytes);
        var includes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        CollectLocalIncludes(fullRoot, rootPrefix, entryRel, entrySource, includes, 0, diagnostics, ref retryableIo);

        byte[]? precompiledBytes = null;
        string? precompiledRel = null;
        if (!string.IsNullOrEmpty(shaderManifest.Precompiled))
        {
            FoliaPluginManifestValidator.IsSafeRelativePath(shaderManifest.Precompiled, out precompiledRel);
            string preFull = Path.Combine(fullRoot, precompiledRel.Replace('/', Path.DirectorySeparatorChar));
            precompiledBytes = TryReadFileBounded(preFull, rootPrefix, MaxPrecompiledBytes, out bool preIo, out _);
            if (preIo) retryableIo = true;
        }

        string sourceHash = ComputeSourceCompileHash(stageName, entryRel, entrySource, includes);
        return new FoliaPluginShaderSource(
            entryRel, entrySource, includes, sourceHash, precompiledRel, precompiledBytes, shaderManifest.PrecompiledHash);
    }

    private static void CollectLocalIncludes(
        string fullRoot,
        string rootPrefix,
        string parentRel,
        string parentSource,
        Dictionary<string, string> includes,
        int depth,
        List<FoliaPluginDiagnostic> diagnostics,
        ref bool retryableIo)
    {
        if (depth >= 4) return;
        string parentDir = Path.GetDirectoryName(parentRel.Replace('/', Path.DirectorySeparatorChar)) ?? "";
        using var reader = new StringReader(parentSource);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            ReadOnlySpan<char> trimmed = line.AsSpan().TrimStart();
            if (!trimmed.StartsWith("#include", StringComparison.Ordinal)) continue;
            trimmed = trimmed[8..].TrimStart();
            if (trimmed.IsEmpty || trimmed[0] != '"') continue;
            int close = trimmed[1..].IndexOf('"');
            if (close < 0) continue;
            string incRaw = trimmed.Slice(1, close).ToString();
            string combined = string.IsNullOrEmpty(parentDir) ? incRaw : Path.Combine(parentDir, incRaw);
            if (!FoliaPluginManifestValidator.IsSafeRelativePath(combined, out string incRel))
            {
                diagnostics.Add(new("ShaderReadFailed", parentRel, 0, 0, $"Unsafe #include path '{incRaw}'."));
                continue;
            }
            if (includes.ContainsKey(incRel)) continue;
            string incFull = Path.Combine(fullRoot, incRel.Replace('/', Path.DirectorySeparatorChar));
            byte[]? bytes = TryReadFileBounded(incFull, rootPrefix, MaxShaderBytes, out bool io, out string? err);
            if (io) retryableIo = true;
            if (bytes is null)
            {
                diagnostics.Add(new("ShaderReadFailed", incRel, 0, 0, err ?? $"Missing include '{incRel}'."));
                continue;
            }
            string norm = NormalizeShaderText(bytes);
            includes[incRel] = norm;
            CollectLocalIncludes(fullRoot, rootPrefix, incRel, norm, includes, depth + 1, diagnostics, ref retryableIo);
        }
    }

    internal static string NormalizeShaderText(byte[] utf8Bytes)
    {
        int start = utf8Bytes.Length >= 3 && utf8Bytes[0] == 0xEF && utf8Bytes[1] == 0xBB && utf8Bytes[2] == 0xBF ? 3 : 0;
        string text = Encoding.UTF8.GetString(utf8Bytes, start, utf8Bytes.Length - start);
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    private static string ComputeContentHash(
        byte[] manifestBytes,
        string entryRel,
        byte[] scriptBytes,
        FoliaPluginShaderSource? bg,
        FoliaPluginShaderSource? post,
        List<FoliaPluginTextureBinding> textures)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Feed(string label, byte[] data)
        {
            byte[] labelBytes = Encoding.UTF8.GetBytes(label);
            Span<byte> len = stackalloc byte[8];
            BitConverter.TryWriteBytes(len[..4], labelBytes.Length);
            BitConverter.TryWriteBytes(len[4..], data.Length);
            hash.AppendData(len);
            hash.AppendData(labelBytes);
            hash.AppendData(data);
        }
        Feed("manifest.json", manifestBytes);
        Feed("entry:" + entryRel, scriptBytes);
        if (bg is not null)
        {
            Feed("bg:" + bg.EntryRelativePath, Encoding.UTF8.GetBytes(bg.EntrySource));
            foreach (var inc in bg.IncludedSources.OrderBy(k => k.Key, StringComparer.Ordinal))
                Feed("bg-inc:" + inc.Key, Encoding.UTF8.GetBytes(inc.Value));
            if (bg.PrecompiledBytes is not null) Feed("bg-cso:" + bg.PrecompiledRelativePath, bg.PrecompiledBytes);
        }
        if (post is not null)
        {
            Feed("post:" + post.EntryRelativePath, Encoding.UTF8.GetBytes(post.EntrySource));
            foreach (var inc in post.IncludedSources.OrderBy(k => k.Key, StringComparer.Ordinal))
                Feed("post-inc:" + inc.Key, Encoding.UTF8.GetBytes(inc.Value));
            if (post.PrecompiledBytes is not null) Feed("post-cso:" + post.PrecompiledRelativePath, post.PrecompiledBytes);
        }
        foreach (var tex in textures.OrderBy(t => t.Slot))
            Feed($"tex:{tex.Slot}:{tex.RelativePath}", tex.RawBytes);
        return "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static string ComputeSourceCompileHash(
        string stageName,
        string entryRel,
        string entrySource,
        IReadOnlyDictionary<string, string> includes)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Feed(string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            Span<byte> len = stackalloc byte[4];
            BitConverter.TryWriteBytes(len, bytes.Length);
            hash.AppendData(len);
            hash.AppendData(bytes);
        }
        Feed("folia-plugin-hlsl-v1");
        Feed("d3dcompiler47/O3/strict/ps_5_0/FoliaPluginPS");
        Feed(stageName);
        Feed(entryRel);
        Feed(entrySource);
        foreach (var pair in includes.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            Feed(pair.Key);
            Feed(pair.Value);
        }
        return "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static bool CheckDirectoryBounds(string fullRoot, out string? error, out bool retryableIo)
    {
        error = null;
        retryableIo = false;
        int files = 0, dirs = 0;
        long totalBytes = 0;
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((fullRoot, 0));
        try
        {
            while (stack.Count > 0)
            {
                var (cur, depth) = stack.Pop();
                if (depth > 4)
                {
                    error = "Plugin directory depth exceeds limit (4).";
                    return false;
                }
                if (IsReparsePoint(cur))
                {
                    error = "Symlink/junction detected inside plugin directory.";
                    return false;
                }
                foreach (string f in Directory.EnumerateFiles(cur))
                {
                    if (++files > MaxFilesPerPlugin)
                    {
                        error = $"Plugin exceeds maximum file count ({MaxFilesPerPlugin}).";
                        return false;
                    }
                    var info = new FileInfo(f);
                    if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        error = "Symlink file detected inside plugin directory.";
                        return false;
                    }
                    totalBytes += info.Length;
                    if (totalBytes > MaxPluginTotalBytes)
                    {
                        error = "Plugin exceeds maximum total size (16 MiB).";
                        return false;
                    }
                }
                foreach (string sub in Directory.EnumerateDirectories(cur))
                {
                    if (++dirs > MaxSubdirectoriesPerPlugin)
                    {
                        error = $"Plugin exceeds maximum directory count ({MaxSubdirectoriesPerPlugin}).";
                        return false;
                    }
                    stack.Push((sub, depth + 1));
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            retryableIo = ex is IOException;
            error = ex.Message;
            return false;
        }
    }

    private static byte[]? TryReadFileBounded(
        string fullPath,
        string rootPrefix,
        int maxBytes,
        out bool retryableIo,
        out string? error)
    {
        retryableIo = false;
        error = null;
        try
        {
            string normalized = Path.GetFullPath(fullPath);
            if (!normalized.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                error = "Path escapes plugin directory.";
                return null;
            }
            // Check every intermediate segment for reparse points.
            string rel = normalized[rootPrefix.Length..];
            string cur = rootPrefix.TrimEnd(Path.DirectorySeparatorChar);
            foreach (string seg in rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                cur = Path.Combine(cur, seg);
                if (!File.Exists(cur) && !Directory.Exists(cur))
                {
                    error = $"Missing file '{rel.Replace('\\', '/')}'.";
                    return null;
                }
                if (IsReparsePoint(cur))
                {
                    error = "Symlink/junction path segment is not permitted.";
                    return null;
                }
            }
            using var fs = new FileStream(normalized, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = fs.Length;
            if (length > maxBytes)
            {
                error = $"File exceeds maximum size ({maxBytes} bytes).";
                return null;
            }
            if (length > 0)
            {
                byte[] direct = new byte[(int)length];
                int offset = 0;
                int read;
                while (offset < direct.Length && (read = fs.Read(direct, offset, direct.Length - offset)) > 0)
                    offset += read;
                if (offset < direct.Length)
                    return direct.AsSpan(0, offset).ToArray();
                int extra = fs.ReadByte();
                if (extra < 0)
                    return direct;
                using var ms = new MemoryStream(Math.Min(maxBytes, direct.Length + 16 * 1024));
                ms.Write(direct);
                ms.WriteByte((byte)extra);
                byte[] buf = new byte[16 * 1024];
                long total = ms.Length;
                while ((read = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    total += read;
                    if (total > maxBytes)
                    {
                        error = $"File grew beyond maximum size ({maxBytes} bytes).";
                        return null;
                    }
                    ms.Write(buf, 0, read);
                }
                return ms.ToArray();
            }
            else
            {
                using var ms = new MemoryStream();
                byte[] buf = new byte[16 * 1024];
                long total = 0;
                int read;
                while ((read = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    total += read;
                    if (total > maxBytes)
                    {
                        error = $"File grew beyond maximum size ({maxBytes} bytes).";
                        return null;
                    }
                    ms.Write(buf, 0, read);
                }
                return ms.ToArray();
            }
        }
        catch (IOException ex)
        {
            retryableIo = true;
            error = ex.Message;
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private FoliaPluginDefinition CreateInvalid(string id, string fullRoot, string displayFolder, List<FoliaPluginDiagnostic> diagnostics) =>
        new(id, "0.0.0", fullRoot, displayFolder, "", Interlocked.Increment(ref _revisionCounter),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["default"] = displayFolder },
            null, null, null, "mode.js", [], new FoliaPluginCapabilities(),
            FoliaPluginBackgroundMode.Shared, 0.8f, [], [], null, null, FoliaPluginStatus.Invalid, diagnostics);

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return false; }
    }

    private static string SanitizeFolderId(string name)
    {
        var sb = new StringBuilder(Math.Min(32, name.Length));
        foreach (char c in name.ToLowerInvariant())
        {
            if (sb.Length >= 32) break;
            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-') sb.Append(c);
            else sb.Append('-');
        }
        string s = sb.ToString().Trim('-');
        return s.Length == 0 ? "unknown" : s;
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(
            Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
}
