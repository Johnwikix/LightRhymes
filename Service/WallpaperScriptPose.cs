using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

// Match the loader's Y-up transform convention. Apply the image anchor only to the
// final quad, never to the coordinate system inherited by its children.
internal sealed record WallpaperScriptPose(WallpaperScriptPose? Parent, WallpaperScript[] Programs,
    double X, double Y, double ScaleX, double ScaleY, double Angle)
{
    internal readonly record struct Placement(double X, double Y, double ScaleX, double ScaleY,
        double Angle, bool Visible, double Shear = 0)
    {
        internal Vector2? Root { get; init; }
        internal double Z { get; init; }
        internal double ScaleZ { get; init; } = 1;
        internal Vector2 Tilt { get; init; }
        // Preserve the complete basis once an ancestor is tilted. A child's
        // translation, including Z, must travel through that same basis.
        private Matrix4x4? Basis { get; init; }
        internal bool Spatial => Basis.HasValue || Tilt != Vector2.Zero;
        internal bool Collapsed => ScaleX == 0 || ScaleY == 0 || ScaleZ == 0;
        internal Matrix4x4 World
        {
            get
            {
                if (Basis is { } matrix) return matrix;
                var result = Matrix4x4.CreateScale((float)ScaleX, (float)ScaleY, (float)ScaleZ);
                if (Tilt != Vector2.Zero)
                    result *= Matrix4x4.CreateRotationX(Tilt.X) * Matrix4x4.CreateRotationY(Tilt.Y);
                if (Shear != 0) result.M21 = (float)(Shear * ScaleY);
                result *= Matrix4x4.CreateRotationZ((float)Angle);
                result.Translation = new((float)X, (float)Y, (float)Z);
                return result;
            }
        }

        internal static Placement Identity => new(0, 0, 1, 1, 0, true);

        internal Placement Attach(Matrix3x2 matrix)
        {
            double sx = double.Hypot(matrix.M11, matrix.M12);
            double sy = matrix.GetDeterminant() / sx;
            if (!(sx > 1e-6 && Math.Abs(sy) > 1e-6)) return default;
            double k = (matrix.M11 * matrix.M21 + matrix.M12 * matrix.M22) / (sx * sy);
            var pose = Append(matrix.M31, matrix.M32, sx, sy, Math.Atan2(matrix.M12, matrix.M11), true);
            if (Spatial) return pose with { Basis = new Matrix4x4(matrix) * World };
            if (pose.ScaleY == 0) return pose;
            return pose with { Shear = pose.Shear + k * pose.ScaleX * sy / (sx * pose.ScaleY) };
        }

        internal (double X, double Y) Transform(double x, double y)
        {
            if (Spatial)
            {
                var basis = World;
                return (X + basis.M11 * x + basis.M21 * y, Y + basis.M12 * x + basis.M22 * y);
            }
            var (sin, cos) = Math.SinCos(Angle);
            if (Shear != 0)
            {
                double dx = ScaleX * x + Shear * ScaleY * y;
                return (X + cos * dx - sin * ScaleY * y, Y + sin * dx + cos * ScaleY * y);
            }
            return (X + cos * ScaleX * x - sin * ScaleY * y, Y + sin * ScaleX * x + cos * ScaleY * y);
        }

        // Factor the composed 2D basis into rotation and upper triangular scale/shear.
        // A non-uniformly scaled parent followed by a rotated child is not orthogonal.
        internal Placement Append(double x, double y, double sx, double sy, double angle, bool visible,
            double z = 0, double sz = 1, Vector2 tilt = default)
        {
            if (Spatial || tilt != Vector2.Zero)
            {
                var local = new Placement(x, y, sx, sy, angle, visible) { Z = z, ScaleZ = sz, Tilt = tilt };
                var world = local.World * World;
                return new(world.M41, world.M42, ScaleX * sx, ScaleY * sy, Angle + angle, Visible && visible)
                {
                    Z = world.M43,
                    ScaleZ = ScaleZ * sz,
                    Basis = world,
                    Tilt = tilt,
                    Root = Root ?? new((float)X, (float)Y)
                };
            }
            (x, y) = Transform(x, y);
            double ax = ScaleX, ay = ScaleY, shear = Shear;
            if (angle != 0 && (shear != 0 || Math.Abs(ax) != Math.Abs(ay)) && ax != 0 && ay != 0)
            {
                var (sin, cos) = Math.SinCos(angle);
                double xx = cos * ax + sin * ay * shear, xy = sin * ay;
                double yx = -sin * ax + cos * ay * shear, yy = cos * ay;
                double determinant = ax * ay;
                ax = Math.CopySign(double.Hypot(xx, xy), ax);
                ay = determinant / ax;
                shear = (xx * yx + xy * yy) / determinant;
                angle = Math.Atan2(xy / ax, xx / ax);
            }
            else if (ax * ay < 0) angle = -angle;
            return new(x, y, sx * ax, sy * ay, Angle + angle, visible && Visible, shear)
            {
                Root = Root ?? new((float)X, (float)Y),
                Z = Z + z * ScaleZ,
                ScaleZ = ScaleZ * sz
            };
        }

        internal Vector2? Reference(double height, bool anchored) =>
            Root is { } root ? new(root.X, (float)height - root.Y) :
            anchored ? new((float)X, (float)(height - Y)) : null;
    }

    internal int Depth { get; } = (Parent?.Depth ?? 0) + 1;
    internal bool InitialVisible { get; init; } = true;
    internal WallpaperAnimation? MoveX { get; init; }
    internal WallpaperAnimation? MoveY { get; init; }
    internal double Z { get; init; }
    internal double ScaleZ { get; init; } = 1;
    internal Vector2 Tilt { get; init; }
    internal WallpaperAnimation? TiltX { get; init; }
    internal WallpaperAnimation? TiltY { get; init; }
    internal double TrackRadians { get; init; } = 1;
    internal WallpaperAnimation? MoveZ { get; init; }
    internal WallpaperAnimation? ResizeZ { get; init; }
    internal WallpaperAnimation? Rotate { get; init; }
    internal WallpaperAnimation? ResizeX { get; init; }
    internal WallpaperAnimation? ResizeY { get; init; }
    internal WallpaperJoint? Attachment { get; init; }
    internal WallpaperSkin? Skin { get; init; }
    internal bool DynamicScale => ResizeX != null || ResizeY != null || Attachment != null && Parent?.Skin != null ||
        Array.Exists(Programs, static script => script.Field == WallpaperField.Scale) ||
        Parent != null && (Parent.DynamicScale || Rotate != null ||
            Array.Exists(Programs, static script => script.Field == WallpaperField.Angles));
    internal bool CanTilt => Tilt != Vector2.Zero || TiltX != null || TiltY != null ||
        Array.Exists(Programs, static script => script.Field == WallpaperField.Angles) || Parent?.CanTilt == true;
    internal bool Dynamic => !InitialVisible || Parent?.Dynamic == true || Attachment != null && Parent?.Skin != null ||
        Programs.Length != 0 || MoveX != null ||
        MoveY != null || MoveZ != null || Rotate != null || ResizeX != null || ResizeY != null || ResizeZ != null ||
        TiltX != null || TiltY != null;

    internal Placement Evaluate(WallpaperScriptPlayer? player, double? seconds = null)
    {
        double x = X, y = Y, z = Z, sx = ScaleX, sy = ScaleY, sz = ScaleZ, angle = Angle;
        var tilt = Tilt;
        if (seconds is double t)
        {
            x = MoveX?.Sample(t) ?? x;
            y = MoveY?.Sample(t) ?? y;
            z = MoveZ?.Sample(t) ?? z;
            sx = ResizeX?.Sample(t) ?? sx;
            sy = ResizeY?.Sample(t) ?? sy;
            sz = ResizeZ?.Sample(t) ?? sz;
            if (Rotate != null) angle = Rotate.Sample(t) * TrackRadians;
            if (TiltX != null) tilt.X = (float)(TiltX.Sample(t) * TrackRadians);
            if (TiltY != null) tilt.Y = (float)(TiltY.Sample(t) * TrackRadians);
        }
        bool visible = InitialVisible;
        foreach (var binding in Programs)
        {
            // A reserved write slot has no value until the worker responds.
            // Keep the authored local sample while starting or after failure.
            if (binding.ExternalLayerTrack && player?.HasResult(binding) != true) continue;
            var value = binding.Index < 0 || player == null ? binding.Initial : player[binding];
            switch (binding.Field)
            {
                case WallpaperField.Visible: visible = value.Truth; break;
                case WallpaperField.Origin: x = value.X; y = value.Y; z = value.Z; break;
                case WallpaperField.Scale: sx = value.X; sy = value.Y; sz = value.Z; break;
                case WallpaperField.Angles:
                    angle = value.Z * (Math.PI / 180);
                    tilt = new((float)(value.X * (Math.PI / 180)), (float)(value.Y * (Math.PI / 180)));
                    break;
            }
        }
        if (Parent == null) return new(x, y, sx, sy, angle, visible) { Z = z, ScaleZ = sz, Tilt = tilt };
        return Parent.ChildBasis(player, seconds, Attachment).Append(x, y, sx, sy, angle, visible, z, sz, tilt);
    }

    // Clones share the original ancestor and joint, but never the source
    // layer's local tracks, visibility or already projected dimensions.
    internal Placement ChildBasis(WallpaperScriptPlayer? player, double? seconds, WallpaperJoint? attachment)
    {
        var parent = Evaluate(player, seconds);
        if (attachment is { } point)
            parent = parent.Attach(seconds is double time && Skin is { } skin
                ? skin.Attachment(point, player, time) : point.Model);
        return parent;
    }
}

