namespace WinExSpectrumTest.Model;

/// <summary>Authoritative metadata for a built-in Folia lyric mode.</summary>
internal readonly record struct FoliaModeDefinition(
    string Id,
    FoliaModeId ModeId,
    bool UsesBottomSubtitle,
    bool UsesTimedLine,
    bool UsesLineHandoff);
