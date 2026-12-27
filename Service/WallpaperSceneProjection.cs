using System;
using System.Numerics;

namespace WinExSpectrumTest.Service;

// Retain full precision for front-facing planes and the default 2D canvas.
internal readonly record struct WallpaperImagePlane(double FocalScale, double Z)
{
    internal bool Enabled => FocalScale > 0;
    internal bool NeedsProjection => Enabled || Z != 0;

    internal double Factor(double viewportHeight)
    {
        if (!Enabled) return Math.Abs(Z) <= WallpaperSceneCamera.CanvasHalfDepth ? 1 : 0;
        double focal = viewportHeight * FocalScale;
        // The canvas itself can lie in front of the near plane. Match the
        // float eye position used by Canvas while preserving unit scale.
        if (Z == 0) return (float)focal >= WallpaperSceneCamera.CanvasPerspectiveNear ? 1 : 0;
        double distance = focal - Z;
        return distance >= WallpaperSceneCamera.CanvasPerspectiveNear && distance <= Math.Max(15000, focal + 1000)
            ? focal / distance : 0;
    }

    internal bool Project(double canvasWidth, double canvasHeight, double viewportHeight,
        ref double x, ref double y, ref double width, ref double height)
    {
        double factor = Factor(viewportHeight);
        if (!(factor > 0 && double.IsFinite(factor))) return false;
        if (factor == 1) return true;
        x = canvasWidth * .5 + (x - canvasWidth * .5) * factor;
        y = canvasHeight * .5 + (y - canvasHeight * .5) * factor;
        width *= factor;
        height *= factor;
        return double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(width) && double.IsFinite(height);
    }
}

// Rows map centered texture coordinates (u - .5, v - .5, 1) to homogeneous
// clip space. X.W and Y.W remain available for the compositor's opacity and mask.
internal readonly record struct WallpaperProjectedQuad(Vector4 X, Vector4 Y, Vector4 Z, Vector4 W)
{
    internal static WallpaperProjectedQuad Create(in Matrix4x4 world, double width, double height, Vector2 anchor,
        in WallpaperSceneCamera camera)
    {
        var clip = world * camera.ViewProjection;
        Vector4 dx = new Vector4(clip.M11, clip.M12, clip.M13, clip.M14) * (float)width;
        Vector4 dy = new Vector4(clip.M21, clip.M22, clip.M23, clip.M24) * -(float)height;
        Vector4 center = new Vector4(clip.M41, clip.M42, clip.M43, clip.M44) + dx * anchor.X - dy * anchor.Y;
        // Compare w to the eye-space near/far planes before the divide.
        // At a long far distance the subtraction w-z loses the entire
        // fractional depth in a float, affecting both clipping and hits.
        var w = new Vector4(dx.W, dy.W, center.W, camera.IsPerspective ? camera.Far : 0);
        return new(new(dx.X, dy.X, center.X, 0), new(dx.Y, dy.Y, center.Y, 0),
            new(dx.Z, dy.Z, center.Z, camera.IsPerspective ? camera.Near : 0), w);
    }

    internal bool Valid => Bounded(X) && Bounded(Y) && Bounded(Z) && Bounded(W);

    private static bool Bounded(Vector4 v) =>
        Math.Abs(v.X) <= 1e15f && Math.Abs(v.Y) <= 1e15f && Math.Abs(v.Z) <= 1e15f;

    internal bool Invert(out Vector4 inverseX, out Vector4 inverseY, out Vector4 inverseW)
    {
        var x = new Vector3(X.X, X.Y, X.Z);
        var y = new Vector3(Y.X, Y.Y, Y.Z);
        var w = new Vector3(W.X, W.Y, W.Z);
        var a = Vector3.Cross(y, w);
        var b = Vector3.Cross(w, x);
        var c = Vector3.Cross(x, y);
        float det = Vector3.Dot(x, a);
        if (det != 0 && float.IsFinite(det))
        {
            // Cross products form columns of the inverse. Publish its rows
            // in clip coordinates, converting local V-down to layer Y-up.
            inverseX = new Vector4(a.X, b.X, 0, c.X) * (2 / det);
            inverseY = new Vector4(a.Y, b.Y, 0, c.Y) * (-2 / det);
            inverseW = new Vector4(a.Z, b.Z, 0, c.Z) / det;
            if (float.IsFinite(inverseX.LengthSquared() + inverseY.LengthSquared() + inverseW.LengthSquared()))
                return true;
        }
        inverseX = inverseY = default;
        inverseW = Vector4.UnitW;
        return false;
    }

    internal bool TryLocal(Vector2 ndc, out Vector2 local)
    {
        local = default;
        if (!Invert(out var ix, out var iy, out var iw)) return false;
        var point = new Vector4(ndc, 0, 1);
        float reciprocal = Vector4.Dot(iw, point);
        if (!(reciprocal > 0)) return false;
        local = new Vector2(Vector4.Dot(ix, point), -Vector4.Dot(iy, point)) * (.5f / reciprocal);
        if (W.W > 0)
        {
            float distance = W.X * local.X + W.Y * local.Y + W.Z;
            return distance >= Z.W && distance <= W.W;
        }
        float depth = Z.X * local.X + Z.Y * local.Y + Z.Z;
        return depth >= 0 && depth * reciprocal <= 1;
    }

    // With positive w the extrema of each projected coordinate occur at
    // vertices. A polygon crossing the eye plane reserves the full viewport.
    internal double PixelBound(int width, int height)
    {
        Vector2 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        for (int i = 0; i < 4; i++)
        {
            float x = (i & 1) - .5f, y = (i >> 1) - .5f;
            float w = W.X * x + W.Y * y + W.Z;
            if (!(w > 0)) return (double)width * height;
            var p = new Vector2(X.X * x + X.Y * y + X.Z, Y.X * x + Y.Y * y + Y.Z) / w;
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y)) return (double)width * height;
            min = Vector2.Min(min, p);
            max = Vector2.Max(max, p);
        }
        double dx = Math.Clamp(Math.Ceiling((max.X - min.X) * .5 * width) + 2, 0, width);
        double dy = Math.Clamp(Math.Ceiling((max.Y - min.Y) * .5 * height) + 2, 0, height);
        return dx * dy;
    }
}
