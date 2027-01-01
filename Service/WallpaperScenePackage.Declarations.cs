using System;
using System.Collections.Generic;
using System.IO;
using System.Security;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperScenePackage
{
    private const int MaxDeclarationBytes = 512 * 1024;
    private readonly Dictionary<string, WallpaperDeclaration?> _documents = new(StringComparer.OrdinalIgnoreCase);
    private List<string>? _installations;
    private int _remainingShaderBytes = 16 * MiB;
    private int _remainingReferenceBytes = 64 * MiB;
    private int _lookups = 8192;

    // Cache by actual mount and path, never by the logical material name alone.
    // A broken project override must fail rather than silently selecting a local default.
    internal WallpaperDeclaration? ResolveDeclaration(string name, string scope = "")
    {
        string key = Normalize(name);
        if (!key.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        string scoped = scope.Length == 0 ? key : Normalize(scope + key);
        var declaration = Lookup(key, false) ?? (scoped != key ? Lookup(scoped, false) : null)
            ?? (scoped != key ? Lookup(scoped, true) : null) ?? Lookup(key, true);
        // Even cached JSON can be traversed many times by a file with thousands
        // of references. Bound expanded work separately from bytes read/retained.
        if (declaration == null) return null;
        if (declaration.ByteCount > _remainingReferenceBytes)
        {
            BudgetExceeded = true;
            throw new InvalidDataException("Scene declaration expansion budget exceeded.");
        }
        _remainingReferenceBytes -= declaration.ByteCount;
        return declaration;
    }

    private WallpaperDeclaration? Lookup(string path, bool builtin)
    {
        string cacheKey = builtin ? "builtin:" + path : path;
        if (_documents.TryGetValue(cacheKey, out var cached)) return cached;
        ChargeLookup();
        byte[]? bytes = builtin ? ReadBuiltin(path, ref _metadataRemaining)
            : Read(path, MaxDeclarationBytes, ref _metadataRemaining);
        if (bytes == null) return _documents[cacheKey] = null;
        using var document = ParseJson(bytes);
        return _documents[cacheKey] = new(path,
            builtin ? WallpaperAssetOrigin.Installation : WallpaperAssetOrigin.Project,
            document.RootElement.Clone(), bytes.Length);
    }

    // The caller may inspect declarations but never compile/execute bytes from the asset source.
    private static string ShaderKey(string path)
    {
        string key = Normalize(path);
        if (!key.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase) ||
            !(key.EndsWith(".frag", StringComparison.OrdinalIgnoreCase) ||
              key.EndsWith(".vert", StringComparison.OrdinalIgnoreCase) ||
              key.Equals("shaders/common.h", StringComparison.OrdinalIgnoreCase) ||
              key.StartsWith("shaders/common_", StringComparison.OrdinalIgnoreCase) &&
              key.EndsWith(".h", StringComparison.OrdinalIgnoreCase) &&
              key.LastIndexOf('/') == 7)) throw new InvalidDataException();
        return key;
    }

    internal byte[]? ReadShader(string path, string scope)
    {
        string key = ShaderKey(path);
        ChargeLookup();
        string scoped = scope.Length == 0 ? key : Normalize(scope + key);
        return Read(key, MaxDeclarationBytes, ref _remainingShaderBytes)
            ?? (scoped != key ? Read(scoped, MaxDeclarationBytes, ref _remainingShaderBytes) : null)
            ?? (scoped != key ? ReadBuiltin(scoped, ref _remainingShaderBytes) : null)
            ?? ReadBuiltin(key, ref _remainingShaderBytes);
    }

    internal byte[]? ReadBuiltinShader(string path, string scope)
    {
        string key = ShaderKey(path);
        ChargeLookup();
        return (scope.Length != 0 ? ReadBuiltin(Normalize(scope + key), ref _remainingShaderBytes) : null)
            ?? ReadBuiltin(key, ref _remainingShaderBytes);
    }

    private void ChargeLookup()
    {
        _cancellation.ThrowIfCancellationRequested();
        if (_lookups-- > 0) return;
        BudgetExceeded = true;
        throw new InvalidDataException("Scene declaration lookup budget exceeded.");
    }

    private int _remainingFontBytes = 40 * MiB;

    // The engine's fallback face belongs to the installation. A package
    // with a font of the same name may override only an explicit font.
    internal byte[]? ReadEmojiFallback() =>
        ReadBuiltin("fonts/TwemojiMozilla.ttf", ref _remainingFontBytes, font: true);

    internal byte[]? ReadFont(string name)
    {
        string path = Normalize(name);
        if (!path.StartsWith("fonts/", StringComparison.OrdinalIgnoreCase) ||
            !(path.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) ||
              path.EndsWith(".otf", StringComparison.OrdinalIgnoreCase))) return null;
        ChargeLookup();
        return Read(path, WallpaperFont.FileLimit, ref _remainingFontBytes)
            ?? ReadBuiltin(path, ref _remainingFontBytes, font: true);
    }

    private byte[]? ReadBuiltin(string path, ref int remaining, bool font = false)
    {
        // Restrict the fallback to known asset namespaces, even for malicious references.
        if (font)
        {
            if (!path.StartsWith("fonts/", StringComparison.OrdinalIgnoreCase)) return null;
        }
        else if (!path.StartsWith("effects/", StringComparison.OrdinalIgnoreCase) &&
                 !path.StartsWith("materials/", StringComparison.OrdinalIgnoreCase) &&
                 !path.StartsWith("models/", StringComparison.OrdinalIgnoreCase) &&
                 !path.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase)) return null;
        foreach (string root in Installations())
        {
            _cancellation.ThrowIfCancellationRequested();
            if (WallpaperLibrary.ResolveAsset(root, "assets/" + path) is not { } file) continue;
            using var stream = File.OpenRead(file);
            return ReadBytes(stream, stream.Length, font ? WallpaperFont.FileLimit : MaxDeclarationBytes, ref remaining);
        }
        return null;
    }

    private List<string> Installations()
    {
        if (_installations == null)
        {
            _installations = [];
            foreach (string root in WallpaperLibrary.InstallationDirectories(_cancellation))
            {
                try
                {
                    if (WallpaperBuiltinTextures.IsLocalInstallation(root) && !_installations.Contains(root))
                        _installations.Add(root);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                    or SecurityException or ArgumentException or NotSupportedException)
                {
                    // A disconnected library must not disable project-local content.
                }
            }
        }
        return _installations;
    }
}
