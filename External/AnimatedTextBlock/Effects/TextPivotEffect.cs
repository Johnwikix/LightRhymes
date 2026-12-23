#nullable disable
using AnimatedWin2dControls.Controls.AnimatedTextBlock.Enums;
using AnimatedWin2dControls.Controls.AnimatedTextBlock.Internals;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Text;
using System;
using System.Collections.Generic;
using System.Numerics;
using Windows.UI;

namespace AnimatedWin2dControls.Controls.AnimatedTextBlock.Effects;

public partial class TextPivotEffect : ITextEffect, IDisposable
{
    private Transform3DEffect _transformEffect;

    public TimeSpan AnimationDuration { get; set; } = TimeSpan.FromMilliseconds(800);

    public TimeSpan DelayPerCluster { get; set; } = TimeSpan.FromMilliseconds(30);

    public void Dispose()
    {
        _transformEffect?.Dispose();
        _transformEffect = null;
    }

    private void DrawPivoted(CanvasDrawingSession ds, GraphemeCluster cluster, float x, float y, float offsetY, float angle, float opacity, Color textColor)
    {
        if (opacity <= 0f) return;
        if (MathF.Abs(angle) <= 0.0005f)
        {
            if (opacity >= 0.999f)
                ShapedText.Draw(ds, cluster, x, y + offsetY, textColor);
            else
                using (ds.CreateLayer(opacity))
                    ShapedText.Draw(ds, cluster, x, y + offsetY, textColor);
            return;
        }
        using var cl = new CanvasCommandList(ds);
        using (var clds = cl.CreateDrawingSession())
        {
            if (offsetY != 0f) clds.Transform = Matrix3x2.CreateTranslation(0, offsetY);
            ShapedText.Draw(clds, cluster, x, y, textColor);
        }
        var fx = _transformEffect ??= new Transform3DEffect();
        fx.Source = cl;
        fx.TransformMatrix = Matrix4x4.CreateRotationY(angle,
            new Vector3(
                (float)(cluster.LayoutBounds.X + cluster.LayoutBounds.Width * 0.5),
                (float)(cluster.LayoutBounds.Y + cluster.LayoutBounds.Height * 0.5),
                0));
        try
        {
            if (opacity >= 0.999f)
                ds.DrawImage(fx);
            else
                using (ds.CreateLayer(opacity))
                    ds.DrawImage(fx);
        }
        finally { fx.Source = null; }
    }

    public void DrawText(string oldText,
        string newText,
        List<TextDiffResult> diffResults,
        CanvasTextLayout oldTextLayout,
        CanvasTextLayout newTextLayout,
        CanvasTextFormat textFormat,
        Color textColor,
        CanvasLinearGradientBrush gradientBrush,
        AnimatedTextBlockRedrawState state,
        CanvasDrawingSession drawingSession)
    {
        if (diffResults == null)
            return;

        var ds = drawingSession;

        if (state == AnimatedTextBlockRedrawState.Idle)
        {
            DrawIdle(ds,
                oldTextLayout,
                newTextLayout,
                textFormat,
                textColor,
                gradientBrush);

            return;
        }

        foreach (var diffResult in diffResults)
        {
            switch (diffResult.Type)
            {
                case AnimatedTextBlockDiffOperationType.Insert:
                    DrawInsert(ds,
                        diffResult.OldGlyphCluster,
                        diffResult.NewGlyphCluster,
                        oldTextLayout,
                        newTextLayout,
                        textFormat,
                        textColor,
                        gradientBrush);
                    break;
                case AnimatedTextBlockDiffOperationType.Remove:
                    DrawRemove(ds,
                        diffResult.OldGlyphCluster,
                        diffResult.NewGlyphCluster,
                        oldTextLayout,
                        newTextLayout,
                        textFormat,
                        textColor,
                        gradientBrush);
                    break;
                case AnimatedTextBlockDiffOperationType.Stay:
                case AnimatedTextBlockDiffOperationType.Move:
                    DrawMove(ds,
                        diffResult.OldGlyphCluster,
                        diffResult.NewGlyphCluster,
                        oldTextLayout,
                        newTextLayout,
                        textFormat,
                        textColor,
                        gradientBrush);
                    break;
                case AnimatedTextBlockDiffOperationType.Update:
                    DrawUpdate(ds,
                        diffResult.OldGlyphCluster,
                        diffResult.NewGlyphCluster,
                        oldTextLayout,
                        newTextLayout,
                        textFormat,
                        textColor,
                        gradientBrush);
                    break;
            }
        }
    }

