using System;
using System.Numerics;
using System.Threading;
using WinExSpectrumTest.Service.RayscapeScenes;

namespace WinExSpectrumTest.Effects.Folia;

internal sealed partial class FoliaMachi
{
    private const int BoardHeight = 320;
    private const int TranslationHeight = 80;
    private const float TranslationUvHeight = 79;
    private const int MetadataHeight = 40;
    private const float BoardMargin = .05f;
    private const float LineGap = 1.22f;
    private readonly record struct Row(int Start, int End, float Offset, float Width);

    internal sealed partial class Plan
    {
        private readonly FoliaTextAtlas _atlas;
        private readonly Row[][] _rows;
        private readonly Vector2[][] _wordSweep;
        private readonly Row[][] _translationRows;
        private readonly FoliaTextBounds _titleSignBounds;
        private readonly Vector3 _lit, _boardBackground, _translationInk;
        private readonly Vector3 _steadyInk, _steadyAccent, _cardArtistInk;
        private readonly Vector3 _sungInk, _sungAccent, _pendingInk, _pendingCueInk, _sweepInk;
        private readonly float _boardHeight, _painterHeight;
        private readonly float _translationWidth, _translationHeight;
        private readonly bool _community;
        private readonly double _duration;
        internal string SceneId { get; }
        internal float DoorInterval { get; }
        internal float DoorPhase { get; }
        internal float FanSpeed { get; }
        internal double[] DoorEvents { get; }

        internal bool UpdateVacancy(int board, float delta, bool reset, ref float chorus, ref float signChorus)
        {
            if (SceneId != "station") return false;
            float target = board >= 0 && _atlas.Lines[board].Source.IsChorus ? 1 : 0;
            if (reset)
            {
                chorus = signChorus = target;
            }
            else
            {
                chorus += (target - chorus) * (1 - MathF.Exp(-delta * 2.5f));
                signChorus += (chorus - signChorus) * (1 - MathF.Exp(-delta * 3));
            }
            return signChorus > .5f;
        }

