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

        internal Placement Attach(Matrix3x2 matrix)
        {
            double sx = double.Hypot(matrix.M11, matrix.M12);
            double sy = matrix.GetDeterminant() / sx;
            if (!(sx > 1e-6 && sy > 1e-6)) return default;
            double k = (matrix.M11 * matrix.M21 + matrix.M12 * matrix.M22) / (sx * sy);
            var pose = Append(matrix.M31, matrix.M32, sx, sy, Math.Atan2(matrix.M12, matrix.M11), true);
            if (pose.ScaleY == 0) return pose with { Z = Z, ScaleZ = ScaleZ };
            return pose with { Shear = pose.Shear + k * pose.ScaleX * sy / (sx * pose.ScaleY), Z = Z, ScaleZ = ScaleZ };
        }

        internal (double X, double Y) Transform(double x, double y)
        {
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
        internal Placement Append(double x, double y, double sx, double sy, double angle, bool visible)
        {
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
                Root = Root ?? new((float)X, (float)Y)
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
    internal bool InheritTilt { get; init; }
    internal WallpaperAnimation? TiltX { get; init; }
    internal WallpaperAnimation? TiltY { get; init; }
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
            angle = Rotate?.Sample(t) ?? angle;
            if (TiltX != null) tilt.X = (float)TiltX.Sample(t);
            if (TiltY != null) tilt.Y = (float)TiltY.Sample(t);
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
        var parent = Parent.Evaluate(player, seconds);
        if (Attachment is { } point)
            parent = parent.Attach(seconds is double time && Parent.Skin is { } skin
                ? skin.Attachment(point, player, time) : point.Model);
        return parent.Append(x, y, sx, sy, angle, visible) with
        {
            Z = parent.Z + z * parent.ScaleZ, ScaleZ = sz * parent.ScaleZ,
            Tilt = InheritTilt ? parent.Tilt : tilt
        };
    }
}

internal sealed record WallpaperScriptLayout(WallpaperScriptPose Pose, double Width, double Height, Vector2 Anchor)
{
    internal WallpaperScriptLayout Child(Vector3 origin, Vector3 scale, double angle) =>
        new(new(Pose, [], origin.X, origin.Y, scale.X, scale.Y, angle)
            { Z = origin.Z, ScaleZ = scale.Z, InheritTilt = true }, Width, Height, Vector2.Zero);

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

        private bool AdmitPose(WallpaperObjectIr node, Pose pose)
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
                var scale = Vector(item, "scale", 1);
                if (scale.X == 0 || scale.Y == 0)
                {
                    var field = Field(item, "scale");
                    if (Field(field, "script").ValueKind != JsonValueKind.String &&
                        !_trackTargets.Contains((item, WallpaperField.Scale)))
                    {
                        var animation = Field(field, "animation");
                        if (scale.X == 0 && !CanMove(Field(animation, "c0")) ||
                            scale.Y == 0 && !CanMove(Field(animation, "c1")) ||
                            Enabled(Field(animation, "options"), "startpaused") && !WantsTrack(field, "scale"))
                            return false;
                    }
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

            static bool CanMove(JsonElement channel) => channel.ValueKind == JsonValueKind.Array &&
                channel.GetArrayLength() is >= 2 and <= 512;
        }

        private void LinkPoses(List<WallpaperLayer> layers, List<WallpaperScript> programs)
        {
            var sources = new Dictionary<int, WallpaperScript[]>();
            HashSet<int>? projected = null;
            foreach (var layer in layers)
            {
                if (layer.SourceId is not int id) continue;
                sources.TryAdd(id, layer.Scripts);
                if (!layer.Plane.Enabled && layer.Particle == null) continue;
                projected ??= [];
                for (int depth = 0; depth < 32 && projected.Add(id); depth++)
                {
                    var parent = Field(_namedLayers.ById(id), "parent");
                    if (parent.ValueKind != JsonValueKind.Number || !parent.TryGetInt32(out id)) break;
                }
            }
            for (int i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                WallpaperScriptPose? node;
                if (layer.SourceId is int id)
                    node = PoseFor(id, 0);
                else
                {
                    // Only the declaration owns this unnamed emitter. An array
                    // position must never become an ID or a parent lookup key.
                    if (layer.Particle == null || _namedLayers.At(layer.SourceIndex) is not
                        { ValueKind: JsonValueKind.Object } item || WallpaperScriptLayers.Id(item) != null ||
                        Field(item, "parent").ValueKind != JsonValueKind.Undefined ||
                        Text(item, "particle").Length == 0) continue;
                    node = MakePose(item, null, null, PoseBindings(layer.Scripts));
                }
                if (node == null)
                {
                    foreach (var binding in layer.Scripts)
                        if (binding.Field is WallpaperField.Origin or WallpaperField.Scale or WallpaperField.Angles ||
                            binding.Hover) binding.MissingPose = true;
                    continue;
                }
                if (!node.Dynamic) continue;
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
                var origin = Vector(item, "origin");
                var scale = Vector(item, "scale", 1);
                var angles = Vector(item, "angles");
                bool needsZ = id == null || projected?.Contains(id.Value) == true;
                bool particle = Text(item, "particle").Length != 0;
                return new(parent, scripts, origin.X, origin.Y, scale.X, scale.Y, angles.Z)
                {
                    Z = origin.Z,
                    ScaleZ = scale.Z,
                    Tilt = new((float)angles.X, (float)angles.Y),
                    TiltX = particle ? ReadAnimation(Field(item, "angles"), "c0", angles.X, 1, 0) : null,
                    TiltY = particle ? ReadAnimation(Field(item, "angles"), "c1", angles.Y, 1, 0) : null,
                    MoveZ = needsZ ? ReadAnimation(Field(item, "origin"), "c2", origin.Z, 1, 0) : null,
                    ResizeZ = needsZ ? ReadAnimation(Field(item, "scale"), "c2", scale.Z, 1, 0) : null,
                    InitialVisible = Value(Field(item, "visible")).ValueKind != JsonValueKind.False,
                    Attachment = id is int key && _attachmentPoints.TryGetValue(key, out var joint) ? joint : null,
                    Skin = id is int owner ? _skins.GetValueOrDefault(owner) : null,
                    MoveX = ReadAnimation(Field(item, "origin"), "c0", origin.X, 1, 0),
                    MoveY = ReadAnimation(Field(item, "origin"), "c1", origin.Y, 1, 0),
                    Rotate = ReadAnimation(Field(item, "angles"), "c2", angles.Z, 1, 0),
                    ResizeX = ReadAnimation(Field(item, "scale"), "c0", scale.X, 1, 0),
                    ResizeY = ReadAnimation(Field(item, "scale"), "c1", scale.Y, 1, 0)
                };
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
