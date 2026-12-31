using System;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

// No element in the IR borrows storage from an open package or a disposable document.
// Raw declarations retain unrecognized fields and bindings even when lowering skips a layer.
internal enum WallpaperAssetOrigin { Project, Installation, Intrinsic }

internal sealed record WallpaperDeclaration(string Path, WallpaperAssetOrigin Origin, JsonElement Data,
    int ByteCount = 0);

internal sealed record WallpaperSceneIr(string Entry, string ContainerVersion, JsonElement Properties,
    JsonElement Declaration, WallpaperObjectIr[] Objects);

internal sealed record WallpaperObjectIr(int Index, int? Id, int? ParentId, JsonElement Instance,
    WallpaperModelIr? Model, WallpaperEffectIr[] Effects)
{
    internal WallpaperMeshIr? Mesh { get; init; }
    internal bool TransformOnly { get; init; }
}

internal sealed record WallpaperMeshIr(string Path, int Skin, bool Sprite = false);

internal readonly record struct WallpaperMaterialPassIr(int Index, string Shader, JsonElement Data);

internal sealed record WallpaperMaterialIr(WallpaperDeclaration Descriptor, WallpaperMaterialPassIr[] Passes)
{
    internal WallpaperAssetOrigin Origin => Descriptor.Origin;
    internal string Path => Descriptor.Path;
    internal JsonElement Data => Descriptor.Data;
}

internal sealed record WallpaperModelIr(WallpaperDeclaration Model, WallpaperMaterialIr? Material,
    WallpaperRenderGraph? Graph, string? Texture, WallpaperLayerSource Source = WallpaperLayerSource.Image,
    WallpaperSceneLimitations Issue = WallpaperSceneLimitations.None, string? Reason = null)
{
    internal WallpaperTextureBinding? TextureBinding { get; init; }
    internal WallpaperImageDepth ImageDepth { get; init; }
    internal bool CullBack { get; init; }
    internal WallpaperAdditiveImage? AdditiveImage { get; init; }
    internal bool Lighting { get; init; }
    internal WallpaperRenderGraph? ImageProgram { get; init; }
}

internal enum WallpaperOperationKind { Draw, Copy, Swap, Unknown }

internal sealed record WallpaperOperationIr(WallpaperOperationKind Kind, int OperationIndex, int MaterialIndex,
    JsonElement Declaration, WallpaperMaterialIr? Material, JsonElement Override)
{
    internal bool Active { get; init; } = true;
}

internal sealed record WallpaperEffectIr(int LayerIndex, int Index, JsonElement Instance,
    WallpaperDeclaration? Descriptor, WallpaperOperationIr[] Operations,
    WallpaperRenderGraph? Graph, WallpaperSceneLimitations Issue)
{
    internal int? SourceId { get; init; }
    internal System.Numerics.Vector2 FixedImage { get; init; }
}

// Declaration findings include hidden content. Only lowering and rejection of
// visible work contribute to the existing aggregate limitations.
internal enum WallpaperDiagnosticStage { Declaration, Lowering, LayerSkipped }

internal readonly record struct WallpaperDiagnostic(int LayerIndex, int EffectIndex, string Path,
    WallpaperSceneLimitations Limitation, string Reason, int OperationIndex, int? SourceId,
    WallpaperDiagnosticStage Stage);

// Preserve a bounded explanation even if no layer survives. The normal fallback
// still catches NotSupportedException, without retaining scene data in the error.
internal sealed class WallpaperSceneUnsupportedException(WallpaperDiagnostic[] diagnostics, int omitted,
    string message = "No supported scene layers.") : NotSupportedException(message)
{
    internal const int DiagnosticLimit = 512;
    internal WallpaperDiagnostic[] Diagnostics { get; } = diagnostics;
    internal int OmittedDiagnostics { get; } = omitted;
}

// IDs are local to one graph. Resource 0 is the incoming image. Each accepted draw
// writes one new version, even when the declaration reuses the previous target name.
internal sealed record WallpaperRenderGraph(WallpaperRenderStep[] Steps, WallpaperRenderResource[] Resources)
{
    internal string? DeferredReason { get; init; }
    internal int DeferredOperation { get; init; } = -1;
    internal bool CanLower => DeferredReason == null;
    internal WallpaperHistory? History { get; init; }
    internal WallpaperFeedback[] Feedback { get; init; } = [];
    internal WallpaperSwap[] Swaps { get; init; } = [];

    // A native color operator expects premultiplied pixels. A dialect can
    // also use RGBA as independent numerical channels. Propagate both uses
    // through bitwise transfers and reject ambiguous fan-out of one value.
    internal bool TryDataLayout(ReadOnlySpan<WallpaperPass> operators, Span<bool> color)
    {
        if (operators.Length != Steps.Length || Resources.Length != Steps.Length + 1 ||
            Resources.Length > WallpaperTargetPool.Capacity + 1 || color.Length < Resources.Length)
            return false;
        Span<bool> data = stackalloc bool[Resources.Length];
        data.Clear();
        color.Clear();
        color[Steps.Length] = true;
        for (int j = Steps.Length - 1; j >= 0; j--)
        {
            bool transfer = operators[j] is WallpaperCopy;
            bool dialect = operators[j] is WallpaperDialect or WallpaperAxisFilter;
            if (!transfer && !dialect && Feedback.Length != 0) return false;
            if (dialect && color[j + 1] && data[j + 1] &&
                Resources[j + 1].Format is "rgba8888" or "rgba_backbuffer") return false;
            foreach (var edge in Steps[j].Inputs)
            {
                if (edge.Kind != WallpaperInputKind.Resource) continue;
                int input = edge.Resource;
                if ((uint)input > (uint)j) return false;
                color[input] |= transfer ? color[j + 1] : !dialect;
                data[input] |= transfer ? data[j + 1] : dialect;
            }
        }
        return true;
    }