        internal Plan(FoliaTextAtlas atlas, FoliaSong song, string sceneId, CancellationToken token,
            RayscapeManifest? manifest = null)
        {
            _duration = song.Duration > 0 ? song.Duration : song.Lines.Length == 0 ? 0 : BoardEnd(song.Lines[^1]);
            _atlas = atlas;
            SceneId = sceneId;
            _community = manifest != null;
            uint fanSeed = Hash("machi-fan:", sceneId, "");
            FanSpeed = 1.6f + 1.6f * NextRandom(ref fanSeed);
            uint actorSeed = Hash("machi:", song.Title, song.Artist);
            // The upstream seed draws these timings after its eleven prop/weather draws.
            for (int i = 0; i < 11; i++) NextRandom(ref actorSeed);
            DoorPhase = NextRandom(ref actorSeed);
            DoorInterval = 22 + 18 * NextRandom(ref actorSeed);
            DoorEvents = sceneId == "konbini" ? BuildDoorEvents(song.Lines, DoorInterval, DoorPhase) : [];
            _boardHeight = manifest != null ? PanelWidth / manifest.BoardAspect : PanelWidth * (sceneId switch
            {
                "station" => 2.02f / 4.79f,
                "kowloon" => 1.8f / 4.2f,
                "cruise" => 2.15f / 5.40f,
                CyberpunkSceneId => 1.85f / 8.40f,
                _ => 2.18f / 5.46f
            });
            // Compose arbitrary Blender panels in a full-width virtual canvas
            // before packing them into atlas bands. Otherwise painter culling
            // drops glyphs on tall boards and at the ends of wide translations.
            _translationHeight = manifest != null ? PanelWidth / manifest.TranslationAspect : TranslationUvHeight;
            _translationWidth = manifest != null ? PanelWidth : TranslationUvHeight * (sceneId switch
            {
                "station" => 1.22f / .37f,
                "kowloon" => 3f / 1.1f,
                "cruise" => 5.20f / .34f,
                CyberpunkSceneId => 7.40f / .50f,
                _ => 5.20f / .44f
            });
            _painterHeight = Math.Max(PanelHeight, Math.Max(_boardHeight, _translationHeight));
            _titleSignBounds = sceneId is "konbini" or "kowloon"
                ? FoliaTextBounds.Measure(atlas.Title)
                : new(0, 0, atlas.TitleWidth, 0);
            _rows = new Row[atlas.Lines.Length][];
            _wordSweep = new Vector2[_rows.Length][];
            _translationRows = new Row[_rows.Length][];
            PrepareRows(token);
            if (sceneId == CyberpunkSceneId)
            {
                _phrases = PrepareTidegatePhrases(atlas.Lines, token);
                (_sungInk, _sweepInk, _sungAccent) = TidegateColors(song, token);
                _steadyInk = EncodeInk(_sungInk);
                _steadyAccent = EncodeInk(_sungAccent);
                _cardArtistInk = EncodeInk(_sungAccent * .75f);
                _pendingInk = new(.14f, .22f, .39f);
                _pendingCueInk = new(.24f, .44f, .65f);
                _translationInk = new(.41f, .59f, .76f);
                return;
            }
            var swatches = song.CoverColors ?? FoliaCoverPalette.Extract(song.CoverRgba, song.CoverWidth, song.CoverHeight, token);
            Vector3 ink, accent, artist, background;
            if (swatches.Length > 0)
            {
                Vector3[] cover = FoliaCoverPalette.CreateTheme(swatches);
                ink = cover[3] / Math.Max(cover[3].X, Math.Max(cover[3].Y, cover[3].Z));
                accent = Vector3.Lerp(ink, cover[1], .55f);
                artist = Vector3.Lerp(cover[2], ink, .35f);
                background = Vector3.Lerp(ink, swatches[0], .45f) * .13f;
            }
            else
            {
                ink = new(1, .58f, .27f);
                accent = new(1, .81f, .53f);
                artist = new(.56f, .68f, .92f);
                background = new(.072f, .055f, .047f);
            }
            _lit = song.IsLightTheme ? Vector3.Lerp(new(.16f, .06f, .03f), song.Palette[3], .30f)
                : Vector3.Lerp(new(1, .37f, .09f), song.Palette[3], .20f);
            _translationInk = sceneId == "kowloon" ? Vector3.One : accent;
            var lumaWeights = new Vector3(.2126f, .7152f, .0722f);
            Vector3 hue = LinearInk(ink);
            Vector3 accentHue = LinearInk(accent);
            _sungInk = new Vector3(.007f) + hue * .090f;
            _sungAccent = new Vector3(.007f) + accentHue * .090f;
            _steadyInk = EncodeInk(_sungInk);
            _steadyAccent = EncodeInk(_sungAccent);
            Vector3 artistInk = new Vector3(.007f) + LinearInk(artist) * .090f;
            artistInk *= Vector3.Dot(_sungInk, lumaWeights) / Vector3.Dot(artistInk, lumaWeights);
            _cardArtistInk = EncodeInk(Vector3.Lerp(_sungInk, artistInk, .28f) * .66f);

            // Limit the diffuse LED field before DXR and bloom while preserving its cover hue.
            Vector3 boardSurface = LinearInk(background);
            float luminance = Vector3.Dot(boardSurface, lumaWeights);
            const float Knee = .000135f;
            if (luminance > Knee)
            {
                float excess = luminance - Knee;
                boardSurface *= (Knee + excess / (1 + excess / .00022f)) / luminance;
            }
            // Unlit diodes need their own legible level against smoked glass.
            _pendingInk = new Vector3(.007f) + hue * .006f;
            _pendingCueInk = _pendingInk + hue * .004f;
            _boardBackground = EncodeInk(boardSurface);

            // Lift the complementary stroke through the LED diffuser without bleaching its hue.
            Vector3 opposite = Vector3.One - hue;
            float span = Math.Max(opposite.X, Math.Max(opposite.Y, opposite.Z));
            Vector3 oppositeHue = Vector3.Lerp(new(.04f, .64f, 1), opposite / Math.Max(span, .001f), Math.Min(1, span * 2));
            _sweepInk = new Vector3(.005f) + oppositeHue * .048f;
        }

        private void PrepareRows(CancellationToken token)
        {
            var translationSize = new Vector2(_translationWidth, _translationHeight);
            FoliaGlyph? space = _atlas.CharacterGlyphs.TryGetValue(" ", out var blank) ? blank : null;
            for (int i = 0; i < _rows.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                FoliaPreparedLine line = _atlas.Lines[i];
                _rows[i] = _community || SceneId == CyberpunkSceneId
                    ? LayoutMeasuredRows(line.Glyphs, line.Width, new(PanelWidth, _boardHeight), 3, token, space)
                    : LayoutRows(line.Glyphs, line.Width, new(PanelWidth, _boardHeight), 3, token);
                _wordSweep[i] = PrepareWordSweep(line);
                _translationRows[i] = string.IsNullOrWhiteSpace(line.Source.Translation) ? []
                    : LayoutMeasuredRows(line.Translation, line.TranslationWidth, translationSize, 2, token, space);
            }
        }

