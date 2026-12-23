#nullable disable
using AnimatedWin2dControls.Controls.AnimatedTextBlock.Enums;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Text;
using System;
using System.Collections.Generic;
using System.Numerics;
using Windows.UI;

namespace AnimatedWin2dControls.Controls.AnimatedTextBlock.Effects;

public enum EasingMode
{
    Linear,
    CubicIn,
    CubicOut,
    CubicInOut,
    QuartOut,
    SineInOut,
    BackOut // 带有一点回弹效果
}

public sealed class TextWipeEffect : IWholeLayoutTextEffect, IDisposable
{
    private CanvasDevice _brushDevice;
    private CanvasLinearGradientBrush _oldMask;
    private CanvasLinearGradientBrush _newMask;

    public TimeSpan AnimationDuration { get; set; } = TimeSpan.FromMilliseconds(1000);
    public TimeSpan DelayPerCluster { get; set; } = TimeSpan.Zero;

    /// <summary>羽化带宽度（像素）。</summary>
    public float FeatherWidth { get; set; } = 24f;

    /// <summary>当前选用的缓动函数</summary>
    public EasingMode Easing { get; set; } = EasingMode.SineInOut;

    public float Progress { get; private set; } = 1f;
    public bool IsFinished => Progress >= 1f;

    public void Reset() => Progress = 0f;

    public void Advance(TimeSpan elapsed)
    {
        float step = (float)(elapsed.TotalMilliseconds / Math.Max(1.0, AnimationDuration.TotalMilliseconds));
        Progress = MathF.Min(Progress + step, 1f);
    }

    public void DrawText(
        string oldText,
        string newText,
        List<TextDiffResult> diffResults,
        CanvasTextLayout oldTextLayout,
        CanvasTextLayout newTextLayout,
        CanvasTextFormat textFormat,
        Color textColor,
        CanvasLinearGradientBrush gradientBrush,
        AnimatedTextBlockRedrawState state,
        CanvasDrawingSession ds)
    {
        if (ds == null) return;


        if (state == AnimatedTextBlockRedrawState.Idle || Progress >= 1f)
        {
            DrawLayout(ds, newTextLayout, textColor, gradientBrush);
            return;
        }

        float W = (float)(oldTextLayout?.RequestedSize.Width ?? newTextLayout?.RequestedSize.Width ?? 0);
        float H = (float)(oldTextLayout?.RequestedSize.Height ?? newTextLayout?.RequestedSize.Height ?? 0);

        if (W <= 0 || H <= 0)
        {
            DrawLayout(ds, newTextLayout, textColor, gradientBrush);
            return;
        }

        // 应用选中的 Ease 算法
        float easedProgress = ApplyEasing(Progress, Easing);

        float scanX = W * easedProgress;
        float half = FeatherWidth * 0.5f;
        float featherL = MathF.Max(scanX - half, 0f);
        float featherR = MathF.Min(scanX + half, W);

        var device = ds.Device;
        EnsureMasks(device);
        var start = new Vector2(featherL, H * 0.5f);
        var end = new Vector2(MathF.Max(featherL + 0.001f, featherR), H * 0.5f);

        if (oldTextLayout != null)
        {
            _oldMask.StartPoint = start;
            _oldMask.EndPoint = end;
            using (ds.CreateLayer(_oldMask))
                DrawLayout(ds, oldTextLayout, textColor, gradientBrush);
        }

        if (newTextLayout != null)
        {
            _newMask.StartPoint = start;
            _newMask.EndPoint = end;
            using (ds.CreateLayer(_newMask))
                DrawLayout(ds, newTextLayout, textColor, gradientBrush);
        }
    }

    private void EnsureMasks(CanvasDevice device)
    {
        if (ReferenceEquals(_brushDevice, device) && _oldMask != null && _newMask != null)
            return;
        Dispose();
        _brushDevice = device;
        _oldMask = CreateMask(device, 0f, 1f);
        _newMask = CreateMask(device, 1f, 0f);
    }

    private static CanvasLinearGradientBrush CreateMask(CanvasDevice device, float alphaL, float alphaR)
        => new(device,
            [
                new CanvasGradientStop { Position = 0f, Color = ToMaskColor(alphaL) },
                new CanvasGradientStop { Position = 1f, Color = ToMaskColor(alphaR) }
            ],
            CanvasEdgeBehavior.Clamp,
            CanvasAlphaMode.Premultiplied);

    public void Dispose()
    {
        _oldMask?.Dispose();
        _newMask?.Dispose();
        _oldMask = null;
        _newMask = null;
        _brushDevice = null;
    }

    private static float ApplyEasing(float t, EasingMode mode)
    {
        return mode switch
        {
            EasingMode.Linear => t,
            EasingMode.CubicIn => t * t * t,
            EasingMode.CubicOut => 1f - MathF.Pow(1f - t, 3),
            EasingMode.CubicInOut => t < 0.5f ? 4f * t * t * t : 1f - MathF.Pow(-2f * t + 2f, 3) / 2f,
            EasingMode.QuartOut => 1f - MathF.Pow(1f - t, 4),
            EasingMode.SineInOut => -(MathF.Cos(MathF.PI * t) - 1f) / 2f,
            EasingMode.BackOut => 1f + 2.70158f * MathF.Pow(t - 1f, 3) + 1.70158f * MathF.Pow(t - 1f, 2),
            _ => t
        };
    }

    private static Color ToMaskColor(float alpha)
        => Color.FromArgb((byte)(Math.Clamp(alpha, 0, 1) * 255), 255, 255, 255);

    private static void DrawLayout(
        CanvasDrawingSession ds,
        CanvasTextLayout layout,
        Color textColor,
        CanvasLinearGradientBrush gradientBrush)
    {
        if (layout == null) return;
        try
        {
            if (gradientBrush != null)
                ds.DrawTextLayout(layout, Vector2.Zero, gradientBrush);
            else
                ds.DrawTextLayout(layout, Vector2.Zero, textColor);
        }
        catch { /* 忽略释放异常 */ }
    }
}
