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
        double Angle, bool Visible)
    {
        internal (double X, double Y) Transform(double x, double y)
        {
            var (sin, cos) = Math.SinCos(Angle);
            return (X + cos * ScaleX * x - sin * ScaleY * y, Y + sin * ScaleX * x + cos * ScaleY * y);
        }
    }

    internal int Depth { get; } = (Parent?.Depth ?? 0) + 1;
    internal bool Dynamic { get; } = Parent?.Dynamic == true || Programs.Length != 0;

    internal Placement Evaluate(WallpaperScriptPlayer? player)
    {
        double x = X, y = Y, sx = ScaleX, sy = ScaleY, angle = Angle;
        bool visible = true;
        foreach (var binding in Programs)
        {
            var value = binding.Index < 0 || player == null ? binding.Initial : player[binding];
            switch (binding.Field)
            {
                case WallpaperField.Visible: visible = value.Truth; break;
                case WallpaperField.Origin: x = value.X; y = value.Y; break;
                case WallpaperField.Scale: sx = value.X; sy = value.Y; break;
                case WallpaperField.Angles: angle = value.Z * (Math.PI / 180); break;
            }
        }
        if (Parent == null) return new(x, y, sx, sy, angle, visible);
        var parent = Parent.Evaluate(player);
        (x, y) = parent.Transform(x, y);
        angle = parent.Angle + (parent.ScaleX * parent.ScaleY < 0 ? -angle : angle);
        return new(x, y, sx * parent.ScaleX, sy * parent.ScaleY, angle, visible && parent.Visible);
    }
}

internal sealed record WallpaperScriptLayout(WallpaperScriptPose Pose, double Width, double Height, Vector2 Anchor)
{
    internal WallpaperScriptLayout Child(Vector3 origin, Vector3 scale, double angle) =>
        new(new(Pose, [], origin.X, origin.Y, scale.X, scale.Y, angle), Width, Height, Vector2.Zero);

    internal void Resolve(WallpaperScriptPlayer? player, double canvasHeight, ref double x, ref double y,
        ref double width, ref double height, ref double angle, ref bool visible)
    {
        var pose = Pose.Evaluate(player);
        var (cx, cy) = pose.Transform(Width * Anchor.X, Height * Anchor.Y);
        x += cx;
        y += canvasHeight - cy;
        width = Width * pose.ScaleX;
        height = Height * pose.ScaleY;
        angle -= pose.Angle * (180 / Math.PI);
        visible &= pose.Visible && Math.Abs(x) <= 1e7 && Math.Abs(y) <= 1e7 && double.IsFinite(angle);
    }
}

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private readonly Dictionary<int, WallpaperScriptPose> _scriptPoses = [];

        private void LinkPoses(List<WallpaperLayer> layers, List<WallpaperScript> programs)
        {
            var sources = new Dictionary<int, WallpaperScript[]>();
            foreach (var layer in layers)
                if (layer.SourceId is int id) sources.TryAdd(id, layer.Scripts);
            for (int i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                if (layer.SourceId is not int id) continue;
                var node = PoseFor(id, 0);
                if (node == null)
                {
                    foreach (var binding in layer.Scripts)
                        if (binding.Field is WallpaperField.Origin or WallpaperField.Scale or WallpaperField.Angles ||
                            binding.Hover) binding.MissingPose = true;
                    continue;
                }
                if (!node.Dynamic) continue;
                var rest = node.Evaluate(null);
                if (rest.ScaleX == 0 || rest.ScaleY == 0) continue;
                // Keep the layer identity used by the child-emitter expansion map.
                layer.Layout = new(node, layer.Width / rest.ScaleX, layer.Height / rest.ScaleY, layer.Anchor);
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
                else scripts = Array.FindAll(scripts, static b => b.Field is WallpaperField.Origin or
                    WallpaperField.Scale or WallpaperField.Angles or WallpaperField.Visible);
                var origin = Vector(item, "origin");
                var scale = Vector(item, "scale", 1);
                var angles = Vector(item, "angles");
                return _scriptPoses[id] = new(parent, scripts, origin.X, origin.Y, scale.X, scale.Y, angles.Z);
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
