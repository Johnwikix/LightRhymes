using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text.Json;
using System.Threading;
using Pose = WinExSpectrumTest.Service.WallpaperScriptPose.Placement;

namespace WinExSpectrumTest.Service;

/// <summary>Resolves Scene declarations, then lowers supported objects in their original draw order.</summary>
internal sealed partial record WallpaperScene
{
    // Including pre-warm, at most 128 * 256 + 4096 * 8 birth attempts across the scene per frame.
    internal static int ParticleBirthLimit(int capacity) => 256 + 8 * capacity;

    internal WallpaperPropertyPlan? PropertyPlan { get; init; }

    internal static WallpaperScene Load(string projectPath, CancellationToken cancellation,
        Func<WallpaperPixels, CancellationToken, WallpaperPixels>? decode = null, bool allowDialect = true,
        WallpaperPropertySource? source = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!WallpaperLibrary.IsLocalPath(projectPath) || !WallpaperLibrary.IsProjectPath(projectPath))
            throw new InvalidDataException();
        string folder = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        try
        {
            for (var directory = new DirectoryInfo(folder); directory != null; directory = directory.Parent)
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
            using var project = WallpaperLibrary.ReadManifest(folder);
            if (WallpaperLibrary.ReadKind(project.RootElement) != WallpaperKind.Scene ||
                project.RootElement.TryGetProperty("preset", out _)) throw new NotSupportedException();
            string entry = Text(project.RootElement, "file");
            if (!entry.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
            using var assets = new WallpaperScenePackage(folder, entry, cancellation);
            using var scene = assets.ReadJson(entry, scene: true) ?? throw new InvalidDataException();
            var plan = source?.Prepare(project.RootElement, cancellation);
            var bindings = new WallpaperPropertyBindings(project.RootElement, plan, cancellation);
            using var bound = bindings.Resolve(scene.RootElement, cancellation);
            var original = scene.RootElement.Clone();
            return new Loader(assets, cancellation, bindings, decode, allowDialect).Parse(entry, original,
                bound?.RootElement.Clone() ?? original);
        }
        catch (Exception e) when (e is JsonException or EndOfStreamException or ArgumentException)
        {
            throw new InvalidDataException("Invalid wallpaper scene.", e);
        }
    }

    private static JsonElement Field(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;

    private static JsonElement Value(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object ? Field(element, "value") : element;

    private static string Text(JsonElement element, string key) =>
        Value(Field(element, key)) is { ValueKind: JsonValueKind.String } text ? text.GetString()! : "";

    private static double Number(JsonElement element, double fallback = 0) =>
        Value(element) is { ValueKind: JsonValueKind.Number } num && num.TryGetDouble(out double value)
            && double.IsFinite(value) ? value : fallback;

    private static bool Enabled(JsonElement item, string key) => Value(Field(item, key)).ValueKind == JsonValueKind.True;

    private static (double X, double Y, double Z) Vector(JsonElement element, string key, double fallback = 0) =>
        VectorValue(Value(Field(element, key)), fallback, key == "scale");

    private static (double X, double Y, double Z) VectorValue(JsonElement value, double fallback = 0,
        bool scale = false)
    {
        if (value.ValueKind == JsonValueKind.Undefined) return (fallback, fallback, fallback);
        Span<double> result = stackalloc double[3];
        int count = 0;
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var component in value.EnumerateArray())
            {
                if (count == 3) break;
                result[count++] = Number(component, double.NaN);
            }
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            ReadOnlySpan<char> input = value.GetString();
            foreach (var range in input.Split(' '))
            {
                if (range.Start.Value == range.End.Value) continue;
                if (count == 3) break;
                if (!double.TryParse(input[range], NumberStyles.Float, CultureInfo.InvariantCulture, out result[count++]))
                    throw new InvalidDataException();
            }
        }
        if (count < 2) throw new InvalidDataException();
        for (int i = 0; i < count; i++)
            if (!(Math.Abs(result[i]) <= 1_000_000)) throw new InvalidDataException();
        return (result[0], result[1], count > 2 ? result[2] : scale ? 1 : 0);
    }

