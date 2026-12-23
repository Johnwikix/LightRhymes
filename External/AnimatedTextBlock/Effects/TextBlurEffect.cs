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

public partial class TextBlurEffect : ITextEffect, IDisposable
{
    private GaussianBlurEffect _blurEffect;

    public TimeSpan AnimationDuration { get; set; } = TimeSpan.FromMilliseconds(800);

    public TimeSpan DelayPerCluster { get; set; } = TimeSpan.FromMilliseconds(20);

    public void Dispose()
    {
        _blurEffect?.Dispose();
        _blurEffect = null;
    }

    private void DrawBlurred(CanvasDrawingSession ds, GraphemeCluster cluster, float offsetY, float blurAmount, float opacity, Color textColor)
    {
        if (opacity <= 0f) return;
        if (blurAmount <= 0.05f)
        {
            if (opacity >= 0.999f)
                ShapedText.Draw(ds, cluster, (float)cluster.DrawBounds.X, (float)cluster.DrawBounds.Y + offsetY, textColor);
            else
                using (ds.CreateLayer(opacity))
                    ShapedText.Draw(ds, cluster, (float)cluster.DrawBounds.X, (float)cluster.DrawBounds.Y + offsetY, textColor);
            return;
        }
        using var cl = new CanvasCommandList(ds);
        using (var clds = cl.CreateDrawingSession())
        {
            if (offsetY != 0f) clds.Transform = Matrix3x2.CreateTranslation(0, offsetY);
            ShapedText.Draw(clds, cluster, (float)cluster.DrawBounds.X, (float)cluster.DrawBounds.Y, textColor);
        }
        var blur = _blurEffect ??= new GaussianBlurEffect { Optimization = EffectOptimization.Speed };
        blur.Source = cl;
        blur.BlurAmount = blurAmount;
        try
        {
            using (ds.CreateLayer(opacity))
                ds.DrawImage(blur);
        }
        finally { blur.Source = null; }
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

    // TextBlurEffect

    private void DrawInsert(CanvasDrawingSession ds,
        GraphemeCluster oldCluster, GraphemeCluster newCluster,
        CanvasTextLayout oldTextLayout, CanvasTextLayout newTextLayout,
        CanvasTextFormat textFormat, Color textColor,
        CanvasLinearGradientBrush gradientBrush)
    {
        if (newCluster == null || newTextLayout == null) return;

        float blurT = 1.0f - Easing.UpdateProgress(newCluster.Progress, Easing.EasingFunction.CubicOut);
        if (blurT >= 1f) return; // 完全透明，跳过

        float opacity = 1.0f - blurT;
        DrawBlurred(ds, newCluster, 0f, (float)(blurT * newCluster.DrawBounds.Height * 0.5f), opacity, textColor);
    }

    private void DrawRemove(CanvasDrawingSession ds,
        GraphemeCluster oldCluster, GraphemeCluster newCluster,
        CanvasTextLayout oldTextLayout, CanvasTextLayout newTextLayout,
        CanvasTextFormat textFormat, Color textColor,
        CanvasLinearGradientBrush gradientBrush)
    {
        if (oldCluster == null || oldTextLayout == null) return;

        float p = Easing.UpdateProgress(oldCluster.Progress, Easing.EasingFunction.CubicOut);
        if (p >= 1f) return; // 完全透明，跳过

        float opacity = 1.0f - p;
        DrawBlurred(ds, oldCluster, 0f, (float)(p * oldCluster.DrawBounds.Height * 0.5f), opacity, textColor);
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
        float blurT = 1.0f - Easing.UpdateProgress(newCluster.Progress, Easing.EasingFunction.CubicOut);

        // 旧字符：模糊淡出
        if (oldP < 1f)
            DrawBlurred(ds, oldCluster, 0f, (float)(oldP * oldCluster.DrawBounds.Height * 0.5f), 1.0f - oldP, textColor);

        // 新字符：模糊淡入
        if (blurT < 1f)
            DrawBlurred(ds, newCluster, (float)(newCluster.LayoutBounds.Height * blurT),
                (float)(blurT * newCluster.DrawBounds.Height * 0.5f), 1.0f - blurT, textColor);
    }

    private void DrawMove(CanvasDrawingSession ds,
        GraphemeCluster oldCluster,
        GraphemeCluster newCluster,
        CanvasTextLayout oldTextLayout,
        CanvasTextLayout newTextLayout,
        CanvasTextFormat textFormat,
        Color textColor,
        CanvasLinearGradientBrush gradientBrush)
    {
        if (oldCluster == null || newCluster == null)
        {
            return;
        }

        float oldProgress = Easing.UpdateProgress(oldCluster.Progress, Easing.EasingFunction.CubicOut);

        var oX = oldCluster.DrawBounds.X;
        var oY = oldCluster.DrawBounds.Y;
        var nX = newCluster.DrawBounds.X;
        var nY = newCluster.DrawBounds.Y;

        var dX = nX - oX;
        var dY = nY - oY;

        ShapedText.Draw(ds, newCluster,
            (float)(oX + dX * oldProgress),
            (float)(oY + dY * oldProgress),
            textColor);
    }

    private static float DegreesToRadians(float degrees)
    {
        float radians = ((MathF.PI / 180) * degrees);
        return (radians);
    }
}
