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
                float enterSpeed = duration < .18 ? 0 : (float)(1 / Math.Min(.36, duration * .34));
                float exitSpeed = enterSpeed * 2.5f;
                if (line.WordSynced && lines[i].Glyphs.Length != 0)
                {
                    // The shared strip settles early. Do not fade a held final
                    // syllable when the next line starts without a gap.
                    double arrival = Math.Min(.16, lines[i].Glyphs[0].End - line.Start);
                    double departure = Math.Min(.144, end - line.Words[^1].End);
                    enterSpeed = duration < .18 || arrival < .04 ? 0 : (float)(1 / arrival);
                    exitSpeed = duration < .18 || departure < .04 ? 0 : (float)(1 / departure);
                }
                result[i] = new(line.Start, end, enterSpeed, exitSpeed, 1f / Math.Max(1, lines[i].Glyphs.Length - 1),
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

        private readonly record struct TidegatePhrase(double Start, double End, float EnterSpeed, float ExitSpeed,
            float Spacing, int FocusWord)
        {
            internal float Arrival(double time) => EnterSpeed == 0 ? 1 : (float)(time - Start) * EnterSpeed;
            internal float Departure(double time) => ExitSpeed == 0 ? 0 : Ease(1 - (float)(End - time) * ExitSpeed);
            internal float Opacity(double time) => (.25f + .75f * Ease(Arrival(time) * 1.3f)) * (1 - .8f * Departure(time));

            internal TidegateGlyph SampleSynced(double time, float progress, Vector2 sweep, bool accent, bool singleRow)
            {
                // Match the leading edge in MachiPanelPS. The local clock spans
                // the complete glyph, even for a short consonant or a long note.
                float t = progress;
                if (progress is > 0 and < 1 && sweep.Y > 0)
                    t = (progress - sweep.X) / sweep.Y;
                float attack = Ease(t / .30f);
                float release = Ease((1 - t) / .45f);
                float rebound = 1 - .18f * Ease((t - .30f) / .25f);
                float lift = attack * rebound * release * (accent ? 1 : .80f);
                float pending = 1 - attack;
                float rise = .055f * pending - .19f * lift;
                return new(0, rise * (singleRow ? 1 : .46f),
                    1 - .055f * pending + .09f * lift, 0, Opacity(time) * (1 - .16f * pending));
            }

            internal TidegateGlyph SampleLine(double time, int index, bool singleRow)
            {
                float phase = index * Spacing;
                float enter = Ease((Arrival(time) - .28f * phase) / .72f);
                float exit = Ease((Departure(time) - .22f * phase) / .78f);
                float travel = 1 - enter;
                float bounce = 4 * enter * travel;
                float rise = .24f * travel - .095f * bounce - .14f * exit;
                return new((phase - .5f) * (.34f * travel - .18f * exit),
                    rise * (singleRow ? 1 : .46f),
                    1 - .28f * travel + .10f * bounce - .09f * exit,
                    (phase - .5f) * .24f * (travel - exit), (.18f + .82f * enter) * (1 - .80f * exit));
            }
        }
    }
}
