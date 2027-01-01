using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperScript
{
    internal WallpaperAnimation?[]? ParticleTracks { get; set; }

    private bool HasLocalParticleResult(WallpaperScriptPlayer? player) =>
        player is { Started: true } && Index >= 0 && HasLocalPlan && Cost > 0;

    // A write-only slot has no local value. Applying its placeholder would
    // replace a preset's random color range before the first worker snapshot.
    internal bool HasParticleValue(WallpaperScriptPlayer? player) =>
        ParticleTracks != null || HasLocalParticleResult(player) || player?.HasResult(this) == true;

    internal Value ParticleValue(WallpaperScriptPlayer? player, double seconds)
    {
        if (player != null && (player.HasResult(this) || HasLocalParticleResult(player))) return player[this];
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
                // The local compiler treats thisObject as thisLayer. Instance
                // references, external writes and timeline control need the worker.
                bool local = Empty(animation) && !InstanceTarget(item, key) &&
                    !NeedsWriteSlot(item, property, field) && Field(property, "script").ValueKind == JsonValueKind.String;
                if (Bind(property, field, startPaused: paused, supplied: initial, tracks: tracks,
                    compileParticle: local) is not { } slot)
                    continue;
                slot.ParticleTracks = tracks;
                (bindings ??= []).Add(slot);
            }

            // Children inherit the same bindings. Check the actual declaration
            // once on its owner, including unsupported keys and exhausted budgets.
            if (values.ValueKind != JsonValueKind.Object) return;
            foreach (var entry in values.EnumerateObject())
            {
                bool script = !Empty(Field(entry.Value, "script"));
                // Particle alpha has a separate layer opacity timeline.
                bool timeline = !entry.NameEquals("alpha") && !Empty(Field(entry.Value, "animation"));
                if (!script && !timeline) continue;
                if (bindings != null)
                    foreach (var slot in bindings)
                    {
                        if (!_declarations[slot].Property.Equals(entry.Value)) continue;
                        if (slot.HasSource) script = false;
                        if (slot.ParticleTracks != null) timeline = false;
                    }
                if (script) _limitations |= WallpaperSceneLimitations.Script;
                if (timeline) _limitations |= WallpaperSceneLimitations.Timeline;
            }
        }
    }
}