    private sealed partial class Loader(WallpaperScenePackage assets, CancellationToken cancellation,
        WallpaperPropertyBindings properties,
        Func<WallpaperPixels, CancellationToken, WallpaperPixels>? decode = null, bool allowDialect = true)
    {
        private readonly Dictionary<int, WallpaperObjectIr?> _objects = [];
        private readonly Dictionary<int, (Pose Pose, int Length)> _parents = [];
        private Dictionary<int, (Pose Pose, int Length)>? _scaleChecks;
        private readonly HashSet<int> _resolvingParents = [];
        private readonly Dictionary<string, WallpaperPixels?> _textures = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, WallpaperPixels?> _images = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(string Path, bool Image)> _newTextures = [];
        private int _remainingTextureReads = 4096;
        private int _textureBudgetFailures;
        // A cropped image can have a very large logical canvas. Bound the total unpacking
        // work separately from retained texture memory, measured in four-byte units.
        private const int MaxImagePixels = 48 * 1024 * 1024;
        private int _remainingLogical = 192 * 1024 * 1024;
        private int _remainingPixels = MaxImagePixels;
        private bool _hasMeshes;
        private int _remainingFrames = 2048;
        private WallpaperSceneLimitations _limitations;
        private (int Width, int Height)? _videoSize;
        private byte[]? _video;
        private int _videoCount, _videoBytes, _videoPixels;
        private WallpaperParallax? _parallax;
        private int _remainingParticles = 4096;
        private int _remainingRefractions = 8;
        private int _pendingParticleRoots;
        private List<WallpaperObjectIr>? _pendingLayers;
        private double _remainingParticleArea = 16;
        private double _particleFocalScale;

        internal WallpaperScene Parse(string entry, JsonElement original, JsonElement root)
        {
            int scriptCount = CountScripts(root);
            _defaults = properties.Properties.ValueKind == JsonValueKind.Undefined ? default : properties.Properties.Clone();
            var general = Field(root, "general");
            var projection = Field(general, "orthogonalprojection");
            // Only perspective-enabled objects use the 2D project's override FOV.
            double fov = Math.Clamp(Number(Field(general, "perspectiveoverridefov"), 95), .1, 179.9);
            _particleFocalScale = .5 / Math.Tan(fov * Math.PI / 360);
            double width = Number(Field(projection, "width"));
            double height = Number(Field(projection, "height"));
            var objects = Field(root, "objects");
            if (objects.ValueKind != JsonValueKind.Array || objects.GetArrayLength() > 4096)
                throw new NotSupportedException();
            if (projection.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null && Field(root, "camera") is
                { ValueKind: JsonValueKind.Object } camera)
            {
                _cameraTrack = ReadCamera(camera, general);
                // Only 2D overlay sizing needs a reference canvas. The perspective
                // camera always uses the actual render target's aspect ratio.
                (width, height) = (1920, 1080);
            }
            bool automatic = Enabled(projection, "auto");
            if (!automatic && (width is < 1 or > 32768 || height is < 1 or > 32768))
                throw new NotSupportedException();
            // Compare authored declarations during device fallback. The projected
            // values can legitimately change while the replacement is decoding.
            var declarations = properties.DeclaredProperties;
            var ir = ReadDeclarations(entry, original, root, declarations.Equals(properties.Properties)
                ? _defaults : declarations.Clone());
            if (automatic) ResolveAutoProjection(ir.Objects, ref width, ref height);
            if (width is < 1 or > 32768 || height is < 1 or > 32768) throw new NotSupportedException();
            if (_cameraTrack == null) _parallax = ReadParallax(root, general);
            else if (Enabled(general, "cameraparallax")) _limitations |= WallpaperSceneLimitations.Camera;
            ReadCameraShake(general);
            if (Enabled(general, "bloom")) _limitations |= WallpaperSceneLimitations.Effect;
            if (!automatic && _cameraTrack == null && !_cameraShake.Enabled && !_dynamicRequested && _parallax == null &&
                _limitations == WallpaperSceneLimitations.None && _zoom == 1 &&
                !Enabled(general, "hdr") && IsVideoLayout(objects, width, height))
                _videoSize = ((int)width, (int)height);
            _hasMeshes = Array.Exists(ir.Objects, static node => node.Mesh != null);
            foreach (var node in ir.Objects)
            {
                var item = node.Instance;
                if (node.Id is int key && !_objects.TryAdd(key, node))
                {
                    _objects[key] = default;
                    Report(node, WallpaperSceneLimitations.UnsupportedObject, "Ambiguous object ID.");
                }
                if (Text(item, "particle").Length != 0 && !DormantParticle(item) &&
                    Value(Field(item, "visible")).ValueKind != JsonValueKind.False)
                    _pendingParticleRoots++;
                _namedLayers.Register(item);
            }

            ResolveTargets();
            BindAttachments(ir.Objects);
            ReadCameraLayers(ir.Objects, general, width, height);
            var layers = new List<WallpaperLayer>();
            var order = new List<int>();
            var pending = _pendingLayers = new List<WallpaperObjectIr>();
            List<WallpaperObjectIr>? captures = null;
            List<WallpaperObjectIr>? additional = null;
            List<(WallpaperObjectIr Node, bool Supplemental)>? meshCaptures = null;
            int firstModel = Array.FindIndex(ir.Objects, static node => node.Mesh != null);
            int firstDrawableModel = int.MaxValue;
            bool spatialResolved = false;
            foreach (var node in ir.Objects)
            {
                if (node.Mesh != null || Text(node.Instance, "light").Length != 0 ||
                    !Empty(Field(node.Instance, "camera"))) continue;
                if (AdditionalComposition(node)) (additional ??= []).Add(node);
                else if (ImplicitVisibility(node.Instance) || DormantParticle(node.Instance)) pending.Add(node);
                else if (_deferred != 0 && NeedsProgrammableCapture(node))
                    (captures ??= []).Add(node);
                else Admit(node, layers.Count);
            }
            FinalizeBudget(layers);
            UpgradeDialect(layers);
            _pendingParticleRoots = 0;
            ReserveChildren(layers, width, height);

            // Deferred layers can fill spare capacity, never displace the
            // initially visible graph or its complete particle families.
            // Insert by declaration index so blending and capture still follow
            // painter's order. The rendering thread never touches this queue.
            _pendingLayers = null;
            // A programmable background capture has to succeed as a unit.
            // Preserve earlier image stacks before reserving its full-size
            // snapshot. Insert it back at its original paint position.
            if (captures != null)
            {
                FitsWithCandidate(layers, null);
                foreach (var node in captures) Admit(node, ~order.BinarySearch(node.Index));
                UpgradeDialect(layers);
            }
            if (pending.Count != 0)
            {
                FitsWithCandidate(layers, null);
                foreach (var node in pending) Admit(node, ~order.BinarySearch(node.Index));
                FinalizeBudget(layers);
                UpgradeDialect(layers);
                ReserveChildren(layers, width, height);
            }

            // An optional composition cannot evict a previously admitted layer,
            // effect, particle child or scene-color capture. Restore paint order
            // before linking poses and assigning the remaining immediate reads.
            if (additional != null)
            {
                FitsWithCandidate(layers, null);
                foreach (var node in additional) Admit(node, ~order.BinarySearch(node.Index), supplemental: true);
                FinalizeBudget(layers);
                UpgradeDialect(layers);
            }
            static bool NeedsProgrammableCapture(WallpaperObjectIr node)
            {
                if (node.Model is not { Source: not WallpaperLayerSource.Image }) return false;
                try
                {
                    bool programmable = false;
                    foreach (var effect in node.Effects)
                    {
                        if (Value(Field(effect.Instance, "visible")).ValueKind == JsonValueKind.False) continue;
                        // Keep established multi-stage captures in their original
                        // priority tier, even if a disabled variant declares extra inputs.
                        if (programmable || effect.Graph is not { CanLower: true, History: null, Feedback.Length: 0,
                                Steps: [{ Kind: WallpaperOperationKind.Draw } step] } ||
                            SupportedInputs(step)) return false;
                        programmable = true;
                    }
                    return programmable;
                }
                catch (Exception e) when (IsDeclarationError(e))
                {
                    // Admission owns reporting and per-layer rollback.
                    return false;
                }
            }

            void Admit(WallpaperObjectIr node, int index, bool supplemental = false)
            {
                cancellation.ThrowIfCancellationRequested();
                // Keep the existing image, particle and model priority. Only
                // defer a capture whose first possible source is a model.
                // A declaration alone is not proof the model can be drawn.
                if (!spatialResolved && index == 0 && firstModel >= 0 && firstModel < node.Index &&
                    node.Model is { Texture: null, Source: not WallpaperLayerSource.Image })
                {
                    (meshCaptures ??= []).Add((node, supplemental));
                    return;
                }
                if (layers.Count + _reservedChildren >= 128)
                {
                    Report(node, WallpaperSceneLimitations.Budget, "Layer limit reached.", skipped: true);
                    return;
                }
                int layerCount = layers.Count;
                int refractions = _remainingRefractions;
                var checkpoint = TextureCheckpoint();
                BeginLayerBudget();
                try
                {
                    if (ReadLayer(node, width, height, index != 0 || firstDrawableModel < node.Index) is { } layer)
                    {
                        if (layer.Text is { Opacity: null } || layer.Particle != null)
                            foreach (var effect in node.Effects)
                                if (Value(Field(effect.Instance, "visible")).ValueKind != JsonValueKind.False)
                                    Report(effect, WallpaperSceneLimitations.Effect,
                                        "Object type does not support an image effect stack.");
                        layers.Insert(index, supplemental ? layer with { AdditionalComposition = true } : layer);
                        if (_pendingLayers == null && layer.Passes.Length != 0 && !FitsWithCandidate(layers, null))
                        {
                            layers.RemoveAt(index);
                            Report(node, WallpaperSceneLimitations.Budget,
                                "Optional layer would displace a visible pass.", skipped: true);
                            return;
                        }
                        order.Insert(index, node.Index);
                    }
                }
                catch (Exception e) when (IsDeclarationError(e))
                {
                    var issue = assets.BudgetExceeded ? WallpaperSceneLimitations.Budget :
                        e is IOException or UnauthorizedAccessException ? WallpaperSceneLimitations.MissingAsset :
                        WallpaperSceneLimitations.UnsupportedObject;
                    Report(node, issue, "Invalid layer declaration or unavailable input.", skipped: true);
                }
                finally
                {
                    if (layerCount == layers.Count)
                    {
                        _remainingRefractions = refractions;
                        RollbackLayerBudget();
                        ReleaseTextures(checkpoint);
                    }
                }
            }
            BindSkins(layers);
            _sceneBloom = ReadBloom(general);
            // Keep already admitted image and particle resources when a model
            // fails or would consume the remaining staging budget.
            var (meshes, lights) = ReadSpatialObjects(ir.Objects);
            if (meshCaptures != null)
            {
                spatialResolved = true;
                if (meshes.Length != 0) firstDrawableModel = meshes[0].Order;
                meshCaptures.Sort(static (a, b) => a.Node.Index.CompareTo(b.Node.Index));
                FitsWithCandidate(layers, null);
                foreach (var (node, supplemental) in meshCaptures)
                    Admit(node, ~order.BinarySearch(node.Index), supplemental);
                FinalizeBudget(layers);
                UpgradeDialect(layers);
            }
            UpgradeImageMaterials(ir.Objects, layers);
            BindLayerBlends(ir.Objects, layers);
            BindImageLighting(layers, ir.Objects, lights);
            if (meshes.Length == 0 && !layers.Exists(static layer => layer.Lighting != null)) lights = [];
            scriptCount += _meshScriptCount;
            var scripts = CollectScripts(layers, scriptCount, meshes, lights);
            if (properties.Plan is { } plan)
            {
                foreach (var script in scripts)
                    if (script.HasLocalPlan && script.CompiledProperties != null)
                        plan.StaticKeys.UnionWith(script.CompiledProperties);
                if (scripts is [{ Package: not null, PropertyIndices: { } indices }, ..])
                    foreach (var property in plan.Initial)
                        if (!indices.ContainsKey(property.Name)) plan.StaticKeys.Add(property.Name);
            }
            if (scripts.Length == 0 || scripts[0].Package == null) _dynamicPlan = null;
            if (layers.Count == 0 && meshes.Length == 0 && _video == null && _dynamicPlan is not { Limit: > 0 })
                throw new WallpaperSceneUnsupportedException([.. _diagnostics], _omittedDiagnostics);
            if (_parallax != null && !_usesParallaxUniform && _dynamicPlan is not { Limit: > 0 } &&
                !layers.Exists(static layer => layer.ParallaxDepth != Vector2.Zero))
                _parallax = null;
            ExpandChildren(layers);
            CompleteStationaryBursts(layers, width, height);
            var targetSlots = RetryStorage(layers, out var additions);
            WallpaperLayer[] admitted = [.. layers];
            PrepareCanvasDepth(admitted, meshes);
            if (assets.BudgetExceeded) _limitations |= WallpaperSceneLimitations.Budget;
            return new((int)width, (int)height, admitted)
            {
                Ir = ir,
                TargetPlan = targetSlots == null ? null : new(targetSlots, admitted, additions),
                Meshes = meshes,
                Lights = lights,
                Hdr = Enabled(general, "hdr"),
                AmbientColor = EnvironmentColor(general, "ambientcolor", .3f),
                SkyLightColor = EnvironmentColor(general, "skylightcolor", .3f),
                ClearColor = SceneClearColor(general),
                PropertyPlan = properties.Plan,
                Diagnostics = [.. _diagnostics],
                OmittedDiagnostics = _omittedDiagnostics,
                ScriptCount = scriptCount,
                Bloom = _sceneBloom,
                Scripts = scripts,
                DynamicPlan = _dynamicPlan,
                Limitations = _limitations,
                EmbeddedVideo = _video,
                Zoom = _zoom,
                CameraTrack = _cameraTrack,
                CameraShake = _cameraShake,
                CameraRig = _cameraRig,
                PerspectiveScale = _particleFocalScale,
                Parallax = _parallax
            };
        }

        // The video host cannot composite transformed layers. Allow only a single plain full-frame
        // image, with optional sound objects (never played) and the saved visibility value.
        private static bool IsVideoLayout(JsonElement objects, double width, double height)
        {
            JsonElement image = default;
            foreach (var item in objects.EnumerateArray())
            {
                if (Text(item, "image").Length == 0 && Field(item, "sound").ValueKind != JsonValueKind.Undefined)
                    continue;
                if (image.ValueKind != JsonValueKind.Undefined || Text(item, "image").Length == 0) return false;
                image = item;
            }
            if (image.ValueKind != JsonValueKind.Object || Field(image, "parent").ValueKind != JsonValueKind.Undefined ||
                Value(Field(image, "visible")).ValueKind == JsonValueKind.False || Text(image, "alignment") is not ("" or "center") ||
                Number(Field(image, "alpha"), 1) != 1 || Number(Field(image, "brightness"), 1) != 1 ||
                Number(Field(image, "colorBlendMode")) != 0 || Enabled(image, "perspective")) return false;
            var effects = Field(image, "effects");
            if (effects.ValueKind != JsonValueKind.Undefined &&
                (effects.ValueKind != JsonValueKind.Array || effects.GetArrayLength() != 0)) return false;
            foreach (var field in image.EnumerateObject())
                if (field.Name is "angles" or "size" or "origin" or "scale" or "color" or "alpha" or "brightness" &&
                    field.Value.ValueKind == JsonValueKind.Object) return false;
            var size = Vector(image, "size");
            return size.X == width && size.Y == height && Vector(image, "origin") == (width / 2, height / 2, 0)
                && Vector(image, "scale", 1) == (1, 1, 1) && Vector(image, "angles") == (0, 0, 0)
                && Vector(image, "color", 1) == (1, 1, 1);
        }

        private Matrix4x4 WorldPose(JsonElement item, out bool collapsed)
        {
            var pose = ReadPose(item, out _, dynamicVisibility: ControlsVisibility(item));
            collapsed = pose.Collapsed;
            if (!pose.Visible) return default;
            if (collapsed && WallpaperScriptLayers.Id(item) is int id && !_namedLayers.ById(id).Equals(item))
                throw new InvalidDataException();
            var world = pose.World;
            // A zero scale can hide a second, unrecoverable transform higher
            // in the chain. Validate the complete chain with only controlled
            // zero axes neutralized. Never publish that test matrix.
            var check = collapsed ? ReadPose(item, out _, dynamicVisibility: ControlsVisibility(item),
                checkScale: true).World : world;
            if (!ValidWorld(check) || collapsed && !Valid(world)) throw new InvalidDataException();
            return world;
        }

        private Pose ReadPose(JsonElement item, out int length, int depth = 0, bool dynamicVisibility = false,
            bool checkScale = false)
        {
            if (depth >= 32) throw new InvalidDataException();
            length = 1;
            var parent = Pose.Identity;
            if (Field(item, "parent") is { ValueKind: JsonValueKind.Number } id)
            {
                if (!id.TryGetInt32(out int key)) throw new InvalidDataException();
                var parents = checkScale ? _scaleChecks ??= [] : _parents;
                if (!parents.TryGetValue(key, out var ancestor))
                {
                    if (!_objects.TryGetValue(key, out var node) || node == null)
                        throw new InvalidDataException();
                    if (!_resolvingParents.Add(key))
                    {
                        Report(node, WallpaperSceneLimitations.UnsupportedObject, "Cyclic layer parent.");
                        return default;
                    }
                    try
                    {
                        var pose = ReadPose(node.Instance, out int count, depth + 1,
                            dynamicVisibility: ControlsVisibility(node.Instance), checkScale: checkScale);
                        parents[key] = ancestor = (pose, count);
                    }
                    finally
                    {
                        _resolvingParents.Remove(key);
                    }
                }
                // The cached section counts toward the same limit as a cold traversal.
                length += ancestor.Length;
                if (depth + length > 32) throw new InvalidDataException();
                parent = ancestor.Pose;
            }
            if (!parent.Visible || !dynamicVisibility && Value(Field(item, "visible")).ValueKind == JsonValueKind.False)
                return default;
            var origin = LayerOrigin(item);
            var scale = Vector(item, "scale", 1);
            if (checkScale && (scale.X == 0 || scale.Y == 0 || scale.Z == 0))
            {
                if (!CanRestoreScale(item, scale, spatial: true)) throw new InvalidDataException();
                scale = (scale.X == 0 ? 1 : scale.X, scale.Y == 0 ? 1 : scale.Y, scale.Z == 0 ? 1 : scale.Z);
            }
            var angles = Vector(item, "angles");
            var tilt = new Vector2((float)angles.X, (float)angles.Y);
            if (Field(item, "parent").ValueKind != JsonValueKind.Number)
                return new(origin.X, origin.Y, scale.X, scale.Y, angles.Z, true)
                    { Z = origin.Z, ScaleZ = scale.Z, Tilt = tilt };
            var basis = parent;
            if (WallpaperScriptLayers.Id(item) is int idKey && _attachmentPoints.TryGetValue(idKey, out var point))
                basis = basis.Attach(point.Model);
            var world = basis.Append(origin.X, origin.Y, scale.X, scale.Y, angles.Z, true, origin.Z, scale.Z, tilt);
            if (!(Math.Abs(world.Shear) <= 1e6 && Math.Abs(world.X) <= 1e7 &&
                Math.Abs(world.Y) <= 1e7 && Math.Abs(world.Z) <= 1e7)) throw new InvalidDataException();
            return world;
        }

        // Explicit callbacks can return true on the first frame even when the
        // saved preview was hidden. Defer only a potential external write.
        private bool ImplicitVisibility(JsonElement item)
        {
            if (_sceneHasScripts && HasControlledAncestor(item)) return true;
            var visible = Field(item, "visible");
            if (Value(visible).ValueKind == JsonValueKind.False && Empty(Field(visible, "script")) &&
                NeedsWriteSlot(item, visible, WallpaperField.Visible)) return true;
            var owner = Text(item, "particle").Length == 0 ? item : Field(item, "instanceoverride");
            var alpha = Field(owner, "alpha");
            var animation = Field(alpha, "animation");
            return Number(alpha, 1) == 0 && (Empty(animation) || Enabled(Field(animation, "options"), "startpaused")) &&
                Empty(Field(alpha, "script")) &&
                NeedsWriteSlot(item, alpha, WallpaperField.Alpha);
        }

        private static Vector2 ImageAnchor(string alignment) => new(
            alignment.Contains("left") ? .5f : alignment.Contains("right") ? -.5f : 0,
            alignment.Contains("bottom") ? .5f : alignment.Contains("top") ? -.5f : 0);

        private WallpaperLayer? ReadLayer(WallpaperObjectIr node, double canvasWidth, double canvasHeight, bool hasBackdrop)
        {
            var item = node.Instance;
            if (item.ValueKind != JsonValueKind.Object)
            {
                Report(node, WallpaperSceneLimitations.UnsupportedObject, "Invalid scene object.", skipped: true);
                return null;
            }
            foreach (var field in item.EnumerateObject())
            {
                if (Field(field.Value, "animation").ValueKind != JsonValueKind.Undefined)
                    _limitations |= WallpaperSceneLimitations.Timeline;
            }
            if (Text(item, "particle").Length != 0)
                return ReadParticleLayer(node, canvasWidth, canvasHeight);
            if (node.Model is not { } model)
            {
                if (Field(item, "text").ValueKind is JsonValueKind.Object or JsonValueKind.String)
                    return ReadTextLayer(node, canvasHeight);
                if (Text(item, "shape") == "quad") return ReadQuad(node, canvasHeight);
                Report(node, WallpaperSceneLimitations.UnsupportedObject, "Unsupported scene object.", skipped: true);
                return null;
            }
            var bindings = BindLayer(item, false);
            var pose = ReadPose(item, out _, dynamicVisibility: Array.Exists(bindings, static s => s.Field == WallpaperField.Visible));
            if (!AdmitPose(node, pose)) return null;
            RememberHoverArea(node, bindings);
            var alpha = Field(item, "alpha");
            double opacity = Math.Clamp(Number(alpha, 1), 0, 1);
            var fade = ReadAnimation(alpha, "c0", opacity, 1, 0, opacity: true);
            bool dynamicAlpha = Array.Exists(bindings, static s => s.Field == WallpaperField.Alpha);
            if ((opacity == 0 && fade == null && !dynamicAlpha) || IsFullyTransparent(node.Effects)) return null;
            if (model.Issue != WallpaperSceneLimitations.None && model.ImageProgram == null)
                Report(node, model.Issue, model.Reason!, skipped: model.Graph == null);
            if (model.TextureBinding != null)
                Report(node, WallpaperSceneLimitations.Material, "Using the declared image instead of a dynamic texture.");
            if (model.Graph == null) return null;
            bool composite = model.Source != WallpaperLayerSource.Image;
            bool customCapture = composite && model.ImageProgram != null;
            var size = Vector(item, "size");
            int checkpointFailures = _textureBudgetFailures;
            WallpaperPixels? pixels;
            if (model.Texture == null)
            {
                if (composite)
                {
                    // An empty compose node is a transform/visibility parent.
                    // LinkPoses resolves it from the declaration for every child.
                    if (node.Effects.Length == 0 && Empty(Field(item, "effects")) &&
                        Number(Field(item, "colorBlendMode")) == 0 && opacity == 1 && fade == null &&
                        !dynamicAlpha && !Enabled(item, "copybackground")) return null;
                    bool copy = Enabled(item, "copybackground") || model.Source == WallpaperLayerSource.Fullscreen &&
                        Field(item, "copybackground").ValueKind == JsonValueKind.Undefined;
                    bool missingPlan = customCapture ? node.Effects.Length != 0 : node.Effects.Length == 0;
                    if ((!hasBackdrop && !customCapture) || !copy || Enabled(item, "perspective") ||
                        Number(Field(item, "colorBlendMode")) != 0 || missingPlan)
                    {
                        Report(node, WallpaperSceneLimitations.UnsupportedObject,
                            "Unsupported background source or blend.", skipped: true);
                        return null;
                    }
                    if (model.Source == WallpaperLayerSource.Fullscreen)
                    {
                        size = (canvasWidth, canvasHeight, 0);
                        pose = new(canvasWidth / 2, canvasHeight / 2, 1, 1, 0, true);
                    }
                    if (size.X is < 1 or > 16384 || size.Y is < 1 or > 16384 ||
                        (long)Math.Ceiling(size.X) * (long)Math.Ceiling(size.Y) > MaxImagePixels ||
                        _remainingRefractions == 0)
                    {
                        Report(node, WallpaperSceneLimitations.Budget,
                            "Composite size or snapshot limit exceeded.", skipped: true);
                        return null;
                    }
                }
                else if (!PlainSolid(item, size.X, size.Y) ||
                    (hasBackdrop && opacity == 1 && Number(Field(item, "colorBlendMode")) == 0 &&
                     Math.Abs(size.X * pose.ScaleX) >= canvasWidth &&
                     Math.Abs(size.Y * pose.ScaleY) >= canvasHeight))
                {
                    Report(node, WallpaperSceneLimitations.UnsupportedObject,
                        "Solid layer requires additional composition.", skipped: true);
                    return null;
                }
                if (_solid == null)
                {
                    var white = new WallpaperPixels(1, 1, [255, 255, 255, 255], false);
                    if (!ReserveTexture(white))
                    {
                        Report(node, WallpaperSceneLimitations.Budget, "No room for solid image.", skipped: true);
                        return null;
                    }
                    _solid = white;
                }
                pixels = _solid;
            }
            else
            {
                pixels = model.Material == null ? Texture(model.Texture, image: true)
                    : MaterialTexture(model.Texture, image: true);
            }
            if (pixels == null)
            {
                if (_video != null) return null;
                Report(node, _textureBudgetFailures != checkpointFailures ? WallpaperSceneLimitations.Budget
                    : WallpaperSceneLimitations.MissingAsset, "Unavailable source texture.", skipped: true);
                return null;
            }
            double w = size.X > 0 ? size.X : pixels.Atlas?.Width ?? pixels.Width;
            double h = size.Y > 0 ? size.Y : pixels.Atlas?.Height ?? pixels.Height;
            string alignment = model.Source == WallpaperLayerSource.Fullscreen ? "" : Text(item, "alignment");
            var anchor = ImageAnchor(alignment);
            var (x, y) = pose.Transform(w * anchor.X, h * anchor.Y);
            var localSize = (w, h);
            w *= pose.ScaleX;
            h *= pose.ScaleY;
            if (Math.Abs(x) > 1_000_000 || Math.Abs(y) > 1_000_000 ||
                Math.Abs(w) > 262144 || Math.Abs(h) > 262144) throw new InvalidDataException();

            // Scene space is Y-up and angles are radians. The compositor uses Y-down and clockwise degrees.
            const double degrees = -180 / Math.PI;
            double rotation = pose.Angle * degrees;
            var color = Vector(item, "color", 1);
            float brightness = (float)Math.Clamp(Number(Field(item, "brightness"), 1), 0, 100);
            int width = composite ? (int)Math.Ceiling(size.X) : pixels.Atlas?.Width ?? pixels.Width;
            int height = composite ? (int)Math.Ceiling(size.Y) : pixels.Atlas?.Height ?? pixels.Height;
            if (model.Source == WallpaperLayerSource.Fullscreen && !Enabled(item, "copybackground"))
            {
                // A fullscreen declaration can describe an 8K design canvas.
                // Bound both ping-pong surfaces without changing the output quad.
                while ((long)width * height > 3840L * 2160)
                {
                    width = (width + 1) / 2;
                    height = (height + 1) / 2;
                }
            }
            var passes = customCapture ? ReadFullscreenMaterial(node, width, height, hasBackdrop) :
                ReadPasses(node.Effects, width, height, ref opacity, fade != null || dynamicAlpha,
                    requireComplete: composite);
            if (passes == null || (composite && passes.Length == 0))
            {
                Report(node, WallpaperSceneLimitations.Effect,
                    composite ? "No complete composite plan." : "Required or unverified opacity operation unavailable.",
                    skipped: true);
                return null;
            }
            if (opacity == 0 && fade == null && !dynamicAlpha && passes.Length == 0) return null;
            int blend = model.Texture == null && !composite ? LayerBlend(node, solid: true) : 0;
            if (blend < 0) return null;
            if (composite) _remainingRefractions--;
            return new(pixels, x, canvasHeight - y, w, h, rotation, opacity)
            {
                Shear = pose.Shear,
                ParallaxOrigin = pose.Reference(canvasHeight, anchor != Vector2.Zero),
                Plane = composite ? default : new(Enabled(item, "perspective") ? _particleFocalScale : 0, pose.Z),
                ImageDepth = model.ImageDepth,
                ColorBlendMode = blend,
                Source = model.Source,
                Rig = node.Id is int id ? _rigs.GetValueOrDefault(id) : null,
                SourceGraph = model.Graph,
                SourceWidth = composite ? width : 0,
                SourceHeight = composite ? height : 0,
                Tint = new Vector3((float)color.X, (float)color.Y, (float)color.Z) * brightness,
                SourceId = WallpaperScriptLayers.Id(item),
                SourceIndex = node.Index,
                Anchor = anchor,
                LocalSize = localSize,
                Scripts = bindings,
                Brightness = brightness,
                Passes = passes,
                ParallaxDepth = _parallax != null ? ReadDepth(item) : Vector2.Zero,
                OpacityAnimation = fade
            };
        }

        private WallpaperLayer? ReadParticleLayer(WallpaperObjectIr node, double width, double height)
        {
            var item = node.Instance;
            if (_pendingParticleRoots > 0 && !DormantParticle(item) && Value(Field(item, "visible")).ValueKind != JsonValueKind.False)
                _pendingParticleRoots--;
            var bindings = BindLayer(item, true);
            var pose = ReadPose(item, out _, dynamicVisibility: Array.Exists(bindings, static s => s.Field == WallpaperField.Visible));
            if (!AdmitPose(node, pose)) return null;
            var alpha = Field(Field(item, "instanceoverride"), "alpha");
            double opacity = Math.Clamp(Number(alpha, 1), 0, 1);
            var fade = ReadAnimation(alpha, "c0", opacity, 1, 0, opacity: true);
            if (opacity == 0 && fade == null && !Array.Exists(bindings, static s => s.Field == WallpaperField.Alpha)) return null;
            bool dynamicRate = ParticleCanChange(item, "count");
            WallpaperParticle? particle;
            try { particle = ReadParticle(item, dynamicRate); }
            catch (NotSupportedException)
            {
                Report(node, WallpaperSceneLimitations.UnsupportedObject, "Unsupported particle emitter.", skipped: true);
                return null;
            }
            if (particle == null) return null;
            if (particle.Rope is { WorldEnd: true } && (pose.ScaleX == 0 || pose.ScaleY == 0))
            {
                Report(node, WallpaperSceneLimitations.UnsupportedObject,
                    "World-space rope endpoint needs a nonzero initial scale.", skipped: true);
                return null;
            }
            if (particle.Palette != null)
            {
                Report(node, WallpaperSceneLimitations.Material,
                    "Using the two-colour sprite distance-field approximation.");
                // Additive sprites can be overdriven. Apply the gain before
                // clamping the product of coverage, fade and particle alpha.
                opacity = Math.Clamp(Number(alpha, 1), 0, 100);
            }
            var tilt = Vector(item, "angles");
            particle = particle with
            {
                FocalScale = (particle.Flags & 4) != 0 ? _particleFocalScale : 0,
                Tilt = new((float)tilt.X, (float)tilt.Y),
                ScaleZ = pose.ScaleZ,
                OriginZ = pose.Z
            };
            if (Math.Abs(pose.X) > 1_000_000 || Math.Abs(pose.Y) > 1_000_000 || Math.Abs(pose.Z) > 1_000_000 ||
                Math.Abs(pose.ScaleX) > 100 || Math.Abs(pose.ScaleY) > 100 || Math.Abs(particle.ScaleZ) > 100 ||
                particle.Pixels.Stream != null)
            {
                Report(node, WallpaperSceneLimitations.UnsupportedObject,
                    "Unsupported particle transform or stream.", skipped: true);
                return null;
            }
            bool hasChildren = _children.ContainsKey(WallpaperScenePackage.Normalize(Text(item, "particle")));
            bool independent = !_queriesParticles && !dynamicRate && particle.StationaryBurst && !hasChildren;
            particle = ReserveParticle(particle, width, height, pose.ScaleX, pose.ScaleY, dynamicRate, independent, node);
            if (particle == null)
            {
                Report(node, WallpaperSceneLimitations.Budget, "Particle or snapshot limit reached.", skipped: true);
                return null;
            }
            // The emitter transform acts on both positions and sprite axes in local particle space.
            var layer = new WallpaperLayer(particle.Pixels, pose.X, height - pose.Y, pose.ScaleX, pose.ScaleY, -pose.Angle * 180 / Math.PI, opacity)
            {
                Particle = particle,
                LocalSize = (1, 1),
                SourceId = WallpaperScriptLayers.Id(item),
                SourceIndex = node.Index,
                Scripts = bindings,
                OpacityAnimation = fade,
                Shear = pose.Shear,
                ParallaxOrigin = pose.Reference(height, false),
                ParallaxDepth = _parallax == null ? Vector2.Zero : ReadDepth(item)
            };
            if (hasChildren) _particleOwners.Add(particle, item);
            return layer;
        }

        private static double ParticleArea(WallpaperParticle particle, double width, double height,
            double scaleX, double scaleY)
        {
            var pixels = particle.Pixels;
            double aspect = (double)(pixels.Atlas?.Height ?? pixels.Height) / (pixels.Atlas?.Width ?? pixels.Width);
            double maximumSize = particle.Size.Y * (particle.Controls.Size > 0 ? particle.Controls.Size : 1);
            if (particle.SizeChange is { } size)
                maximumSize *= Math.Max(1, Math.Max(size.StartValue, size.EndValue));
            if (particle.SecondSizeChange is { } second)
                maximumSize *= Math.Max(1, Math.Max(second.StartValue, second.EndValue));
            if (particle.OscillateSize is { } wobble)
                maximumSize *= Math.Max(1, wobble.Scale.Y);
            double projectedScale = (particle.Flags & 1) != 0 ? 1 : Math.Abs(scaleX * scaleY);
            return Math.Min(1, projectedScale * maximumSize * maximumSize *
                aspect * Math.Max(1, particle.TrailMaxLength) / (width * height));
        }

        private WallpaperParticle? ReserveParticle(WallpaperParticle particle, double width, double height,
            double scaleX, double scaleY, bool dynamicRate, bool independent = false, WallpaperObjectIr? node = null)
        {
            double area = ParticleArea(particle, width, height, scaleX, scaleY);
            // Keep headroom for a variable rate. The emitter always enforces the reserved capacity.
            double peak = particle.Lifetime.Y * particle.Rate;
            bool triggered = particle.Trigger != ParticleTrigger.Static;
            double requested = triggered || particle.LimitOnePerFrame && particle.Rope != null ? particle.Count :
                Math.Min(particle.Count, particle.Burst +
                    Math.Ceiling(peak * Math.Max(dynamicRate ? 4 : 0, particle.Controls.Count)));
            if (requested == 0 && _queriesParticles && particle.Rope == null)
                requested = Math.Min(particle.Count, Math.Max(1, Math.Ceiling(peak)));
            // Reserve slots for later foreground emitters, including connected ropes.
            // Dividing the remainder in half at every layer starved the last few layers.
            int reserve = Math.Min(Math.Min(512, _pendingParticleRoots * 64),
                _remainingParticles * _pendingParticleRoots / (_pendingParticleRoots + 1));
            // New long-lived bursts take a single placeholder until established
            // emitters, their children and script templates have been reserved.
            int initialLimit = independent && particle.Lifetime.Y > 600 ? 1 : 2048;
            int live = (int)Math.Min(Math.Min(initialLimit, _remainingParticles - reserve), requested);
            if (area > 0)
            {
                double available = Math.Min(12, _remainingParticleArea);
                if (_pendingParticleRoots > 0)
                {
                    // Spend less of the static fill estimate on broad layers in a dense
                    // scene. Actual clipped coverage is still enforced by the renderer.
                    double share = _remainingParticleArea / (1 + _pendingParticleRoots * .25);
                    double minimum = particle.Rope is { Trail: false } ? 2 * area : area;
                    available = Math.Min(available, Math.Max(minimum, share));
                }
                live = (int)Math.Min(live, Math.Floor(available / area));
            }
            if (particle.Rope is { } rope) live = ReserveRope(rope, live);
            if (live <= 0 || (particle.Refract && _remainingRefractions == 0))
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                return null;
            }
            if (independent && live < requested)
                particle = particle with { StationaryCount = (int)requested };
            else if (live < requested)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                if (node != null)
                    Report(node, WallpaperSceneLimitations.Budget, $"Simulated particles limited to {live}/{requested}.");
                double nominal = Math.Min(particle.Count, Math.Ceiling(peak * particle.Controls.Count));
                if (!triggered && live < nominal) particle = particle with { Rate = particle.Rate * live / nominal };
            }
            if ((dynamicRate && live < particle.Count) ||
                (dynamicRate ? 100 : particle.Controls.Count) * particle.Rate * Math.Max(particle.StartTime, .25) > ParticleBirthLimit(live))
            {
                _limitations |= WallpaperSceneLimitations.Budget;
            }
            particle = particle with { Count = live };
            if (particle.Refract) _remainingRefractions--;
            _remainingParticles -= live;
            _remainingParticleArea -= live * area;
            return particle;
        }

        private WallpaperPixels? _solid;

        // The built-in solid model uses the flat shader with uniform color and alpha.
        // It has no source image. Do not replace a mask, animated control or effect
        // stack with an opaque rectangle when its rendering path is unsupported.
        private static bool PlainSolid(JsonElement item, double width, double height)
        {
            if (width <= 0 || height <= 0 || Enabled(item, "perspective")) return false;
            foreach (var field in item.EnumerateObject())
                if (!Empty(Field(field.Value, "script")) || !Empty(Field(field.Value, "animation"))) return false;
            var effects = Field(item, "effects");
            if (Empty(effects)) return true;
            if (effects.ValueKind != JsonValueKind.Array) return false;
            foreach (var effect in effects.EnumerateArray())
                if (Field(effect, "visible").ValueKind != JsonValueKind.False) return false;
            return true;
        }

        private string? WhiteOverride() => ProjectTexture("materials/util/white");
        private string? ProjectTexture(string name)
        {
            foreach (var extension in TextureExtensions)
            {
                string path = name + extension;
                if (assets.Contains(path)) return path;
            }
            return null;
        }

        private const string BlendGradient = "materials/gradient/blend_gradient";

        private WallpaperPixels? MaterialTexture(string source, bool image = false)
        {
            string name = source.StartsWith("materials/", StringComparison.OrdinalIgnoreCase)
                ? source : "materials/" + source;
            if (IsTexture(name)) return Texture(name, image) ?? Texture(source, image);
            if ((name.StartsWith("materials/util/", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals(BlendGradient, StringComparison.OrdinalIgnoreCase)) &&
                ProjectTexture(name) is { } path) return Texture(path, image);
            return Texture(name + ".tex", image) ?? Texture(name + ".png", image) ??
                Texture(name + ".jpg", image) ?? Texture(name + ".jpeg", image);
        }

        private static bool IsTexture(string name) => Path.GetExtension(name).ToLowerInvariant()
            is ".tex" or ".png" or ".jpeg" or ".jpg";

        // Rejected draws must not consume retained image, instruction or keyframe
        // capacity. Decoding and script parsing work stay charged across retries.
        private readonly record struct Checkpoint(int Textures, int Bindings, int Instructions, int Frames, int HoverAreas,
            int MaterialTextures);
        private Checkpoint TextureCheckpoint() =>
            new(_newTextures.Count, _bindings, _instructions, _remainingFrames, _hoverAreas.Count, _meshTextureCount);

        private void ReleaseTextures(Checkpoint checkpoint)
        {
            _bindings = checkpoint.Bindings;
            _meshTextureCount = checkpoint.MaterialTextures;
            _instructions = checkpoint.Instructions;
            _remainingFrames = checkpoint.Frames;
            // Transparent hit regions can drive other layers without a drawable
            // image. Their programs survive independently and stay budgeted.
            for (int i = checkpoint.HoverAreas; i < _hoverAreas.Count; i++)
            {
                foreach (var script in _hoverAreas[i].Scripts)
                {
                    _bindings--;
                    _instructions -= script.Cost;
                    if (_declarations.TryGetValue(script, out var entry) && entry.Tracks != null)
                        foreach (var track in entry.Tracks) _remainingFrames -= track?.Frames.Length ?? 0;
                }
            }
            for (int i = _newTextures.Count - 1; i >= checkpoint.Textures; i--)
            {
                var (path, image) = _newTextures[i];
                if ((image ? _images : _textures).Remove(path, out var pixels) && pixels != null)
                {
                    _remainingPixels += StorageUnits(pixels);
                    if (pixels.Video is { } clip)
                    {
                        _videoCount--;
                        _videoBytes -= clip.Data.Length;
                        _videoPixels -= clip.Width * clip.Height;
                    }
                }
                _newTextures.RemoveAt(i);
            }
        }

        private static int StorageUnits(WallpaperPixels pixels)
        {
            int bytes = pixels.BlockCompressed ? pixels.Data.Length :
                checked(pixels.StoredWidth * pixels.StoredHeight * pixels.Channels);
            return (bytes + 3) / 4;
        }

        private bool ReserveTexture(WallpaperPixels pixels)
        {
            int storage = StorageUnits(pixels);
            if (storage > _remainingPixels)
            {
                _textureBudgetFailures++;
                _limitations |= WallpaperSceneLimitations.Budget;
                return false;
            }
            _remainingPixels -= storage;
            return true;
        }

        private WallpaperPixels? Texture(string path, bool image, int mip = 0)
        {
            // Only the primary image sampler remaps cropped texels. A mask or particle
            // referencing the same path needs a separate full source in that case.
            if (path.Contains('\0') || mip != 0 && image) throw new InvalidDataException();
            // The suffix cannot appear in a valid VFS path. This key is used only
            // for the retained texture and rollback, never for opening the file.
            string key = mip == 0 ? path : path + '\0' + mip.ToString(System.Globalization.CultureInfo.InvariantCulture);
            bool gradientMask = !image && mip == 0 && path == BlendGradient + ".tex" && !assets.Contains(path);
            if (gradientMask) key += "\0installed-mask";
            if (image && _images.TryGetValue(path, out var cropped)) return cropped;
            if (_textures.TryGetValue(key, out var result)) return result;
            if (!IsTexture(path)) return null;
            int limit = Math.Min(MaxImagePixels, _remainingLogical);
            if (_remainingPixels <= 0 || limit <= 0 || _textures.Count + _images.Count >= 1024 ||
                _remainingTextureReads <= 0)
            {
                _textureBudgetFailures++;
                _limitations |= WallpaperSceneLimitations.Budget;
                return null;
            }
            var cache = image ? _images : _textures;
            cache.Add(key, null);
            _remainingTextureReads--;
            _newTextures.Add((key, image));
            if (!gradientMask && mip == 0 && assets.TryReadStream(path, Math.Min(_remainingPixels, limit)) is { } streamed)
            {
                _remainingLogical -= checked(streamed.Width * streamed.Height);
                return ReserveTexture(streamed) ? cache[path] = streamed : null;
            }
            var bytes = gradientMask ? WallpaperBuiltinTextures.ReadBlendGradient(cancellation) : assets.ReadTexture(path);
            if (bytes == null && mip != 0) return null;
            bytes ??= path switch
            {
                "materials/util/noise.tex" => WallpaperBuiltinTextures.Read("util/noise", cancellation),
                "materials/gradient/gradient_iridescent.tex" when !image =>
                    WallpaperBuiltinTextures.Read("gradient/gradient_iridescent", cancellation),
                "materials/util/black.tex" when !image => WallpaperBuiltinTextures.Read("util/black", cancellation),
                "materials/util/noflow.tex" when !image => WallpaperBuiltinTextures.Read("util/noflow", cancellation),
                "materials/util/flatnormal.tex" when !image => WallpaperBuiltinTextures.Read("util/flatnormal", cancellation),
                "materials/util/clouds_256.tex" => WallpaperBuiltinTextures.Read("util/clouds_256", cancellation),
                "materials/util/perlin_256.tex" => WallpaperBuiltinTextures.Read("util/perlin_256", cancellation),
                "materials/util/white.tex" => WallpaperBuiltinTextures.Read("util/white", cancellation),
                _ => null
            };
            if (bytes == null) return null;
            if (mip == 0 && _videoSize is { } video && (_limitations & WallpaperSceneLimitations.Material) == 0 &&
                WallpaperTexture.TryGetVideo(bytes, video.Width, video.Height, out _video)) return null;
            if (image && assets.IsPackage && WallpaperVideo.IsVideo(bytes))
            {
                // The full-frame video host owns its source above. Only primary
                // image samplers may schedule in-scene uploads. Keep them out
                // of the static mask cache, including when paths are shared.
                long area = (long)BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(34)) *
                    BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(38));
                if (_videoCount >= WallpaperVideo.MaxVideos || bytes.Length - WallpaperVideo.Header > WallpaperVideo.MaxBytes - _videoBytes ||
                    area > Math.Min(Math.Min(limit, _remainingPixels), WallpaperVideo.MaxPixels - _videoPixels))
                {
                    _textureBudgetFailures++;
                    _limitations |= WallpaperSceneLimitations.Budget;
                    return null;
                }
                var clip = new WallpaperVideo(bytes, cancellation);
                _videoCount++;
                _videoBytes += clip.Data.Length;
                _videoPixels += (int)area;
                _remainingLogical -= (int)area;
                _remainingPixels -= (int)area;
                return _images[path] = new WallpaperPixels(clip.Width, clip.Height, [], false)
                {
                    Video = clip,
                    TextureFlags = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(22))
                };
            }
            if (bytes.Length >= 42 && bytes.AsSpan().StartsWith("TEXV"u8) &&
                (BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(22)) & 4) == 0 &&
                (long)BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(34)) *
                BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(38)) > limit)
            {
                _textureBudgetFailures++;
                _limitations |= WallpaperSceneLimitations.Budget;
                return null;
            }
            result = WallpaperTexture.Decode(bytes, limit, cancellation, blockCompressed: image, mip: mip,
                retainOpaque: _hasMeshes);
            if (bytes.AsSpan().StartsWith("TEXV"u8))
                result = result with { TextureFlags = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(22)) };
            var logical = result.MipSource ?? (result.Width, result.Height);
            _remainingLogical -= checked(logical.Width * logical.Height);
            if (image)
            {
                if (result.Encoded && decode != null) result = decode(result, cancellation);
                result = result.Trim(cancellation);
            }
            if (!ReserveTexture(result)) return null;
            if (result.BlockCompressed || result.StoredWidth != result.Width || result.StoredHeight != result.Height)
                return _images[path] = result;
            if (image)
            {
                _images.Remove(path);
                _newTextures[^1] = (path, false);
            }
            return _textures[key] = result;
        }
    }
}