        internal int LyricTarget(int activeLine) =>
            activeLine >= 0 && IsLyric(_atlas.Lines[activeLine].Source) ? activeLine : -1;

        internal bool HasSteadyBoardText(int target) =>
            SceneId != CyberpunkSceneId && (target < 0 || !_atlas.Lines[target].Source.WordSynced);

        internal int WritePanel(Span<FoliaInstance> output, int target, double position, double ambientTime, float scale,
            bool showContent = true, bool showTranslation = true)
        {
            var painter = new FoliaPainter(output, PanelWidth, _painterHeight);
            if (SceneId == CyberpunkSceneId)
            {
                if (!showContent) return 0;
                if (target < 0)
                    WriteCard(ref painter, Math.Min(scale, 1.24f));
                else
                    WriteLine(ref painter, output, target, position, scale);

                float stretch = BoardHeight / _boardHeight;
                foreach (ref FoliaInstance instance in output[..painter.Count])
                {
                    instance.Rect.Y *= stretch;
                    instance.Rect.W *= stretch;
                }
                if (showTranslation && target >= 0)
                {
                    int first = painter.Count;
                    WriteTranslation(ref painter, output, target, BoardHeight + TranslationHeight * .5f, scale);
                    MarkBand(output, first, painter.Count, 1);
                    float opacity = _phrases[target].Opacity(position);
                    foreach (ref FoliaInstance glyph in output[first..painter.Count])
                        glyph.Color.W *= opacity;
                }
                return painter.Count;
            }
            painter.Shape(3, 0, 0, PanelWidth, BoardHeight, _boardBackground, 1);
            // Material 8 tests alpha for cutouts, including during word sweeps.
            // MachiPanelPS keeps the LED background in RGB only for these atlases.
            if (_community && painter.Count > 0) output[0].Effect.W = -1;
            if (!showContent) return painter.Count;
            int firstGlyph = painter.Count;
            double switched = target >= 0 ? (position - _atlas.Lines[target].Source.Start) / .3 : 1;
            if (target < 0)
                WriteCard(ref painter, scale);
            else
                WriteLine(ref painter, output, target, position, scale);

            int endBoard = painter.Count;
            float boardScale = BoardHeight / _boardHeight;
            float glitch = switched is >= 0 and < 1 ? MathF.Pow(MathF.Sin((float)switched * MathF.PI), .7f) : 0;
            for (int i = firstGlyph; i < endBoard; i++)
            {
                if (glitch > 0)
                {
                    float band = MathF.Floor(output[i].Rect.Y * 22 / _boardHeight);
                    double noise = Math.Sin((band + Math.Floor(ambientTime * 24) * 7) * 127.1) * 43758.5453;
                    float tear = (float)(noise - Math.Floor(noise));
                    if (tear > .62f) output[i].Rect.X += (tear - .5f) * .08f * PanelWidth * glitch;
                    output[i].Color.W *= 1 - .3f * glitch;
                }
                output[i].Rect.Y *= boardScale;
                output[i].Rect.W *= boardScale;
            }

            bool hologram = SceneId == "kowloon";
            if (!hologram && showTranslation)
                WriteTranslation(ref painter, output, target, BoardHeight + TranslationHeight * .5f);
            int endTranslation = painter.Count;
            MarkBand(output, endBoard, endTranslation, 1);
            WriteTitleSign(ref painter, output);
            int endTitle = painter.Count;
            MarkBand(output, endTranslation, endTitle, 2);
            WriteArtistSign(ref painter, output);
            int endArtist = painter.Count;
            MarkBand(output, endTitle, endArtist, 3);
            if (hologram && showTranslation)
                WriteTranslation(ref painter, output, target, PanelHeight - TranslationHeight * .5f);
            else if (SceneId == "station")
                WriteStationPylon(ref painter, target, position);
            MarkBand(output, endArtist, painter.Count, 4);
            return painter.Count;
        }

        private static void MarkBand(Span<FoliaInstance> output, int first, int end, int band)
        {
            foreach (ref FoliaInstance instance in output[first..end])
                instance.GlyphData.W = band;
        }

