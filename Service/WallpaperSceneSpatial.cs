using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private static Vector3 MeshColor(JsonElement owner, string key, float fallback)
        {
            var (x, y, z) = Vector(owner, key, fallback);
            return Vector3.Clamp(new((float)x, (float)y, (float)z), Vector3.Zero, new(64));
        }

        // Clearing defaults to enabled. When explicitly disabled, our shared scene
        // target still needs a known backdrop to avoid leaking the previous effect.
        private Vector3 SceneClearColor(JsonElement general) =>
            Value(Field(general, "clearenabled")).ValueKind == JsonValueKind.False
                ? Vector3.Zero : EnvironmentColor(general, "clearcolor", 0);

        private Vector3 EnvironmentColor(JsonElement general, string key, float fallback)
        {
            try { return MeshColor(general, key, fallback); }
            catch (InvalidDataException)
            {
                Record(-1, null, -1, "", WallpaperSceneLimitations.Material, "Invalid environment color.",
                    stage: WallpaperDiagnosticStage.Lowering);
                return new(fallback);
            }
        }

        private (WallpaperMesh[], WallpaperLight[]) ReadSpatialObjects(WallpaperObjectIr[] nodes)
        {
            if (!_hasMeshes && !Array.Exists(nodes, static node => node.Model?.Lighting == true)) return ([], []);
            List<WallpaperMesh> meshes = [];
            List<WallpaperLight> lights = [];
            Dictionary<string, WallpaperMeshData?> geometries = new(StringComparer.OrdinalIgnoreCase);
            int vertices = 0, indices = 0, drawn = 0, draws = 0, billboards = 0;
            WallpaperGeometry? quad = null;
            foreach (var node in nodes)
            {
                string light = Text(node.Instance, "light");
                if (node.Mesh == null && light == "") continue;
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    var world = WorldPose(node.Instance, out bool collapsed);
                    if (world == default) continue;
                    if (light != "")
                    {
                        if (lights.Count >= WallpaperMesh.MaxLights)
                            Report(node, WallpaperSceneLimitations.Budget, "Model light limit reached.", true);
                        else lights.Add(ReadLight(node, world, light));
                    }
                    if (node.Mesh is not { } request) continue;
                    if (meshes.Count >= WallpaperMesh.MaxInstances)
                    {
                        Report(node, WallpaperSceneLimitations.Budget, "Model instance limit reached.", true);
                        continue;
                    }
                    string path = WallpaperScenePackage.Normalize(request.Path);
                    WallpaperMeshData? data;
                    float? occlusion = null;
                    if (request.Sprite)
                    {
                        double scale = Number(Field(node.Instance, "occlusiontestscale"), 1);
                        if (_cameraTrack == null || !Enabled(node.Instance, "camerarelative") ||
                            !(scale >= .0001 && scale <= 10) || Enabled(node.Instance, "reflected") ||
                            assets.Contains("materials/util/occlusiontest.json") || assets.Contains("shaders/occlusiontest.vert") ||
                            assets.Contains("shaders/occlusiontest.frag"))
                        {
                            Report(node, WallpaperSceneLimitations.UnsupportedObject,
                                "Expected a camera-relative sprite and stock occlusion test in a 3D scene.", true);
                            continue;
                        }
                        // Count the visibility pass separately, including its
                        // six indices. All sprites share the same unit quad.
                        if (billboards >= WallpaperMesh.MaxBillboards || draws > WallpaperMesh.MaxDraws - 2 ||
                            drawn > WallpaperMesh.MaxIndices - 12 || quad == null &&
                            (vertices > WallpaperMesh.MaxVertices - 4 || indices > WallpaperMesh.MaxIndices - 6))
                        {
                            Report(node, WallpaperSceneLimitations.Budget, "Sprite draw limit reached.", true);
                            continue;
                        }
                        if (quad == null)
                        {
                            quad = BillboardGeometry();
                            vertices += 4;
                            indices += 6;
                        }
                        data = new(0, quad, [new(1, 0, 6, [path])]);
                        occlusion = (float)scale;
                    }
                    else if (!geometries.TryGetValue(path, out data))
                    {
                        if (geometries.Count >= WallpaperMesh.MaxInstances)
                        {
                            Report(node, WallpaperSceneLimitations.Budget, "Model input limit reached.", true);
                            continue;
                        }
                        geometries.Add(path, null);
                        data = WallpaperMeshData.Read(assets.ReadMesh(path), WallpaperMesh.MaxVertices - vertices,
                            WallpaperMesh.MaxIndices - indices, cancellation);
                        vertices += data.Geometry.Vertices.Length;
                        indices += data.Geometry.Indices.Length;
                        geometries[path] = data;
                    }
                    if (data == null) throw new InvalidDataException();
                    if (data.Parts.Length > WallpaperMesh.MaxDraws - draws ||
                        data.Geometry.Indices.Length > WallpaperMesh.MaxIndices - drawn)
                    {
                        Report(node, WallpaperSceneLimitations.Budget, "Model draw limit reached.", true);
                        continue;
                    }
                    if ((uint)request.Skin >= data.Parts[0].Materials.Length)
                        throw new InvalidDataException();
                    List<WallpaperSubmesh> parts = [];
                    foreach (var part in data.Parts)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var checkpoint = TextureCheckpoint();
                        int textureCount = _meshTextureCount;
                        int failures = _textureBudgetFailures;
                        try
                        {
                            var material = MeshMaterial(node, part.Materials[request.Skin], part.Layout);
                            parts.Add(new(part.IndexOffset, part.IndexCount, material));
                            drawn += part.IndexCount;
                            draws++;
                        }
                        catch (Exception ex) when (IsDeclarationError(ex))
                        {
                            ReleaseTextures(checkpoint);
                            _meshTextureCount = textureCount;
                            Report(node, failures != _textureBudgetFailures ? WallpaperSceneLimitations.Budget :
                                FailureKind(ex), request.Sprite ? "Unsupported sprite pass or unavailable sprite texture." :
                                    "Model material or texture unavailable. Part omitted.");
                        }
                    }
                    if (parts.Count == 0)
                    {
                        Report(node, WallpaperSceneLimitations.Material,
                            request.Sprite ? "No drawable sprite." : "No drawable model parts.", true);
                        continue;
                    }
                    if (request.Sprite)
                    {
                        billboards++;
                        draws++;
                        drawn += 6;
                    }
                    bool castShadow = Enabled(node.Instance, "castshadow");
                    if (castShadow && parts.Exists(static part => !part.Material.ShadowCaster))
                        Report(node, WallpaperSceneLimitations.Material,
                            "Only rigid generic4/chroma4 non-additive parts can cast shadows.");
                    meshes.Add(new(node.Id, node.Index, world, data.Geometry, [.. parts])
                    {
                        CastShadow = castShadow,
                        OcclusionTestScale = occlusion,
                        InitiallyCollapsed = collapsed,
                        Reflected = Enabled(node.Instance, "reflected"),
                        Perspective = _cameraTrack != null || Enabled(node.Instance, "perspective"),
                        Version = data.Version,
                        Skin = request.Skin
                    });
                    if (node.Effects.Length != 0)
                        Report(node, WallpaperSceneLimitations.Effect, "Model image effects are unavailable.");
                }
                catch (Exception ex) when (IsDeclarationError(ex))
                {
                    var issue = assets.BudgetExceeded ? WallpaperSceneLimitations.Budget :
                        ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException
                            ? WallpaperSceneLimitations.MissingAsset : WallpaperSceneLimitations.UnsupportedObject;
                    Report(node, issue, "Invalid or unsupported model, light or transform.", true);
                }
            }
            BindMeshPrograms(meshes, nodes);
            return ([.. meshes], [.. lights]);
        }

        private static WallpaperGeometry BillboardGeometry()
        {
            static WallpaperMeshVertex Corner(float u, float v) =>
                new(new(u - .5f, .5f - v, 0), Vector3.UnitZ, new(1, 0, 0, 1), new(u, v), Vector4.One, default);
            return new([Corner(0, 1), Corner(1, 1), Corner(1, 0), Corner(0, 0)], [0, 1, 2, 0, 2, 3]);
        }

        private static bool ValidWorld(Matrix4x4 matrix) =>
            Valid(matrix) && Matrix4x4.Invert(matrix, out var inverse) && Valid(inverse);

        private static bool Valid(Matrix4x4 m)
        {
            static bool Finite(float a, float b, float c) =>
                MathF.Abs(a) <= 1e8f && MathF.Abs(b) <= 1e8f && MathF.Abs(c) <= 1e8f;
            return Finite(m.M11, m.M12, m.M13) && Finite(m.M21, m.M22, m.M23) &&
                Finite(m.M31, m.M32, m.M33) && Finite(m.M41, m.M42, m.M43) &&
                m.M14 == 0 && m.M24 == 0 && m.M34 == 0 && MathF.Abs(m.M44 - 1) < 1e-4f;
        }

        private WallpaperLight ReadLight(WallpaperObjectIr node, Matrix4x4 world, string name)
        {
            var kind = name switch
            {
                "point" or "lpoint" => WallpaperLightKind.Point,
                "spot" or "lspot" => WallpaperLightKind.Spot,
                "directional" or "ldirectional" => WallpaperLightKind.Directional,
                "ltube" => WallpaperLightKind.Tube,
                _ => throw new NotSupportedException()
            };
            var item = node.Instance;
            bool castShadow = Enabled(item, "castshadow");
            if (castShadow && name is "point" or "ltube")
                Report(node, WallpaperSceneLimitations.Material, "Legacy point and tube lights have no shadow projection.");
            if (Number(Field(item, "density")) > 0)
                Report(node, WallpaperSceneLimitations.Material, "Volume lighting unavailable.");
            float Param(string key, double fallback, double max) =>
                (float)Math.Clamp(Number(Field(item, key), fallback), 0, max);
            float outer = Param("outercone", WallpaperLight.DefaultOuterCone, 179.9);
            float inner = Param("innercone", WallpaperLight.DefaultInnerCone, outer);
            if (castShadow && kind == WallpaperLightKind.Spot && outer is <= 0 or >= 90)
                Report(node, WallpaperSceneLimitations.Material, "Spot shadow requires an outer half-angle between 0 and 90 degrees.");
            var end = kind == WallpaperLightKind.Tube ? Vector(item, "controlpoint") : default;
            // The editor exposes both cone half-angles directly in degrees.
            var axis = Vector3.TransformNormal(-Vector3.UnitZ, world);
            return new(kind, world.Translation, axis.LengthSquared() > 0 ? Vector3.Normalize(axis) : default,
                MeshColor(item, "color", 1), Param("intensity", 1, 10000), MathF.Max(.001f, Param("radius", 1, 1e7)),
                MathF.Cos(inner * MathF.PI / 180), MathF.Cos(outer * MathF.PI / 180), Param("exponent", 1, 128))
            {
                Order = node.Index,
                CastShadow = castShadow,
                SourceSize = name == "lpoint" ? Param("lightsourcesize", 0, 1e7) : 0,
                Cascades = kind == WallpaperLightKind.Directional
                    ? new(Param("cascadedistance0", 3, 1e7), Param("cascadedistance1", 10, 1e7),
                        Param("cascadedistance2", 100, 1e7)) : default,
                LegacyPoint = name == "point",
                World = world,
                TubeEnd = Vector3.Clamp(new((float)end.X, (float)end.Y, (float)end.Z), new(-1e7f), new(1e7f))
            };
        }
    }
}
