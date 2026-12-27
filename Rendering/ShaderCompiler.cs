using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SharpGen.Runtime;
using Vortice.D3DCompiler;
using Vortice.Direct3D;

namespace WinExSpectrumTest.Rendering;

/// <summary>Loads build-time bytecode or a persistent runtime cache; compilation is only a cache-miss fallback.</summary>
internal static partial class ShaderCompiler
{
    // Only initialization calls this cache. Reuse bytecode across sizes and hosts;
    // Lazy also prevents startup warmup and a consumer compiling the same source twice.
    private static readonly ConcurrentDictionary<(string Source, string Entry, string Profile), Lazy<byte[]>> Cache = new();

    private static readonly ReaderWriterLockSlim Maintenance = new();
    private static string _runtimeCacheDirectory = PackagedCacheDirectory;
    internal static string PackagedCacheDirectory => RenderCacheFile.DirectoryFor("ShaderCache");
    internal static void ConfigureCacheDirectory(string directory)
    {
        if (!string.IsNullOrWhiteSpace(directory)) Volatile.Write(ref _runtimeCacheDirectory, directory);
    }

    internal static byte[] Compile(string sourceText, string entry, string profile)
    {
        Maintenance.EnterReadLock();
        try
        {
            var key = (sourceText, entry, profile);
            var lazy = Cache.GetOrAdd(key, static k => new Lazy<byte[]>(
                () => CompileCore(k.Source, k.Entry, k.Profile), LazyThreadSafetyMode.ExecutionAndPublication));
            try
            {
                return lazy.Value;
            }
            catch
            {
                Cache.TryRemove(new System.Collections.Generic.KeyValuePair<(string, string, string), Lazy<byte[]>>(key, lazy));
                throw;
            }
        }
        finally { Maintenance.ExitReadLock(); }
    }

    internal static int Rebuild(Action<Action<string, string, string>> catalog)
    {
        Maintenance.EnterWriteLock();
        try
        {
            Cache.Clear();
            Interlocked.Increment(ref DialectGeneration);
            string directory = CacheDirectory;
            RenderCacheFile.Clear(directory);
            var completed = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            catalog((source, entry, profile) =>
            {
                string key = Key(source, entry, profile);
                if (!completed.Add(key)) return;
                byte[] bytes = CompileNative(source, entry, profile);
                if (!RenderCacheFile.Write(directory, key, bytes))
                    throw new IOException("The application shader cache directory is not writable: " + directory);
            });
            return completed.Count;
        }
        finally { Maintenance.ExitWriteLock(); }
    }

    private static int _compiled, _diskHits;
    internal static int CompilationCount => Volatile.Read(ref _compiled);
    internal static int DiskHitCount => Volatile.Read(ref _diskHits);
    internal static string CacheDirectory => Volatile.Read(ref _runtimeCacheDirectory);

    // Complete source, compiler options, entry point and target profile invalidate bytecode together.
    internal static string Key(string source, string entry, string profile)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            (UsesDxc(profile) ? "dxc-1.9.2609.5/O3/HV2021/cache-v1\n" : "d3dcompiler47/O3/cache-v1\n") +
            (Native16(source) ? "-enable-16bit-types\n" : "") + profile + "\n" + entry + "\n" + source)));

    private static bool Native16(string source) => source.StartsWith("#define MACHI_SHARC 1\n", StringComparison.Ordinal);

    private static bool UsesDxc(string profile) => profile.Contains("_6_", StringComparison.Ordinal);

    private static byte[]? TryReadValid(string directory, string key)
    {
        byte[]? cached = RenderCacheFile.Read(directory, key, 16 * 1024 * 1024);
        if (cached is { Length: >= 32 } && cached.AsSpan(0, 4).SequenceEqual("DXBC"u8))
        {
            Interlocked.Increment(ref _diskHits);
            return cached;
        }
        return null;
    }

    internal static byte[] CompileToDirectory(string source, string entry, string profile, string directory)
    {
        string key = Key(source, entry, profile);
        if (TryReadValid(directory, key) is { } cached) return cached;
        byte[] bytes = CompileNative(source, entry, profile);
        if (!RenderCacheFile.Write(directory, key, bytes))
            throw new IOException("Unable to write shader cache entry: " + Path.Combine(directory, key + ".bin"));
        return bytes;
    }

    private static byte[] CompileCore(string source, string entry, string profile)
    {
        string key = Key(source, entry, profile);
        string runtimeDirectory = CacheDirectory;
        if (TryReadValid(runtimeDirectory, key) is { } runtimeCached) return runtimeCached;
        string packagedDirectory = PackagedCacheDirectory;
        if (!string.Equals(runtimeDirectory, packagedDirectory, StringComparison.OrdinalIgnoreCase) &&
            TryReadValid(packagedDirectory, key) is { } packagedCached)
            return packagedCached;
        byte[] bytes = CompileNative(source, entry, profile);
        RenderCacheFile.Write(runtimeDirectory, key, bytes);
        return bytes;
    }

    private static unsafe byte[] CompileNative(string sourceText, string entry, string profile)
    {
        Interlocked.Increment(ref _compiled);
        if (UsesDxc(profile)) return CompileDxil(sourceText, entry, profile);
        byte[] source = Encoding.UTF8.GetBytes(sourceText);
        fixed (byte* pointer = source)
        {
            var result = Compiler.Compile(pointer, new PointerUSize((nuint)source.Length), "Spectrum.hlsl",
                null, null, entry, profile, ShaderFlags.OptimizationLevel3, EffectFlags.None, out Blob shader, out Blob errors);
            using (shader)
            using (errors)
            {
                if (shader == null || result.Failure)
                    throw new InvalidOperationException($"Shader {entry}: {errors?.AsString()} ({result})");
                byte[] bytes = new byte[(int)(ulong)shader.BufferSize];
                Marshal.Copy(shader.BufferPointer, bytes, 0, bytes.Length);
                return bytes;
            }
        }
    }

    // Builds ship the bytecode. The packaged compiler also services explicit cache rebuilds.
    private static byte[] CompileDxil(string source, string entry, string profile)
    {
        string directory = Directory.CreateTempSubdirectory("Spectrum-DXC-").FullName;
        string input = Path.Combine(directory, "shader.hlsl");
        string output = Path.Combine(directory, "shader.dxil");
        try
        {
            File.WriteAllText(input, source, new UTF8Encoding(false));
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "DXC", "dxc.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
            };
            foreach (string arg in new[] { "-T", profile, "-HV", "2021", "-O3", "-Fo", output })
                start.ArgumentList.Add(arg);
            if (entry.Length > 0)
            {
                start.ArgumentList.Add("-E");
                start.ArgumentList.Add(entry);
            }
            if (Native16(source)) start.ArgumentList.Add("-enable-16bit-types");
            start.ArgumentList.Add(input);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("DXC failed to start.");
            string errors = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0) throw new InvalidOperationException($"DXC {profile} {entry}: {errors}");
            return File.ReadAllBytes(output);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