    // An exchange is an SSA rename. At the graph boundary each observable
    // name receives its last value, possibly a snapshot of another old name.
    internal int CommitCount
    {
        get
        {
            int count = 0;
            foreach (var item in Feedback)
                count += item.InitialSource != null ? 2 : item.WrittenResource > 0 ? 1 : 0;
            return count;
        }
    }
}

internal readonly record struct WallpaperFeedback(WallpaperRenderResource Initial, bool Read,
    int WrittenResource, string? InitialSource);

internal readonly record struct WallpaperSwap(int OperationIndex, string Source, string Target);

// A history read refers to the last completed frame, never a pooled temporary.
// First input after creation/reset uses the current image as an explicit approximation.
internal readonly record struct WallpaperHistory(string Name, int ReadStep, int WrittenResource);

internal sealed record WallpaperRenderStep(string Shader, JsonElement Material, JsonElement Override,
    JsonElement Declaration, WallpaperRenderBinding[] Inputs, int Output, int OperationIndex, int MaterialIndex,
    string Scope = "", WallpaperOperationKind Kind = WallpaperOperationKind.Draw)
{
    internal WallpaperPixels? LayerTexture { get; init; }
    internal string? DeclaredShader { get; init; }
}

internal enum WallpaperInputKind { Resource, History, Layer, External }

internal readonly record struct WallpaperRenderBinding(int Slot, int Resource, bool Implicit = false,
    WallpaperInputKind Kind = WallpaperInputKind.Resource, string? Symbol = null, int? LayerId = null);

internal enum WallpaperTargetFormat { Rgba8, R8, Rg8, R16Float, Rg16Float }

// This describes an actual intermediate. The source is the logical layer image
// (or captured quad), not the current sampler, cropped storage or screen size.
internal readonly record struct WallpaperTargetSpec(int Width, int Height,
    WallpaperTargetFormat Format = WallpaperTargetFormat.Rgba8, bool Repeat = false)
{
    internal int BytesPerPixel => Format switch
    {
        WallpaperTargetFormat.Rgba8 => 4,
        WallpaperTargetFormat.R8 => 1,
        WallpaperTargetFormat.Rg8 or WallpaperTargetFormat.R16Float => 2,
        WallpaperTargetFormat.Rg16Float => 4,
        _ => 0
    };
}

internal readonly record struct WallpaperRenderResource(string Name, int Version, int Scale, string Format,
    int LastRead, int Width = 0, int Height = 0, int Fit = 0, bool Unique = false, string? Address = null)
{
    // Layer color (including compose) is not a named FBO. Even a 1px layer
    // keeps its own dimensions when entering or leaving an effect.
    internal bool LayerSized { get; init; }
    internal Vector4? Clear { get; init; }
    internal bool CurrentImageSeed { get; init; }

    // The original treats dimensions above 4096 as absent. Reject them instead
    // of silently substituting an unrelated texture. Zero denotes an absent field
    // in this IR only. The reader rejects explicitly zero dimensions.
    internal bool HasSupportedLayout =>
        Format is "rgba8888" or "rgba_backbuffer" or "r8" or "rg88" or "r16f" or "rg1616f" &&
        Address is null or "repeat" &&
        (Width, Height, Fit, Scale) is (0, 0, 0, >= 1 and <= byte.MaxValue)
            or (0, 0, >= 1 and <= 4096, 1)
            or (>= 1 and <= 4096, >= 1 and <= 4096, 0, 1);

    internal bool FullColorHistory => Width == 0 && Height == 0 && Fit == 0 &&
        Scale == 1 && Address == null && Format is "rgba8888" or "rgba_backbuffer";

    internal bool CanCopyTo(WallpaperRenderResource destination) =>
        !LayerSized && !destination.LayerSized &&
        Scale == destination.Scale && Width == destination.Width && Height == destination.Height &&
        Fit == destination.Fit && Format == destination.Format;

    internal bool TryResolve(int sourceWidth, int sourceHeight, out WallpaperTargetSpec spec)
    {
        spec = default;
        if (!HasSupportedLayout || sourceWidth is <= 0 or > 16384 || sourceHeight is <= 0 or > 16384)
            return false;
        if (LayerSized)
        {
            if (!FullColorHistory || Unique) return false;
            spec = new(sourceWidth, sourceHeight);
            return true;
        }
        // History must exactly match the input. A named FBO's two-pixel
        // minimum would otherwise force a copy across incompatible extents.
        if (CurrentImageSeed && (!FullColorHistory || sourceWidth < 2 || sourceHeight < 2)) return false;

        int w = Width, h = Height;
        if (Fit != 0)
        {
            // Keep the divide/multiply order and single-precision truncation
            // before applying the physical minimum, including for thin inputs.
            if (sourceWidth >= sourceHeight)
            {
                w = Math.Min(sourceWidth, Fit);
                h = (int)((float)sourceHeight / sourceWidth * w);
            }
            else
            {
                h = Math.Min(sourceHeight, Fit);
                w = (int)((float)sourceWidth / sourceHeight * h);
            }
        }
        else if (Width == 0)
        {
            w = sourceWidth / Scale;
            h = sourceHeight / Scale;
        }
        var format = Format switch
        {
            "r8" => WallpaperTargetFormat.R8,
            "rg88" => WallpaperTargetFormat.Rg8,
            "r16f" => WallpaperTargetFormat.R16Float,
            "rg1616f" => WallpaperTargetFormat.Rg16Float,
            _ => WallpaperTargetFormat.Rgba8
        };
        spec = new(Math.Max(2, w), Math.Max(2, h), format, Address == "repeat");
        return true;
    }
}
