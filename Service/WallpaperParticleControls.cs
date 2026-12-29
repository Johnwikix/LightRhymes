using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperScript
{
    // The renderer samples a local timeline only while no authoritative worker
    // snapshot is available. A running script can pause or seek that same track.
    internal WallpaperAnimation?[]? ParticleTracks { get; set; }

    internal Value ParticleValue(WallpaperScriptPlayer? player, double seconds)
    {
        if (player?.HasResult(this) == true) return player[this];
        var channels = ParticleTracks;
        if (channels == null) return Initial;
        return new(channels[0]?.Sample(seconds) ?? Initial.X,
            channels.Length > 1 ? channels[1]?.Sample(seconds) ?? Initial.Y : Initial.Y,
            channels.Length > 2 ? channels[2]?.Sample(seconds) ?? Initial.Z : Initial.Z, Size: Initial.Size);
    }
}

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private readonly HashSet<(JsonElement Layer, string Key)> _instanceFields = [];
        private readonly HashSet<(string? Name, int Index, string Key)> _instanceReferences = [];
        private static readonly string[] ParticleKeys = ["size", "count", "colorn", "brightness", "rate", "alpha"];

        private bool InstanceTarget(JsonElement item, string key) =>
            _instanceFields.Contains((item, key)) || _instanceFields.Contains((default, key));

        private static WallpaperParticleControls ParticleControls(JsonElement obj)
        {
            // The legacy color uses bytes. An explicit colorn replaces the
            // randomized endpoints before material brightness and life curves.
            Vector3? color = !Empty(Field(obj, "colorn")) ? ParticleColor(obj, "colorn", 1) :
                !Empty(Field(obj, "color")) ? ParticleColor(obj, "color", 255) : null;
            // This scales birth frequency, never the reserved pool. Legacy
            // exports can request hundreds of births per interval.
            return new(Multiplier(obj, "size"), Scalar(obj, "count", 1, 0, 1000), Multiplier(obj, "rate"),
                Multiplier(obj, "brightness"), color);
        }

        private static bool DormantParticle(JsonElement item)
        {
            if (Text(item, "particle").Length == 0) return false;
            var values = Field(item, "instanceoverride");
            return Number(Field(values, "count"), 1) == 0 || Number(Field(values, "size"), 1) == 0 ||
                Number(Field(values, "rate"), 1) == 0;
        }

        private bool ParticleCanChange(JsonElement item, string key)
        {
            var property = Field(Field(item, "instanceoverride"), key);
            return InstanceTarget(item, key) || Field(property, "script").ValueKind == JsonValueKind.String ||
                Field(property, "animation").ValueKind == JsonValueKind.Object;
        }

        private void BindParticleControls(JsonElement item, ref List<WallpaperScript>? bindings)
        {
            var values = Field(item, "instanceoverride");
            var controls = ParticleControls(values);
            foreach (var field in (ReadOnlySpan<WallpaperField>)[WallpaperField.ParticleCount,
                WallpaperField.ParticleSize, WallpaperField.ParticleColor, WallpaperField.ParticleBrightness, WallpaperField.Rate])
            {
                string key = FieldName(field);
                var property = Field(values, key);
                if (!ParticleCanChange(item, key) &&
                    !(field == WallpaperField.Rate && NeedsWriteSlot(item, property, field))) continue;
                var color = controls.Color ?? Vector3.One;
                WallpaperScript.Value initial = field switch
                {
                    WallpaperField.ParticleColor => new(color.X, color.Y, color.Z, Size: 3),
                    WallpaperField.ParticleCount => new(controls.Count),
                    WallpaperField.ParticleSize => new(controls.Size),
                    WallpaperField.ParticleBrightness => new(controls.Brightness),
                    _ => new(controls.Rate)
                };
                var animation = Field(property, "animation");
                var tracks = Empty(animation) ? null : ReadScriptTracks(property, field, initial);
                bool paused = Enabled(Field(animation, "options"), "startpaused");
                if (Bind(property, field, startPaused: paused, supplied: initial, tracks: tracks) is not { } slot)
                    continue;
                slot.ParticleTracks = tracks;
                (bindings ??= []).Add(slot);
            }
        }
    }
}
