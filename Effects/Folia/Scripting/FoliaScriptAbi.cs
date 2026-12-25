using System.Runtime.InteropServices;
using System.Text;

namespace WinExSpectrumTest.Effects.Folia.Scripting;

internal static class FoliaScriptConstants
{
    internal const uint AbiVersion = 1u;
    internal const uint InvalidIndex = uint.MaxValue;
    internal const int MaxParameters = 32;
    internal const int MaxTextures = 4;

    internal const int Ok = 0;
    internal const int ErrInvalidArg = -1;
    internal const int ErrAbiMismatch = -2;
    internal const int ErrOom = -3;
    internal const int ErrCompile = -4;
    internal const int ErrRuntime = -5;
    internal const int ErrTimeout = -6;
    internal const int ErrCancelled = -7;
    internal const int ErrStackOverflow = -8;
    internal const int ErrSecurity = -9;
    internal const int ErrPromiseNotAllowed = -10;
    internal const int ErrMissingEntry = -11;
    internal const int ErrInvalidOutput = -12;
    internal const int ErrState = -13;
    internal const int ErrSoftBudget = -14;
    internal const int ErrBufferTooSmall = -15;

    internal const uint PhaseNone = 0u;
    internal const uint PhaseCreate = 1u;
    internal const uint PhaseCompile = 2u;
    internal const uint PhasePrepare = 3u;
    internal const uint PhaseBindAtlas = 4u;
    internal const uint PhaseFrame = 5u;

    internal const uint CapAudio = 1u << 0;
    internal const uint CapArtwork = 1u << 1;
    internal const uint CapPalette = 1u << 2;
    internal const uint CapItalicGlyphs = 1u << 3;
    internal const uint CapSharedBg = 1u << 4;
    internal const uint CapSubtitle = 1u << 5;
    internal const uint CapLineHandoff = 1u << 6;
    internal const uint CapBloom = 1u << 7;
    internal const uint CapRayscape = 1u << 8;
    internal const uint CapSonic = 1u << 9;

    internal const uint LineWordSynced = 1u << 0;
    internal const uint LineIsChorus = 1u << 1;
    internal const uint LineHasTranslation = 1u << 2;

    internal const uint GlyphHasActiveColor = 1u << 0;
    internal const uint GlyphHasRealItalic = 1u << 1;
    internal const uint GlyphTranslation = 1u << 2;

    internal const uint FramePlaying = 1u << 0;
    internal const uint FrameLyricsVisible = 1u << 1;
    internal const uint FrameLyricsPending = 1u << 2;
    internal const uint FrameAudioEnabled = 1u << 3;
    internal const uint FrameSeek = 1u << 4;
    internal const uint FrameLayoutReset = 1u << 5;
    internal const uint FrameHdrEnabled = 1u << 6;
    internal const uint FrameTemporalEnabled = 1u << 7;
    internal const uint FrameLightTheme = 1u << 8;
    internal const uint FrameHasCover = 1u << 9;

