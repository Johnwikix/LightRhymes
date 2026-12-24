using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace WinExSpectrumTest.Rendering;

/// <summary>Zero-reflection, 2-slot ID3DInclude COM vtable (Open/Close only, NOT IUnknown) resolving solely from an in-memory snapshot.</summary>
internal sealed unsafe class ShaderIncludeSandbox : IDisposable
{
    internal const int MaxIncludeDepth = 4;
    internal const int MaxExpandedBytes = 1024 * 1024;
    private const int E_FAIL = unchecked((int)0x80004005);

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DIncludeVtbl
    {
        internal delegate* unmanaged[Stdcall]<nint, int, byte*, nint, nint*, uint*, int> Open;
        internal delegate* unmanaged[Stdcall]<nint, nint, int> Close;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DIncludeNative
    {
        internal D3DIncludeVtbl* Vtbl;
        internal GCHandle SelfHandle;
    }

    private readonly IReadOnlyDictionary<string, string> _sources;
    private readonly Dictionary<nint, string> _parentByBuffer = [];
    private readonly List<string> _stack = [];
    private int _expandedBytes;
    private D3DIncludeVtbl* _vtbl;
    private D3DIncludeNative* _native;
    private bool _disposed;

    internal nint NativePointer => (nint)_native;
    internal string? LastError { get; private set; }

    internal ShaderIncludeSandbox(string entryPath, IReadOnlyDictionary<string, string> includedSources)
    {
        _sources = includedSources;
        _stack.Add(NormalizeKey(entryPath));

        _vtbl = (D3DIncludeVtbl*)NativeMemory.Alloc((nuint)sizeof(D3DIncludeVtbl));
        _vtbl->Open = &OpenCallback;
        _vtbl->Close = &CloseCallback;

        _native = (D3DIncludeNative*)NativeMemory.Alloc((nuint)sizeof(D3DIncludeNative));
        _native->Vtbl = _vtbl;
        _native->SelfHandle = GCHandle.Alloc(this);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int OpenCallback(nint thisPtr, int includeType, byte* pFileName, nint pParentData, nint* ppData, uint* pBytes)
    {
        try
        {
            if (thisPtr == 0 || pFileName == null || ppData == null || pBytes == null)
                return E_FAIL;
            *ppData = 0;
            *pBytes = 0;

            var inst = (D3DIncludeNative*)thisPtr;
            if (!inst->SelfHandle.IsAllocated || inst->SelfHandle.Target is not ShaderIncludeSandbox self)
                return E_FAIL;

            if (includeType != 0) // D3D_INCLUDE_LOCAL only; reject system includes (<...>)
            {
                self.LastError = "System #include <...> is not permitted.";
                return E_FAIL;
            }

            if (self._stack.Count > MaxIncludeDepth)
            {
                self.LastError = $"#include nesting exceeds maximum depth ({MaxIncludeDepth}).";
                return E_FAIL;
            }

            string rawName = Marshal.PtrToStringAnsi((nint)pFileName) ?? "";
            if (rawName.Length == 0 || rawName.Contains(':') || rawName.StartsWith('/') || rawName.StartsWith('\\') || rawName.Contains(".."))
            {
                self.LastError = $"Unsafe #include path '{rawName}'.";
                return E_FAIL;
            }

            string parentKey = pParentData != 0 && self._parentByBuffer.TryGetValue(pParentData, out var found)
                ? found : self._stack[^1];
            string parentDir = Path.GetDirectoryName(parentKey.Replace('/', Path.DirectorySeparatorChar)) ?? "";
            string combined = string.IsNullOrEmpty(parentDir) ? rawName : Path.Combine(parentDir, rawName);
            string key = NormalizeKey(combined);

            foreach (var active in self._stack)
            {
                if (string.Equals(active, key, StringComparison.OrdinalIgnoreCase))
                {
                    self.LastError = $"Cyclic #include detected for '{key}'.";
                    return E_FAIL;
                }
            }

            if (!self._sources.TryGetValue(key, out string? sourceText))
            {
                self.LastError = $"Included file '{key}' not found in plugin snapshot.";
                return E_FAIL;
            }

            byte[] utf8 = Encoding.UTF8.GetBytes(sourceText);
            if (self._expandedBytes + utf8.Length > MaxExpandedBytes)
            {
                self.LastError = "Total expanded #include size exceeds 1 MiB limit.";
                return E_FAIL;
            }
            self._expandedBytes += utf8.Length;

            nint mem = (nint)NativeMemory.Alloc((nuint)Math.Max(1, utf8.Length));
            if (utf8.Length > 0)
                Marshal.Copy(utf8, 0, mem, utf8.Length);

            self._parentByBuffer[mem] = key;
            self._stack.Add(key);
            *ppData = mem;
            *pBytes = (uint)utf8.Length;
            return 0; // S_OK
        }
        catch
        {
            return E_FAIL;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int CloseCallback(nint thisPtr, nint pData)
    {
        try
        {
            if (thisPtr == 0 || pData == 0) return 0;
            var inst = (D3DIncludeNative*)thisPtr;
            if (inst->SelfHandle.IsAllocated && inst->SelfHandle.Target is ShaderIncludeSandbox self)
            {
                if (self._parentByBuffer.Remove(pData) && self._stack.Count > 1)
                    self._stack.RemoveAt(self._stack.Count - 1);
            }
            NativeMemory.Free((void*)pData);
            return 0;
        }
        catch
        {
            return E_FAIL;
        }
    }

    private static string NormalizeKey(string path) =>
        path.Replace('\\', '/').TrimStart('/');

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var ptr in _parentByBuffer.Keys)
            NativeMemory.Free((void*)ptr);
        _parentByBuffer.Clear();
        if (_native != null)
        {
            if (_native->SelfHandle.IsAllocated) _native->SelfHandle.Free();
            NativeMemory.Free(_native);
            _native = null;
        }
        if (_vtbl != null)
        {
            NativeMemory.Free(_vtbl);
            _vtbl = null;
        }
    }
}
