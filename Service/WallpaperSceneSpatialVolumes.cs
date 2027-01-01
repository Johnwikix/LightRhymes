using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Security;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal readonly record struct WallpaperFogValue(float Initial, WallpaperScript? Script, WallpaperAnimation? Track)
{
    internal float Read(WallpaperScriptPlayer? player, double seconds)
    {
        // A reserved slot is not a sample. Keep the local clock alive during
        // worker startup or failure, including the first key of paused tracks.
        if (Script != null && player?.HasResult(Script) == true &&
            player[Script] is { Valid: true, Size: 1 } live) return (float)live.X;
        float value = (float)(Track?.Sample(seconds) ?? Initial);
        return float.IsFinite(value) ? value : Initial;
    }
}

internal sealed record WallpaperFog(bool Enabled, Vector3 Color, WallpaperFogValue Start,
    WallpaperFogValue End, WallpaperFogValue StartDensity, WallpaperFogValue EndDensity)
{
    internal Vector4 Parameters(WallpaperScriptPlayer? player, double seconds)
    {
        if (!Enabled) return default;
        // The CPU upload stores signed differences in float precision. Both
        // descending ranges and zero extents are independent of enablement.
        float start = Start.Read(player, seconds);
        float density = StartDensity.Read(player, seconds);
        return new(start, End.Read(player, seconds) - start, density, EndDensity.Read(player, seconds) - density);
    }

    internal void Project(Utf8JsonWriter writer, string key)
    {
        writer.WriteBoolean(key, Enabled);
        writer.WriteStartArray(key + "color");
        writer.WriteNumberValue(Color.X);
        writer.WriteNumberValue(Color.Y);
        writer.WriteNumberValue(Color.Z);
        writer.WriteEndArray();
        writer.WriteNumber(key + "start", Start.Initial);
        writer.WriteNumber(key + "end", End.Initial);
        writer.WriteNumber(key + "startdensity", StartDensity.Initial);
        writer.WriteNumber(key + "enddensity", EndDensity.Initial);
    }
}

internal readonly record struct WallpaperVolumeSettings(int Quality, WallpaperFog? Distance, WallpaperFog? Height)
{
    internal uint FogMask => (Distance?.Enabled == true ? 1u : 0) | (Height?.Enabled == true ? 2u : 0);
    internal const int DefaultQuality = 2;
    internal int Scale => Quality <= 2 ? 8 : 4;
    internal int BlurPasses => Quality switch { 4 => 1, 3 => 0, _ => 2 };
    // Keep shader sampling and the atlas/cookie admission costs in lockstep.
    internal Vector4 Sampling => Quality switch
    {
        1 => new(1, 2, 2, 12),
        3 => new(3, 5, 3, 32),
        4 => new(4, 8, 4, 48),
        _ => new(2, 3, 2, 24)
    };
    internal int ProjectedSteps => (int)Sampling.W;
}

internal sealed partial class WallpaperScenePackage
{
    private readonly record struct Preferences(int VolumeQuality, float AudioGain)
    {
        internal static Preferences Default => new(WallpaperVolumeSettings.DefaultQuality, 1);
    }
    private Preferences? _preferences;
    internal int ReadVolumeQuality() => (_preferences ??= ReadPreferences()).VolumeQuality;
    internal float ReadAudioGain() => (_preferences ??= ReadPreferences()).AudioGain;