        private void WriteCard(ref FoliaPainter painter, float scale)
        {
            ReadOnlySpan<FoliaPreparedGlyph> title = _atlas.HasMachiCard ? _atlas.MachiCardTitle : _atlas.Title;
            ReadOnlySpan<FoliaPreparedGlyph> artist = _atlas.HasMachiCard ? _atlas.MachiCardArtist : _atlas.Artist;
            float titleWidth = _atlas.HasMachiCard ? _atlas.MachiCardTitleWidth : _atlas.TitleWidth;
            float artistWidth = _atlas.HasMachiCard ? _atlas.MachiCardArtistWidth : _atlas.ArtistWidth;
            bool subtitle = artist.Length > 0;
            float titleFont = Fit(titleWidth, _boardHeight * (subtitle ? .4f : .5f) * scale);
            float artistFont = subtitle ? Fit(artistWidth, titleFont * .52f) : 0;
            float titleHeight = titleFont * 1.15f;
            float artistHeight = artistFont * 1.4f;
            float top = (_boardHeight - titleHeight - artistHeight) * .5f;
            PaintCentered(ref painter, title, titleWidth, top + titleHeight * .5f, titleFont, _steadyInk);
            if (subtitle)
                PaintCentered(ref painter, artist, artistWidth, top + titleHeight + artistHeight * .5f, artistFont, _cardArtistInk);
        }

        private void WriteLine(ref FoliaPainter painter, Span<FoliaInstance> output, int target, double position, float scale)
        {
            var line = _atlas.Lines[target];
            var timing = line.Source.Timing;
            var rows = _rows[target].AsSpan();
            var sweeps = _wordSweep[target];
            bool wordSynced = line.Source.WordSynced;
            float widest = 0;
            foreach (ref readonly Row row in rows)
                widest = Math.Max(widest, row.Width);
            float fill = VerticalFill(rows.Length) * scale;
            bool tidegate = SceneId == CyberpunkSceneId;
            if (tidegate)
                fill = Math.Min(fill, rows.Length == 1 ? .59f : .86f / (rows.Length * LineGap));
            float font = Fit(widest, _boardHeight * fill);
            float rowHeight = font * LineGap;
            float y = (_boardHeight - rowHeight * rows.Length) * .5f + rowHeight * .5f;
            foreach (ref readonly Row row in rows)
            {
                float x = (PanelWidth - row.Width * font) * .5f;
                for (int i = row.Start; i < row.End; i++)
                {
                    ref readonly var glyph = ref line.Glyphs[i];
                    float at = x + (glyph.Offset - row.Offset) * font;
                    bool accent = glyph.ActiveColor.HasValue;
                    Vector2 sweep = sweeps.Length == 0 ? Vector2.UnitY : sweeps[i];
                    float progress = -1, cue = 0;
                    if (wordSynced)
                    {
                        // A continuous word sweep already has a distinct ink interval
                        // for each letter. Other Tidegate glyphs use the atlas clock.
                        ref readonly var word = ref line.Source.Words[glyph.Word];
                        bool glyphClock = tidegate && sweep == Vector2.UnitY;
                        double start = glyphClock ? glyph.Start : word.Start;
                        double end = glyphClock ? glyph.End : word.End;
                        cue = Math.Clamp((float)((position - timing.WordEntrance(start)) / timing.Lookahead), 0, 1);
                        if (position >= start)
                            progress = Math.Clamp((float)((position - start) / Math.Max(.001, end - start)), 0, 1);
                    }
                    float size = font, center = y, alpha = 1, angle = 0;
                    if (tidegate)
                    {
                        ref readonly TidegatePhrase phrase = ref _phrases[target];
                        accent |= glyph.Word == phrase.FocusWord;
                        var pose = wordSynced
                            ? phrase.SampleSynced(position, progress, sweep, accent, rows.Length == 1)
                            : phrase.SampleLine(position, glyph.Index, rows.Length == 1);
                        size = font * pose.Scale;
                        at += (font - size) * glyph.Glyph.Advance * .5f + font * pose.X;
                        center += font * pose.Y;
                        alpha = pose.Opacity;
                        angle = pose.Angle;
                    }
                    float top = center - (glyph.Glyph.BearingY + glyph.Glyph.Height * .5f - glyph.Glyph.CanvasCenterY) * size;
                    if (!wordSynced)
                    {
                        painter.Glyph(glyph.Glyph, at, top, size, accent ? _steadyAccent : _steadyInk, alpha, angle);
                        continue;
                    }
                    Vector3 sung = accent ? _sungAccent : _sungInk;
                    Vector3 pending = Vector3.Lerp(_pendingInk, _pendingCueInk, cue);
                    Vector3 sweepInk = _sweepInk;
                    if (tidegate && accent)
                    {
                        pending = Vector3.Lerp(pending, sung, .38f + .22f * cue);
                        sweepInk = Vector3.Lerp(sung, Vector3.One, .27f);
                    }
                    int first = painter.Count;
                    painter.Glyph(glyph.Glyph, at, top, size, sung, alpha, angle);
                    if (painter.Count == first) continue;
                    // MachiPanelPS shades all three LED states under one MSDF coverage.
                    ref FoliaInstance instance = ref output[first];
                    instance.GlyphData.Y = 1;
                    instance.GlyphData.Z = FoliaTextAtlas.GlyphPaddingEm / glyph.Glyph.Width;
                    instance.Transform.Y = sweep.X;
                    instance.Transform.Z = sweep.Y;
                    instance.Effect = new(progress, pending.X, pending.Y, pending.Z);
                    instance.Shape = new(0, sweepInk.X, sweepInk.Y, sweepInk.Z);
                }
                y += rowHeight;
            }
        }

