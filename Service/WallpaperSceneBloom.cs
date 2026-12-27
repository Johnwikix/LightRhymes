using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal readonly record struct WallpaperBloomValue(float Initial, WallpaperScript? Script, WallpaperAnimation? Track)
{
    internal float Read(WallpaperScriptPlayer? player, double seconds, float maximum)
    {
        double value = Initial;
        if (player != null && Script is { Index: >= 0 } binding && player[binding] is { Valid: true, Size: 1 } live)
            value = live.X;
        else if (Script == null && Track != null)
            value = Track.Sample(seconds);
        return (float)Math.Clamp(double.IsFinite(value) ? value : Initial, 0, maximum);
    }
}

// HDR here is the project's working mode. Switching the physical display
// between SDR and HDR10 must not retarget a scene's scripts.
internal sealed record WallpaperBloom(bool Hdr, int Levels, Vector3 Tint,
    WallpaperBloomValue Strength, WallpaperBloomValue Threshold,
    WallpaperBloomValue HdrStrength, WallpaperBloomValue HdrThreshold,
    WallpaperBloomValue Feather, WallpaperBloomValue Scatter)
{
    internal const int MaxLevels = 6;

    internal void Collect(List<WallpaperScript> programs)
    {
        Add(Strength);
        Add(Threshold);
        Add(HdrStrength);
        Add(HdrThreshold);
        Add(Feather);
        Add(Scatter);

        void Add(WallpaperBloomValue value)
        {
            if (value.Script != null) programs.Add(value.Script);
        }
    }

    internal Vector4 Parameters(WallpaperScriptPlayer? player, double seconds, int levels)
    {
        if (!Hdr) return new(Strength.Read(player, seconds, 4), Threshold.Read(player, seconds, 1), 0, 1);
        float scatter = Scatter.Read(player, seconds, 2);
        float strength = HdrStrength.Read(player, seconds, 16);
        float threshold = HdrThreshold.Read(player, seconds, 16);
        float knee = threshold * Feather.Read(player, seconds, 1);
        return new(strength / (1 + MathF.Pow(scatter, Math.Max(0, levels - 2))), threshold, knee, scatter);
    }
}

internal sealed partial record WallpaperScene
{
    internal WallpaperBloom? Bloom { get; init; }

    private sealed partial class Loader
    {
        private WallpaperBloom? _sceneBloom;

        private void ProjectBloom(Utf8JsonWriter writer)
        {
            if (_sceneBloom is not { } bloom) return;
            writer.WriteStartObject("general");
            writer.WriteBoolean("hdr", bloom.Hdr);
            writer.WriteBoolean("bloom", true);
            writer.WriteNumber("bloomstrength", bloom.Strength.Initial);
            writer.WriteNumber("bloomthreshold", bloom.Threshold.Initial);
            writer.WriteNumber("bloomhdrstrength", bloom.HdrStrength.Initial);
            writer.WriteNumber("bloomhdrthreshold", bloom.HdrThreshold.Initial);
            writer.WriteNumber("bloomhdrfeather", bloom.Feather.Initial);
            writer.WriteNumber("bloomhdrscatter", bloom.Scatter.Initial);
            writer.WriteEndObject();
        }

        private WallpaperBloom? ReadBloom(JsonElement general)
        {
            if (!Enabled(general, "bloom")) return null;
            // Limit the approximate post-process to animated declarations.
            // Static effects retain the existing limitation until calibrated.
            bool animated = false;
            foreach (var key in (ReadOnlySpan<string>)["bloomstrength", "bloomthreshold", "bloomhdrstrength",
                "bloomhdrthreshold", "bloomhdrfeather", "bloomhdrscatter"])
            {
                var property = Field(general, key);
                animated |= !Empty(Field(property, "script")) || !Empty(Field(property, "animation"));
            }
            if (!animated) return null;
            var checkpoint = TextureCheckpoint();
            var previous = _scriptOwner;
            _scriptOwner = default;
            try
            {
                bool hdr = Enabled(general, "hdr");
                var (r, g, b) = Vector(general, "bloomtint", 1);
                if (r is < 0 or > 1 || g is < 0 or > 1 || b is < 0 or > 1) throw new InvalidDataException();
                var tint = new Vector3((float)r, (float)g, (float)b);
                var iterations = Scalar(general, "bloomhdriterations", 5, 1, 64);
                int levels = hdr ? (int)Math.Min(iterations, WallpaperBloom.MaxLevels) : 2;
                if (hdr && iterations > levels) _limitations |= WallpaperSceneLimitations.Budget;
                var bloom = new WallpaperBloom(hdr, levels, tint, Read("bloomstrength", 2), Read("bloomthreshold", .65f),
                    Read("bloomhdrstrength", 2), Read("bloomhdrthreshold", 1),
                    Read("bloomhdrfeather", 0), Read("bloomhdrscatter", 1));
                Record(-1, null, -1, "", WallpaperSceneLimitations.Effect,
                    "Using bounded dynamic bloom in the linear scene. Filter and output transfer are approximate.",
                    stage: WallpaperDiagnosticStage.Lowering);
                return bloom;
            }
            catch (Exception error) when (IsDeclarationError(error))
            {
                ReleaseTextures(checkpoint);
                Record(-1, null, -1, "", WallpaperSceneLimitations.Effect,
                    "Invalid or unsupported dynamic bloom settings.", stage: WallpaperDiagnosticStage.Lowering);
                return null;
            }
            finally { _scriptOwner = previous; }

            WallpaperBloomValue Read(string key, float fallback)
            {
                var property = Field(general, key);
                var initial = Scalar(general, key, fallback);
                var source = Field(property, "script");
                if (!Empty(source) && (source.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(source.GetString())))
                    throw new InvalidDataException();
                var animation = Field(property, "animation");
                bool paused = Enabled(Field(animation, "options"), "startpaused");
                WallpaperAnimation? track = null;
                if (!Empty(animation))
                {
                    track = ReadAnimation(property, "c0", initial, 1, 0, allowPaused: true);
                    if (track == null) throw new InvalidDataException();
                }
                WallpaperScript? script = null;
                if (!Empty(source) || track != null && _sceneHasScripts || WritesMaterial(key))
                {
                    script = Bind(property, WallpaperField.General, track, paused, key, new(initial));
                    if (script == null) throw new InvalidDataException();
                }
                return new(initial, script, paused ? null : track);
            }
        }
    }
}
