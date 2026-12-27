using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial class WallpaperScript
{
    private readonly Section _enter, _leave;
    private readonly Shared[] _shared;
    private readonly int[] _slots;
    private readonly record struct Shared(string Name, bool Writer);
    internal bool Hover => _enter.End > _enter.Start || _leave.End > _leave.Start;
    internal Region? HitRegion { get; set; }

    internal bool Supplies(List<WallpaperScript> programs)
    {
        foreach (var key in _shared)
            if (key.Writer)
                foreach (var program in programs)
                    foreach (var input in program._shared)
                        if (input.Name == key.Name && !input.Writer) return true;
        return false;
    }

    // Transparent image pixels participate in cursor events. Test the transformed quad,
    // including its anchor and the same parallax offset as the D3D12 pass.
    internal sealed record Region(double X, double Y, double Width, double Height, double Angle,
        Vector2 Depth, WallpaperScriptLayout? Layout, double Shear = 0, Vector2? ParallaxOrigin = null,
        WallpaperImagePlane Plane = default, WallpaperText? Text = null)
    {
        internal bool Contains(WallpaperScriptPlayer player, in WallpaperScriptFrame frame) =>
            TryProject(player, frame, out _);

        internal bool TryProject(WallpaperScriptPlayer player, in WallpaperScriptFrame frame, out Vector2 uv)
        {
            uv = default;
            if (!frame.Inside) return false;
            double x = X, y = Y, w = Width, h = Height, angle = Angle;
            double shear = Shear;
            var reference = ParallaxOrigin;
            var plane = Plane;
            bool visible = true;
            if (Layout != null)
            {
                x = y = angle = 0;
                double z = Layout.Resolve(player, frame.Canvas.Y, frame.PoseSeconds, ref x, ref y, ref w, ref h, ref angle,
                    ref visible, out shear, out reference);
                plane = plane with { Z = z };
            }
            if (!visible || w == 0 || h == 0) return false;
            var offset = frame.Camera?.Offset(reference?.X ?? (float)x, reference?.Y ?? (float)y, Depth) ?? Vector2.Zero;
            if (plane.Enabled && !plane.Project(frame.Canvas.X, frame.Canvas.Y, frame.ProjectionHeight,
                    ref x, ref y, ref w, ref h)) return false;
            double dx = frame.Cursor.X - x - offset.X, dy = frame.Canvas.Y - frame.Cursor.Y - y - offset.Y;
            var (sin, cos) = Math.SinCos(angle * Math.PI / 180);
            double localY = dy * cos - dx * sin;
            double localX = dx * cos + dy * sin + shear * localY;
            if (Text != null) return Text.Resolve(player).TryProject(localX / w, localY / h, out uv);
            double u = .5 + localX / w, v = .5 + localY / h;
            if (!(u is >= 0 and <= 1 && v is >= 0 and <= 1)) return false;
            uv = new((float)u, (float)v);
            return true;
        }
    }

    private sealed partial class Compiler
    {
        internal readonly List<Shared> SharedNames = [];
        internal Section Enter, Leave;
        private string? _event;
        private bool _inCursor;

        private int SharedSlot(bool write)
        {
            Need(".");
            var name = Name();
            if (name is "__proto__" or "prototype" or "constructor" || name.Length > 128) throw Unsupported();
            for (int i = 0; i < SharedNames.Count; i++)
            {
                if (SharedNames[i].Name != name) continue;
                if (write) SharedNames[i] = new(name, true);
                return i;
            }
            if (SharedNames.Count == 32) throw Unsupported();
            SharedNames.Add(new(name, write));
            return SharedNames.Count - 1;
        }
    }
}

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private readonly List<WallpaperScript> _hoverAreas = [];

        // A transparent or textureless input area can still drive visible layers. Keep
        // its declared bounds only if they are independent of unsupported animations.
        private void RememberHoverArea(JsonElement item, WallpaperScript[] scripts, Pose pose, double height)
        {
            if (scripts.Length != 1 || !scripts[0].Hover || scripts[0].Field != WallpaperField.Visible ||
                !scripts[0].Initial.Truth || Field(item, "parent").ValueKind != JsonValueKind.Undefined ||
                Text(item, "alignment") is not ("" or "center") ||
                Field(item, "size").ValueKind != JsonValueKind.String ||
                Field(item, "origin").ValueKind == JsonValueKind.Object ||
                Field(item, "scale").ValueKind == JsonValueKind.Object ||
                Field(item, "angles").ValueKind == JsonValueKind.Object) return;
            var size = Vector(item, "size");
            if (!(size.X > 0 && size.Y > 0)) return;
            var depth = _parallax == null ? Vector2.Zero : ReadDepth(item);
            scripts[0].HitRegion = new(pose.X, height - pose.Y, size.X * pose.ScaleX,
                size.Y * pose.ScaleY, -pose.Angle * 180 / Math.PI, depth, null,
                Plane: Enabled(item, "perspective") ? new(_particleFocalScale, pose.Z) : default);
            _hoverAreas.Add(scripts[0]);
        }
    }
}
