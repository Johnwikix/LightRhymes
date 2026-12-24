using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SharpGen.Runtime;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using WinExSpectrumTest.Effects.Folia;
using WinExSpectrumTest.Service.FoliaPlugins;

namespace WinExSpectrumTest.Rendering;

internal static partial class ShaderCompiler
{
    private const long MaxPluginMemCacheBytes = 64L * 1024 * 1024;
    private const long MaxPluginDiskCacheBytes = 256L * 1024 * 1024;
    private const int MaxPluginCacheEntries = 256;

    private static readonly object PluginCacheGate = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, byte[] Bytes)>> PluginMemCache = new(StringComparer.Ordinal);
    private static readonly LinkedList<(string Key, byte[] Bytes)> PluginMemLru = new();
    private static long _pluginMemBytes;

    private static readonly Lazy<(string Source, string Hash)> PluginApiInfo = new(() =>
    {
        string source = FoliaShaderLibrary.Load("PluginApi");
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)))[..16];
        return (source, hash);
    });

    /// <summary>Compiles an untrusted community Folia plugin pixel shader strictly from source with sandboxed includes and reflection validation.</summary>
    internal static byte[] CompilePluginPixelShader(
        FoliaPluginShaderSource shader,
        bool isPostPass,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var (apiSource, apiHash) = PluginApiInfo.Value;
        string cacheKey = $"{shader.SourceCompileHash}/{apiHash}/{(isPostPass ? "post" : "bg")}/v2";

        lock (PluginCacheGate)
        {
            if (PluginMemCache.TryGetValue(cacheKey, out var node))
            {
                PluginMemLru.Remove(node);
                PluginMemLru.AddFirst(node);
                return node.Value.Bytes;
            }
        }

        string diskDir = Path.Combine(CacheDirectory, "Plugins");
        string diskFile = Path.Combine(diskDir, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey))) + ".dxbc");
        byte[]? cached = TryReadPluginDisk(diskFile);
        if (cached is not null)
        {
            StorePluginMem(cacheKey, cached);
            return cached;
        }

        token.ThrowIfCancellationRequested();
        var wrapped = new StringBuilder(apiSource.Length + shader.EntrySource.Length + 512);
        wrapped.AppendLine(apiSource);
        wrapped.AppendLine("#line 1 \"" + shader.EntryRelativePath.Replace('"', '_') + "\"");
        wrapped.AppendLine(shader.EntrySource);
        wrapped.AppendLine();
        wrapped.AppendLine("float4 FoliaPluginPS(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target");
        wrapped.AppendLine("{");
        wrapped.AppendLine("    float4 _out = mainImage(uv);");
        wrapped.AppendLine("    _out = FoliaSafeColor(_out);");
        wrapped.AppendLine("    return float4(FoliaToSrgb(_out.rgb), _out.a);");
        wrapped.AppendLine("}");

        byte[] bytecode = CompileWithSandbox(wrapped.ToString(), shader.EntryRelativePath, shader.IncludedSources, token);
        ValidatePluginDxbc(bytecode);

        StorePluginMem(cacheKey, bytecode);
        TryWritePluginDisk(diskDir, diskFile, bytecode);
        return bytecode;
    }

    private static unsafe byte[] CompileWithSandbox(
        string wrappedSource,
        string entryRelativePath,
        IReadOnlyDictionary<string, string> includes,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte[] srcBytes = Encoding.UTF8.GetBytes(wrappedSource);
        byte[] srcNameBytes = Encoding.UTF8.GetBytes(entryRelativePath + "\0");
        byte[] entryBytes = Encoding.ASCII.GetBytes("FoliaPluginPS\0");
        byte[] targetBytes = Encoding.ASCII.GetBytes("ps_5_0\0");

        using var sandbox = new ShaderIncludeSandbox(entryRelativePath, includes);
        nint codePtr = 0;
        nint errPtr = 0;

        fixed (byte* pSrc = srcBytes)
        fixed (byte* pName = srcNameBytes)
        fixed (byte* pEntry = entryBytes)
        fixed (byte* pTarget = targetBytes)
        {
            // D3DCOMPILE_OPTIMIZATION_LEVEL3 = (1 << 15), D3DCOMPILE_ENABLE_STRICTNESS = (1 << 11)
            uint flags = (1u << 15) | (1u << 11);
            int hr = D3DCompileRaw(
                (nint)pSrc,
                (nuint)srcBytes.Length,
                (nint)pName,
                0,
                sandbox.NativePointer,
                (nint)pEntry,
                (nint)pTarget,
                flags,
                0,
                &codePtr,
                &errPtr);

            try
            {
                if (hr < 0 || codePtr == 0)
                {
                    string errText = errPtr != 0 ? ReadBlobString(errPtr) : "";
                    if (!string.IsNullOrEmpty(sandbox.LastError))
                        errText = string.IsNullOrEmpty(errText) ? sandbox.LastError : $"{errText}\n{sandbox.LastError}";
                    throw new InvalidOperationException($"Plugin shader compile failed (0x{hr:X8}): {errText}");
                }
                using var blob = new Blob(codePtr);
                codePtr = 0;
                byte[] bytes = new byte[(int)(ulong)blob.BufferSize];
                Marshal.Copy(blob.BufferPointer, bytes, 0, bytes.Length);
                return bytes;
            }
            finally
            {
                if (codePtr != 0) ReleaseCom(codePtr);
                if (errPtr != 0) ReleaseCom(errPtr);
            }
        }
    }

    private static void ValidatePluginDxbc(byte[] dxbc)
    {
        if (dxbc.Length < 32 || !dxbc.AsSpan(0, 4).SequenceEqual("DXBC"u8))
            throw new InvalidOperationException("Plugin shader did not produce a valid DXBC container.");

        using var reflector = Compiler.Reflect<Vortice.Direct3D12.Shader.ID3D12ShaderReflection>(dxbc);
        if (reflector is null) return;
        var desc = reflector.Description;
        for (uint i = 0; i < desc.BoundResources; i++)
        {
            var res = reflector.GetResourceBindingDescription(i);
            bool allowed = res.Type switch
            {
                ShaderInputType.ConstantBuffer => res.BindPoint is 0 or 1,
                ShaderInputType.Texture => res.BindPoint <= 7,
                ShaderInputType.Sampler => res.BindPoint <= 3,
                _ => false
            };
            if (!allowed)
                throw new InvalidOperationException($"Plugin shader uses disallowed resource binding '{res.Name}' ({res.Type} slot {res.BindPoint}).");
        }
    }

    private static void StorePluginMem(string key, byte[] bytes)
    {
        lock (PluginCacheGate)
        {
            if (PluginMemCache.TryGetValue(key, out var existing))
            {
                PluginMemLru.Remove(existing);
                PluginMemLru.AddFirst(existing);
                return;
            }
            var node = PluginMemLru.AddFirst((key, bytes));
            PluginMemCache[key] = node;
            _pluginMemBytes += bytes.Length;
            while ((_pluginMemBytes > MaxPluginMemCacheBytes || PluginMemLru.Count > MaxPluginCacheEntries) && PluginMemLru.Last is { } last)
            {
                PluginMemLru.RemoveLast();
                PluginMemCache.Remove(last.Value.Key);
                _pluginMemBytes -= last.Value.Bytes.Length;
            }
        }
    }

    private static byte[]? TryReadPluginDisk(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length >= 32 && bytes.AsSpan(0, 4).SequenceEqual("DXBC"u8))
                return bytes;
        }
        catch { }
        return null;
    }

    private static void TryWritePluginDisk(string dir, string path, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);

            // Best-effort bounded disk cache eviction.
            var files = new DirectoryInfo(dir).GetFiles("*.dxbc");
            if (files.Length > MaxPluginCacheEntries)
            {
                Array.Sort(files, static (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
                long total = 0;
                foreach (var f in files) total += f.Length;
                for (int i = 0; i < files.Length && (files.Length - i > MaxPluginCacheEntries || total > MaxPluginDiskCacheBytes); i++)
                {
                    total -= files[i].Length;
                    try { files[i].Delete(); } catch { }
                }
            }
        }
        catch { }
    }

    private static unsafe string ReadBlobString(nint blobPtr)
    {
        var vtbl = *(void***)blobPtr;
        var getPtr = (delegate* unmanaged[Stdcall]<nint, nint>)vtbl[3];
        var getSize = (delegate* unmanaged[Stdcall]<nint, nuint>)vtbl[4];
        nint p = getPtr(blobPtr);
        nuint sz = getSize(blobPtr);
        if (p == 0 || sz == 0) return "";
        int len = (int)Math.Min(sz, 8192);
        return Marshal.PtrToStringUTF8(p, len) ?? "";
    }

    private static unsafe void ReleaseCom(nint comPtr)
    {
        var vtbl = *(void***)comPtr;
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2];
        release(comPtr);
    }

    [LibraryImport("d3dcompiler_47.dll", EntryPoint = "D3DCompile")]
    private static unsafe partial int D3DCompileRaw(
        nint pSrcData,
        nuint srcDataSize,
        nint pSourceName,
        nint pDefines,
        nint pInclude,
        nint pEntrypoint,
        nint pTarget,
        uint flags1,
        uint flags2,
        nint* ppCode,
        nint* ppErrorMsgs);
}
