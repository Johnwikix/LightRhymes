using WinExSpectrumTest.Model;
using System;
using System.Numerics;

namespace WinExSpectrumTest.Effects.Folia;

internal sealed partial class FoliaLumiere
{
    private readonly record struct WindowGlyph(FoliaLumiereGeometry.Pose Pose, FoliaGlyph Glyph, Vector3? ActiveColor,
        Vector3 Color, Vector4 Star, float StarStrength, float Lit, float Flash, float Illumination, float Opacity, float Halo);
    private WindowGlyph[] _windowCache = [];

    private void WriteWindow(AppSettings settings, ref FoliaPainter p, FoliaTextAtlas atlas, double time)
    {
        _window.BeginFrame(time);
        WriteBursts(ref p, atlas, time);
        // Pixi orders complete layers: tracks / spots / halos, then glyphs, then stars.
        int cacheCount = 0;
        float introEase = FoliaPainter.Ease((float)time / .6f);
        for (int line = _window.Low; line <= _window.High; line++)
        {
            _window.BeginLine(line);
            if (settings.FoliaLumiereTrails && settings.FoliaLumiereDecay > 0)
            {
                int firstTrail = p.Count;
                _window.WriteTrails(ref p, _lit);
                p.FadeFrom(firstTrail, settings.FoliaLumiereDecay);
            }
            _window.WriteSpot(ref p, _lit);
            var glyphs = atlas.Lines[line].Glyphs;
            int count = Math.Min(glyphs.Length, _window.GlyphCount(line));
            for (int i = 0; i < count && cacheCount < _windowCache.Length; i++)
            {
                var pose = _window.Resolve(i);
                float alpha = pose.Alpha * introEase;
                if (alpha <= .003f)
                    continue;
                float x = pose.Position.X, y = pose.Position.Y;
                ref readonly var glyph = ref glyphs[i];
                float lit = FoliaPainter.Ease((float)((time - glyph.Start) / Math.Max(.3, glyph.End - glyph.Start)));
                float age = (float)(time - glyph.Start);
                float flash = age <= 0 ? 0 : age < .15f ? FoliaPainter.Ease(age / .15f) : MathF.Exp(-(age - .15f) / .45f);
                float illumination = Illumination(x / p.Height, y / p.Height);
                float heat = Math.Clamp(illumination * 1.3f + flash * .2f, 0, 1);
                float revealed = Math.Min(1, settings.FoliaLumiereUnlitOpacity + illumination * .45f + pose.Flying * .4f);
                float opacity = alpha * (revealed * (1 - lit) + lit * Math.Min(1, .55f + .4f * heat + .3f * pose.Flying));
                Vector3 hot = Vector3.Lerp(_lit, Vector3.One, Math.Clamp(.08f * illumination + .1f * flash + .25f * pose.Flying, 0, 1));
                if (glyph.ActiveColor is { } keyword) hot = KeywordLight(hot, keyword, .6f);
                Vector3 cold = Vector3.Lerp(_unlit, _lit, illumination * .35f);
                Vector3 color = Vector3.Lerp(cold, hot, lit);
                float halo = alpha * lit * (.03f + .14f * illumination + .08f * flash);
                _windowCache[cacheCount++] = new(pose, glyph.Glyph, glyph.ActiveColor, color, _window.Star(i),
                    _window.StarStrength(pose), lit, flash, illumination, opacity, halo);
            }
        }
        var visible = _windowCache.AsSpan(0, cacheCount);
        for (int i = 0; i < visible.Length; i++)
        {
            ref readonly var item = ref visible[i];
            if (item.Halo <= .003f) continue;
            float size = item.Pose.Font * (2.2f + .8f * item.Illumination);
            p.Shape(17, item.Pose.Position.X - size * .5f, item.Pose.Position.Y - size * .45f, size, size * .9f,
                item.ActiveColor is { } haloKeyword ? KeywordLight(_lit, haloKeyword, .75f) : _lit,
                item.Halo * (item.ActiveColor.HasValue ? 1.25f : 1), lightCore: true);
        }
        for (int i = 0; i < visible.Length; i++)
        {
            ref readonly var item = ref visible[i];
            p.GlyphCentered(item.Glyph, item.Pose.Position.X, item.Pose.Position.Y, item.Pose.Font, item.Color,
                item.Opacity, item.Pose.Rotation, letterSpacing: .04f, paperWhite: item.Lit);
        }
        for (int i = 0; i < visible.Length; i++)
        {
            ref readonly var item = ref visible[i];
            float starAlpha = item.StarStrength * item.Flash * .55f;
            float size = item.Pose.Font * item.Star.W * (.8f + .5f * item.Flash);
            p.Shape(18, item.Pose.Position.X + item.Pose.Font * item.Star.X - size * .5f,
                item.Pose.Position.Y + item.Pose.Font * item.Star.Y - size * .5f, size, size,
                item.ActiveColor is { } starKeyword ? Vector3.Lerp(KeywordLight(_lit, starKeyword, .55f), Vector3.One, .35f) : Vector3.Lerp(_lit, Vector3.One, .5f),
                starAlpha, rotation: item.Star.Z * (1 + (1 - item.Flash) * .6f), lightCore: true);
        }
    }
    private static Vector3 KeywordLight(Vector3 light, Vector3 keyword, float amount)
    {
        float peak = Math.Max(keyword.X, Math.Max(keyword.Y, keyword.Z));
        Vector3 hue = peak > .0001f ? keyword / peak : Vector3.One;
        Vector3 mixed = Vector3.Lerp(light, hue, amount);
        float mixedPeak = Math.Max(mixed.X, Math.Max(mixed.Y, mixed.Z));
        float target = Math.Max(light.X, Math.Max(light.Y, light.Z));
        return mixedPeak > .0001f ? mixed * (target / mixedPeak) : light;
    }
    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}
