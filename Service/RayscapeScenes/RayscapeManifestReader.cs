using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinExSpectrumTest.Manager;
using WinExSpectrumTest.Model;

namespace WinExSpectrumTest.Service.RayscapeScenes;

internal static class RayscapeManifestReader
{
    // Limit the stricter wire format to scene packages. Existing user settings keep their original names.
    private static readonly SettingsJsonContext Json = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        MaxDepth = 8
    });

    internal static RayscapeManifest Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Encoding.UTF8.Preamble))
            bytes = bytes[Encoding.UTF8.Preamble.Length..];
        return JsonSerializer.Deserialize(bytes, Json.RayscapeManifest)
            ?? throw new InvalidDataException("manifest.json must contain an object.");
    }

    internal static bool ValidId(string id) => FoliaSettings.IsValidCommunityId(id) && !id.EndsWith('\n');

    internal static void Validate(RayscapeManifest scene)
    {
        if (scene.FormatVersion != 1)
            throw new InvalidDataException($"Unsupported formatVersion {scene.FormatVersion}. Expected 1.");
        if (!ValidId(scene.Id))
            throw new InvalidDataException("Expected id community.<author>.<scene>.");
        CheckText(scene.Name, "name");
        CheckText(scene.Author, "author");
        CheckText(scene.Version, "version", 64);
        CheckRange(scene.BoardAspect, 0.01f, 100, "boardAspect");
        CheckRange(scene.TranslationAspect, 0.01f, 100, "translationAspect");
        CheckCamera(scene.Camera);
        CheckWeather(scene.Weather);

        if (scene.Actors.Length > 16 || scene.Parameters.Length > 16)
            throw new InvalidDataException("At most 16 actors and 16 parameters are supported.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var actor in scene.Actors)
        {
            if (actor is null || !names.Add(actor.Name))
                throw new InvalidDataException("Actors must have unique names.");
            CheckText(actor.Name, "actors.name");
            CheckRange(actor.Speed, -1000, 1000, "actors.speed");
            CheckRange(actor.Amplitude, -10000, 10000, "actors.amplitude");
            CheckRange(actor.Band, -1, 511, "actors.band");
        }
        names.Clear();
        foreach (var parameter in scene.Parameters)
        {
            if (parameter is null || !ValidParameterId(parameter.Id) || !names.Add(parameter.Id))
                throw new InvalidDataException("Invalid or duplicate parameter id.");
            CheckText(parameter.Label, "parameters.label");
            CheckRange(parameter.Min, -1_000_000, 1_000_000, "parameters.min");
            CheckRange(parameter.Max, -1_000_000, 1_000_000, "parameters.max");
            CheckRange(parameter.Default, parameter.Min, parameter.Max, "parameters.default");
            float width = parameter.Max - parameter.Min;
            if (!(parameter.Step > 0 && parameter.Step <= width && width / parameter.Step <= 10000))
                throw new InvalidDataException("Parameter step must give between 1 and 10000 intervals.");
        }
    }

    internal static bool ValidParameterId(string id)
    {
        if (id.Length is 0 or > 48 || !(char.IsAsciiLetter(id[0]) || id[0] == '_'))
            return false;
        foreach (char c in id)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))
                return false;
        return true;
    }

    private static void CheckCamera(RayscapeCamera camera)
    {
        CheckVector(camera.Eye, 3, 1000, "camera.eye");
        CheckVector(camera.Target, 3, 1000, "camera.target");
        float dx = camera.Eye[0] - camera.Target[0];
        float dz = camera.Eye[2] - camera.Target[2];
        if (dx * dx + dz * dz < 0.0001f)
            throw new InvalidDataException("Camera eye and target need at least 0.01 m horizontal separation.");
        CheckRange(camera.Sweep, -360, 360, "camera.sweep");
        CheckRange(camera.Period, 0.1f, 86400, "camera.period");
        CheckRange(camera.Lens, 1, 1000, "camera.lens");
    }

    private static void CheckWeather(RayscapeWeather weather)
    {
        CheckRange(weather.Half, 0.1f, 10000, "weather.half");
        CheckRange(weather.GroundY, -10000, 10000, "weather.groundY");
        CheckRange(weather.WindYaw, -360, 360, "weather.windYaw");
        CheckRange(weather.WindSlant, -10, 10, "weather.windSlant");
        if (weather.Roofs.Length > 4 || weather.Steam.Length > 2)
            throw new InvalidDataException("At most 4 roofs and 2 steam sources are supported.");
        foreach (var roof in weather.Roofs)
        {
            CheckVector(roof, 5, 10000, "weather.roofs");
            if (roof[0] >= roof[2] || roof[1] >= roof[3])
                throw new InvalidDataException("Each roof must have x0 < x1 and z0 < z1.");
        }
        foreach (var steam in weather.Steam)
        {
            CheckVector(steam, 5, 10000, "weather.steam");
            CheckRange(steam[3], 0.001f, 1000, "steam height");
            CheckRange(steam[4], 0.001f, 1000, "steam radius");
        }
    }

    private static void CheckText(string text, string field, int limit = 128)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > limit)
            throw new InvalidDataException($"Expected 1 to {limit} characters in {field}.");
        foreach (char c in text)
            if (char.IsControl(c))
                throw new InvalidDataException($"Control character in {field}.");
    }

    private static void CheckVector(float[] values, int count, float limit, string field)
    {
        if (values is null || values.Length != count)
            throw new InvalidDataException($"Expected {count} components in {field}.");
        foreach (float value in values)
            CheckRange(value, -limit, limit, field);
    }

    private static void CheckRange(float value, float min, float max, string field)
    {
        if (!(value >= min && value <= max))
            throw new InvalidDataException($"{field} outside [{min}, {max}].");
    }
}