    // Retain just the two scalar settings of the installation owning this
    // project. Never take a configuration path from a scene or its scripts.
    private Preferences ReadPreferences()
    {
        if (!_folder.Contains(@"\projects\", StringComparison.OrdinalIgnoreCase) &&
            !_folder.Contains(@"\workshop\content\431960\", StringComparison.OrdinalIgnoreCase))
            return Preferences.Default;
        foreach (string root in Installations())
        {
            _cancellation.ThrowIfCancellationRequested();
            try
            {
                if (!OwnsProject(root)) continue;
                if (WallpaperLibrary.ResolveAsset(root, "config.json") is not { } path) break;
                using var file = File.OpenRead(path);
                if (file.Length is <= 0 or > 4 * MiB) break;
                byte[] data = new byte[(int)file.Length];
                try
                {
                    file.ReadExactly(data);
                    _cancellation.ThrowIfCancellationRequested();
                    using var config = ParseJson(data);
                    return ParsePreferences(config.RootElement);
                }
                finally { Array.Clear(data); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException
                or ArgumentException or NotSupportedException or JsonException)
            {
                // Optional preference: a malformed or busy file must not reject the scene.
                break;
            }
        }
        return Preferences.Default;
    }

    private bool OwnsProject(string root)
    {
        if (_folder.StartsWith(Path.Combine(root, "projects") + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase)) return true;
        var common = Directory.GetParent(root);
        if (common?.Parent is not { } apps || !common.Name.Equals("common", StringComparison.OrdinalIgnoreCase)
            || !apps.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase)) return false;
        string workshop = Path.Combine(apps.FullName, "workshop", "content", "431960");
        return _folder.StartsWith(workshop + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    // Do not select an arbitrary user when several profiles disagree.
    private static Preferences ParsePreferences(JsonElement config)
    {
        const int fallback = WallpaperVolumeSettings.DefaultQuality;
        if (config.ValueKind != JsonValueKind.Object) return Preferences.Default;
        int? found = null;
        float? gain = null;
        foreach (var profile in config.EnumerateObject())
        {
            if (profile.Value.ValueKind != JsonValueKind.Object ||
                !profile.Value.TryGetProperty("general", out var general) || general.ValueKind != JsonValueKind.Object ||
                !general.TryGetProperty("user", out var user) || user.ValueKind != JsonValueKind.Object) continue;
            int value = fallback;
            if (user.TryGetProperty("volumetrics", out var option) && option.ValueKind == JsonValueKind.String)
            {
                if (option.ValueEquals("disabled")) value = 0;
                else if (option.ValueEquals("low")) value = 1;
                else if (option.ValueEquals("high")) value = 3;
                else if (option.ValueEquals("ultra")) value = 4;
            }
            float level = user.TryGetProperty("audioinputvolume", out var volume) &&
                volume.ValueKind == JsonValueKind.Number && volume.TryGetSingle(out float percent) &&
                percent is >= 0 and <= 100 ? percent * .02f : 1;
            found = found.HasValue && found != value ? fallback : value;
            gain = gain.HasValue && gain != level ? 1 : level;
        }
        return new(found ?? fallback, gain ?? 1);
    }
}

internal sealed partial record WallpaperScene
{
    internal WallpaperVolumeSettings VolumeSettings { get; init; }

    private sealed partial class Loader
    {
        private WallpaperVolumeSettings? _volumeSettings;
        private WallpaperFog? _distanceFog, _heightFog;
        private List<WallpaperScript>? _fogPrograms;
        private bool _mayControlFog;

        private void ReadSceneFog(JsonElement general)
        {
            if (!_sceneFogDeclared && !_sceneHasScripts) return;
            // The scene object exists even without volume lights. Its scripts
            // may read disabled fog or drive another layer from its color.
            var previous = _scriptOwner;
            _scriptOwner = default;
            try
            {
                _distanceFog = Read("fogdistance", 5);
                _heightFog = Read("fogheight", -3);
            }
            finally { _scriptOwner = previous; }

            WallpaperFog Read(string key, float defaultEnd)
            {
                var flag = Field(general, key);
                if (DynamicVolumeFlag(flag) || !Empty(flag) &&
                    Value(flag).ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    Issue(key, WallpaperSceneLimitations.Material, "Fog enablement requires a static boolean.");
                bool enabled = Enabled(general, key);
                string colorKey = key + "color";
                Vector3 color = default;
                try
                {
                    var (r, g, b) = Vector(general, colorKey);
                    color = new((float)r, (float)g, (float)b);
                }
                catch (InvalidDataException)
                {
                    Issue(colorKey, WallpaperSceneLimitations.Material, "Invalid fog color. Using black.");
                }
                // Volume visibility depends on density alone. Color still
                // participates in the shared SceneScript property object.
                if (_sceneHasScripts)
                    BindFog(colorKey, new(color.X, color.Y, color.Z, Size: 3), false, out _);
                return new(enabled, color, Scalar("start", 1), Scalar("end", defaultEnd),
                    Scalar("startdensity", 0), Scalar("enddensity", 1));

                WallpaperFogValue Scalar(string suffix, float fallback)
                {
                    string name = key + suffix;
                    var field = Field(general, name);
                    double initial = Empty(field) ? fallback : Number(field, double.NaN);
                    if (!(Math.Abs(initial) <= 1e7))
                    {
                        Issue(name, WallpaperSceneLimitations.Material, "Invalid fog scalar. Using its default.");
                        initial = fallback;
                    }
                    float value = (float)initial;
                    var program = BindFog(name, new(value), enabled, out var track);
                    return new(value, program, track);
                }
            }

            WallpaperScript? BindFog(string name, WallpaperScript.Value initial, bool rendered, out WallpaperAnimation? track)
            {
                var property = Field(general, name);
                var animation = Field(property, "animation");
                var tracks = Empty(animation) ? null : ReadScriptTracks(property, WallpaperField.General, initial);
                track = tracks?[0];
                if (!Empty(animation) && tracks == null)
                    Issue(name, WallpaperSceneLimitations.Timeline, "Unsupported fog animation. Using its initial value.");
                var source = Field(property, "script");
                bool scripted = source.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(source.GetString());
                if (!Empty(source) && !scripted)
                    Issue(name, WallpaperSceneLimitations.Script, "Invalid fog script.");
                // Indirect writes through aliases and computed keys also need
                // return slots. Unrelated local scripts need no worker.
                bool controlled = _mayControlFog && (rendered || tracks != null);
                if (!scripted && !controlled && (tracks == null || !WantsTrack(property, name))) return null;
                var program = Bind(property, WallpaperField.General, track,
                    Enabled(Field(animation, "options"), "startpaused"), name, initial, tracks: tracks);
                if (program == null)
                    Issue(name, WallpaperSceneLimitations.Script, "Fog controller unavailable. Using local values.");
                else (_fogPrograms ??= []).Add(program);
                return program;
            }

            void Issue(string key, WallpaperSceneLimitations limitation, string reason) =>
                Record(-1, null, -1, key, limitation, reason, stage: WallpaperDiagnosticStage.Lowering);
        }

        private WallpaperVolumeSettings ReadVolumeSettings(JsonElement root, WallpaperObjectIr node)
        {
            int quality = assets.ReadVolumeQuality();
            if (quality == 0) return default;
            var settings = new WallpaperVolumeSettings(quality, default, default);
            if (quality != 3 && (assets.Contains("shaders/common_blur.h") ||
                assets.Contains("shaders/blur_k3.frag") || assets.Contains("shaders/blur_k3.vert") ||
                (quality == 4 ? assets.Contains("materials/util/volumetrics_blur_depthaware.json") :
                    assets.Contains("materials/util/volumetrics_blur_h.json") ||
                    assets.Contains("materials/util/volumetrics_blur_v.json"))))
                Report(node, WallpaperSceneLimitations.Material, "Custom volume blur replaced by stock filtering.");
            if (!_sceneFogDeclared) return settings;
            var general = Field(root, "general");
            bool unsupported = HasFogDeclaration(root) || HasFogDeclaration(Field(root, "camera"));
            if (general.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in general.EnumerateObject())
                {
                    string key = field.Name;
                    if (!key.Contains("fog", StringComparison.OrdinalIgnoreCase)) continue;
                    if (key is not ("fogdistance" or "fogdistancestart" or "fogdistanceend" or
                        "fogdistancestartdensity" or "fogdistanceenddensity" or "fogdistancecolor" or
                        "fogheight" or "fogheightstart" or "fogheightend" or "fogheightstartdensity" or
                        "fogheightenddensity" or "fogheightcolor")) unsupported = true;
                }
            }
            if (assets.Contains("shaders/common_fog.h")) unsupported = true;
            else settings = new(quality, _distanceFog, _heightFog);
            if (unsupported)
                Report(node, WallpaperSceneLimitations.Material, "Only stock general distance and height fog modulate volume lighting.");
            return settings;
        }
    }
}
