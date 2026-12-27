using System;

namespace WinExSpectrumTest.Service;

// A front-facing plane in a 2D project. Use the same canvas-space projection
// for static images, runtime templates, hit regions and projected fill limits.
// Tilting an image around X/Y requires a projective quad, not this scale.
internal readonly record struct WallpaperImagePlane(double FocalScale, double Z)
{
    internal bool Enabled => FocalScale > 0;

    internal double Factor(double viewportHeight)
    {
        if (!Enabled || Z == 0) return 1;
        double focal = viewportHeight * FocalScale;
        double distance = focal - Z;
        return distance >= 5 && distance <= Math.Max(15000, focal + 1000) ? focal / distance : 0;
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
