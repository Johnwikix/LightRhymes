using System;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private static readonly string[] SoundControls = ["volume", "mintime", "maxtime", "attenuation", "mindistance"];
        private int _remainingSoundEntries = 512;

        private static double SoundValue(JsonElement prop, string key) =>
            Math.Clamp(Number(prop, key == "volume" ? 1 : 0), 0, key == "volume" ? 1 : 1e15);

        // Only lengths, modes and controls cross the worker boundary. A soundtrack
        // must never start audio output or request spectrum capture on its own.
        private void ProjectSound(Utf8JsonWriter json, JsonElement layer, int index)
        {
            var clips = Value(Field(layer, "sound"));
            bool array = clips.ValueKind == JsonValueKind.Array;
            int count = array ? clips.GetArrayLength() : 1;
            int accepted = 0;
            bool limited = count > _remainingSoundEntries;
            json.WriteStartObject("sound");
            json.WriteStartArray("durations");
            for (int i = 0; i < count && _remainingSoundEntries > 0; i++)
            {
                _remainingSoundEntries--;
                var clip = array ? clips[i] : clips;
                string path = clip.ValueKind == JsonValueKind.String ? clip.GetString()! : Text(clip, "file");
                if (path.Length is 0 or > 260) continue;
                try
                {
                    double seconds = assets.SoundDuration(path);
                    if (seconds <= 0) continue;
                    json.WriteNumberValue(seconds);
                    accepted++;
                }
                catch (Exception error) when (IsDeclarationError(error)) { }
            }
            json.WriteEndArray();
            foreach (string key in SoundControls)
                json.WriteNumber(key, SoundValue(Field(layer, key), key));
            string mode = Text(layer, "playbackmode").ToLowerInvariant();
            json.WriteString("playbackmode", mode switch
            {
                "random" or "single" or "loop" => mode,
                "" => "loop",
                _ => ""
            });
            json.WriteBoolean("startsilent", Enabled(layer, "startsilent"));
            json.WriteEndObject();
            var limitation = WallpaperSceneLimitations.Script;
            bool missing = accepted == 0 || accepted != count;
            if (missing) limitation |= limited || assets.BudgetExceeded
                ? WallpaperSceneLimitations.Budget : WallpaperSceneLimitations.MissingAsset;
            Record(index, WallpaperScriptLayers.Id(layer), -1, "", limitation,
                missing ? "Silent sound transport omitted clips with unavailable durations." :
                "Sound controls use a silent scene clock. Audio output and spatialization are unavailable.",
                stage: WallpaperDiagnosticStage.Lowering);
        }
    }
}
