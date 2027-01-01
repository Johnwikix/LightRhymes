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

        private (WallpaperMesh[], WallpaperLight[]) ReadSpatialObjects(WallpaperObjectIr[] nodes, JsonElement root)
        {
            bool surfaces = _hasMeshes || Array.Exists(nodes, static node => node.Model?.Lighting == true);
            List<WallpaperMesh> meshes = [];
            List<WallpaperLight> lights = [];
            Dictionary<string, WallpaperMeshData?> geometries = new(StringComparer.OrdinalIgnoreCase);
            int vertices = 0, indices = 0, drawn = 0, draws = 0, billboards = 0;
            WallpaperGeometry? quad = null;
            foreach (var node in nodes)
            {
                string light = Text(node.Instance, "light");
                if (node.Mesh == null && light == "") continue;
                if (!surfaces && !VolumeRequested(node.Instance)) continue;
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    var world = WorldPose(node.Instance, out bool collapsed);
                    if (world == default) continue;
                    if (light != "")
                    {
                        if (lights.Count >= WallpaperMesh.MaxLights)
                            Report(node, WallpaperSceneLimitations.Budget, "Model light limit reached.", true);
                        else
                        {
                            if (_cameraTrack != null && _volumeSettings == null && VolumeRequested(node.Instance))
                                _volumeSettings = ReadVolumeSettings(root, node);
                            lights.Add(ReadLight(node, world, light));
                        }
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
            // Projection maps are optional. Reserve geometry and all material
            // inputs before looking up the additional light textures.
            bool receivers = meshes.Exists(static m => Array.Exists(m.Parts, static part => part.Material.ProjectedLighting));
            foreach (var light in lights)
            {
                var node = nodes[light.Order];
                if (light.Volume != null || receivers && Text(node.Instance, "light") == "lspot" && _cameraTrack != null)
                    light.Cookie = ReadLightCookie(node, light);
                else if (light.UseCookie)
                    Report(node, WallpaperSceneLimitations.Material, "No supported light cookie receiver.");
            }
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

        private bool VolumeRequested(JsonElement item)
        {
            var flag = Field(item, "castvolumetrics");
            return _spatialWrites.Contains("castvolumetrics") || !Empty(flag) &&
                (Value(flag).ValueKind != JsonValueKind.False || DynamicVolumeFlag(flag));
        }

        private static bool DynamicVolumeFlag(JsonElement value) =>
            !Empty(Field(value, "animation")) || !Empty(Field(value, "script"));

        private WallpaperVolume? ReadVolume(WallpaperObjectIr node, string name, float outer)
        {
            var item = node.Instance;
            if (!VolumeRequested(item)) return null;
            if (_volumeSettings is { Quality: 0 }) return null;
            var flag = Field(item, "castvolumetrics");
            string? reason = null;
            if (_cameraTrack == null) reason = "Volume lighting requires a 3D camera.";
            else if (name is not ("lpoint" or "lspot" or "ldirectional"))
                reason = "Volume lighting requires an lpoint, lspot or ldirectional light.";
            else if (!Empty(flag) && Value(flag).ValueKind is not (JsonValueKind.True or JsonValueKind.False) && !DynamicVolumeFlag(flag))
                reason = "Unresolved volume lighting switch.";
            else if (name == "lspot" && outer is <= 0 or >= 90)
                reason = "Volume spot requires an outer half-angle between 0 and 90 degrees.";
            else if (assets.Contains("shaders/common_volumetrics.h") || assets.Contains("shaders/common_depth.h") ||
                assets.Contains("shaders/volumetricscombine.frag") || assets.Contains("materials/util/volumetrics_combine.json") ||
                assets.Contains("shaders/volumetricsback.frag") || assets.Contains("materials/util/volumetrics_back.json") ||
                (name == "ldirectional"
                    ? assets.Contains("shaders/volumetricsdirectional.frag") || assets.Contains("materials/util/volumetrics_directional.json")
                    : assets.Contains("shaders/volumetricsfront.frag") || assets.Contains("materials/util/volumetrics_front.json")))
                reason = "Custom volume lighting programs unavailable.";
            if (reason != null)
            {
                Report(node, WallpaperSceneLimitations.Material, reason);
                return null;
            }
            var shadow = Field(item, "castshadow");
            if (!Empty(shadow) && Value(shadow).ValueKind is not (JsonValueKind.True or JsonValueKind.False) &&
                !DynamicVolumeFlag(shadow))
                Report(node, WallpaperSceneLimitations.Material, "Unresolved shadow switch. Using unshadowed volume lighting.");
            return new(Enabled(item, "castvolumetrics"), Param("density", 2, 10000),
                Param("volumetricsscattering", .5, 10000), Param("volumetricsexponent", 1, 128),
                Param("distance", 100, 1e7));

            float Param(string key, double fallback, double max) =>
                (float)Math.Clamp(Number(Field(item, key), fallback), 0, max);
        }

        private WallpaperPixels? ReadLightCookie(WallpaperObjectIr node, WallpaperLight light)
        {
            var flag = Field(node.Instance, "usecookie");
            if (!light.UseCookie && !DynamicVolumeFlag(flag))
            {
                if (!Empty(flag) && Value(flag).ValueKind != JsonValueKind.False)
                    Report(node, WallpaperSceneLimitations.Material, "Unresolved cookie switch. Using untextured lighting.");
                return null;
            }
            if (light.Kind == WallpaperLightKind.Directional)
            {
                Report(node, WallpaperSceneLimitations.Material, "Directional volume lights have no cookie projection.");
                return null;
            }
            if (light.Kind == WallpaperLightKind.Spot && light.OuterCone is <= 0 or >= 1 &&
                !DynamicVolumeFlag(Field(node.Instance, "outercone")) && !_spatialWrites.Contains("outercone"))
            {
                Report(node, WallpaperSceneLimitations.Material, "Spot cookie requires an outer half-angle between 0 and 90 degrees.");
                return null;
            }
            if (light.Kind == WallpaperLightKind.Point && !light.CastShadow && !DynamicVolumeFlag(Field(node.Instance, "castshadow")))
            {
                Report(node, WallpaperSceneLimitations.Material, "Point volume cookies require a cube shadow projection.");
                return null;
            }
            var texture = Field(node.Instance, "cookie");
            if (DynamicVolumeFlag(texture) || !Empty(texture) && Value(texture).ValueKind != JsonValueKind.String)
                Report(node, WallpaperSceneLimitations.Material, "Expected a static cookie texture name. Using its initial value or default.");
            const string fallback = "cookie/flashlight1";
            string name = Text(node.Instance, "cookie");
            if (name == "") name = fallback;
            while (true)
            {
                var checkpoint = TextureCheckpoint();
                int failures = _textureBudgetFailures;
                try { return MeshTexture(name); }
                catch (Exception error) when (IsDeclarationError(error))
                {
                    ReleaseTextures(checkpoint);
                    var issue = failures != _textureBudgetFailures ? WallpaperSceneLimitations.Budget : FailureKind(error);
                    if (name == fallback || issue == WallpaperSceneLimitations.Budget)
                    {
                        Report(node, issue, "Light cookie unavailable. Using untextured lighting.");
                        return null;
                    }
                    Report(node, issue, "Light cookie unavailable. Trying the default cookie.");
                    name = fallback;
                }
            }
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
            float Param(string key, double fallback, double max) =>
                (float)Math.Clamp(Number(Field(item, key), fallback), 0, max);
            float outer = Param("outercone", WallpaperLight.DefaultOuterCone, 179.9);
            float inner = Param("innercone", WallpaperLight.DefaultInnerCone, outer);
            if (castShadow && kind == WallpaperLightKind.Spot && outer is <= 0 or >= 90)
                Report(node, WallpaperSceneLimitations.Material, "Spot shadow requires an outer half-angle between 0 and 90 degrees.");
            var end = kind == WallpaperLightKind.Tube ? Vector(item, "controlpoint") : default;
            // A 3D lspot projects along its first world basis vector. Keep
            // the canvas and legacy lights on their existing convention.
            var localDirection = name == "lspot" && _cameraTrack != null ? Vector3.UnitX : -Vector3.UnitZ;
            var axis = Vector3.TransformNormal(localDirection, world);
            return new(kind, world.Translation, axis.LengthSquared() > 0 ? Vector3.Normalize(axis) : default,
                MeshColor(item, "color", 1), Param("intensity", 1, 10000), MathF.Max(.001f, Param("radius", 1, 1e7)),
                MathF.Cos(inner * MathF.PI / 180), MathF.Cos(outer * MathF.PI / 180), Param("exponent", 1, 128))
            {
                Order = node.Index,
                LocalDirection = localDirection,
                Volume = ReadVolume(node, name, outer),
                UseCookie = Enabled(item, "usecookie"),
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