internal sealed record WallpaperScriptLayout(WallpaperScriptPose Pose, double Width, double Height, Vector2 Anchor)
{
    internal WallpaperScriptLayout Child(Vector3 origin, Vector3 scale, double angle) =>
        new(new(Pose, [], origin.X, origin.Y, scale.X, scale.Y, angle)
            { Z = origin.Z, ScaleZ = scale.Z }, Width, Height, Vector2.Zero);

    internal double Resolve(WallpaperScriptPlayer? player, double canvasHeight, double seconds, ref double x, ref double y,
        ref double width, ref double height, ref double angle, ref bool visible, out double shear, out Vector2? reference) =>
        ResolvePose(player, canvasHeight, seconds, ref x, ref y, ref width, ref height, ref angle,
            ref visible, out shear, out reference).Z;

    internal WallpaperScriptPose.Placement ResolvePose(WallpaperScriptPlayer? player, double canvasHeight, double seconds,
        ref double x, ref double y, ref double width, ref double height, ref double angle, ref bool visible,
        out double shear, out Vector2? reference)
    {
        var pose = Pose.Evaluate(player, seconds);
        shear = pose.Shear;
        reference = pose.Reference(canvasHeight, Anchor != Vector2.Zero);
        var (cx, cy) = pose.Transform(Width * Anchor.X, Height * Anchor.Y);
        x += cx;
        y += canvasHeight - cy;
        width = Width * pose.ScaleX;
        height = Height * pose.ScaleY;
        angle -= pose.Angle * (180 / Math.PI);
        visible &= pose.Visible && Math.Abs(x) <= 1e7 && Math.Abs(y) <= 1e7 && double.IsFinite(angle);
        return pose;
    }
}

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private readonly Dictionary<int, WallpaperScriptPose> _scriptPoses = [];

        private bool CanRestoreScale(JsonElement item, (double X, double Y, double Z) scale, bool spatial)
        {
            var field = Field(item, "scale");
            if ((Field(field, "script") is { ValueKind: JsonValueKind.String } script &&
                !string.IsNullOrWhiteSpace(script.GetString())) ||
                _trackTargets.Contains((item, WallpaperField.Scale))) return true;
            var animation = Field(field, "animation");
            if (Enabled(Field(animation, "options"), "startpaused") && !WantsTrack(field, "scale")) return false;
            return (scale.X != 0 || CanMove("c0")) && (scale.Y != 0 || CanMove("c1")) &&
                (!spatial || scale.Z != 0 || CanMove("c2"));

            bool CanMove(string channel) => spatial
                ? TryReadAnimation(field, channel, 0, 1, 0, opacity: false, allowPaused: true,
                    inspectOnly: true, out _, out var sample) && sample.Moves
                : Field(animation, channel) is { ValueKind: JsonValueKind.Array } keys &&
                    keys.GetArrayLength() is >= 2 and <= 512;
        }

        private bool AdmitPose(WallpaperObjectIr node, WallpaperScriptPose.Placement pose)
        {
            if (!pose.Visible) return false;
            if (pose.ScaleX != 0 && pose.ScaleY != 0) return true;
            if (node.Id is not int id || !_namedLayers.ById(id).Equals(node.Instance)) return false;
            // Every zero axis in the inherited chain must have a real writer.
            // A general hint about a scale assignment elsewhere is insufficient.
            bool recoverable = false;
            var item = node.Instance;
            for (int depth = 0; depth < 32; depth++)
            {
                var scale = LayerVector(item, WallpaperField.Scale, 1);
                if (scale.X == 0 || scale.Y == 0)
                {
                    if (!CanRestoreScale(item, scale, spatial: false)) return false;
                    recoverable = true;
                }
                var parent = Field(item, "parent");
                if (parent.ValueKind != JsonValueKind.Number || !parent.TryGetInt32(out int parentId)) break;
                item = _namedLayers.ById(parentId);
            }
            if (!recoverable) return false;
            // Admit the initially visible chain and its particle families first.
            if (_pendingLayers == null) return true;
            _pendingLayers.Add(node);
            return false;
        }

        private void LinkPoses(List<WallpaperLayer> layers, List<WallpaperScript> programs,
            WallpaperMesh[] meshes, WallpaperLight[] lights)
        {
            bool hasGroups = layers.Exists(static layer => layer.Source == WallpaperLayerSource.Group);
            var sources = new Dictionary<int, WallpaperScript[]>();
            foreach (var layer in layers)
            {
                if (layer.SourceId is not int id) continue;
                sources.TryAdd(id, layer.Scripts);
            }
            if (_cameraRig != null)
            {
                foreach (var camera in _cameraRig.Layers)
                {
                    var item = _namedLayers.At(camera.Index);
                    camera.Pose = SpatialPose(item);
                    _scriptOwner = item;
                    camera.Fov = BindLens("fov", camera.View.Fov);
                    camera.Zoom = BindLens("zoom", camera.View.Pose.Zoom);
                }
            }

            WallpaperCameraRig.Lens BindLens(string name, float value)
            {
                var property = Field(_scriptOwner, name);
                var animation = Field(property, "animation");
                bool paused = Enabled(Field(animation, "options"), "startpaused");
                var curve = ReadAnimation(property, "c0", value, 1, 0, allowPaused: true);
                if (curve == null || !_sceneHasScripts) return new(curve, null);
                var binding = Bind(property, WallpaperField.Material, curve, paused, name, new(value));
                if (binding != null)
                {
                    binding.ExternalLayerTrack = !binding.HasSource;
                    programs.Add(binding);
                }
                return new(curve, binding);
            }
            // Share the exact parent nodes, local tracks and script slots that
            // also place images. A model can be an image's parent or vice versa.
            foreach (var mesh in meshes)
            {
                var item = _namedLayers.At(mesh.Order);
                var pose = SpatialPose(item);
                if (pose?.Dynamic == true) mesh.Pose = pose;
                BindModel(item, mesh, programs);
            }
            foreach (var light in lights)
            {
                var item = _namedLayers.At(light.Order);
                var pose = SpatialPose(item);
                if (pose?.Dynamic == true) light.Pose = pose;
                BindLight(item, light, programs);
            }
            WallpaperScriptPose? SpatialPose(JsonElement item)
            {
                if (WallpaperScriptLayers.Id(item) is int id) return PoseFor(id, 0);
                var scripts = BindPose(item);
                programs.AddRange(scripts);
                return Unnamed(item, scripts);
            }
            if (_hoverAreas.Count > 0)
            {
                var drawn = new HashSet<int>();
                foreach (var layer in layers) drawn.Add(layer.SourceIndex);
                foreach (var area in _hoverAreas)
                {
                    if (drawn.Contains(area.Index)) continue;
                    if (area.Id is int key && !sources.TryAdd(key, area.Scripts)) continue;
                    programs.AddRange(area.Scripts);
                }
                foreach (var area in _hoverAreas)
                {
                    if (drawn.Contains(area.Index)) continue;
                    var pose = area.Id is int key ? PoseFor(key, 0) : Unnamed(area.Owner, area.Scripts);
                    if (pose == null) continue;
                    var layout = new WallpaperScriptLayout(pose, area.Width, area.Height, area.Anchor);
                    var region = new WallpaperScript.Region(0, 0, area.Width, area.Height, 0, area.Depth, layout,
                        Plane: area.Plane, Fullscreen: area.Fullscreen ? area.Scripts : null);
                    foreach (var binding in area.Scripts)
                        if (binding.Hover || binding.Cursor || binding.ReceivesButton || binding.CursorEvents) binding.HitRegion = region;
                }
            }
            // Child declarations are reserved now but flattened only after
            // script bindings are finalized. A child can be the sole path user.
            void LinkParticlePaths(WallpaperParticle particle)
            {
                if (particle.Path is { SourceId: int pathId, Pose: null } path)
                {
                    // Link once, after admission, so a geometry-only layer has
                    // the same controller slots and parent clock as drawables.
                    path.Pose = PoseFor(pathId, 0);
                    if (path.Pose == null) _limitations |= WallpaperSceneLimitations.Timeline;
                    else if (path.Animation is { } animation)
                        LinkPathAnimation(animation, _namedLayers.ById(pathId), programs);
                }
                if (_families.TryGetValue(particle, out var children))
                    foreach (var (_, child) in children) LinkParticlePaths(child.Particle!);
            }
            for (int i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                if (layer.Particle != null) LinkParticlePaths(layer.Particle);
                if (layer.Source == WallpaperLayerSource.Fullscreen) continue;
                WallpaperScriptPose? node;
                if (layer.SourceId is int id)
                    node = PoseFor(id, 0);
                else
                {
                    // An unnamed layer can consume its named parent's pose. Its
                    // declaration index must never become a parent lookup key.
                    if (_namedLayers.At(layer.SourceIndex) is not { ValueKind: JsonValueKind.Object } item ||
                        WallpaperScriptLayers.Id(item) != null) continue;
                    node = Unnamed(item, layer.Scripts);
                }
                if (node == null)
                {
                    foreach (var binding in layer.Scripts)
                        if (binding.Field is WallpaperField.Origin or WallpaperField.Scale or WallpaperField.Angles ||
                            binding.Hover) binding.MissingPose = true;
                    continue;
                }
                // A lit quad also depends on Z. If a requested controller was
                // unavailable, keep the collapsed pose so it still suppresses
                // submission instead of falling through to a flat rectangle.
                if (!node.Dynamic && !node.CanTilt && !layer.ImageDepth.Enabled &&
                    (!hasGroups || layer.Source != WallpaperLayerSource.Group && node.Parent == null) &&
                    _cameraTrack == null && _cameraRig == null && !_cameraShake.Enabled &&
                    !(layer.Lighting != null && node.Evaluate(null).Collapsed)) continue;
                // Keep the layer identity used by the child-emitter expansion map.
                if (layer.LocalSize is { } local)
                    layer.Layout = new(node, local.Width, local.Height, layer.Anchor);
                else
                {
                    var rest = node.Evaluate(null);
                    if (rest.ScaleX != 0 && rest.ScaleY != 0)
                        layer.Layout = new(node, layer.Width / rest.ScaleX, layer.Height / rest.ScaleY, layer.Anchor);
                }
            }

            // A hidden prototype may be the only child of a non-drawing
            // controller. Bind the ancestor before finalizing script indices.
            if (_cloneRequested)
                foreach (var candidate in _objects.Values)
                    if (candidate is { ParentId: int parentId, Id: int, Mesh: null } &&
                        (candidate.Model?.Source == WallpaperLayerSource.Image ||
                            Value(Field(candidate.Instance, "text")).ValueKind == JsonValueKind.String))
                        PoseFor(parentId, 1);

            WallpaperScriptPose? Unnamed(JsonElement item, WallpaperScript[] scripts)
            {
                var parent = Field(item, "parent");
                var ancestor = parent.ValueKind == JsonValueKind.Number && parent.TryGetInt32(out int key)
                    ? PoseFor(key, 1) : null;
                if (parent.ValueKind != JsonValueKind.Undefined && ancestor == null) return null;
                return MakePose(item, null, ancestor, PoseBindings(scripts));
            }

            WallpaperScriptPose? PoseFor(int id, int depth)
            {
                // A previously resolved path may already contain several ancestors. The
                // bound covers the full linked path, not just this uncached suffix.
                if (_scriptPoses.TryGetValue(id, out var saved) && depth + saved.Depth <= 32) return saved;
                if (saved != null || depth >= 32)
                {
                    _limitations |= WallpaperSceneLimitations.Budget | WallpaperSceneLimitations.Script;
                    return null;
                }
                if (_namedLayers.ById(id) is not { ValueKind: JsonValueKind.Object } item) return null;
                WallpaperScriptPose? parent = null;
                if (Field(item, "parent") is { ValueKind: JsonValueKind.Number } key && key.TryGetInt32(out int parentId))
                {
                    parent = PoseFor(parentId, depth + 1);
                    if (parent == null) return null;
                }
                if (!sources.TryGetValue(id, out var scripts))
                {
                    // Null objects can control several visible descendants without owning a texture.
                    scripts = BindPose(item);
                    programs.AddRange(scripts);
                }
                else scripts = PoseBindings(scripts);
                return _scriptPoses[id] = MakePose(item, id, parent, scripts);
            }

            static WallpaperScript[] PoseBindings(WallpaperScript[] scripts) =>
                Array.FindAll(scripts, static b => b.Field is WallpaperField.Origin or
                    WallpaperField.Scale or WallpaperField.Angles or WallpaperField.Visible);

            WallpaperScriptPose MakePose(JsonElement item, int? id, WallpaperScriptPose? parent,
                WallpaperScript[] scripts)
            {
                var origin = LayerOrigin(item);
                var scale = LayerVector(item, WallpaperField.Scale, 1);
                var angles = LayerVector(item, WallpaperField.Angles);
                // A bound script already owns the decoded keys. Reuse those keys
                // for the initial local sample instead of charging them twice.
                // Script angles use degrees. Local JSON angles use radians.
                var movement = Tracks(WallpaperField.Origin, origin);
                var rotation = Tracks(WallpaperField.Angles, angles);
                var resize = Tracks(WallpaperField.Scale, scale);
                return new(parent, scripts, origin.X, origin.Y, scale.X, scale.Y, angles.Z)
                {
                    Z = origin.Z,
                    ScaleZ = scale.Z,
                    Tilt = new((float)angles.X, (float)angles.Y),
                    TrackRadians = rotation.Bound ? Math.PI / 180 : 1,
                    TiltX = rotation.X,
                    TiltY = rotation.Y,
                    Rotate = rotation.Z,
                    MoveX = movement.X,
                    MoveY = movement.Y,
                    MoveZ = movement.Z,
                    ResizeX = resize.X,
                    ResizeY = resize.Y,
                    ResizeZ = resize.Z,
                    InitialVisible = Value(Field(item, "visible")).ValueKind != JsonValueKind.False,
                    Attachment = id is int key && _attachmentPoints.TryGetValue(key, out var joint) ? joint : null,
                    Skin = id is int owner ? _skins.GetValueOrDefault(owner) : null
                };

                (WallpaperAnimation? X, WallpaperAnimation? Y, WallpaperAnimation? Z, bool Bound)
                    Tracks(WallpaperField field, (double X, double Y, double Z) value)
                {
                    foreach (var binding in scripts)
                        if (binding.Field == field && _declarations.TryGetValue(binding, out var entry) &&
                            entry.Owner.Equals(item) && !entry.Paused && entry.Tracks is { Length: 3 } tracks)
                            return (tracks[0], tracks[1], tracks[2], true);
                    var property = Field(item, FieldName(field));
                    return (ReadAnimation(property, "c0", value.X, 1, 0),
                        ReadAnimation(property, "c1", value.Y, 1, 0),
                        ReadAnimation(property, "c2", value.Z, 1, 0), false);
                }
            }
        }

        private WallpaperScript[] BindPose(JsonElement item)
        {
            _scriptOwner = item;
            List<WallpaperScript> scripts = [];
            if (Bind(Field(item, "visible"), WallpaperField.Visible) is { } visible) scripts.Add(visible);
            if (Bind(Field(item, "origin"), WallpaperField.Origin) is { } origin) scripts.Add(origin);
            if (Bind(Field(item, "angles"), WallpaperField.Angles) is { } angle) scripts.Add(angle);
            if (Bind(Field(item, "scale"), WallpaperField.Scale) is { } scale) scripts.Add(scale);
            return [.. scripts];
        }
    }
}