        private static Vector2[] PrepareWordSweep(FoliaPreparedLine line)
        {
            if (!line.Source.WordSynced) return [];
            const float Padding = FoliaTextAtlas.GlyphPaddingEm;
            var glyphs = line.Glyphs.AsSpan();
            Vector2[]? sweeps = null;
            for (int start = 0, end; start < glyphs.Length; start = end)
            {
                int word = glyphs[start].Word;
                end = start + 1;
                while (end < glyphs.Length && glyphs[end].Word == word)
                    end++;
                if (end - start < 2 || !FoliaWordSegmentation.UsesWordSweep(line.Source.Words[word].Text))
                    continue;

                float left = float.PositiveInfinity, right = float.NegativeInfinity;
                for (int i = start; i < end; i++)
                {
                    ref readonly var glyph = ref glyphs[i];
                    if (glyph.Glyph.Width <= 2 * Padding) continue;
                    float tileLeft = glyph.Offset + glyph.Glyph.BearingX;
                    left = Math.Min(left, tileLeft + Padding);
                    right = Math.Max(right, tileLeft + glyph.Glyph.Width - Padding);
                }
                if (right <= left) continue;
                if (sweeps == null)
                {
                    sweeps = new Vector2[glyphs.Length];
                    Array.Fill(sweeps, Vector2.UnitY);
                }
                float inverseWidth = 1 / (right - left);
                for (int i = start; i < end; i++)
                {
                    ref readonly var glyph = ref glyphs[i];
                    if (glyph.Glyph.Width <= 2 * Padding) continue;
                    float inkLeft = glyph.Offset + glyph.Glyph.BearingX + Padding;
                    sweeps[i] = new((inkLeft - left) * inverseWidth, (glyph.Glyph.Width - 2 * Padding) * inverseWidth);
                }
            }
            return sweeps ?? [];
        }

        private static Vector3 LinearInk(Vector3 color) => new(LinearInk(color.X), LinearInk(color.Y), LinearInk(color.Z));

        private static float LinearInk(float value) => value <= .04045f ? value / 12.92f : MathF.Pow((value + .055f) / 1.055f, 2.4f);

        private static Vector3 EncodeInk(Vector3 color) => new(EncodeInk(color.X), EncodeInk(color.Y), EncodeInk(color.Z));

        private static float EncodeInk(float value) => value <= .0031308f ? value * 12.92f : 1.055f * MathF.Pow(value, 1 / 2.4f) - .055f;

        private void WriteTranslation(ref FoliaPainter painter, Span<FoliaInstance> output, int target, float center, float scale = 1)
        {
            if (target < 0) return;
            var rows = _translationRows[target].AsSpan();
            if (rows.IsEmpty) return;
            var text = _atlas.Lines[target].Translation.AsSpan();
            float widest = 0;
            foreach (ref readonly Row row in rows)
                widest = Math.Max(widest, row.Width);
            float fill = Math.Min(VerticalFill(rows.Length) * scale, .94f / (rows.Length * LineGap));
            float font = Fit(widest, _translationHeight * fill, _translationWidth);
            float rowHeight = font * LineGap;
            float layoutCenter = _community ? _translationHeight * .5f : center;
            float y = layoutCenter - (rows.Length - 1) * rowHeight * .5f;
            int start = painter.Count;
            foreach (ref readonly Row row in rows)
            {
                float x = (PanelWidth - row.Width * font) * .5f - row.Offset * font;
                PaintText(ref painter, text[row.Start..row.End], x, y, font, _translationInk);
                y += rowHeight;
            }
            if (_community)
            {
                float stretch = TranslationUvHeight / _translationHeight;
                foreach (ref FoliaInstance glyph in output[start..painter.Count])
                {
                    glyph.Rect.Y = center + (glyph.Rect.Y - layoutCenter) * stretch;
                    glyph.Rect.W *= stretch;
                }
            }
            else
            {
                StretchBand(output[start..painter.Count], PanelWidth / _translationWidth);
            }
        }

