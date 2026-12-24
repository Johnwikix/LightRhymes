using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace WinExSpectrumTest.Model;

public partial class SaveSetting
{
    /// <summary>Per-window persisted parameters for community Folia lyric mode plugins, keyed by plugin id.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, FoliaPluginSavedParameters>? FoliaPluginParameters { get; set; }
}
