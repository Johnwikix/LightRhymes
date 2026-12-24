using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.RegularExpressions;
using WinExSpectrumTest.Model;

namespace WinExSpectrumTest.Service.FoliaPlugins;

internal static partial class FoliaPluginManifestValidator
{
    internal const int SupportedSchemaVersion = 1;
    internal const int SupportedApiVersion = 1;
    internal const int MaxParameters = 32;
    internal const int MaxTextures = 4;
    internal const int MaxChoices = 64;
    internal const int MaxSliderSteps = 10000;

    private static readonly HashSet<string> AllowedTextureExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp"
    };

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    [GeneratedRegex(@"^\d+\.\d+\.\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex ThreePartVersionRegex();

    [GeneratedRegex(@"^\d+\.\d+\.\d+(?:\.\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex HostVersionRegex();

    [GeneratedRegex(@"^[a-z][a-zA-Z0-9_]{0,47}$", RegexOptions.CultureInvariant)]
    private static partial Regex ParameterKeyRegex();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,47}$", RegexOptions.CultureInvariant)]
    private static partial Regex ChoiceValueRegex();

    internal sealed record ValidationOutput(
        bool Ok,
        FoliaPluginStatus Status,
        string? ErrorMessage,
        FoliaPluginCapabilities Capabilities,
        FoliaPluginBackgroundMode BackgroundMode,
        float BloomStrength,
        List<FoliaPluginParameterDefinition> Parameters);

    internal static bool CheckDuplicateJsonKeys(ReadOnlySpan<byte> utf8Json, out string? error)
    {
        error = null;
        try
        {
            var options = new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 16
            };
            using var doc = JsonDocument.Parse(utf8Json.ToArray(), options);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "manifest.json root must be a JSON object.";
                return false;
            }
            return CheckElementNoDuplicates(doc.RootElement, out error);
        }
        catch (JsonException ex)
        {
            error = $"Invalid JSON: {ex.Message}";
            return false;
        }
    }

    private static bool CheckElementNoDuplicates(JsonElement element, out string? error)
    {
        error = null;
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var prop in element.EnumerateObject())
                {
                    if (!seen.Add(prop.Name))
                    {
                        error = $"Duplicate JSON property '{prop.Name}'.";
                        return false;
                    }
                    if (!CheckElementNoDuplicates(prop.Value, out error))
                        return false;
                }
                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Null)
                    {
                        error = "JSON array must not contain null elements.";
                        return false;
                    }
                    if (!CheckElementNoDuplicates(item, out error))
                        return false;
                }
                break;
        }
        return true;
    }

    internal static ValidationOutput Validate(FoliaPluginManifest manifest, Version hostVersion)
    {
        var caps = manifest.Capabilities ?? new FoliaPluginCapabilities();
        var parameters = new List<FoliaPluginParameterDefinition>();

        ValidationOutput Fail(FoliaPluginStatus status, string message) =>
            new(false, status, message, caps, FoliaPluginBackgroundMode.Shared, 0.8f, parameters);

        if (manifest.SchemaVersion != SupportedSchemaVersion)
            return Fail(FoliaPluginStatus.Incompatible, $"Unsupported schemaVersion {manifest.SchemaVersion}. Expected {SupportedSchemaVersion}.");

        if (manifest.ApiVersion != SupportedApiVersion)
            return Fail(FoliaPluginStatus.Incompatible, $"Unsupported apiVersion {manifest.ApiVersion}. Expected {SupportedApiVersion}.");

        if (!FoliaSettings.IsValidCommunityId(manifest.Id))
            return Fail(FoliaPluginStatus.Invalid, $"Invalid plugin id '{manifest.Id}'. Must match community.<author>.<name>.");

        if (string.IsNullOrWhiteSpace(manifest.Version) || !ThreePartVersionRegex().IsMatch(manifest.Version))
            return Fail(FoliaPluginStatus.Invalid, $"Invalid version '{manifest.Version}'. Expected major.minor.patch.");

        if (!string.IsNullOrWhiteSpace(manifest.MinHostVersion))
        {
            if (!HostVersionRegex().IsMatch(manifest.MinHostVersion) || !TryParseNormalizedVersion(manifest.MinHostVersion, out var minVer))
                return Fail(FoliaPluginStatus.Invalid, $"Invalid minHostVersion '{manifest.MinHostVersion}'.");
            if (NormalizeVersion(hostVersion) < minVer)
                return Fail(FoliaPluginStatus.Incompatible, $"Plugin requires host version >= {manifest.MinHostVersion}.");
        }

        if (manifest.Name is null || !manifest.Name.TryGetValue("default", out var defaultName) || string.IsNullOrWhiteSpace(defaultName))
            return Fail(FoliaPluginStatus.Invalid, "manifest.name.default is required.");

        if (manifest.Author?.Length > 128)
            return Fail(FoliaPluginStatus.Invalid, "manifest.author exceeds 128 characters.");
        if (manifest.License?.Length > 128)
            return Fail(FoliaPluginStatus.Invalid, "manifest.license exceeds 128 characters.");

        if (!IsSafeRelativePath(manifest.Entry, out var entryNorm) || !entryNorm.EndsWith(".js", StringComparison.OrdinalIgnoreCase))
            return Fail(FoliaPluginStatus.Invalid, $"Invalid script entry path '{manifest.Entry}'. Expected relative .js file.");

        // Phase 2 compatibility gate: reject plugins requiring unimplemented v2 features cleanly.
        if (manifest.RequiredFeatures is { Count: > 0 })
            return Fail(FoliaPluginStatus.Incompatible, $"Unsupported requiredFeatures: {string.Join(", ", manifest.RequiredFeatures)}.");
        if (caps.NeedsStrokePaths)
            return Fail(FoliaPluginStatus.Incompatible, "capabilities.needsStrokePaths requires a newer version of LightRhymes.");
        if (manifest.Passes is { Count: > 0 })
            return Fail(FoliaPluginStatus.Incompatible, "Non-empty passes[] render graph requires a newer version of LightRhymes.");
        if (manifest.Meshes is { Count: > 0 })
            return Fail(FoliaPluginStatus.Incompatible, "Non-empty meshes[] requires a newer version of LightRhymes.");

        // Render options validation.
        var render = manifest.Render;
        bool hasBgShader = manifest.BackgroundShader != null;
        string? rawBgMode = render?.BackgroundMode;
        FoliaPluginBackgroundMode bgMode;
        if (string.IsNullOrEmpty(rawBgMode))
            bgMode = hasBgShader ? FoliaPluginBackgroundMode.Replace : FoliaPluginBackgroundMode.Shared;
        else if (string.Equals(rawBgMode, "shared", StringComparison.Ordinal))
            bgMode = FoliaPluginBackgroundMode.Shared;
        else if (string.Equals(rawBgMode, "replace", StringComparison.Ordinal))
            bgMode = FoliaPluginBackgroundMode.Replace;
        else if (string.Equals(rawBgMode, "overlay", StringComparison.Ordinal))
            bgMode = FoliaPluginBackgroundMode.Overlay;
        else
            return Fail(FoliaPluginStatus.Invalid, $"Invalid render.backgroundMode '{rawBgMode}'.");

        if (bgMode == FoliaPluginBackgroundMode.Shared && hasBgShader)
            return Fail(FoliaPluginStatus.Invalid, "render.backgroundMode 'shared' cannot declare backgroundShader.");
        if (bgMode == FoliaPluginBackgroundMode.Replace && !hasBgShader)
            return Fail(FoliaPluginStatus.Invalid, "render.backgroundMode 'replace' requires backgroundShader.");
        if (bgMode == FoliaPluginBackgroundMode.Overlay && (!hasBgShader || !caps.UsesSharedBackground))
            return Fail(FoliaPluginStatus.Invalid, "render.backgroundMode 'overlay' requires backgroundShader and usesSharedBackground=true.");

        string colorSpace = render?.ColorSpace ?? "linear-srgb";
        if (!string.Equals(colorSpace, "linear-srgb", StringComparison.Ordinal))
            return Fail(FoliaPluginStatus.Invalid, $"Unsupported render.colorSpace '{colorSpace}'.");

        float bloomStrength = render?.BloomStrength ?? 0.8f;
        if (!float.IsFinite(bloomStrength) || bloomStrength < 0f || bloomStrength > 3f)
            return Fail(FoliaPluginStatus.Invalid, "render.bloomStrength must be finite and within [0, 3].");

        // Shader paths validation.
        if (manifest.BackgroundShader is { } bgSh)
        {
            if (!IsSafeRelativePath(bgSh.Entry, out var shPath) || !shPath.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase))
                return Fail(FoliaPluginStatus.Invalid, $"Invalid backgroundShader.entry '{bgSh.Entry}'.");
            if (!string.IsNullOrEmpty(bgSh.Precompiled) && (!IsSafeRelativePath(bgSh.Precompiled, out var csoPath) || !csoPath.EndsWith(".cso", StringComparison.OrdinalIgnoreCase)))
                return Fail(FoliaPluginStatus.Invalid, $"Invalid backgroundShader.precompiled '{bgSh.Precompiled}'.");
        }
        if (manifest.PostShader is { } postSh)
        {
            if (!IsSafeRelativePath(postSh.Entry, out var shPath) || !shPath.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase))
                return Fail(FoliaPluginStatus.Invalid, $"Invalid postShader.entry '{postSh.Entry}'.");
            if (!string.IsNullOrEmpty(postSh.Precompiled) && (!IsSafeRelativePath(postSh.Precompiled, out var csoPath) || !csoPath.EndsWith(".cso", StringComparison.OrdinalIgnoreCase)))
                return Fail(FoliaPluginStatus.Invalid, $"Invalid postShader.precompiled '{postSh.Precompiled}'.");
        }

        // Textures validation.
        if (manifest.Textures is { } textures)
        {
            if (textures.Count > MaxTextures)
                return Fail(FoliaPluginStatus.Invalid, $"Too many textures ({textures.Count}); maximum is {MaxTextures}.");
            var usedSlots = new HashSet<int>();
            foreach (var tex in textures)
            {
                if (tex.Slot < 0 || tex.Slot >= MaxTextures || !usedSlots.Add(tex.Slot))
                    return Fail(FoliaPluginStatus.Invalid, $"Invalid or duplicate texture slot {tex.Slot}.");
                if (!IsSafeRelativePath(tex.File, out var texPath))
                    return Fail(FoliaPluginStatus.Invalid, $"Invalid texture path '{tex.File}'.");
                string ext = System.IO.Path.GetExtension(texPath);
                if (!AllowedTextureExtensions.Contains(ext))
                    return Fail(FoliaPluginStatus.Invalid, $"Unsupported texture format '{ext}'.");
                if (tex.ColorSpace is not (null or "srgb" or "linear"))
                    return Fail(FoliaPluginStatus.Invalid, $"Invalid texture colorSpace '{tex.ColorSpace}'.");
                if (tex.Filter is not (null or "linear" or "point"))
                    return Fail(FoliaPluginStatus.Invalid, $"Invalid texture filter '{tex.Filter}'.");
                if (tex.Address is not (null or "clamp" or "wrap"))
                    return Fail(FoliaPluginStatus.Invalid, $"Invalid texture address '{tex.Address}'.");
            }
        }

        // Parameters validation.
        if (manifest.Parameters is { } paramList)
        {
            if (paramList.Count > MaxParameters)
                return Fail(FoliaPluginStatus.Invalid, $"Too many parameters ({paramList.Count}); maximum is {MaxParameters}.");
            var usedKeys = new HashSet<string>(StringComparer.Ordinal);
            var usedSlots = new HashSet<int>();
            foreach (var p in paramList)
            {
                if (string.IsNullOrEmpty(p.Key) || !ParameterKeyRegex().IsMatch(p.Key) || !usedKeys.Add(p.Key))
                    return Fail(FoliaPluginStatus.Invalid, $"Invalid or duplicate parameter key '{p.Key}'.");
                if (p.Slot < 0 || p.Slot >= MaxParameters || !usedSlots.Add(p.Slot))
                    return Fail(FoliaPluginStatus.Invalid, $"Invalid or duplicate parameter slot {p.Slot}.");
                if (p.Label is null || !p.Label.TryGetValue("default", out var lbl) || string.IsNullOrWhiteSpace(lbl))
                    return Fail(FoliaPluginStatus.Invalid, $"Parameter '{p.Key}' requires label.default.");

                var affects = p.Affects switch
                {
                    null or "frame" => FoliaPluginParameterAffects.Frame,
                    "prepare" => FoliaPluginParameterAffects.Prepare,
                    _ => (FoliaPluginParameterAffects)(-1)
                };
                if ((int)affects < 0)
                    return Fail(FoliaPluginStatus.Invalid, $"Parameter '{p.Key}' has invalid affects value '{p.Affects}'.");

                switch (p.Type)
                {
                    case "slider":
                    {
                        if (p.Min is not double min || p.Max is not double max || p.Step is not double step)
                            return Fail(FoliaPluginStatus.Invalid, $"Slider '{p.Key}' requires min, max, and step.");
                        if (!double.IsFinite(min) || !double.IsFinite(max) || !double.IsFinite(step) || min >= max || step <= 0)
                            return Fail(FoliaPluginStatus.Invalid, $"Slider '{p.Key}' has invalid range/step.");
                        if ((max - min) / step > MaxSliderSteps)
                            return Fail(FoliaPluginStatus.Invalid, $"Slider '{p.Key}' exceeds {MaxSliderSteps} steps.");
                        if (p.Default.ValueKind != JsonValueKind.Number || !p.Default.TryGetDouble(out double defVal) || !double.IsFinite(defVal))
                            return Fail(FoliaPluginStatus.Invalid, $"Slider '{p.Key}' requires a numeric default.");
                        parameters.Add(new(p.Key, p.Slot, FoliaPluginParameterType.Slider,
                            new Dictionary<string, string>(p.Label, StringComparer.OrdinalIgnoreCase),
                            p.Description is null ? null : new Dictionary<string, string>(p.Description, StringComparer.OrdinalIgnoreCase),
                            FoliaPluginSavedValue.FromNumber(Math.Clamp(defVal, min, max)),
                            min, max, step, [], affects));
                        break;
                    }
                    case "toggle":
                    {
                        if (p.Default.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            return Fail(FoliaPluginStatus.Invalid, $"Toggle '{p.Key}' requires a boolean default.");
                        parameters.Add(new(p.Key, p.Slot, FoliaPluginParameterType.Toggle,
                            new Dictionary<string, string>(p.Label, StringComparer.OrdinalIgnoreCase),
                            p.Description is null ? null : new Dictionary<string, string>(p.Description, StringComparer.OrdinalIgnoreCase),
                            FoliaPluginSavedValue.FromBool(p.Default.GetBoolean()),
                            0, 1, 1, [], affects));
                        break;
                    }
                    case "choice":
                    {
                        if (p.Options is null || p.Options.Count < 2 || p.Options.Count > MaxChoices)
                            return Fail(FoliaPluginStatus.Invalid, $"Choice '{p.Key}' requires 2..{MaxChoices} options.");
                        var choiceDefs = new List<FoliaPluginChoiceDefinition>(p.Options.Count);
                        var seenValues = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var opt in p.Options)
                        {
                            if (string.IsNullOrEmpty(opt.Value) || !ChoiceValueRegex().IsMatch(opt.Value) || !seenValues.Add(opt.Value))
                                return Fail(FoliaPluginStatus.Invalid, $"Choice '{p.Key}' has invalid or duplicate option value '{opt.Value}'.");
                            if (opt.Label is null || !opt.Label.TryGetValue("default", out var optLbl) || string.IsNullOrWhiteSpace(optLbl))
                                return Fail(FoliaPluginStatus.Invalid, $"Choice '{p.Key}' option '{opt.Value}' requires label.default.");
                            choiceDefs.Add(new(opt.Value, new Dictionary<string, string>(opt.Label, StringComparer.OrdinalIgnoreCase)));
                        }
                        if (p.Default.ValueKind != JsonValueKind.String || p.Default.GetString() is not string defChoice || !seenValues.Contains(defChoice))
                            return Fail(FoliaPluginStatus.Invalid, $"Choice '{p.Key}' default must match one of its option values.");
                        parameters.Add(new(p.Key, p.Slot, FoliaPluginParameterType.Choice,
                            new Dictionary<string, string>(p.Label, StringComparer.OrdinalIgnoreCase),
                            p.Description is null ? null : new Dictionary<string, string>(p.Description, StringComparer.OrdinalIgnoreCase),
                            FoliaPluginSavedValue.FromString(defChoice),
                            0, choiceDefs.Count - 1, 1, choiceDefs, affects));
                        break;
                    }
                    case "color":
                    {
                        if (p.Default.ValueKind != JsonValueKind.String || p.Default.GetString() is not string defColor || !FoliaPluginParameterSnapshot.TryParseHexColor(defColor, out _))
                            return Fail(FoliaPluginStatus.Invalid, $"Color '{p.Key}' default must be #RRGGBBAA.");
                        parameters.Add(new(p.Key, p.Slot, FoliaPluginParameterType.Color,
                            new Dictionary<string, string>(p.Label, StringComparer.OrdinalIgnoreCase),
                            p.Description is null ? null : new Dictionary<string, string>(p.Description, StringComparer.OrdinalIgnoreCase),
                            FoliaPluginSavedValue.FromString(defColor.ToUpperInvariant()),
                            0, 1, 0, [], affects));
                        break;
                    }
                    default:
                        return Fail(FoliaPluginStatus.Invalid, $"Parameter '{p.Key}' has unsupported type '{p.Type}'.");
                }
            }
        }

        return new(true, FoliaPluginStatus.Ready, null, caps, bgMode, bloomStrength, parameters);
    }

    internal static bool IsSafeRelativePath(string? raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 240) return false;
        if (raw.Contains(':') || raw.StartsWith('/') || raw.StartsWith('\\')) return false;
        if (raw.IndexOf('\0') >= 0) return false;
        string replaced = raw.Replace('\\', '/');
        if (replaced.EndsWith('/')) return false;
        string[] segments = replaced.Split('/');
        if (segments.Length > 4) return false;
        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i];
            if (seg.Length == 0 || seg is "." or "..") return false;
            if (seg.EndsWith('.') || seg.EndsWith(' ')) return false;
            string stem = seg;
            int dot = seg.IndexOf('.');
            if (dot >= 0) stem = seg[..dot];
            if (ReservedWindowsNames.Contains(stem)) return false;
        }
        normalized = string.Join('/', segments);
        return true;
    }

    internal static Version NormalizeVersion(Version v) =>
        new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build), Math.Max(0, v.Revision));

    private static bool TryParseNormalizedVersion(string text, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (!Version.TryParse(text, out var parsed)) return false;
        version = NormalizeVersion(parsed);
        return true;
    }
}