        private void WriteTitleSign(ref FoliaPainter painter, Span<FoliaInstance> output)
        {
            var (aspect, ink) = SceneId switch
            {
                // The exporter maps the full text band to the usable width inside the side artwork.
                "konbini" => (4.55f / .44f, new Vector3(.012f, .017f, .022f)),
                "kowloon" => (2.95f / .46f, _lit),
                "station" => (2.00f * .92f / .52f, new Vector3(.29f, .67f, 1)),
                _ => (4.40f * .92f / .56f, new Vector3(.97f, .92f, .78f))
            };
            WriteStretchedMetadata(ref painter, output, _atlas.Title, _titleSignBounds.Width, 421.5f, aspect, ink, _titleSignBounds.Left);
        }

        private static void WriteStretchedMetadata(ref FoliaPainter painter, Span<FoliaInstance> output,
            ReadOnlySpan<FoliaPreparedGlyph> glyphs, float width, float centerY, float physicalAspect, Vector3 color, float left = 0)
        {
            if (glyphs.IsEmpty) return;
            // The normalized UV samples 38 rows of the band, regardless of the plaque's aspect.
            float stretch = PanelWidth / (38 * physicalAspect);
            float font = Math.Min(38 * .62f, PanelWidth * .86f / (.92f * stretch * Math.Max(1, width)));
            int start = painter.Count;
            PaintText(ref painter, glyphs, (PanelWidth - width * font) * .5f - left * font, centerY, font, color);
            StretchBand(output[start..painter.Count], stretch);
        }

        private static void StretchBand(Span<FoliaInstance> instances, float stretch)
        {
            const float Center = PanelWidth * .5f;
            foreach (ref FoliaInstance instance in instances)
            {
                instance.Rect.X = Center + (instance.Rect.X - Center) * stretch;
                instance.Rect.Z *= stretch;
            }
        }

        private void WriteArtistSign(ref FoliaPainter painter, Span<FoliaInstance> output)
        {
            ReadOnlySpan<FoliaPreparedGlyph> artist = _atlas.Artist;
            if (artist.IsEmpty) return;
            if (SceneId != "kowloon")
            {
                // Allow for the artwork at both ends of each plaque.
                var (aspect, ink) = SceneId switch
                {
                    "konbini" => (2.20f * .92f / .34f, new Vector3(.95f, .76f, .47f)),
                    "station" => ((2.30f - 3.36f * .34f) / .34f, new Vector3(.012f, .017f, .022f)),
                    _ => (3.40f * .92f / .44f, new Vector3(.94f, .78f, .48f))
                };
                WriteStretchedMetadata(ref painter, output, artist, _atlas.ArtistWidth,
                    SceneId == "cruise" ? 461.5f : 460, aspect, ink);
                return;
            }

            // The vertical blade maps 1024 atlas columns onto 1.72 m, and
            // only 38 rows onto .72 m. Compensate along the rotated height
            // of each glyph, keeping its own centre on the vertical baseline.
            const float stretch = PanelWidth / (38 * (1.72f / .72f));
            float advance = Math.Min(25 * stretch, .90f * PanelWidth / artist.Length);
            float font = Math.Min(22, advance / stretch);
            float x = (PanelWidth - advance * (artist.Length - 1)) * .5f;
            foreach (ref readonly FoliaPreparedGlyph glyph in artist)
            {
                int start = painter.Count;
                painter.GlyphCentered(glyph.Glyph, x, 460, font, new(.033f, .016f, .014f), 1, rotation: -MathF.PI / 2);
                if (painter.Count > start)
                {
                    ref Vector4 rect = ref output[start].Rect;
                    rect.X += (rect.X + rect.Z * .5f - x) * (stretch - 1);
                    rect.Y -= rect.W * (stretch - 1) * .5f;
                    rect.W *= stretch;
                }
                x += advance;
            }
        }

        private static void PaintCentered(ref FoliaPainter painter, ReadOnlySpan<FoliaPreparedGlyph> glyphs, float width,
            float center, float font, Vector3 color) =>
            PaintText(ref painter, glyphs, (PanelWidth - width * font) * .5f, center, font, color);

