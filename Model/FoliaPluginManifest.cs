using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinExSpectrumTest.Model;

public sealed class FoliaPluginManifest
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    [JsonPropertyName("apiVersion")]
    public int ApiVersion { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("minHostVersion")]
    public string? MinHostVersion { get; set; }

    [JsonPropertyName("name")]
    public Dictionary<string, string>? Name { get; set; }

    [JsonPropertyName("description")]
    public Dictionary<string, string>? Description { get; set; }

    [JsonPropertyName("author")]
    public string? Author { get; set; }

    [JsonPropertyName("license")]
    public string? License { get; set; }

    [JsonPropertyName("entry")]
    public string? Entry { get; set; }

    [JsonPropertyName("capabilities")]
    public FoliaPluginCapabilities? Capabilities { get; set; }

    [JsonPropertyName("render")]
    public FoliaPluginRenderOptions? Render { get; set; }

    [JsonPropertyName("textures")]
    public List<FoliaPluginTextureManifest>? Textures { get; set; }

    [JsonPropertyName("parameters")]
    public List<FoliaPluginParameterManifest>? Parameters { get; set; }

    [JsonPropertyName("backgroundShader")]
    public FoliaPluginShaderManifest? BackgroundShader { get; set; }

    [JsonPropertyName("postShader")]
    public FoliaPluginShaderManifest? PostShader { get; set; }

    [JsonPropertyName("requiredFeatures")]
    public List<string>? RequiredFeatures { get; set; }

    // Reserved for Phase 2 Render Graph / static 2D mesh extensions. Non-empty values mark plugin incompatible in v1.
    [JsonPropertyName("passes")]
    public List<JsonElement>? Passes { get; set; }

    [JsonPropertyName("meshes")]
    public List<JsonElement>? Meshes { get; set; }

    [JsonPropertyName("extensions")]
    public Dictionary<string, JsonElement>? Extensions { get; set; }
}

public sealed class FoliaPluginCapabilities
{
    [JsonPropertyName("needsAudio")]
    public bool NeedsAudio { get; set; }

    [JsonPropertyName("needsArtwork")]
    public bool NeedsArtwork { get; set; }

    [JsonPropertyName("needsPalette")]
    public bool NeedsPalette { get; set; } = true;

    [JsonPropertyName("needsItalicGlyphs")]
    public bool NeedsItalicGlyphs { get; set; }

    [JsonPropertyName("needsStrokePaths")]
    public bool NeedsStrokePaths { get; set; }

    [JsonPropertyName("usesSharedBackground")]
    public bool UsesSharedBackground { get; set; } = true;

    [JsonPropertyName("usesBottomSubtitle")]
    public bool UsesBottomSubtitle { get; set; } = true;

    [JsonPropertyName("usesLineHandoff")]
    public bool UsesLineHandoff { get; set; }

    [JsonPropertyName("usesBloom")]
    public bool UsesBloom { get; set; }
}

public sealed class FoliaPluginRenderOptions
{
    [JsonPropertyName("backgroundMode")]
    public string? BackgroundMode { get; set; }

    [JsonPropertyName("colorSpace")]
    public string? ColorSpace { get; set; }

    [JsonPropertyName("bloomStrength")]
    public float? BloomStrength { get; set; }
}

public sealed class FoliaPluginTextureManifest
{
    [JsonPropertyName("slot")]
    public int Slot { get; set; }

    [JsonPropertyName("file")]
    public string? File { get; set; }

    [JsonPropertyName("colorSpace")]
    public string? ColorSpace { get; set; }

    [JsonPropertyName("filter")]
    public string? Filter { get; set; }

    [JsonPropertyName("address")]
    public string? Address { get; set; }
}

public sealed class FoliaPluginShaderManifest
{
    [JsonPropertyName("entry")]
    public string? Entry { get; set; }

    [JsonPropertyName("precompiled")]
    public string? Precompiled { get; set; }

    [JsonPropertyName("precompiledHash")]
    public string? PrecompiledHash { get; set; }
}

public sealed class FoliaPluginParameterManifest
{
    [JsonPropertyName("key")]
    public string? Key { get; set; }

    [JsonPropertyName("slot")]
    public int Slot { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("label")]
    public Dictionary<string, string>? Label { get; set; }

    [JsonPropertyName("description")]
    public Dictionary<string, string>? Description { get; set; }

    [JsonPropertyName("default")]
    public JsonElement Default { get; set; }

    [JsonPropertyName("min")]
    public double? Min { get; set; }

    [JsonPropertyName("max")]
    public double? Max { get; set; }

    [JsonPropertyName("step")]
    public double? Step { get; set; }

    [JsonPropertyName("options")]
    public List<FoliaPluginChoiceManifest>? Options { get; set; }

    [JsonPropertyName("affects")]
    public string? Affects { get; set; }
}

public sealed class FoliaPluginChoiceManifest
{
    [JsonPropertyName("value")]
    public string? Value { get; set; }

    [JsonPropertyName("label")]
    public Dictionary<string, string>? Label { get; set; }
}

public sealed class FoliaPluginProbeEntry
{
    [JsonPropertyName("activationId")]
    public string ActivationId { get; set; } = "";

    [JsonPropertyName("windowId")]
    public string WindowId { get; set; } = "";

    [JsonPropertyName("pluginId")]
    public string PluginId { get; set; } = "";

    [JsonPropertyName("contentHash")]
    public string ContentHash { get; set; } = "";

    [JsonPropertyName("adapterLuid")]
    public string AdapterLuid { get; set; } = "";

    [JsonPropertyName("driverVersion")]
    public string DriverVersion { get; set; } = "";

    [JsonPropertyName("hdr")]
    public bool Hdr { get; set; }

    [JsonPropertyName("phase")]
    public string Phase { get; set; } = "prepare";

    [JsonPropertyName("startedUtc")]
    public DateTimeOffset StartedUtc { get; set; }
}

public sealed class FoliaPluginProbeFile
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("processSessionId")]
    public string ProcessSessionId { get; set; } = "";

    [JsonPropertyName("processId")]
    public int ProcessId { get; set; }

    [JsonPropertyName("probes")]
    public List<FoliaPluginProbeEntry> Probes { get; set; } = [];
}

public sealed class FoliaPluginQuarantineEntry
{
    [JsonPropertyName("pluginId")]
    public string PluginId { get; set; } = "";

    [JsonPropertyName("contentHash")]
    public string ContentHash { get; set; } = "";

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = "";

    [JsonPropertyName("phase")]
    public string Phase { get; set; } = "";

    [JsonPropertyName("failureCount")]
    public int FailureCount { get; set; }

    [JsonPropertyName("lastFailureUtc")]
    public DateTimeOffset LastFailureUtc { get; set; }
}

public sealed class FoliaPluginQuarantineFile
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("entries")]
    public List<FoliaPluginQuarantineEntry> Entries { get; set; } = [];
}
