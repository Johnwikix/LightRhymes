using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace WinExSpectrumTest.Effects.Folia.Scripting;

/// <summary>NativeAOT-safe P/Invoke bindings to Spectrum.FoliaScript.dll (QuickJS-ng).</summary>
internal static unsafe partial class FoliaScriptNative
{
    private const string Library = "Spectrum.FoliaScript";

    [LibraryImport(Library, EntryPoint = "FoliaScript_GetAbiVersion")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial uint GetAbiVersion();

    [LibraryImport(Library, EntryPoint = "FoliaScript_GetEngineVersion")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial byte* GetEngineVersion();

    [LibraryImport(Library, EntryPoint = "FoliaScript_Create")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int Create(FoliaScriptConfig* config, nint* outSession);

    [LibraryImport(Library, EntryPoint = "FoliaScript_Compile")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int Compile(nint session, byte* utf8Source, uint sourceLength, byte* utf8FileName);

    [LibraryImport(Library, EntryPoint = "FoliaScript_Prepare")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int Prepare(nint session, FoliaScriptSongData* song);

    [LibraryImport(Library, EntryPoint = "FoliaScript_GetItalicRequests")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int GetItalicRequests(nint session, uint* glyphIndices, uint capacity, uint* outRequired);

    [LibraryImport(Library, EntryPoint = "FoliaScript_BindFinalAtlas")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int BindFinalAtlas(nint session, FoliaScriptSongData* song);

    // Intentionally omits [SuppressGCTransition]: frames may run for milliseconds or trigger GC/timeout.
    [LibraryImport(Library, EntryPoint = "FoliaScript_Frame")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int Frame(
        nint session,
        FoliaScriptFrameInput* input,
        FoliaScriptFrameBuffers* buffers,
        FoliaScriptFrameOutput* output);

    [LibraryImport(Library, EntryPoint = "FoliaScript_GetLastError")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int GetLastError(nint session, FoliaScriptError* outError);

    [LibraryImport(Library, EntryPoint = "FoliaScript_GetStats")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int GetStats(nint session, FoliaScriptStats* outStats);

    [LibraryImport(Library, EntryPoint = "FoliaScript_RequestCancel")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void RequestCancel(nint session);

    [LibraryImport(Library, EntryPoint = "FoliaScript_Destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void Destroy(nint session);
}