        private static void PaintText(ref FoliaPainter painter, ReadOnlySpan<FoliaPreparedGlyph> glyphs, float x,
            float center, float font, Vector3 color)
        {
            foreach (ref readonly FoliaPreparedGlyph glyph in glyphs)
            {
                float at = x + glyph.Offset * font;
                if (at < -160 || at > PanelWidth + 160) continue;
                float top = center - (glyph.Glyph.BearingY + glyph.Glyph.Height * .5f - glyph.Glyph.CanvasCenterY) * font;
                painter.Glyph(glyph.Glyph, at, top, font, color, 1);
            }
        }

        private static float Fit(float width, float limit, float panelWidth = PanelWidth) =>
            Math.Min(limit, panelWidth * (1 - 2 * BoardMargin) / Math.Max(1, width));

        private static float VerticalFill(int rows) => rows == 1 ? .56f : .86f / (Math.Max(1, rows) * LineGap);

        private Row[] LayoutMeasuredRows(ReadOnlySpan<FoliaPreparedGlyph> glyphs, float textWidth, Vector2 size,
            int maxRows, CancellationToken token, FoliaGlyph? space)
        {
            var rows = LayoutRows(glyphs, textWidth, size, maxRows, token, space);
            for (int i = 0; i < rows.Length; i++)
            {
                ref Row row = ref rows[i];
                // Bearing overhangs can extend beyond the advance of the first and last glyphs.
                var bounds = FoliaTextBounds.Measure(glyphs[row.Start..row.End]);
                row = row with { Offset = bounds.Left, Width = bounds.Width };
            }
            return rows;
        }

        private Row[] LayoutRows(ReadOnlySpan<FoliaPreparedGlyph> glyphs, float textWidth, Vector2 size,
            int maxRows, CancellationToken token, FoliaGlyph? space = null)
        {
            if (glyphs.IsEmpty) return [];
            Span<Row> best = stackalloc Row[3];
            Span<Row> candidate = stackalloc Row[3];
            float score = 0;
            int chosen = 1;
            for (int count = 1; count <= maxRows && count <= glyphs.Length; count++)
            {
                int first = 0;
                for (int row = 0; row < count; row++)
                {
                    int end = row == count - 1 ? glyphs.Length :
                        FindBreak(glyphs, first, glyphs.Length - (count - row - 1), textWidth * (row + 1) / count, token, space);
                    int left = first, right = end;
                    if (space is { } blank)
                    {
                        while (left + 1 < right && glyphs[left].Glyph == blank) left++;
                        while (left + 1 < right && glyphs[right - 1].Glyph == blank) right--;
                    }
                    float width = glyphs[right - 1].Offset + glyphs[right - 1].Glyph.Advance - glyphs[left].Offset;
                    candidate[row] = new(left, right, glyphs[left].Offset, width);
                    first = end;
                }
                float widest = 0;
                foreach (ref readonly Row row in candidate[..count])
                    widest = Math.Max(widest, row.Width);
                float nextScore = Fit(widest, size.Y * VerticalFill(count), size.X) * (count is 1 ? 1 : count is 2 ? .94f : .84f);
                if (nextScore <= score) continue;
                candidate[..count].CopyTo(best);
                score = nextScore;
                chosen = count;
            }
            return best[..chosen].ToArray();
        }

        private int FindBreak(ReadOnlySpan<FoliaPreparedGlyph> glyphs, int start, int maximum, float target,
            CancellationToken token, FoliaGlyph? space)
        {
            int selected = start + 1;
            float best = float.PositiveInfinity;
            for (int i = selected; i <= maximum; i++)
            {
                if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                bool gap = space is { } blank && (glyphs[i - 1].Glyph == blank || glyphs[i].Glyph == blank);
                bool wordBreak = glyphs[i - 1].Word != glyphs[i].Word || gap;
                float penalty = wordBreak ? 0 : .8f;
                // Timed syllables can split a single word. Prefer a nearby space
                // on author-sized panels while still fitting unspaced scripts.
                if (_community && !gap) penalty += 2;
                float error = MathF.Abs(target - glyphs[i].Offset) + penalty;
                if (error >= best) continue;
                best = error;
                selected = i;
            }
            return selected;
        }

        private static bool IsLyric(FoliaLine line) => !string.IsNullOrWhiteSpace(line.Text) && line.Text is not ("♪" or "♫" or "···");

