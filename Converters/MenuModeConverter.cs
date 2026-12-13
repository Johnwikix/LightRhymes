using Microsoft.Windows.ApplicationModel.Resources;

namespace WinExSpectrumTest.Converters;

internal static class MenuModeConverter
{
    private static readonly ResourceLoader Resources = new();

    public static (string Glyph, string Text) Pause(bool paused) => paused
        ? ("\uE768", Resources.GetString("TrayResumeAll"))
        : ("\uE769", Resources.GetString("TrayPauseAll"));

    public static (string Glyph, string Text) Eco(bool enabled) => enabled
        ? ("\uE945", Resources.GetString("TrayDisableEco"))
        : ("\uF432", Resources.GetString("TrayEnableEco"));

    public static (string Glyph, string Text) Wallpaper(bool enabled) => enabled
        ? ("\uE8A7", Resources.GetString("WindowManagementUseWidget"))
        : ("\uE91B", Resources.GetString("WindowManagementUseWallpaper"));

    public static (string Glyph, string Text) Lock(bool locked) => locked
        ? ("\uE785", Resources.GetString("TrayUnlockWindow"))
        : ("\uE72E", Resources.GetString("TrayLockWindow"));
}
