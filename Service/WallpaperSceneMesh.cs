using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    internal WallpaperMesh[] Meshes { get; init; } = [];
    internal WallpaperLight[] Lights { get; init; } = [];
    internal Vector3 AmbientColor { get; init; }
    internal Vector3 SkyLightColor { get; init; }
    internal Vector3 ClearColor { get; init; }
    internal bool Hdr { get; init; }
}

// The loader reuses geometry and material instances. Model instances can
// change their placement independently without duplicating vertex buffers.
internal readonly record struct WallpaperMeshVertex(Vector3 Position, Vector3 Normal, Vector4 Tangent,
    Vector2 Texcoord, Vector4 Color, Vector2 LightmapTexcoord);

internal sealed record WallpaperGeometry(WallpaperMeshVertex[] Vertices, uint[] Indices);

internal sealed record WallpaperMesh(int? SourceId, int Order, Matrix4x4 World, WallpaperGeometry Geometry,
    WallpaperSubmesh[] Parts)
{
    internal const int MaxVertices = 524288;
    internal const int MaxIndices = 3 * 1024 * 1024;
    internal const int MaxDraws = 512;
    internal const int MaxInstances = 256;
    internal const int MaxLights = 16;
    internal const int MaxBillboards = 32;
    internal const int MaxTextures = 256;
    internal const int MaxVertexWork = 192 * 1024 * 1024;
    internal bool Reflected { get; init; }
    internal bool CastShadow { get; init; }
    internal WallpaperSpatialInput? ShadowInput { get; set; }
    internal bool MayCastShadow => CastShadow || ShadowInput != null;
    internal bool Perspective { get; init; }
    internal float? OcclusionTestScale { get; init; }
    internal bool InitiallyCollapsed { get; init; }
    internal int Version { get; init; }
    internal int Skin { get; init; }
    internal WallpaperScriptPose? Pose { get; set; }
    internal WallpaperSpatialInput? PerspectiveInput { get; set; }
}

internal sealed record WallpaperSubmesh(int IndexOffset, int IndexCount, WallpaperMeshMaterial Material);

internal enum WallpaperMeshBlend { Opaque, Alpha, Additive }

internal sealed record WallpaperMeshProgram(WallpaperDialectCompiler.Program Vertex,
    WallpaperDialectCompiler.Program Pixel, WallpaperDialect Bindings, int VertexCost, int PixelCost, int Samples)
{
    internal WallpaperDialectCompiler.Program? CanvasPixel { get; init; }
}

internal sealed record WallpaperMeshMaterial(string Shader, WallpaperPixels?[] Textures)
{
    internal WallpaperSpatialInput[] Inputs { get; set; } = [];
    internal (int Slot, int Width, string Key, JsonElement Value)[] Parameters { get; init; } = [];
    internal JsonElement Declaration { get; init; }
    internal string? ProgramPath { get; init; }
    internal int VertexLayout { get; init; }
    internal WallpaperMeshProgram? Program { get; init; }
    internal Vector3 Color { get; init; } = Vector3.One;
    internal float Alpha { get; init; } = 1;
    internal float AlphaCutoff { get; init; }
    internal float Brightness { get; init; } = 1;
    internal Vector3 EmissiveColor { get; init; } = Vector3.One;
    internal Vector3 SpecularTint { get; init; } = Vector3.One;
    internal Vector3 TintFront { get; init; } = Vector3.One;
    internal Vector3 TintBack { get; init; } = Vector3.One;
    internal Vector2 UvScrollSpeed { get; init; }
    internal float EmissiveBrightness { get; init; } = 1;
    internal float Reflectivity { get; init; } = 1;
    internal float TintPigmentation { get; init; } = .5f;
    internal float TintExponent { get; init; } = 1.5f;
    internal float RimAmount { get; init; } = 2;
    internal float RimExponent { get; init; } = 4;
    internal float Light { get; init; }
    internal float Metallic { get; init; }
    internal float Roughness { get; init; } = .5f;
    internal bool DepthTest { get; init; } = true;
    internal bool DepthWrite { get; init; } = true;
    internal bool DoubleSided { get; init; }
    internal bool DetailInAlpha { get; init; }
    internal bool Lighting { get; init; }
    internal bool ReceiveShadows { get; init; } = true;
    // Restrict depth submission to stock programs with the same rigid
    // vertex transform. Additive passes have no obscuring surface.
    internal bool ShadowCaster => ProgramPath == null && Program == null &&
        Shader is "generic4" or "chroma4" && ReflectionSlot != 0 &&
        Blend != WallpaperMeshBlend.Additive;
    internal bool ProjectedLighting => Lighting && ProgramPath == null && Program == null &&
        Shader is "generic4" or "chroma4";
    internal bool ShadowReceiver => ReceiveShadows && ProjectedLighting;
    internal bool Lightmap { get; init; }
    internal bool NormalMap { get; init; }
    internal bool VertexColor { get; init; }
    internal bool TintMaskAlpha { get; init; }
    internal bool MetallicMap { get; init; }
    internal bool RoughnessMap { get; init; }
    internal bool ReflectionMap { get; init; }
    internal bool EmissiveMap { get; init; }
    internal bool RimLighting { get; init; }
    internal bool DoubleSidedLighting { get; init; }
    internal uint ClampMask { get; init; }
    internal int NormalFormat { get; init; }
    internal bool Reflection { get; init; }
    internal int ReflectionSlot { get; init; } = -1;
    internal WallpaperMeshBlend Blend { get; init; }
}

internal enum WallpaperLightKind { Point, Spot, Directional, Tube }

internal readonly record struct WallpaperVolume(bool Enabled, float Density, float Scattering, float Exponent, float Distance);

// Cones are stored as cosines of half angles. Direction points out of the light.
internal sealed record WallpaperLight(WallpaperLightKind Kind, Vector3 Position, Vector3 Direction,
    Vector3 Color, float Intensity, float Radius, float InnerCone, float OuterCone, float Exponent)
{
    internal const int DefaultInnerCone = 20, DefaultOuterCone = 30;
    internal int Order { get; init; } = -1;
    internal Vector3 LocalDirection { get; init; } = -Vector3.UnitZ;
    internal bool LegacyPoint { get; init; }
    internal WallpaperVolume? Volume { get; init; }
    internal WallpaperPixels? Cookie { get; set; }
    internal bool UseCookie { get; init; }
    internal bool CastShadow { get; init; }
    internal float SourceSize { get; init; }
    internal Vector3 Cascades { get; init; } = new(3, 10, 100);
    internal WallpaperSpatialInput? ShadowInput { get; set; }
    internal int ShadowFaces => LegacyPoint || (!CastShadow && ShadowInput == null) ? 0 : Kind switch
    {
        WallpaperLightKind.Spot => 1,
        WallpaperLightKind.Directional => 3,
        WallpaperLightKind.Point => 6,
        _ => 0
    };
    internal Matrix4x4 World { get; init; } = Matrix4x4.Identity;
    internal Vector3 TubeEnd { get; init; }
    internal WallpaperScriptPose? Pose { get; set; }
    internal WallpaperSpatialInput[] Inputs { get; set; } = [];
}
