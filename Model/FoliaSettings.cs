using System;
using System.Text.RegularExpressions;

namespace WinExSpectrumTest.Model;

public enum FoliaAudioResponse
{
    Off = 0,
    Soft = 1,
    Standard = 2,
    Strong = 3,
    Custom = 4
}

public enum FoliaCameraMotion
{
    Full = 0,
    Reduced = 1,
    Custom = 2
}

/// <summary>Persistent lyric mode identifiers are independent of display names.</summary>
public static partial class FoliaSettings
{
    internal const string DefaultLyricMode = WenflashMode;
    internal const string WenflashMode = "wenflash";
    internal const string OverprintMode = "overprint";
    internal const string CommunityTiltMode = "community.lightrhymes.tilt";
    internal const int MaxCommunityIdLength = 96;

    [GeneratedRegex(@"^community\.[a-z0-9][a-z0-9-]{0,31}(?:\.[a-z0-9][a-z0-9-]{0,31})+$", RegexOptions.CultureInvariant)]
    private static partial Regex CommunityIdPattern();

    private static readonly FoliaModeDefinition[] BuiltInModeDefinitions =
    [
        new("classic", FoliaModeId.Classic, true, true, true),
        new("cadenza", FoliaModeId.Cadenza, true, true, false),
        new("partita", FoliaModeId.Partita, true, true, true),
        new("fume", FoliaModeId.Fume, false, false, false),
        new("cappella", FoliaModeId.Cappella, false, false, false),
        new("claddagh", FoliaModeId.Claddagh, true, false, false),
        new("monet", FoliaModeId.Monet, false, false, false),
        new("diorama", FoliaModeId.Diorama, true, false, false),
        new("pendolo", FoliaModeId.Pendolo, false, false, false),
        new("sonnet", FoliaModeId.Sonnet, true, false, false),
        new("tempera", FoliaModeId.Tempera, true, false, false),
        new("lumiere", FoliaModeId.Lumiere, true, false, false),
        new("hanabi", FoliaModeId.Hanabi, true, false, false),
        new("metaphor", FoliaModeId.Metaphor, true, false, false),
        new("nebbia", FoliaModeId.Nebbia, true, false, false),
        new(WenflashMode, FoliaModeId.Wenflash, true, false, false),
        new(OverprintMode, FoliaModeId.Overprint, true, false, false)
    ];

    private static readonly string[] Modes = CreateModeIds();
    private static readonly string[] Backgrounds = ["common", "latent", "monet", "nomand", "sora"];
    private static readonly string[] ImageModes = ["dithering", "fluted-glass", "paper-texture", "halftone-dots", "lens-distortion"];

    private static string[] CreateModeIds()
    {
        var ids = new string[BuiltInModeDefinitions.Length];
        for (int i = 0; i < ids.Length; i++) ids[i] = BuiltInModeDefinitions[i].Id;
        return ids;
    }

    internal static ReadOnlySpan<FoliaModeDefinition> BuiltInModes => BuiltInModeDefinitions;
    public static ReadOnlySpan<string> LyricModes => Modes;
    public static ReadOnlySpan<string> BackgroundModes => Backgrounds;
    public static ReadOnlySpan<string> ImageEffects => ImageModes;

    internal static bool TryGetBuiltIn(string? id, out FoliaModeDefinition definition)
    {
        if (!string.IsNullOrEmpty(id))
        {
            for (int i = 0; i < BuiltInModeDefinitions.Length; i++)
            {
                if (string.Equals(BuiltInModeDefinitions[i].Id, id, StringComparison.Ordinal))
                {
                    definition = BuiltInModeDefinitions[i];
                    return true;
                }
            }
        }
        definition = default;
        return false;
    }

    internal static bool IsBuiltIn(string? id) => TryGetBuiltIn(id, out _);

    internal static bool IsValidCommunityId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= MaxCommunityIdLength && CommunityIdPattern().IsMatch(id);

    internal static FoliaModeId ResolveModeId(string? id) =>
        TryGetBuiltIn(id, out var definition) ? definition.ModeId :
        IsValidCommunityId(id) ? FoliaModeId.Community : FoliaModeId.Wenflash;

    public static string NormalizeLyricMode(string? value) =>
        string.Equals(value, "tilt", StringComparison.Ordinal) ? CommunityTiltMode :
        TryGetBuiltIn(value, out var definition) ? definition.Id :
        IsValidCommunityId(value) ? value! : DefaultLyricMode;

    public static string NormalizeBackground(string? value) => IndexOf(BackgroundModes, value) is int index && index >= 0 ? BackgroundModes[index] : "common";
    public static string NormalizeImageEffect(string? value) => IndexOf(ImageEffects, value) is int index && index >= 0 ? ImageEffects[index] : "dithering";
    public static int IndexOf(ReadOnlySpan<string> values, string? value)
    {
        for (int i = 0; i < values.Length; i++) if (string.Equals(values[i], value, StringComparison.Ordinal)) return i;
        return -1;
    }
}
