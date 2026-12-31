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

    // Layers without a pose layout apply script deltas to their lowered rectangle.
    // The fullscreen hit test and the compositor consume the same published slots.
    internal void ApplyPlanarTransform(in Value value, ref double x, ref double y, ref double width,
        ref double height, ref double angle, ref WallpaperImagePlane plane)
    {
        switch (Field)
        {
            case WallpaperField.Origin:
                plane = plane with { Z = plane.Z + value.Z - Initial.Z };
                x += value.X - Initial.X;
                y -= value.Y - Initial.Y;
                break;
            case WallpaperField.Angles when Index >= 0:
                angle = -value.Z;
                break;
            case WallpaperField.Scale when Initial.X != 0 && Initial.Y != 0:
                width *= value.X / Initial.X;
                height *= value.Y / Initial.Y;
                break;
        }
    }

    // Transparent image pixels participate in cursor events. Test the transformed quad,
    // including its anchor and the same parallax offset as the D3D12 pass.
    internal sealed record Region(double X, double Y, double Width, double Height, double Angle,
        Vector2 Depth, WallpaperScriptLayout? Layout, double Shear = 0, Vector2? ParallaxOrigin = null,
        WallpaperImagePlane Plane = default, WallpaperText? Text = null, WallpaperScript[]? Fullscreen = null)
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
            var textOffset = Text?.ScreenOffset(player, frame.TextCrop) ?? default;
            bool visible = true;
            if (Fullscreen != null)
            {
                // In fill mode the canvas can extend outside the viewport.
                if (!(Math.Abs(frame.CursorClip.X) <= 1 && Math.Abs(frame.CursorClip.Y) <= 1) ||
                    Layout?.Pose.Evaluate(player, frame.PoseSeconds).Visible == false) return false;
                w = frame.Canvas.X;
                h = frame.Canvas.Y;
                x = w / 2;
                y = h / 2;
                foreach (var binding in Fullscreen)
                {
                    if (binding.Field is not (WallpaperField.Visible or WallpaperField.Origin or
                        WallpaperField.Scale or WallpaperField.Angles)) continue;
                    if (binding.ExternalLayerTrack && !player.HasResult(binding)) continue;
                    var value = binding.Index < 0 ? binding.Initial : player[binding];
                    if (binding.Field == WallpaperField.Visible && !value.Truth) return false;
                    binding.ApplyPlanarTransform(value, ref x, ref y, ref w, ref h, ref angle, ref plane);
                }
            }
            else if (Layout != null)
            {
                x = y = angle = 0;
                var pose = Layout.ResolvePose(player, frame.Canvas.Y, frame.PoseSeconds, ref x, ref y, ref w, ref h, ref angle,
                    ref visible, out shear, out reference);
                if (!visible || w == 0 || h == 0) return false;
                if (pose.Spatial || frame.CameraTrack != null || frame.View != null)
                {
                    var camera = frame.View != null ? plane.Enabled ? frame.View.Override : frame.View.Scene :
                        frame.CameraTrack?.Sample(frame.PoseSeconds, frame.Screen.X / Math.Max(frame.Screen.Y, 1))
                        ?? WallpaperSceneCamera.Canvas((int)frame.Canvas.X, (int)frame.Canvas.Y, frame.Canvas.X,
                            frame.Canvas.Y, frame.ProjectionHeight * plane.FocalScale);
                    var quad = WallpaperProjectedQuad.Create(pose.World, Layout.Width, Layout.Height, Layout.Anchor, camera);
                    var shift = frame.Camera?.Offset(reference?.X ?? (float)x, reference?.Y ?? (float)y, Depth) ?? Vector2.Zero;
                    shift += textOffset;
                    var ndc = frame.View != null ? frame.CursorClip - shift * frame.View.ClipScale :
                        frame.CameraTrack != null ? frame.CursorClip :
                        (frame.Cursor - new Vector2(shift.X, -shift.Y)) * 2 / frame.Canvas - Vector2.One;
                    if (!quad.Valid || !quad.TryLocal(ndc, out var local)) return false;
                    if (Text != null) return Text.Resolve(player).TryProject(local.X, local.Y, out uv);
                    uv = local + new Vector2(.5f);
                    return Math.Abs(local.X) <= .5f && Math.Abs(local.Y) <= .5f;
                }
                plane = plane with { Z = pose.Z };
            }
            if (!visible || w == 0 || h == 0) return false;
            var offset = Fullscreen != null ? Vector2.Zero :
                frame.Camera?.Offset(reference?.X ?? (float)x, reference?.Y ?? (float)y, Depth) ?? Vector2.Zero;
            offset += textOffset;
            if (plane.NeedsProjection && !plane.Project(frame.Canvas.X, frame.Canvas.Y, frame.ProjectionHeight,
                    ref x, ref y, ref w, ref h)) return false;
            double dx, dy;
            if (Fullscreen != null)
            {
                // Perspective scenes replace the final quad with the full viewport.
                if (frame.CameraTrack != null)
                {
                    uv = frame.FullscreenUv;
                    return true;
                }
                dx = frame.FullscreenUv.X * frame.Canvas.X - x;
                dy = frame.FullscreenUv.Y * frame.Canvas.Y - y;
            }
            else
            {
                dx = frame.Cursor.X - x - offset.X;
                dy = frame.Canvas.Y - frame.Cursor.Y - y - offset.Y;
            }
            var (sin, cos) = Math.SinCos(angle * Math.PI / 180);
            double localY = dy * cos - dx * sin;
            double localX = dx * cos + dy * sin + shear * localY;
            if (Text != null) return Text.Resolve(player).TryProject(localX / w, localY / h, out uv);
            double u = .5 + localX / w, v = .5 + localY / h;
            // Captured motion continues beyond the edge of the quad. Keep
            // local coordinates separate from the press and click hit test.
            if (float.IsFinite((float)u) && float.IsFinite((float)v)) uv = new((float)u, (float)v);
            return u is >= 0 and <= 1 && v is >= 0 and <= 1;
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
        private readonly record struct InputArea(int Index, int? Id, JsonElement Owner, WallpaperScript[] Scripts,
            double Width, double Height, Vector2 Anchor, Vector2 Depth, WallpaperImagePlane Plane, bool Fullscreen);
        private readonly List<InputArea> _hoverAreas = [];

        // A transparent control may have no draw. Retain its input programs and
        // authored space so it can still follow a moving parent or bone.
        private void RememberHoverArea(WallpaperObjectIr node, WallpaperScript[] scripts)
        {
            if (!Array.Exists(scripts, static s => s.Hover || s.CursorEvents)) return;
            var item = node.Instance;
            var size = Vector(item, "size");
            if (!(size.X is > 0 and <= 32768 && size.Y is > 0 and <= 32768)) return;
            var depth = _parallax == null ? Vector2.Zero : ReadDepth(item);
            var retained = Array.FindAll(scripts, static s => s.HasSource ||
                s.Field is WallpaperField.Origin or WallpaperField.Angles or WallpaperField.Scale or WallpaperField.Visible);
            _hoverAreas.Add(new(node.Index, node.Id, item, retained, size.X, size.Y,
                ImageAnchor(Text(item, "alignment")), depth, Enabled(item, "perspective") ? new(_particleFocalScale, 0) : default,
                node.Model?.Source == WallpaperLayerSource.Fullscreen));
        }
    }
}
