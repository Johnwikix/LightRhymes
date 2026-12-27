using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using WinExSpectrumTest.Model;

namespace WinExSpectrumTest.Manager
{
    [JsonSerializable(typeof(SaveSetting))]
    [JsonSerializable(typeof(Dictionary<string, Dictionary<string, string>>))]
    [JsonSerializable(typeof(Service.ScenePreset))]
    [JsonSerializable(typeof(WindowSession))]
    [JsonSerializable(typeof(ShortcutSettings))]
    [JsonSerializable(typeof(FoliaThemeSettings))]
    [JsonSerializable(typeof(Services.Lyrics.OriginalSoundPreferences))]
    [JsonSerializable(typeof(Services.Lyrics.LyricsContent))]
    [JsonSerializable(typeof(Services.Lyrics.LyricsCacheEntry))]
    [JsonSerializable(typeof(FoliaPluginManifest))]
    [JsonSerializable(typeof(Service.RayscapeScenes.RayscapeManifest))]
    [JsonSerializable(typeof(Service.SonicModes.SonicManifest))]
    [JsonSerializable(typeof(Service.SonicModes.SonicQuarantineFile))]
    [JsonSerializable(typeof(FoliaPluginCapabilities))]
    [JsonSerializable(typeof(FoliaPluginRenderOptions))]
    [JsonSerializable(typeof(FoliaPluginShaderManifest))]
    [JsonSerializable(typeof(FoliaPluginTextureManifest))]
    [JsonSerializable(typeof(FoliaPluginParameterManifest))]
    [JsonSerializable(typeof(FoliaPluginChoiceManifest))]
    [JsonSerializable(typeof(FoliaPluginSavedParameters))]
    [JsonSerializable(typeof(FoliaPluginSavedValue))]
    [JsonSerializable(typeof(FoliaPluginProbeFile))]
    [JsonSerializable(typeof(FoliaPluginProbeEntry))]
    [JsonSerializable(typeof(FoliaPluginQuarantineFile))]
    [JsonSerializable(typeof(FoliaPluginQuarantineEntry))]
    [JsonSerializable(typeof(Dictionary<string, FoliaPluginSavedParameters>))]
    internal partial class SettingsJsonContext : JsonSerializerContext
    {
    }
}