    internal const uint CharWhitespace = 1u << 0;
    internal const uint CharWordStart = 1u << 1;
    internal const uint CharHasCjk = 1u << 2;
    internal const int CharCategoryShift = 8;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct FoliaFloat4
{
    internal float X, Y, Z, W;

    internal FoliaFloat4(float x, float y, float z, float w)
    {
        X = x; Y = y; Z = z; W = w;
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct FoliaStringRef
{
    internal uint Offset;
    internal uint Length;

    internal FoliaStringRef(uint offset, uint length)
    {
        Offset = offset;
        Length = length;
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct FoliaRange
{
    internal uint First;
    internal uint Count;

    internal FoliaRange(uint first, uint count)
    {
        First = first;
        Count = count;
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct FoliaScriptMetric
{
    internal float U, V, Uw, Vh;
    internal float Width, Height, Advance, BearingX;
    internal float BearingY, CanvasCenterY, LineHeight, AlphabeticBaseline;
    internal uint Page;
    internal uint Flags;
    internal double PlanAdvance;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct FoliaScriptGlyph
{
    internal double Start;
    internal double End;
    internal uint NormalMetric;
    internal uint ItalicMetric;
    internal uint WordIndex;
    internal uint IndexInLine;
    internal FoliaStringRef Text;
    internal float Offset;
    internal float ActiveR;
    internal float ActiveG;
    internal float ActiveB;
    internal uint Flags;
    internal uint Reserved;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct FoliaScriptWord
{
    internal double Start;
    internal double End;
    internal FoliaStringRef Text;
    internal FoliaRange Glyphs;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct FoliaScriptGrapheme
{
    internal uint Utf16Start;
    internal uint Utf16Length;
    internal uint NormalMetric;
    internal uint Flags;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct FoliaScriptLine
{
    internal double Start;
    internal double End;
    internal double RenderEnd;
    internal FoliaStringRef Text;
    internal FoliaStringRef Translation;
    internal FoliaRange Words;
    internal FoliaRange Glyphs;
    internal FoliaRange TranslationGlyphs;
    internal FoliaRange Graphemes;
    internal float Enter;
    internal float Exit;
    internal float Hold;
    internal float Width;
    internal float TranslationWidth;
    internal uint TimingMode;
    internal uint Flags;
    internal uint Reserved;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal unsafe struct FoliaScriptSongData
{
    internal uint AbiVersion;
    internal uint StructSize;
    internal double Duration;
    internal FoliaStringRef Title;
    internal FoliaStringRef Artist;
    internal char* Text;
    internal uint TextLength;
    internal uint Flags;
    internal FoliaScriptLine* Lines;
    internal uint LineCount;
    internal uint Reserved0;
    internal FoliaScriptWord* Words;
    internal uint WordCount;
    internal uint Reserved1;
    internal FoliaScriptGlyph* Glyphs;
    internal uint GlyphCount;
    internal uint Reserved2;
    internal FoliaScriptMetric* Metrics;
    internal uint MetricCount;
    internal uint Reserved3;
    internal FoliaScriptGrapheme* Graphemes;
    internal uint GraphemeCount;
    internal uint Reserved4;
    internal FoliaFloat4* Palette;
    internal uint PaletteCount;
    internal uint Reserved5;
    internal FoliaFloat4* Parameters;
    internal uint ParameterCount;
    internal uint Reserved6;
    internal float WidthDip;
    internal float HeightDip;
    internal float FontScale;
    internal float BottomInsetDip;
    internal double PlanWidth;
    internal double PlanFontScale;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal unsafe struct FoliaScriptFrameInput
{
    internal uint AbiVersion;
    internal uint StructSize;
    internal uint Flags;
    internal uint FrameIndex;
    internal double Position;
    internal double StagePosition;
    internal double AnimationTime;
    internal double AmbientTime;
    internal double HandoffTime;
    internal double DeltaTime;
    internal int AnchorLine;
    internal int ActiveLine;
    internal uint RenderWidth;
    internal uint RenderHeight;
    internal float WidthDip;
    internal float HeightDip;
    internal float PixelsPerDip;
    internal float BottomInsetDip;
    internal float FontScale;
    internal float Energy;
    internal float Bass;
    internal float HdrPeakToWhite;
    internal float* Bands;
    internal uint BandCount;
    internal uint Reserved0;
    internal float* Features;
    internal uint FeatureCount;
    internal uint Reserved1;
    internal FoliaFloat4* Parameters;
    internal uint ParameterCount;
    internal uint Reserved2;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal unsafe struct FoliaScriptSlice
{
    internal FoliaInstance* Items;
    internal uint Capacity;
    internal uint Reserved;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct FoliaScriptFrameBuffers
{
    internal FoliaScriptSlice Background;
    internal FoliaScriptSlice Bloom;
    internal FoliaScriptSlice Main;
    internal FoliaScriptSlice Hud;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct FoliaScriptFrameOutput
{
    internal uint AbiVersion;
    internal uint StructSize;
    internal uint Flags;
    internal uint RejectedWrites;
    internal uint BackgroundCount;
    internal uint BloomCount;
    internal uint MainCount;
    internal uint HudCount;
    internal float BloomStrength;
    internal float Reserved0;
    internal float Reserved1;
    internal float Reserved2;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal unsafe struct FoliaScriptPrepareCallbacks
{
    internal delegate* unmanaged[Cdecl]<char*, int, int*, int, int> SegmentText;
    internal delegate* unmanaged[Cdecl]<float, double> PlanFromSingle;
    internal delegate* unmanaged[Cdecl]<double, float> PlanToSingle;
    internal delegate* unmanaged[Cdecl]<ushort, uint> ClassifyCodeUnit;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct FoliaScriptConfig
{
    internal uint AbiVersion;
    internal uint StructSize;
    internal uint CapabilityFlags;
    internal uint MaxFrameMutations;
    internal ulong MemoryLimitBytes;
    internal ulong StackLimitBytes;
    internal ulong GcThresholdBytes;
    internal uint CompileTimeoutMs;
    internal uint PrepareTimeoutMs;
    internal uint FrameSoftBudgetUs;
    internal uint FrameHardTimeoutMs;
    internal float DefaultBloomStrength;
    internal uint Reserved0;
    internal FoliaScriptPrepareCallbacks Callbacks;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal unsafe struct FoliaScriptError
{
    internal int Code;
    internal uint Phase;
    internal int Line;
    internal int Column;
    internal fixed byte File[260];
    internal fixed byte Message[1024];
    internal fixed byte Stack[4096];

    internal string ReadFile()
    {
        fixed (byte* p = File) return ReadNullTerminatedUtf8(p, 260);
    }

    internal string ReadMessage()
    {
        fixed (byte* p = Message) return ReadNullTerminatedUtf8(p, 1024);
    }

    internal string ReadStack()
    {
        fixed (byte* p = Stack) return ReadNullTerminatedUtf8(p, 4096);
    }

    private static string ReadNullTerminatedUtf8(byte* buffer, int maxLength)
    {
        int len = 0;
        while (len < maxLength && buffer[len] != 0) len++;
        return len == 0 ? "" : Encoding.UTF8.GetString(buffer, len);
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct FoliaScriptStats
{
    internal ulong CurrentAllocBytes;
    internal ulong PeakAllocBytes;
    internal ulong AllocCount;
    internal ulong FreeCount;
    internal ulong LastFrameUs;
    internal ulong FrameCount;
}

internal sealed record FoliaScriptErrorInfo(
    int Code,
    uint Phase,
    int Line,
    int Column,
    string File,
    string Message,
    string Stack);
