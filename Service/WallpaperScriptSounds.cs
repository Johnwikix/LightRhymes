using System;
using System.Collections.Generic;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed record WallpaperSound(int Layer, WallpaperSoundClip[] Clips, string Mode,
    bool AutoPlay, float Volume, double MinTime, double MaxTime)
{
    // Assigned only when an isolated worker was already required by the scene.
    internal int Slot { get; set; } = -1;
    internal WallpaperAnimation? VolumeTrack { get; init; }
}

internal sealed partial record WallpaperScene
{
    internal WallpaperSound[] Sounds { get; init; } = [];

    private sealed partial class Loader
    {
        private static readonly string[] SoundControls = ["volume", "mintime", "maxtime", "attenuation", "mindistance"];
        private readonly Dictionary<int, WallpaperSound> _sounds = [];
        private int _remainingSoundEntries = 512;

        private static double SoundValue(JsonElement prop, string key) =>
            Math.Clamp(Number(prop, key == "volume" ? 1 : 0), 0, key == "volume" ? 1 : 1e15);

        private static string PlaybackMode(JsonElement layer) => Text(layer, "playbackmode").ToLowerInvariant() switch
        {
            "random" => "random",
            "single" => "single",
            "" or "loop" => "loop",
            _ => ""
        };

        private void ReadSound(WallpaperObjectIr node)
        {
            if (_sounds.Count >= 16)
            {
                Report(node, WallpaperSceneLimitations.Budget, "Scene sound layer limit exceeded.", skipped: true);
                return;
            }
            var layer = node.Instance;
            var field = Field(layer, "sound");
            var clips = field.ValueKind == JsonValueKind.Object && !Empty(Field(field, "file")) ? field : Value(field);
            bool array = clips.ValueKind == JsonValueKind.Array;
            int count = array ? clips.GetArrayLength() : 1;
            bool limited = count > _remainingSoundEntries;
            List<WallpaperSoundClip> accepted = [];
            for (int i = 0; i < count && _remainingSoundEntries > 0; i++)
            {
                _remainingSoundEntries--;
                var clip = array ? clips[i] : clips;
                string path = clip.ValueKind == JsonValueKind.String ? clip.GetString()! : Text(clip, "file");
                if (path.Length is 0 or > 260) continue;
                try
                {
                    if (assets.SoundClip(path) is { } source) accepted.Add(source);
                }
                catch (Exception error) when (IsDeclarationError(error)) { }
            }
            if (accepted.Count == 0 || accepted.Count != count)
                Report(node, limited || assets.BudgetExceeded ? WallpaperSceneLimitations.Budget :
                    WallpaperSceneLimitations.MissingAsset, "Some local sound clips are missing or unsupported.",
                    skipped: accepted.Count == 0);
            if (accepted.Count == 0) return;
            bool visible = true;
            for (var (owner, depth) = (node, 0); ; depth++)
            {
                visible &= Value(Field(owner.Instance, "visible")).ValueKind != JsonValueKind.False;
                if (Empty(Field(owner.Instance, "parent"))) break;
                if (depth >= 32 || owner.ParentId is not int id || _objects.GetValueOrDefault(id) is not { } parent)
                {
                    Report(node, WallpaperSceneLimitations.UnsupportedObject, "Invalid sound hierarchy.", skipped: true);
                    return;
                }
                owner = parent;
            }
            string mode = PlaybackMode(layer);
            if (mode.Length == 0)
                Report(node, WallpaperSceneLimitations.UnsupportedObject, "Unknown sound playback mode.");
            if (Number(Field(layer, "attenuation")) > 0 || Number(Field(layer, "mindistance")) > 0)
                Report(node, WallpaperSceneLimitations.UnsupportedObject, "Spatial sound uses a non-positional mix.");
            var volume = Field(layer, "volume");
            double gain = SoundValue(volume, "volume");
            // A scene without scripts has no interpreter to drive its tracks.
            // Sample the same bounded curve on the native sound transport.
            var track = !_sceneHasScripts && !Empty(Field(volume, "animation"))
                ? ReadScriptTracks(volume, WallpaperField.Material, new(gain))?[0] : null;
            _sounds.Add(node.Index, new(node.Index, [.. accepted], mode, visible && !Enabled(layer, "startsilent"),
                (float)gain, SoundValue(Field(layer, "mintime"), "mintime"), SoundValue(Field(layer, "maxtime"), "maxtime"))
                { VolumeTrack = track });
        }

        private void BindSounds(List<WallpaperScript> ordered)
        {
            _scriptOwner = default;
            foreach (var sound in _sounds.Values)
            {
                if (ordered.Count >= WallpaperScriptSession.MaximumBindings ||
                    Bind(default, WallpaperField.General, name: "sound", supplied: new(0, Size: 4)) is not { } slot)
                {
                    Record(sound.Layer, null, -1, "", WallpaperSceneLimitations.Budget,
                        "Sound transport binding limit exceeded.", stage: WallpaperDiagnosticStage.Lowering);
                    continue;
                }
                slot.HasLocalPlan = false;
                slot.Index = sound.Slot = ordered.Count;
                slot.Sound = sound;
                ordered.Add(slot);
            }
        }

        // Scripts get no file names, streams, host volume or output capability.
        private void ProjectSound(Utf8JsonWriter json, JsonElement layer, int index)
        {
            json.WriteStartObject("sound");
            json.WriteStartArray("durations");
            if (_sounds.TryGetValue(index, out var sound))
                foreach (var clip in sound.Clips) json.WriteNumberValue(clip.Duration);
            json.WriteEndArray();
            if (sound is { Slot: >= 0 }) json.WriteNumber("slot", sound.Slot);
            foreach (string key in SoundControls)
                json.WriteNumber(key, SoundValue(Field(layer, key), key));
            json.WriteString("playbackmode", PlaybackMode(layer));
            json.WriteBoolean("startsilent", Enabled(layer, "startsilent"));
            json.WriteEndObject();
        }
    }
}
