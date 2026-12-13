using System;
using System.Numerics;
using System.Threading;

namespace WinExSpectrumTest.Effects.Folia;

internal sealed partial class FoliaMachi
{
    internal sealed partial class Plan
    {
        private readonly TidegatePhrase[] _phrases = [];

        // Both the instance transform and the ink use the playback clock. No
        // integrator to catch up after a seek, and no motion while paused.
        internal Matrix4x4 TidegateLyricPose(int target, double position)
        {
            if (target < 0) return Matrix4x4.Identity;
            ref readonly var phrase = ref _phrases[target];
            float enter = 1 - Ease(phrase.Arrival(position));
            float exit = phrase.Departure(position);
            float settle = 4 * enter * (1 - enter);
            // Keep the translation's reflected edges clear of the bank lights.
            return Matrix4x4.CreateTranslation(0, -.02f * enter + .055f * exit,
                -.85f * enter + .36f * settle - .38f * exit);
        }

        private static (Vector3 Ink, Vector3 Sweep, Vector3 Accent) TidegateColors(FoliaSong song, CancellationToken token)
        {
            // Reuse the same cover swatches as the other four sets. Reserve a
            // separate hue for the emphasis even on a monochrome cover.
            Vector3 gold = new(1, .35f, .035f);
            Vector3 mint = new(.025f, 1, .58f);
            var swatches = song.CoverColors ?? FoliaCoverPalette.Extract(song.CoverRgba, song.CoverWidth, song.CoverHeight, token);
            if (swatches.Length > 0)
            {
                Vector3 hue = LinearInk(FoliaCoverPalette.CreateTheme(swatches)[3]);
                float low = Math.Min(hue.X, Math.Min(hue.Y, hue.Z));
                float span = Math.Max(hue.X, Math.Max(hue.Y, hue.Z)) - low;
                if (span > .06f)
                {
                    hue = (hue - new Vector3(low)) / span;
                    Vector3 sweep = Vector3.Lerp(hue, Vector3.One, .12f);
                    Vector3 accent = hue.X > .60f ? mint : gold;
                    return (Vector3.Lerp(sweep, Vector3.One, .42f), sweep, accent);
                }
            }
            return (new(.39f, .80f, 1), mint, gold);
        }

        private static TidegatePhrase[] PrepareTidegatePhrases(FoliaPreparedLine[] lines, CancellationToken token)
        {
            var result = new TidegatePhrase[lines.Length];
            for (int i = 0; i < lines.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var line = lines[i].Source;
                double end = line.Timing.RenderEnd;
                if (i + 1 < lines.Length && lines[i + 1].Source.Start > line.Start)
                    end = Math.Min(end, lines[i + 1].Source.Start);
                double duration = end - line.Start;
                float speed = duration < .18 ? 0 : (float)(1 / Math.Min(.36, duration * .34));
                result[i] = new(line.Start, end, speed, 1f / Math.Max(1, lines[i].Glyphs.Length - 1),
                    AccentWord(lines[i]));
            }
            return result;
        }

        private static int AccentWord(FoliaPreparedLine line)
        {
            foreach (ref readonly var glyph in line.Glyphs.AsSpan())
                if (glyph.ActiveColor.HasValue) return -1;

            // Without marked syllables, pick one complete word. For a plain
            // LRC line use the last substantial word, never its estimated times.
            int best = -1;
            double score = 0;
            var words = line.Source.Words;
            for (int i = 0; i < words.Length; i++)
            {
                ref readonly var word = ref words[i];
                int units = FoliaSyllableEmphasis.CountSyllables(word.Text);
                if (units == 0) continue;
                double value = line.Source.WordSynced ? word.End - word.Start : Math.Min(units, 2);
                if (value < score) continue;
                best = i;
                score = value;
            }
            return best;
        }

        private static float Ease(float t)
        {
            t = Math.Clamp(t, 0, 1);
            return t * t * (3 - 2 * t);
        }

        private readonly record struct TidegateGlyph(float X, float Y, float Scale, float Angle, float Opacity);

        private readonly record struct TidegatePhrase(double Start, double End, float Speed, float Spacing, int FocusWord)
        {
            internal float Arrival(double time) => Speed == 0 ? 1 : (float)(time - Start) * Speed;
            internal float Departure(double time) => Speed == 0 ? 0 : Ease(1 - (float)(End - time) * Speed * 2.5f);
            internal float Opacity(double time) => (.25f + .75f * Ease(Arrival(time) * 1.3f)) * (1 - .8f * Departure(time));

            internal TidegateGlyph Sample(FoliaLine line, in FoliaPreparedGlyph glyph, double time, bool accent, bool singleRow)
            {
                // A short stagger brings the whole phrase into view. Only a
                // timed word gets the second lift at its actual vocal attack.
                float phase = glyph.Index * Spacing;
                float enter = Ease((Arrival(time) - .28f * phase) / .72f);
                float exit = Ease((Departure(time) - .22f * phase) / .78f);
                float lift = 0;
                if (line.WordSynced && Speed > 0)
                {
                    ref readonly var word = ref line.Words[glyph.Word];
                    float age = (float)(time - word.Start);
                    float pulse = Math.Clamp((float)(word.End - word.Start) * .72f, .12f, .38f);
                    if (age >= 0 && age < pulse)
                    {
                        float t = age / pulse;
                        lift = Ease(t * 3) * Ease((1 - t) * 1.5f) * (accent ? 1 : .68f);
                    }
                }
                float travel = 1 - enter;
                float bounce = 4 * enter * travel;
                float rise = .24f * travel - .095f * bounce - .11f * lift - .14f * exit;
                return new((phase - .5f) * (.34f * travel - .18f * exit),
                    rise * (singleRow ? 1 : .46f),
                    1 - .28f * travel + .10f * bounce + .066f * lift - .09f * exit,
                    (phase - .5f) * .24f * (travel - exit), (.18f + .82f * enter) * (1 - .80f * exit));
            }
        }
    }
}
