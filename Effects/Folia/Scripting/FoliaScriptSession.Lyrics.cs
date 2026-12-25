using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace WinExSpectrumTest.Effects.Folia.Scripting;

internal sealed unsafe partial class FoliaScriptSession
{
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

    static partial void ConfigureLyrics(ref FoliaScriptConfig config) => config.Callbacks = new()
    {
        SegmentText = &SegmentTextCallback,
        PlanFromSingle = &PlanFromSingleCallback,
        PlanToSingle = &PlanToSingleCallback,
        ClassifyCodeUnit = &ClassifyCodeUnitCallback
    };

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
}