    private void DrawIdle(CanvasDrawingSession ds,
        CanvasTextLayout oldTextLayout,
        CanvasTextLayout newTextLayout,
        CanvasTextFormat textFormat,
        Color textColor,
        CanvasLinearGradientBrush gradientBrush)
    {
        if (newTextLayout == null) return;
        try
        {
            ds.DrawTextLayout(newTextLayout, 0, 0, textColor);
        }
        catch (Exception ex) when (ex is ObjectDisposedException || ex is ArgumentException) { }
    }

    private void DrawInsert(CanvasDrawingSession ds,
    GraphemeCluster oldCluster, GraphemeCluster newCluster,
    CanvasTextLayout oldTextLayout, CanvasTextLayout newTextLayout,
    CanvasTextFormat textFormat, Color textColor,
    CanvasLinearGradientBrush gradientBrush)
    {
        if (newCluster == null || newTextLayout == null) return;

        float t = 1.0f - Easing.UpdateProgress(newCluster.Progress, Easing.EasingFunction.CubicOut);
        if (t >= 1f) return;

        DrawPivoted(ds, newCluster, (float)newCluster.DrawBounds.X, (float)newCluster.DrawBounds.Y, 0f, t, 1.0f - t, textColor);
    }

    private void DrawRemove(CanvasDrawingSession ds,
        GraphemeCluster oldCluster, GraphemeCluster newCluster,
        CanvasTextLayout oldTextLayout, CanvasTextLayout newTextLayout,
        CanvasTextFormat textFormat, Color textColor,
        CanvasLinearGradientBrush gradientBrush)
    {
        if (oldCluster == null || oldTextLayout == null) return;

        float p = Easing.UpdateProgress(oldCluster.Progress, Easing.EasingFunction.CubicOut);
        if (p >= 1f) return;

        DrawPivoted(ds, oldCluster, (float)oldCluster.DrawBounds.X, (float)oldCluster.DrawBounds.Y, 0f, p, 1.0f - p, textColor);
    }

    private void DrawMove(CanvasDrawingSession ds,
        GraphemeCluster oldCluster, GraphemeCluster newCluster,
        CanvasTextLayout oldTextLayout, CanvasTextLayout newTextLayout,
        CanvasTextFormat textFormat, Color textColor,
        CanvasLinearGradientBrush gradientBrush)
    {
        if (oldCluster == null || newCluster == null) return;
        if (oldTextLayout == null || newTextLayout == null) return;

        float p = Easing.UpdateProgress(oldCluster.Progress, Easing.EasingFunction.CubicOut);
        float pivotProgress = 0f;

        var oX = oldCluster.DrawBounds.X;
        var oY = oldCluster.DrawBounds.Y;
        var dX = newCluster.DrawBounds.X - oX;
        var dY = newCluster.DrawBounds.Y - oY;

        if (dX != 0)
        {
            pivotProgress = Easing.UpdateProgress(oldCluster.Progress * 2.0f, Easing.EasingFunction.SinusoidalOut);
            pivotProgress = (float)Math.Clamp(pivotProgress, 0, 0.5);
        }

        // pivotProgress == 0 时跳过离屏路径，直接绘制
        if (pivotProgress == 0f)
        {
            ShapedText.Draw(ds, newCluster,
                (float)(oX + dX * p),
                (float)(oY + dY * p),
                textColor);
            return;
        }

        DrawPivoted(ds, newCluster, (float)(oX + dX * p), (float)(oY + dY * p), 0f, pivotProgress, 1.0f, textColor);
    }

    private void DrawUpdate(CanvasDrawingSession ds,
        GraphemeCluster oldCluster, GraphemeCluster newCluster,
        CanvasTextLayout oldTextLayout, CanvasTextLayout newTextLayout,
        CanvasTextFormat textFormat, Color textColor,
        CanvasLinearGradientBrush gradientBrush)
    {
        if (oldCluster == null || newCluster == null) return;
        if (oldTextLayout == null || newTextLayout == null) return;

        float oldP = Easing.UpdateProgress(oldCluster.Progress, Easing.EasingFunction.CubicOut);
        float newT = 1.0f - Easing.UpdateProgress(newCluster.Progress, Easing.EasingFunction.CubicOut);

        // 旧字符：旋转淡出
        if (oldP < 1f)
            DrawPivoted(ds, oldCluster, (float)oldCluster.DrawBounds.X, (float)oldCluster.DrawBounds.Y, 0f, oldP, 1.0f - oldP, textColor);

        // 新字符：旋转淡入（从下方滑入）
        if (newT < 1f)
            DrawPivoted(ds, newCluster, (float)newCluster.DrawBounds.X, (float)newCluster.DrawBounds.Y,
                (float)(newCluster.LayoutBounds.Height * newT), newT, 1.0f - newT, textColor);
    }
}
