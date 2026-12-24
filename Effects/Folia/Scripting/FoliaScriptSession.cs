using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Folia.Scripting;

/// <summary>Owns a single QuickJS-ng runtime/context with exclusive single-thread ownership transitions.</summary>
internal sealed unsafe class FoliaScriptSession : IDisposable
{
    private nint _handle;
    private int _disposed;
    private int _faulted;
    private int _consecutiveSoftOverruns;
    private int _softWindowCount;
    private readonly byte[] _softHistory = new byte[120];
    private int _softCursor;

    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    internal bool IsFaulted => Volatile.Read(ref _faulted) != 0;
    internal FoliaScriptErrorInfo? LastError { get; private set; }
    internal string[] GlyphTexts { get; private set; } = [];

    private FoliaScriptSession(nint handle)
    {
        _handle = handle;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SegmentTextCallback(char* text, int length, int* offsets, int capacity)
    {
        try
        {
            if (text == null || length <= 0 || offsets == null || capacity <= 0) return 0;
            var str = new string(text, 0, length);
            int[] parsed = StringInfo.ParseCombiningCharacters(str);
            int count = Math.Min(parsed.Length, capacity);
            for (int i = 0; i < count; i++) offsets[i] = parsed[i];
            return count;
        }
        catch
        {
            return -1;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static double PlanFromSingleCallback(float value)
    {
        try { return FoliaPlanNumber.FromSingle(value); }
        catch { return value; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static float PlanToSingleCallback(double value)
    {
        try { return FoliaPlanNumber.ToSingle(value); }
        catch { return (float)value; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ClassifyCodeUnitCallback(ushort codeUnit)
    {
        try
        {
            char c = (char)codeUnit;
            uint flags = 0;
            if (FoliaLyricLayoutWords.IsWhitespace(c)) flags |= FoliaScriptConstants.CharWhitespace;
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (char.IsLetterOrDigit(c) || cat == UnicodeCategory.ModifierLetter)
                flags |= FoliaScriptConstants.CharWordStart;
            if (c is (>= '\u4e00' and <= '\u9fa5') or (>= '\u3040' and <= '\u30ff') or (>= '\uac00' and <= '\ud7af'))
                flags |= FoliaScriptConstants.CharHasCjk;
            flags |= ((uint)cat << FoliaScriptConstants.CharCategoryShift);
            return flags;
        }
        catch
        {
            return 0;
        }
    }

    internal static FoliaScriptSession? Create(
        uint capabilityFlags,
        float defaultBloomStrength,
        out FoliaScriptErrorInfo? error,
        ulong memoryLimitBytes = 32UL * 1024 * 1024,
        ulong stackLimitBytes = 256UL * 1024,
        uint compileTimeoutMs = 500,
        uint prepareTimeoutMs = 1000,
        uint frameSoftBudgetUs = 2000,
        uint frameHardTimeoutMs = 8)
    {
        error = null;
        if (FoliaScriptNative.GetAbiVersion() != FoliaScriptConstants.AbiVersion)
        {
            error = new(FoliaScriptConstants.ErrAbiMismatch, FoliaScriptConstants.PhaseCreate, 0, 0,
                "", "Spectrum.FoliaScript.dll ABI version mismatch.", "");
            return null;
        }

        var cfg = new FoliaScriptConfig
        {
            AbiVersion = FoliaScriptConstants.AbiVersion,
            StructSize = (uint)sizeof(FoliaScriptConfig),
            CapabilityFlags = capabilityFlags,
            MaxFrameMutations = 65536u,
            MemoryLimitBytes = memoryLimitBytes,
            StackLimitBytes = stackLimitBytes,
            GcThresholdBytes = 4UL * 1024 * 1024,
            CompileTimeoutMs = compileTimeoutMs,
            PrepareTimeoutMs = prepareTimeoutMs,
            FrameSoftBudgetUs = frameSoftBudgetUs,
            FrameHardTimeoutMs = frameHardTimeoutMs,
            DefaultBloomStrength = defaultBloomStrength,
            Callbacks = new FoliaScriptPrepareCallbacks
            {
                SegmentText = &SegmentTextCallback,
                PlanFromSingle = &PlanFromSingleCallback,
                PlanToSingle = &PlanToSingleCallback,
                ClassifyCodeUnit = &ClassifyCodeUnitCallback
            }
        };

        nint handle = 0;
        int rc = FoliaScriptNative.Create(&cfg, &handle);
        if (rc != FoliaScriptConstants.Ok || handle == 0)
        {
            error = new(rc, FoliaScriptConstants.PhaseCreate, 0, 0, "", $"Failed to create script runtime ({rc}).", "");
            return null;
        }
        return new FoliaScriptSession(handle);
    }

    internal int Compile(ReadOnlySpan<byte> utf8Source, string relativeFileName, CancellationToken token)
    {
        if (IsDisposed) return FoliaScriptConstants.ErrState;
        byte[] fileBytes = Encoding.UTF8.GetBytes(relativeFileName + "\0");
        using var reg = RegisterCancellation(token);
        fixed (byte* src = utf8Source)
        fixed (byte* file = fileBytes)
        {
            int rc = FoliaScriptNative.Compile(_handle, src, (uint)utf8Source.Length, file);
            if (rc != FoliaScriptConstants.Ok)
            {
                LastError = ReadLastError();
                if (IsFatal(rc)) Volatile.Write(ref _faulted, 1);
            }
            return rc;
        }
    }

    internal int Prepare(FoliaScriptSongArena arena, CancellationToken token)
    {
        if (IsDisposed) return FoliaScriptConstants.ErrState;
        GlyphTexts = arena.GlyphTexts;
        using var reg = RegisterCancellation(token);
        fixed (FoliaScriptSongData* pSong = &arena.Data)
        {
            int rc = FoliaScriptNative.Prepare(_handle, pSong);
            if (rc != FoliaScriptConstants.Ok)
            {
                LastError = ReadLastError();
                if (IsFatal(rc)) Volatile.Write(ref _faulted, 1);
            }
            return rc;
        }
    }

    internal HashSet<string> GetItalicCharacters()
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (IsDisposed) return result;
        uint required = 0;
        int rc = FoliaScriptNative.GetItalicRequests(_handle, null, 0, &required);
        if (required == 0 || (rc != FoliaScriptConstants.Ok && rc != FoliaScriptConstants.ErrBufferTooSmall))
            return result;
        var indices = new uint[required];
        fixed (uint* ptr = indices)
        {
            rc = FoliaScriptNative.GetItalicRequests(_handle, ptr, required, &required);
            if (rc != FoliaScriptConstants.Ok) return result;
        }
        var texts = GlyphTexts;
        for (int i = 0; i < indices.Length; i++)
        {
            uint gi = indices[i];
            if (gi < (uint)texts.Length)
            {
                string t = texts[gi];
                if (t.Length > 0) result.Add(t);
            }
        }
        return result;
    }

    internal int BindFinalAtlas(FoliaScriptSongArena finalArena)
    {
        if (IsDisposed) return FoliaScriptConstants.ErrState;
        fixed (FoliaScriptSongData* pSong = &finalArena.Data)
        {
            int rc = FoliaScriptNative.BindFinalAtlas(_handle, pSong);
            if (rc != FoliaScriptConstants.Ok)
            {
                LastError = ReadLastError();
                Volatile.Write(ref _faulted, 1);
            }
            return rc;
        }
    }

    internal int ExecuteFrame(
        ref FoliaScriptFrameInput input,
        ref FoliaScriptFrameBuffers buffers,
        out FoliaScriptFrameOutput output,
        out bool shouldQuarantine)
    {
        shouldQuarantine = false;
        output = default;
        if (IsDisposed || IsFaulted) return FoliaScriptConstants.ErrState;

        int rc;
        fixed (FoliaScriptFrameInput* pInput = &input)
        fixed (FoliaScriptFrameBuffers* pBuffers = &buffers)
        fixed (FoliaScriptFrameOutput* pOutput = &output)
        {
            rc = FoliaScriptNative.Frame(_handle, pInput, pBuffers, pOutput);
        }

        if (rc == FoliaScriptConstants.Ok)
        {
            _consecutiveSoftOverruns = 0;
            RecordSoftSample(0);
            return rc;
        }

        if (rc == FoliaScriptConstants.ErrSoftBudget)
        {
            _consecutiveSoftOverruns++;
            RecordSoftSample(1);
            if (_consecutiveSoftOverruns >= 5 || _softWindowCount >= 20)
            {
                Volatile.Write(ref _faulted, 1);
                shouldQuarantine = true;
                LastError = new(FoliaScriptConstants.ErrSoftBudget, FoliaScriptConstants.PhaseFrame, 0, 0,
                    "", "Script repeatedly exceeded the 2 ms frame soft budget.", "");
                return FoliaScriptConstants.ErrTimeout;
            }
            return FoliaScriptConstants.Ok;
        }

        LastError = ReadLastError();
        Volatile.Write(ref _faulted, 1);
        shouldQuarantine = IsFatal(rc);
        return rc;
    }

    private void RecordSoftSample(byte hit)
    {
        byte old = _softHistory[_softCursor];
        _softHistory[_softCursor] = hit;
        _softWindowCount += hit - old;
        _softCursor++;
        if (_softCursor >= _softHistory.Length) _softCursor = 0;
    }

    internal FoliaScriptStats GetStats()
    {
        if (IsDisposed) return default;
        FoliaScriptStats stats = default;
        FoliaScriptNative.GetStats(_handle, &stats);
        return stats;
    }

    internal FoliaScriptErrorInfo? ReadLastError()
    {
        if (IsDisposed) return LastError;
        FoliaScriptError err = default;
        if (FoliaScriptNative.GetLastError(_handle, &err) != FoliaScriptConstants.Ok) return null;
        return new FoliaScriptErrorInfo(err.Code, err.Phase, err.Line, err.Column,
            err.ReadFile(), err.ReadMessage(), err.ReadStack());
    }

    private CancellationTokenRegistration RegisterCancellation(CancellationToken token)
    {
        if (!token.CanBeCanceled) return default;
        nint h = _handle;
        return token.UnsafeRegister(static state =>
        {
            nint handle = (nint)state!;
            if (handle != 0) FoliaScriptNative.RequestCancel(handle);
        }, h);
    }

    private static bool IsFatal(int code) => code is
        FoliaScriptConstants.ErrOom or
        FoliaScriptConstants.ErrTimeout or
        FoliaScriptConstants.ErrStackOverflow or
        FoliaScriptConstants.ErrInvalidOutput or
        FoliaScriptConstants.ErrAbiMismatch;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        nint handle = Interlocked.Exchange(ref _handle, 0);
        if (handle != 0)
        {
            try { FoliaScriptNative.Destroy(handle); }
            catch (Exception ex) { AppLog.Caught(ex, "Disposing FoliaScript session"); }
        }
    }
}