        private void WriteStationPylon(ref FoliaPainter painter, int target, double position)
        {
            Span<int> digits = stackalloc int[5];
            WritePylonClock(digits, position);
            WritePylonRow(ref painter, digits, 0);
            WritePylonClock(digits, _duration);
            WritePylonRow(ref painter, digits, 1);
            int index = Math.Min(999, target + 1);
            digits[0] = index >= 100 ? index / 100 : target < 0 ? -1 : -2;
            digits[1] = index >= 10 ? index / 10 % 10 : target < 0 ? -1 : -2;
            digits[2] = target < 0 ? -1 : index % 10;
            WritePylonRow(ref painter, digits[..3], 2);
        }

        private static void WritePylonClock(Span<int> digits, double value)
        {
            int seconds = (int)Math.Clamp(value, 0, 5999);
            digits[0] = seconds / 600;
            digits[1] = seconds / 60 % 10;
            digits[2] = -3;
            digits[3] = seconds % 60 / 10;
            digits[4] = seconds % 10;
        }

        private static void WritePylonRow(ref FoliaPainter painter, scoped ReadOnlySpan<int> digits, int row)
        {
            const float DigitWidth = PanelWidth * .135f;
            const float Gap = DigitWidth * .32f;
            const float Half = DigitWidth * .5f;
            const float DigitHeight = 7.6f;
            const float ThicknessX = DigitWidth * .19f;
            const float ThicknessY = .55f;
            Vector3 on = new(.98f, .11f, .035f);
            Vector3 off = new(.027f, .029f, .037f);
            float width = 0;
            for (int i = 0; i < digits.Length; i++)
            {
                if (i > 0 && digits[i] != -3 && digits[i - 1] != -3) width += Gap;
                width += digits[i] == -3 ? Half : DigitWidth;
            }
            float x = PanelWidth * .9f - width;
            float y = 481 + 78 * (.37f + row * .2f + .07f);
            for (int i = 0; i < digits.Length; i++)
            {
                int digit = digits[i];
                if (i > 0 && digit != -3 && digits[i - 1] != -3) x += Gap;
                if (digit == -3)
                {
                    const float dotWidth = ThicknessX * .95f;
                    float dotX = x + .5f * (Half - dotWidth);
                    painter.Shape(3, dotX, y + DigitHeight * .28f, dotWidth, ThicknessY * 1.35f, on, 1);
                    painter.Shape(3, dotX, y + DigitHeight * .68f, dotWidth, ThicknessY * 1.35f, on, 1);
                    x += Half;
                    continue;
                }
                int mask = digit switch { 0 => 0x3f, 1 => 0x06, 2 => 0x5b, 3 => 0x4f, 4 => 0x66, 5 => 0x6d,
                    6 => 0x7d, 7 => 0x07, 8 => 0x7f, 9 => 0x6f, -1 => 0x40, _ => 0 };
                float right = x + DigitWidth - ThicknessX;
                float inside = DigitWidth - 1.4f * ThicknessX;
                float middle = y + DigitHeight * .5f;
                float sideHeight = DigitHeight * .5f - ThicknessY * .85f;
                painter.Shape(3, x + ThicknessX * .7f, y, inside, ThicknessY, (mask & 0x01) != 0 ? on : off, 1);
                painter.Shape(3, right, y + ThicknessY * .65f, ThicknessX, sideHeight, (mask & 0x02) != 0 ? on : off, 1);
                painter.Shape(3, right, middle + ThicknessY * .65f, ThicknessX, sideHeight, (mask & 0x04) != 0 ? on : off, 1);
                painter.Shape(3, x + ThicknessX * .7f, y + DigitHeight, inside, ThicknessY, (mask & 0x08) != 0 ? on : off, 1);
                painter.Shape(3, x, middle + ThicknessY * .65f, ThicknessX, sideHeight, (mask & 0x10) != 0 ? on : off, 1);
                painter.Shape(3, x, y + ThicknessY * .65f, ThicknessX, sideHeight, (mask & 0x20) != 0 ? on : off, 1);
                painter.Shape(3, x + ThicknessX * .7f, middle, inside, ThicknessY, (mask & 0x40) != 0 ? on : off, 1);
                x += DigitWidth;
            }
        }
    }

    internal static Plan Prepare(FoliaTextAtlas atlas, FoliaSong song, string sceneId,
        CancellationToken token = default, RayscapeManifest? manifest = null) =>
        new(atlas, song, sceneId, token, manifest);

    private static double BoardEnd(FoliaLine line) => line.Words.Length == 0 ?
        line.Timing.RenderEnd : Math.Max(line.Start + .067, line.Words[^1].End);
}
