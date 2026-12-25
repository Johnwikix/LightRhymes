using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinExSpectrumTest.Manager;
using WinExSpectrumTest.Model;

namespace WinExSpectrumTest.Service.SonicModes;

internal static class SonicManifestReader
{
    internal static readonly SettingsJsonContext Json = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        MaxDepth = 8
    });

    internal static SonicManifest Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Encoding.UTF8.Preamble))
            bytes = bytes[Encoding.UTF8.Preamble.Length..];
        var manifest = JsonSerializer.Deserialize(bytes, Json.SonicManifest)
            ?? throw new InvalidDataException("manifest.json must contain an object.");
        Validate(manifest);
        return manifest;
    }

    internal static bool ValidId(string? id) =>
        FoliaSettings.IsValidCommunityId(id) && !id!.EndsWith('\n');

    internal static bool ValidParameterId(string? id) =>
        id is not null && RayscapeScenes.RayscapeManifestReader.ValidParameterId(id);

    private static void Validate(SonicManifest m)
    {
        if (m.FormatVersion != 1 || m.Kind is not ("scene" or "layer") || !ValidId(m.Id))
            throw new InvalidDataException("Expected formatVersion 1, kind scene or layer and id community.<author>.<name>.");
        Text(m.Name, "name", 128);
        Text(m.Author, "author", 128);
        Text(m.Version, "version", 64);
        if (m.Description.Length != 0) Text(m.Description, "description", 1024);
        if (!(m.Near >= .001f && m.Far > m.Near && m.Far <= 1_000_000 && m.Fov is >= 1 and <= 179))
            throw new InvalidDataException("Expected 0.001 ≤ near < far ≤ 1000000 and vertical fov in [1, 179] degrees.");
        if (m.Script is { } script) FileName(script, ".js");
        if (m.Parameters.Length > 16 || m.Textures.Length > 8 || m.Passes.Length is 0 or > 8)
            throw new InvalidDataException("Expected 1–8 passes, up to 8 textures and up to 16 parameters.");

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var param in m.Parameters)
        {
            if (param is null || !ValidParameterId(param.Id) || !ids.Add(param.Id))
                throw new InvalidDataException("Invalid or duplicate parameter id.");
            Text(param.Label, "parameter label", 128);
            float width = param.Max - param.Min;
            if (!(param.Min >= -1_000_000 && param.Max <= 1_000_000
                && param.Default >= param.Min && param.Default <= param.Max
                && param.Step > 0 && param.Step <= width && width / param.Step <= 10000))
                throw new InvalidDataException($"Parameter '{param.Id}' needs a valid default, range within ±1000000 and 1–10000 intervals.");
        }
        ValidateGraph(m);
    }

    private static void ValidateGraph(SonicManifest m)
    {
        var textures = new Dictionary<string, SonicTexture>(StringComparer.Ordinal);
        var written = new HashSet<string>(StringComparer.Ordinal);
        long bytes = 0;
        foreach (var texture in m.Textures)
        {
            if (texture is null || !ValidParameterId(texture.Id) || !textures.TryAdd(texture.Id, texture))
                throw new InvalidDataException("Invalid or duplicate texture id.");
            if (texture.Width is < 1 or > 4096 || texture.Height is < 1 or > 4096)
                throw new InvalidDataException($"Texture '{texture.Id}' dimensions must be in [1, 4096].");
            long row = texture.Width * 16;
            // Reserve both simulation slots, or the immutable texture plus its padded upload rows.
            if (texture.Source is { } source)
            {
                FileName(source, ".bin", ".f32", ".rgba32f");
                if (texture.History) throw new InvalidDataException("Static textures cannot declare history.");
                written.Add(texture.Id);
                bytes += texture.Height * (row + ((row + 255) & ~255L));
            }
            else bytes += texture.Height * row * 2;
            if (bytes > 32 * 1024 * 1024)
                throw new InvalidDataException("Texture budget exceeded (32 MiB including copies).");
        }

        bool overlay = false, draws = false, writesDepth = false, needsDepth = false;
        long vertices = 0, threads = 0;
        foreach (var pass in m.Passes)
        {
            if (pass is null) throw new InvalidDataException("Null pass.");
            FileName(pass.File, ".hlsl");
            if (pass.Stage is not ("scene" or "overlay") || (overlay && pass.Stage != "overlay"))
                throw new InvalidDataException($"{pass.File}: expected scene passes followed by overlay passes.");
            overlay = pass.Stage == "overlay";
            if (pass.Reads.Length > 8) throw new InvalidDataException($"{pass.File}: at most 8 reads.");
            foreach (string? read in pass.Reads)
            {
                if (read is null) throw new InvalidDataException($"{pass.File}: null read.");
                bool previous = read.StartsWith("previous.", StringComparison.Ordinal);
                string id = previous ? read["previous.".Length..] : read;
                if (!textures.TryGetValue(id, out var texture)
                    || (previous ? overlay || !texture.History : !written.Contains(id) || id == pass.Write))
                    throw new InvalidDataException($"{pass.File}: invalid or unavailable texture '{read}'.");
            }

            if (pass.Kind == "compute")
            {
                if (overlay || pass.Color || pass.Depth || pass.DepthTest || pass.DepthWrite
                    || pass.Blend != "replace" || pass.Instances != 1 || pass.Vertices != 3
                    || pass.Write is null || !textures.TryGetValue(pass.Write, out var output)
                    || !written.Add(pass.Write))
                    throw new InvalidDataException($"{pass.File}: expected a scene compute pass with one unique writable texture and no graphics state.");
                threads += ((output.Width + 7) & ~7) * ((output.Height + 7) & ~7);
                if (threads > 4_194_304) throw new InvalidDataException("Compute budget exceeded (4194304 threads).");
                continue;
            }

            if (pass.Kind is not ("mesh" or "fullscreen") || pass.Write is not null
                || pass.Blend is not ("replace" or "alpha" or "add")
                || pass.Vertices <= 0 || pass.Vertices % 3 != 0 || pass.Instances is < 1 or > 65536
                || (pass.Kind == "fullscreen" && (pass.Vertices != 3 || pass.Instances != 1)))
                throw new InvalidDataException($"{pass.File}: invalid graphics pass, vertex count, instance count or blend mode.");
            vertices += (long)pass.Vertices * pass.Instances;
            if (vertices > 4_194_304) throw new InvalidDataException("Draw budget exceeded (4194304 vertices).");

            if ((overlay && (pass.Depth || pass.DepthTest || pass.DepthWrite))
                || (pass.Depth && (pass.DepthTest || pass.DepthWrite))
                || (pass.DepthWrite && (!pass.DepthTest || m.Kind != "scene" || pass.Kind != "mesh")))
                throw new InvalidDataException($"{pass.File}: incompatible depth access.");
            // The same blend state also applies to the motion and reactive targets.
            if (m.Temporal && pass.DepthWrite && pass.Blend != "replace")
                throw new InvalidDataException($"{pass.File}: temporal depth writes require replace blending.");
            draws |= !overlay || m.Kind == "layer";
            needsDepth |= pass.Depth || pass.DepthTest;
            writesDepth |= pass.DepthWrite;
        }

        if (!draws || written.Count != textures.Count)
            throw new InvalidDataException("Expected a graphics pass (scene stage for scenes) and a producer for each dynamic texture.");
        if ((m.Temporal && !writesDepth) || (m.Kind == "scene" && needsDepth && !writesDepth))
            throw new InvalidDataException("Temporal reconstruction or scene depth access requires a depth-writing scene mesh.");
    }

    private static void Text(string text, string key, int limit)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > limit)
            throw new InvalidDataException($"Expected 1 to {limit} characters in {key}.");
        foreach (char c in text)
            if (char.IsControl(c)) throw new InvalidDataException($"Control character in {key}.");
    }

    private static void FileName(string value, params ReadOnlySpan<string> extensions)
    {
        if (value.Length is 0 or > 96 || !char.IsAsciiLetterOrDigit(value[0])
            || value.AsSpan().IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-.".AsSpan()) >= 0
            || value.Contains("..", StringComparison.Ordinal)
            || !extensions.Contains(Path.GetExtension(value)))
            throw new InvalidDataException($"Invalid package file name or extension '{value}'.");
        var stem = value[..value.IndexOf('.')].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL"
            || (stem.Length == 4 && stem[..3] is "COM" or "LPT" && char.IsAsciiDigit(stem[3])))
            throw new InvalidDataException($"Reserved Windows file name '{value}'.");
    }
}
