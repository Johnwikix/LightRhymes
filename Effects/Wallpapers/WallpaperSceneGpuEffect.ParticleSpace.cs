using System;
using System.Numerics;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private sealed partial class ParticleEmitter
    {
        // Scene coordinates here are Y-up, centered at the canvas origin. Keep camera
        // motion outside the model so a world-space emission never bakes in parallax.
        private Matrix4x4 _model = Matrix4x4.Identity;
        private Matrix4x4 _inverse = Matrix4x4.Identity;
        private Matrix4x4? _world;
        private WallpaperSceneCamera _view;
        private Vector3 _canvasOrigin;
        private Vector3 _canvasCenter;
        private Vector3 _viewOffset;
        private bool _worldCamera;
        private bool _transformCanvas;
        private Vector3 _right, _up, _forward;
        private ParticleVortex? _vortex;
        private float _vortexGain = 1;
        private Vector3 _gravity, _gravityProjection;
        private float _gravityMagnitude;
        private bool WorldSpace => (_config.Flags & 1) != 0;

        internal void SetSceneCamera(in WallpaperSceneCamera camera, in WallpaperSceneCamera overrideCamera,
            int width, int height, bool transformCanvas)
        {
            _worldCamera = camera.IsPerspective;
            _transformCanvas = transformCanvas && !_worldCamera;
            _view = _transformCanvas && _focalLength > 0 ? overrideCamera : camera;
            var origin = new Vector3(width * .5f, height * .5f, 0);
            _canvasCenter = origin;
            _canvasOrigin = _worldCamera ? origin : default;
            if (_transformCanvas)
                _viewOffset = origin - _view.CameraPosition;
        }

        private Vector3 ToCamera(Vector3 center)
        {
            // Canvas particles use centered XY and divide by (1 - z / focal).
            // Subtract the actual eye before rotation. Only the depth encoding
            // needs the reference distance added back in view space.
            var point = Vector3.TransformNormal(center + _viewOffset, _view.View);
            point.Z += (float)_focalLength;
            return point;
        }

        // Like X/Y, the emitter's remaining local axes are frame state. Keep
        // them separate from camera perspective and already born world points.
        internal bool SetPose(in WallpaperScriptPose.Placement pose)
        {
            if (!(Math.Abs(pose.Z) <= 1e7 && Math.Abs(pose.ScaleZ) <= 1e8 &&
                  float.IsFinite(pose.Tilt.X) && float.IsFinite(pose.Tilt.Y))) return false;
            _originZ = (float)pose.Z;
            _scaleZ = (float)pose.ScaleZ;
            _tilt = pose.Tilt;
            _world = pose.World;
            return true;
        }

        // Instance control points are in authored canvas space. Transform
        // them once per frame, including when a scripted parent moves.
        private void BindAttractions(Vector3 cursor)
        {
            for (int i = 0; i < _attractionCenters.Length; i++)
            {
                ref readonly var point = ref _config.Attractions[i];
                Vector3 center = point.Origin;
                if (point.WorldPoint is { } world)
                {
                    if (!_worldCamera) world -= _canvasCenter;
                    center = WorldSpace ? world + Vector3.TransformNormal(center, _model) :
                        Vector3.Transform(world, _inverse) + center;
                }
                else
                {
                    if (point.Cursor) center += cursor;
                    if (WorldSpace) center = Vector3.Transform(center, _model);
                }
                _attractionCenters[i] = center;
            }
        }

        private void BindForces(Vector3 cursor)
        {
            if (_vortex is { Audio.Enabled: true } vortex)
                _vortex = vortex with { Speed = vortex.Speed * _vortexGain, SpeedDelta = vortex.SpeedDelta * _vortexGain };
            if (_attractionCenters.Length != 0) BindAttractions(cursor);
        }

        private void BindSpace(in Layer layer, double x, double y, double sin, double cos)
        {
            float c = (float)cos, s = (float)sin;
            var turn = new Matrix4x4(c, -s, 0, 0, s, c, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1);
            turn.M21 += (float)layer.Shear * c;
            turn.M22 -= (float)layer.Shear * s;
            Matrix4x4 model;
            if (_world is { } world)
                model = world;
            else
            {
                model = Matrix4x4.CreateScale((float)layer.Width, (float)layer.Height, _scaleZ);
                if (_tilt != default)
                    model *= Matrix4x4.CreateRotationX(_tilt.X) * Matrix4x4.CreateRotationY(_tilt.Y);
                model *= turn;
            }
            if (!_worldCamera || !_world.HasValue)
                model.Translation = new Vector3((float)x - _cameraShift.X, (float)-y - _cameraShift.Y, _originZ) + _canvasOrigin;
            BindModel(model);
        }

        private void BindModel(Matrix4x4 model)
        {
            var p = _config;
            _model = model;
            _vortex = p.Vortex;
            if (_vortex is { } vortex && WorldSpace)
                _vortex = vortex with
                {
                    Center = Vector3.Transform(vortex.Center, model),
                    Axis = UnitOr(Vector3.TransformNormal(vortex.Axis, model), Vector3.UnitZ)
                };
            if (!WorldSpace && (p.HasTrail || p.GravityWorldSpace || _parent is { WorldSpace: true } || p.Attractions.Length > 0) &&
                !Matrix4x4.Invert(model, out _inverse))
                _inverse = Matrix4x4.Identity;
            bool worldGravity = p.GravityWorldSpace && !WorldSpace;
            _gravity = worldGravity ? Vector3.TransformNormal(p.Gravity, _inverse) : p.Gravity;
            if (p.GravitySpeedLimit > 0)
            {
                // Compare velocity in the same space as the authored limit.
                // Dot(v * model, axis) == Dot(v, axis * transpose(model)).
                _gravityMagnitude = p.Gravity.Length();
                var axisInGravitySpace = UnitOr(p.Gravity, Vector3.Zero);
                _gravityProjection = worldGravity
                    ? Vector3.TransformNormal(axisInGravitySpace, Matrix4x4.Transpose(model)) : axisInGravitySpace;
            }
            if (p.Rope != null) return;

            // Renderer flags and simulation flags are independent. Bit 0 on a
            // renderer fixes the orientation reference in view space.
            if (WorldSpace) model = Matrix4x4.Identity;
            var axis = p.Axis;
            var up = Vector3.UnitY;
            var forward = _worldCamera ? -_view.Forward : Vector3.UnitZ;
            switch (p.Orientation)
            {
                case ParticleOrientation.Fixed:
                    forward = axis;
                    var reference = Math.Abs(axis.Y) > .99999f ? -Vector3.UnitZ : Vector3.UnitY;
                    up = UnitOr(reference - axis * Vector3.Dot(reference, axis), Vector3.UnitY);
                    if (!p.LockOrientation)
                    {
                        forward = Vector3.TransformNormal(forward, model);
                        up = Vector3.TransformNormal(up, model);
                    }
                    break;
                case ParticleOrientation.Upright:
                    up = p.LockOrientation ? Vector3.UnitY : Vector3.TransformNormal(axis, model);
                    var lateral = Vector3.Cross(up, forward);
                    forward = Vector3.Cross(lateral, up);
                    break;
                default:
                    if (_worldCamera)
                    {
                        var view = _view.View;
                        up = new(view.M12, view.M22, view.M32);
                    }
                    else if (!p.LockOrientation)
                    {
                        up = Vector3.TransformNormal(up, model);
                        up.Z = 0;
                    }
                    break;
            }

            // The native sprite constants are normalized in local space after
            // multiplication by the transposed linear model (not its inverse).
            var transpose = Matrix4x4.Transpose(model);
            _forward = UnitOr(Vector3.TransformNormal(forward, transpose), Vector3.UnitZ);
            _up = UnitOr(Vector3.TransformNormal(up, transpose), Vector3.UnitY);
            _right = UnitOr(Vector3.Cross(_up, _forward), Vector3.UnitX);
        }

        private static Vector3 UnitOr(Vector3 value, Vector3 fallback) =>
            value.LengthSquared() is > 1e-12f and < float.PositiveInfinity ? Vector3.Normalize(value) : fallback;

        private void PlaceInWorld(ref Sprite sprite, bool secondary = false)
        {
            if ((secondary ? _config.Secondary.Path : _config.Spawn.Path) != null) return;
            sprite.Position = Vector3.Transform(sprite.Position, _model);
            sprite.SpawnPosition = sprite.Position;
            sprite.Velocity = Vector3.TransformNormal(sprite.Velocity, _model);
        }

        private void SpriteAxes(in Sprite sprite, out Vector3 right, out Vector3 up)
        {
            var (s, c) = MathF.SinCos(sprite.Rotation);
            if (sprite.Tilt == default)
            {
                right = c * _right - s * _up;
                up = s * _right + c * _up;
                return;
            }

            // Z, then X, then Y. Keep the out-of-plane components through the
            // projection divide so near and far corners have different screen sizes.
            var (sx, cx) = MathF.SinCos(sprite.Tilt.X);
            var (sy, cy) = MathF.SinCos(sprite.Tilt.Y);
            var x = cy * _right + sy * _forward;
            var y = sx * sy * _right + cx * _up - sx * cy * _forward;
            right = c * x - s * y;
            up = s * x + c * y;
        }

        private bool ProjectSprite(in Sprite sprite, Vector3 position, double size, double aspect, bool trail,
            double clipX, double clipY, out ParticleInstance instance, ref double budget, double reserve,
            double spare, ref double reclaimed)
        {
            instance = default;
            var p = _config;
            var center = WorldSpace ? position : Vector3.Transform(position, _model);
            center += new Vector3(_cameraShift, 0);
            Vector3 right, up;
            if (trail)
            {
                float speed = sprite.Velocity.Length();
                if (!(speed > 1e-6f)) return false;
                up = sprite.Velocity / speed;
                var eye = _worldCamera ? center - _view.CameraPosition :
                    _transformCanvas ? (_focalLength > 0 ? center + _viewOffset : _view.Forward) :
                    _focalLength == 0 ? -Vector3.UnitZ : center - new Vector3(0, 0, (float)_focalLength);
                if (!WorldSpace) eye = Vector3.TransformNormal(eye, _inverse);
                right = UnitOr(Vector3.Cross(eye, up), Vector3.Zero);
                aspect *= Math.Clamp(speed * p.TrailLength, p.TrailMinLength, p.TrailMaxLength);
            }
            else SpriteAxes(sprite, out right, out up);
            if (!WorldSpace)
            {
                right = Vector3.TransformNormal(right, _model);
                up = Vector3.TransformNormal(up, _model);
            }
            if (_worldCamera)
            {
                center = Vector3.Transform(center, _view.View);
                right = Vector3.TransformNormal(right, _view.View);
                up = Vector3.TransformNormal(up, _view.View);
                clipX = _view.Projection.M11;
                clipY = _view.Projection.M22;
            }
            else if (_transformCanvas)
            {
                center = ToCamera(center);
                right = Vector3.TransformNormal(right, _view.View);
                up = Vector3.TransformNormal(up, _view.View);
            }
            if (p.Refract)
            {
                var r = UnitOr(right, Vector3.UnitX);
                var u = UnitOr(up, Vector3.UnitY);
                instance.Tangents = new(r.X, u.X, r.Y, u.Y);
            }
            var a = right * (float)size;
            var b = up * (float)(-size * aspect);
            double ax = a.X * clipX, bx = b.X * clipX, x = center.X * clipX;
            double ay = a.Y * clipY, by = b.Y * clipY, y = center.Y * clipY;
            double w = 1, aw = 0, bw = 0, nearest = 1, farthest = 1;
            if (_worldCamera)
            {
                w = -center.Z;
                aw = -a.Z;
                bw = -b.Z;
                double extent = .5 * (Math.Abs(aw) + Math.Abs(bw));
                nearest = Math.Max(_view.Near, w - extent);
                farthest = Math.Min(_view.Far, w + extent);
                if (!(nearest <= farthest)) return false;
            }
            else if (_focalLength > 0)
            {
                w = 1 - center.Z / _focalLength;
                aw = -a.Z / _focalLength;
                bw = -b.Z / _focalLength;
                double extent = .5 * (Math.Abs(aw) + Math.Abs(bw));
                nearest = Math.Max(5 / _focalLength, w - extent);
                farthest = Math.Min(Math.Max(15000, _focalLength + 1000) / _focalLength, w + extent);
                if (!(nearest <= farthest)) return false;
            }
            else if (_view.Far > 0)
            {
                double distance = -center.Z;
                double extent = .5 * (Math.Abs(a.Z) + Math.Abs(b.Z));
                if (distance + extent < _view.Near || distance - extent > _view.Far) return false;
            }
            if (Math.Abs(x) > farthest + .5 * (Math.Abs(ax) + Math.Abs(bx)) ||
                Math.Abs(y) > farthest + .5 * (Math.Abs(ay) + Math.Abs(by))) return false;

            // Signed area of a projective quad has constant sign over its visible
            // domain. The nearest clipped depth bounds the Jacobian for the fill cap.
            double determinant = (ax * by - ay * bx) * w +
                (ay * bw - aw * by) * x + (aw * bx - ax * bw) * y;
            if (!double.IsFinite(determinant) || determinant == 0 || (p.CullBack && determinant > 0)) return false;
            double area = Math.Min(1, Math.Abs(determinant) * .25 / (nearest * nearest * nearest));
            if (aw == 0 && bw == 0 && w > 0)
            {
                // With constant depth the clipped bounding box also bounds
                // coverage. Wide fog and trails often span a viewport edge.
                double rx = .5 * (Math.Abs(ax) + Math.Abs(bx));
                double ry = .5 * (Math.Abs(ay) + Math.Abs(by));
                double dx = Math.Min(w, x + rx) - Math.Max(-w, x - rx);
                double dy = Math.Min(w, y + ry) - Math.Max(-w, y - ry);
                if (!(dx > 0 && dy > 0)) return false;
                area = Math.Min(area, dx * dy * .25 / (w * w));
            }
            if (area <= budget - reserve) budget -= area;
            else if (area <= spare - reclaimed) reclaimed += area;
            else
            {
                FillSkips++;
                return false;
            }
            instance.X = new((float)ax, (float)bx, (float)x, 0);
            instance.Y = new((float)ay, (float)by, (float)y, 0);
            instance.Projection = new(a.Z, b.Z, center.Z, _worldCamera ? -1 : (float)_focalLength);
            return true;
        }
    }
}
