using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using WinExSpectrumTest.Manager;
using WinExSpectrumTest.Model;

namespace WinExSpectrumTest.Service;

internal static class ScenePresets
{
    private static string Folder
    {
        get
        {
            UserDataPaths.EnsurePresetsMigrated();
            return UserDataPaths.PresetsDirectory;
        }
    }

    internal static void SaveFavorite(SaveSetting scene, string name)
    {
        Directory.CreateDirectory(Folder);
        string path = Path.Combine(Folder, $"{Guid.NewGuid():N}.json");
        string? temp = path + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(
                new ScenePreset(1, scene, name), SettingsJsonContext.Default.ScenePreset));
            File.Move(temp, path);
            temp = null;
        }
        finally
        {
            if (temp is not null)
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Caught(ex); }
            }
        }
    }

    internal static (Guid Id, ScenePreset Preset)[] Favorites()
    {
        if (!Directory.Exists(Folder)) return [];
        var result = new System.Collections.Generic.List<(Guid, ScenePreset)>();
        foreach (string path in Directory.EnumerateFiles(Folder, "*.json").OrderByDescending(File.GetLastWriteTimeUtc))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out Guid id)) continue;
            try { result.Add((id, Read(path))); }
            catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                AppLog.Caught(error, "Reading a saved scene");
            }
        }
        return result.ToArray();
    }

    internal static void RemoveFavorite(Guid id) => File.Delete(Path.Combine(Folder, $"{id:N}.json"));

    internal static SaveSetting Create(int index) => index switch
    {
        0 => new() { VisualEffect = "aurora-ring", RotationSpeed = 4, SpectrumOpacity = .75f,
            IsDrawRoundSpectrum = true, CoverPulseEnabled = false, FontShadow = 28 },
        1 => new() { VisualEffect = "sonic-topography", SonicTheme = "minimal-monochrome",
            SonicMeteorEnabled = false, SonicRippleEnabled = false, SonicPeakIntensity = .55f },
        2 => new() { VisualEffect = "folia", FoliaLyricMode = "diorama",
            FoliaDioramaGlow = true, FoliaDioramaSoulActive = true, FoliaFontScale = 1.1f },
        3 => new() { VisualEffect = "folia", FoliaLyricMode = "wenflash",
            FoliaWenflashLetterbox = true, FoliaWenflashMonochrome = true },
        4 => new() { VisualEffect = "rayscape", FoliaMachiScene = "konbini",
            FoliaMachiTimeOfDay = "night", FoliaMachiWeather = "rain", FoliaMachiBloom = true },
        5 => new() { VisualEffect = "rayscape", FoliaMachiScene = "cruise",
            FoliaMachiTimeOfDay = "dusk", FoliaMachiWeather = "clear", FoliaMachiMotion = true },
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    internal static SaveSetting Capture(AppSettings current)
    {
        // Project into a clean profile before serializing. Never export a window snapshot directly.
        var scene = new AppSettings { VisualEffect = current.VisualEffect };
        var saved = DataJsonService.CreateSaveSetting(current);
        if (current.VisualEffect == "folia" && FoliaSettings.IsValidCommunityId(current.RequestedFoliaLyricMode))
            saved.FoliaPluginParameters = current.GetSavedFoliaPluginParametersCopy(current.RequestedFoliaLyricMode);
        else
            saved.FoliaPluginParameters = null;
        saved.RayscapeParameters = current.VisualEffect == "rayscape"
            ? current.GetSavedRayscapeParameters(current.FoliaMachiScene) : null;
        saved.SonicParameters = current.VisualEffect == "sonic-topography"
            ? current.GetSavedSonicParameters(requestedOnly: true) : null;
        DataJsonService.ApplyEffectSettings(scene, saved, current.VisualEffect);
        return DataJsonService.CreateSaveSetting(scene);
    }

    internal static byte[] Encode(SaveSetting scene) =>
        JsonSerializer.SerializeToUtf8Bytes(new ScenePreset(1, scene), SettingsJsonContext.Default.ScenePreset);

    internal static ScenePreset Read(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length is 0 or > 256 * 1024) throw new InvalidDataException();
        var preset = JsonSerializer.Deserialize(file, SettingsJsonContext.Default.ScenePreset);
        if (preset is not { LightRhymesVersion: 1, Scene: { } scene } ||
            scene.VisualEffect is not ("aurora-ring" or "sonic-topography" or "folia" or "rayscape" or Effects.EffectRegistry.VideoEffectId) ||
            !AppSettings.ValidSonicPreset(scene) ||
            (scene.VisualEffect == "rayscape" && !AppSettings.BuiltInRayscapeScenes.Contains(scene.FoliaMachiScene)
                && !RayscapeScenes.RayscapeManifestReader.ValidId(scene.FoliaMachiScene)) ||
            scene.FoliaLyricMode is "machi" or "still" ||
            (!FoliaSettings.IsBuiltIn(scene.FoliaLyricMode) && !FoliaSettings.IsValidCommunityId(scene.FoliaLyricMode)) ||
            scene.FoliaFontFamily?.Length > 256 || scene.RayscapeBoardFontFamily?.Length > 256)
            throw new InvalidDataException();
        if (scene.VisualEffect == Effects.EffectRegistry.VideoEffectId && !string.IsNullOrEmpty(scene.VideoPath))
        {
            if (!WallpaperLibrary.IsSourcePath(scene.VideoPath)) throw new InvalidDataException();
            if (WallpaperLibrary.IsProjectPath(scene.VideoPath))
                scene.VideoPath = WallpaperLibrary.ReadProject(Path.GetDirectoryName(scene.VideoPath)!)?.MediaPath
                    ?? throw new InvalidDataException();
        }
        if (scene.FoliaPluginParameters is { } pluginParams)
        {
            if (pluginParams.Count > FoliaPluginSavedParameters.MaxGroupsPerWindow)
                throw new InvalidDataException();
            scene.FoliaPluginParameters = AppSettings.SanitizePluginParameterDictionary(pluginParams);
        }
        // Older spectrum controls do not clamp values in AppSettings. Bound external input here.
        scene.RotationSpeed = Math.Clamp(scene.RotationSpeed, 0, 100);
        scene.CoverOpacity = Math.Clamp(scene.CoverOpacity, 0, 1);
        scene.SpectrumOpacity = Math.Clamp(scene.SpectrumOpacity, 0, 1);
        scene.FontOpacity = Math.Clamp(scene.FontOpacity, 0, 1);
        scene.FontShadow = Math.Clamp(scene.FontShadow, 0, 100);
        scene.SmoothingFactor = Math.Clamp(scene.SmoothingFactor, 0, 1);
        scene.Sensitivity = Math.Clamp(scene.Sensitivity, 0, 100);
        scene.PowCoe = Math.Clamp(scene.PowCoe, 50, 500);
        scene.SonicRotateSpeed = Math.Clamp(scene.SonicRotateSpeed, 1, 60);
        scene.SonicPeakIntensity = Math.Clamp(scene.SonicPeakIntensity, 0, 2);
        scene.SonicResponseRange = Math.Clamp(scene.SonicResponseRange, .3f, 2);
        scene.SonicAudioIntensity = Math.Clamp(scene.SonicAudioIntensity, .3f, 4);
        return preset;
    }
}
