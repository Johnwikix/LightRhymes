using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace WinExSpectrumTest.Service.SonicModes;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed class SonicManifest
{
    public required int FormatVersion { get; init; }
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Author { get; init; }
    public required string Version { get; init; }
    public required string Kind { get; init; } // scene, layer
    public string Description { get; init; } = "";
    public bool Temporal { get; init; }
    public float Near { get; init; } = .1f;
    public float Far { get; init; } = 1000;
    public float Fov { get; init; } = 45;
    public string? Script { get; init; }
    public SonicParameter[] Parameters { get; init; } = [];
    public SonicTexture[] Textures { get; init; } = [];
    public required SonicPass[] Passes { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed class SonicParameter
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public required float Min { get; init; }
    public required float Max { get; init; }
    public required float Step { get; init; }
    public required float Default { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed class SonicTexture
{
    public required string Id { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public bool History { get; init; }
    public string? Source { get; init; } // little-endian float4 texels
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed class SonicPass
{
    public required string Kind { get; init; } // compute, mesh, fullscreen
    public required string File { get; init; }
    public string Stage { get; init; } = "scene"; // scene, overlay
    public string[] Reads { get; init; } = []; // local id or previous.id, t2..t9
    public string? Write { get; init; } // compute only
    public bool Color { get; init; } // t0
    public bool Depth { get; init; } // t1
    public string Blend { get; init; } = "replace"; // replace, alpha, add
    public bool DepthTest { get; init; }
    public bool DepthWrite { get; init; }
    public int Vertices { get; init; } = 3;
    public int Instances { get; init; } = 1;
}

internal sealed record SonicPackage(SonicManifest Manifest, string Hash, IReadOnlyDictionary<string, string> Sources,
    IReadOnlyDictionary<string, byte[]> Data, byte[]? Script)
{
    internal int InputBytes { get; init; }
}

internal sealed record SonicEntry(string Id, string Name, string DirectoryPath, SonicPackage? Package,
    bool Quarantined, string Diagnostic)
{
    internal SonicPackage? Fallback { get; init; }
    internal bool Ready => Package != null && !Quarantined;
}

internal sealed record SonicPart(SonicPackage Package, float[] Values);

internal sealed class SonicSelection
{
    internal static readonly SonicSelection BuiltIn = new(null, []);
    internal SonicPart? Scene { get; }
    internal SonicPart[] Layers { get; }
    internal SonicPart[] RenderLayers { get; }
    internal bool IsBuiltIn => Scene is null && Layers.Length == 0;

    internal SonicSelection(SonicPart? scene, SonicPart[] layers)
    {
        Scene = scene;
        Layers = layers;
        // Keep skipped layers editable, but do not rebuild the active graph on edits to them.
        RenderLayers = scene != null && !Array.Exists(scene.Package.Manifest.Passes, static p => p.DepthWrite)
            && Array.Exists(layers, RequiresDepth)
            ? Array.FindAll(layers, static layer => !RequiresDepth(layer)) : layers;
    }

    internal bool SkipsLayer(SonicPart layer) => !ReferenceEquals(RenderLayers, Layers) && RequiresDepth(layer);

    internal bool SameRenderVersions(SonicSelection? other)
    {
        if (ReferenceEquals(other, this)) return true;
        if (other == null || !ReferenceEquals(other.Scene?.Package, Scene?.Package)
            || other.RenderLayers.Length != RenderLayers.Length) return false;
        for (int i = 0; i < RenderLayers.Length; i++)
            if (!ReferenceEquals(other.RenderLayers[i].Package, RenderLayers[i].Package)) return false;
        return true;
    }

    internal SonicSelection RenderedOnly() =>
        ReferenceEquals(RenderLayers, Layers) ? this : new SonicSelection(Scene, RenderLayers);

    private static bool RequiresDepth(SonicPart layer) =>
        Array.Exists(layer.Package.Manifest.Passes, static p => p.Depth || p.DepthTest);
}
