#include "FoliaScriptInternal.h"

void FoliaFreeSongSnapshot(FoliaScriptSession *s)
{
    free(s->song.text);
    free(s->song.lines);
    free(s->song.words);
    free(s->song.glyphs);
    free(s->song.metrics);
    free(s->song.graphemes);
    free(s->song.palette);
    free(s->song.parameters);
    memset(&s->song, 0, sizeof(s->song));

    free(s->italicRequests);
    s->italicRequests = NULL;
    s->italicRequestCount = 0;
    s->italicRequestCapacity = 0;
    free(s->italicSeenBitmap);
    s->italicSeenBitmap = NULL;
    s->italicSeenBytes = 0;
}

static bool CopyArray(void **dst, const void *src, uint32_t count, size_t elemSize)
{
    if (count == 0) {
        *dst = NULL;
        return true;
    }
    if (!src) return false;
    if ((size_t)count > SIZE_MAX / elemSize) return false;
    size_t bytes = (size_t)count * elemSize;
    void *mem = malloc(bytes);
    if (!mem) return false;
    memcpy(mem, src, bytes);
    *dst = mem;
    return true;
}

bool FoliaCopySongSnapshot(FoliaScriptSession *s, const FoliaScriptSongData *src)
{
    if (src->lineCount > FOLIA_MAX_LINES
        || src->wordCount > FOLIA_MAX_WORDS
        || src->glyphCount > FOLIA_MAX_GLYPHS
        || src->metricCount > FOLIA_MAX_METRICS
        || src->graphemeCount > FOLIA_MAX_GRAPHEMES
        || src->textLength > FOLIA_MAX_TEXT_UNITS
        || src->parameterCount > FOLIA_MAX_PARAMETERS)
        return false;

    if (!FoliaRangeValid(src->title.offset, src->title.length, src->textLength)
        || !FoliaRangeValid(src->artist.offset, src->artist.length, src->textLength))
        return false;

    FoliaFreeSongSnapshot(s);

    s->song.duration = src->duration;
    s->song.title = src->title;
    s->song.artist = src->artist;
    s->song.textLength = src->textLength;
    s->song.lineCount = src->lineCount;
    s->song.wordCount = src->wordCount;
    s->song.glyphCount = src->glyphCount;
    s->song.metricCount = src->metricCount;
    s->song.graphemeCount = src->graphemeCount;
    s->song.paletteCount = src->paletteCount > 10 ? 10 : src->paletteCount;
    s->song.parameterCount = src->parameterCount;
    s->song.widthDip = src->widthDip;
    s->song.heightDip = src->heightDip;
    s->song.fontScale = src->fontScale;
    s->song.bottomInsetDip = src->bottomInsetDip;
    s->song.planWidth = src->planWidth;
    s->song.planFontScale = src->planFontScale;

    if (!CopyArray((void **)&s->song.text, src->text, src->textLength, sizeof(uint16_t))
        || !CopyArray((void **)&s->song.lines, src->lines, src->lineCount, sizeof(FoliaScriptLine))
        || !CopyArray((void **)&s->song.words, src->words, src->wordCount, sizeof(FoliaScriptWord))
        || !CopyArray((void **)&s->song.glyphs, src->glyphs, src->glyphCount, sizeof(FoliaScriptGlyph))
        || !CopyArray((void **)&s->song.metrics, src->metrics, src->metricCount, sizeof(FoliaScriptMetric))
        || !CopyArray((void **)&s->song.graphemes, src->graphemes, src->graphemeCount, sizeof(FoliaScriptGrapheme))
        || !CopyArray((void **)&s->song.palette, src->palette, s->song.paletteCount, sizeof(FoliaFloat4))
        || !CopyArray((void **)&s->song.parameters, src->parameters, src->parameterCount, sizeof(FoliaFloat4))) {
        FoliaFreeSongSnapshot(s);
        return false;
    }

    for (uint32_t i = 0; i < s->song.lineCount; ++i) {
        const FoliaScriptLine *l = &s->song.lines[i];
        if (!FoliaRangeValid(l->text.offset, l->text.length, s->song.textLength)
            || !FoliaRangeValid(l->translation.offset, l->translation.length, s->song.textLength)
            || !FoliaRangeValid(l->words.first, l->words.count, s->song.wordCount)
            || !FoliaRangeValid(l->glyphs.first, l->glyphs.count, s->song.glyphCount)
            || !FoliaRangeValid(l->translationGlyphs.first, l->translationGlyphs.count, s->song.glyphCount)
            || !FoliaRangeValid(l->graphemes.first, l->graphemes.count, s->song.graphemeCount)) {
            FoliaFreeSongSnapshot(s);
            return false;
        }
    }

    for (uint32_t i = 0; i < s->song.wordCount; ++i) {
        const FoliaScriptWord *w = &s->song.words[i];
        if (!FoliaRangeValid(w->text.offset, w->text.length, s->song.textLength)
            || !FoliaRangeValid(w->glyphs.first, w->glyphs.count, s->song.glyphCount)) {
            FoliaFreeSongSnapshot(s);
            return false;
        }
    }

    for (uint32_t i = 0; i < s->song.glyphCount; ++i) {
        const FoliaScriptGlyph *g = &s->song.glyphs[i];
        if (!FoliaRangeValid(g->text.offset, g->text.length, s->song.textLength)
            || g->normalMetric >= s->song.metricCount
            || (g->italicMetric != FOLIA_INVALID_INDEX && g->italicMetric >= s->song.metricCount)) {
            FoliaFreeSongSnapshot(s);
            return false;
        }
    }

    s->paletteCount = s->song.paletteCount;
    for (uint32_t i = 0; i < s->paletteCount; ++i)
        s->palette[i] = s->song.palette[i];

    if (s->song.glyphCount > 0) {
        uint32_t bytes = (s->song.glyphCount + 7u) / 8u;
        s->italicSeenBitmap = (uint8_t *)calloc(bytes, 1);
        if (!s->italicSeenBitmap) {
            FoliaFreeSongSnapshot(s);
            return false;
        }
        s->italicSeenBytes = bytes;
    }

    return true;
}

bool FoliaBindFinalSongMetrics(FoliaScriptSession *s, const FoliaScriptSongData *src)
{
    if (src->glyphCount != s->song.glyphCount || src->lineCount != s->song.lineCount)
        return false;
    if (src->metricCount > FOLIA_MAX_METRICS)
        return false;

    FoliaScriptMetric *newMetrics = NULL;
    if (!CopyArray((void **)&newMetrics, src->metrics, src->metricCount, sizeof(FoliaScriptMetric)))
        return false;

    /* Validate all new indices before mutating snapshot */
    for (uint32_t i = 0; i < src->glyphCount; ++i) {
        if (src->glyphs[i].normalMetric >= src->metricCount) {
            free(newMetrics);
            return false;
        }
        if (src->glyphs[i].italicMetric != FOLIA_INVALID_INDEX && src->glyphs[i].italicMetric >= src->metricCount) {
            free(newMetrics);
            return false;
        }
    }

    free(s->song.metrics);
    s->song.metrics = newMetrics;
    s->song.metricCount = src->metricCount;

    for (uint32_t i = 0; i < src->glyphCount; ++i) {
        s->song.glyphs[i].normalMetric = src->glyphs[i].normalMetric;
        s->song.glyphs[i].italicMetric = src->glyphs[i].italicMetric;
        s->song.glyphs[i].flags = src->glyphs[i].flags;
    }

    for (uint32_t i = 0; i < src->graphemeCount && i < s->song.graphemeCount; ++i) {
        s->song.graphemes[i].normalMetric = src->graphemes[i].normalMetric;
    }

    return true;
}

bool FoliaAddItalicRequest(FoliaScriptSession *s, uint32_t glyphIndex)
{
    if (glyphIndex >= s->song.glyphCount) return false;
    if (!s->italicSeenBitmap) return false;
    uint32_t byteIdx = glyphIndex >> 3;
    uint8_t bit = (uint8_t)(1u << (glyphIndex & 7u));
    if (byteIdx >= s->italicSeenBytes) return false;
    if (s->italicSeenBitmap[byteIdx] & bit) return true;

    if (s->italicRequestCount >= s->italicRequestCapacity) {
        uint32_t nextCap = s->italicRequestCapacity == 0 ? 64u : s->italicRequestCapacity * 2u;
        if (nextCap > FOLIA_MAX_GLYPHS) nextCap = FOLIA_MAX_GLYPHS;
        if (s->italicRequestCount >= nextCap) return false;
        uint32_t *grown = (uint32_t *)realloc(s->italicRequests, (size_t)nextCap * sizeof(uint32_t));
        if (!grown) return false;
        s->italicRequests = grown;
        s->italicRequestCapacity = nextCap;
    }
    s->italicSeenBitmap[byteIdx] |= bit;
    s->italicRequests[s->italicRequestCount++] = glyphIndex;
    return true;
}

static JSValue MakeStringFromRef(JSContext *ctx, const FoliaSongSnapshot *song, FoliaStringRef ref)
{
    if (ref.length == 0 || !song->text) return JS_NewStringLen(ctx, "", 0);
    return JS_NewStringUTF16(ctx, song->text + ref.offset, ref.length);
}

static JSValue MakeMetricJsObject(JSContext *ctx, const FoliaScriptMetric *m)
{
    JSValue obj = JS_NewObject(ctx);
    if (JS_IsException(obj)) return obj;
    FoliaDefineReadOnly(ctx, obj, "advance", JS_NewFloat64(ctx, m->advance));
    FoliaDefineReadOnly(ctx, obj, "planAdvance", JS_NewFloat64(ctx, m->planAdvance));
    FoliaDefineReadOnly(ctx, obj, "width", JS_NewFloat64(ctx, m->width));
    FoliaDefineReadOnly(ctx, obj, "height", JS_NewFloat64(ctx, m->height));
    FoliaDefineReadOnly(ctx, obj, "bearingX", JS_NewFloat64(ctx, m->bearingX));
    FoliaDefineReadOnly(ctx, obj, "bearingY", JS_NewFloat64(ctx, m->bearingY));
    FoliaDefineReadOnly(ctx, obj, "canvasCenterY", JS_NewFloat64(ctx, m->canvasCenterY));
    FoliaDefineReadOnly(ctx, obj, "lineHeight", JS_NewFloat64(ctx, m->lineHeight));
    FoliaDefineReadOnly(ctx, obj, "alphabeticBaseline", JS_NewFloat64(ctx, m->alphabeticBaseline));
    JS_PreventExtensions(ctx, obj);
    return obj;
}

static JSValue JsSongParam(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    uint32_t slot = 0;
    int32_t component = 0;
    if (argc < 1 || !FoliaStrictUInt32(ctx, argv[0], &slot)) return JS_EXCEPTION;
    if (argc >= 2 && !JS_IsUndefined(argv[1]) && !FoliaStrictInt32(ctx, argv[1], &component)) return JS_EXCEPTION;
    if (slot >= s->song.parameterCount || !s->song.parameters) return JS_NewFloat64(ctx, 0.0);
    FoliaFloat4 p = s->song.parameters[slot];
    switch (component) {
        case 0: return JS_NewFloat64(ctx, p.x);
        case 1: return JS_NewFloat64(ctx, p.y);
        case 2: return JS_NewFloat64(ctx, p.z);
        case 3: return JS_NewFloat64(ctx, p.w);
        default: return JS_NewFloat64(ctx, 0.0);
    }
}

static JSValue JsSongPalette(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    uint32_t idx = 0;
    int32_t comp = 0;
    if (argc < 2 || !FoliaStrictUInt32(ctx, argv[0], &idx) || !FoliaStrictInt32(ctx, argv[1], &comp))
        return JS_EXCEPTION;
    if (s->paletteCount == 0) return JS_NewFloat64(ctx, 0.0);
    FoliaFloat4 c = s->palette[idx % s->paletteCount];
    switch (comp) {
        case 0: return JS_NewFloat64(ctx, c.x);
        case 1: return JS_NewFloat64(ctx, c.y);
        case 2: return JS_NewFloat64(ctx, c.z);
        case 3: return JS_NewFloat64(ctx, c.w);
        default: return JS_NewFloat64(ctx, 0.0);
    }
}

JSValue FoliaBuildSongJsObject(FoliaScriptSession *s)
{
    JSContext *ctx = s->ctx;
    const FoliaSongSnapshot *song = &s->song;

    JSValue root = JS_NewObject(ctx);
    if (JS_IsException(root)) return root;

    FoliaDefineReadOnly(ctx, root, "duration", JS_NewFloat64(ctx, song->duration));
    FoliaDefineReadOnly(ctx, root, "title", MakeStringFromRef(ctx, song, song->title));
    FoliaDefineReadOnly(ctx, root, "artist", MakeStringFromRef(ctx, song, song->artist));
    FoliaDefineReadOnly(ctx, root, "width", JS_NewFloat64(ctx, song->widthDip));
    FoliaDefineReadOnly(ctx, root, "height", JS_NewFloat64(ctx, song->heightDip));
    FoliaDefineReadOnly(ctx, root, "scale", JS_NewFloat64(ctx, song->fontScale));
    FoliaDefineReadOnly(ctx, root, "bottomInset", JS_NewFloat64(ctx, song->bottomInsetDip));
    FoliaDefineReadOnly(ctx, root, "planWidth", JS_NewFloat64(ctx, song->planWidth));
    FoliaDefineReadOnly(ctx, root, "planFontScale", JS_NewFloat64(ctx, song->planFontScale));
    FoliaDefineMethod(ctx, root, "param", JsSongParam, 2);
    FoliaDefineMethod(ctx, root, "palette", JsSongPalette, 2);

    JSValue linesArr = JS_NewArray(ctx);
    for (uint32_t i = 0; i < song->lineCount; ++i) {
        const FoliaScriptLine *l = &song->lines[i];
        JSValue lo = JS_NewObject(ctx);
        FoliaDefineReadOnly(ctx, lo, "index", JS_NewUint32(ctx, i));
        FoliaDefineReadOnly(ctx, lo, "start", JS_NewFloat64(ctx, l->start));
        FoliaDefineReadOnly(ctx, lo, "end", JS_NewFloat64(ctx, l->end));
        FoliaDefineReadOnly(ctx, lo, "renderEnd", JS_NewFloat64(ctx, l->renderEnd));
        FoliaDefineReadOnly(ctx, lo, "text", MakeStringFromRef(ctx, song, l->text));
        FoliaDefineReadOnly(ctx, lo, "translation", MakeStringFromRef(ctx, song, l->translation));
        FoliaDefineReadOnly(ctx, lo, "firstWord", JS_NewUint32(ctx, l->words.first));
        FoliaDefineReadOnly(ctx, lo, "wordCount", JS_NewUint32(ctx, l->words.count));
        FoliaDefineReadOnly(ctx, lo, "firstGlyph", JS_NewUint32(ctx, l->glyphs.first));
        FoliaDefineReadOnly(ctx, lo, "glyphCount", JS_NewUint32(ctx, l->glyphs.count));
        FoliaDefineReadOnly(ctx, lo, "firstTranslationGlyph", JS_NewUint32(ctx, l->translationGlyphs.first));
        FoliaDefineReadOnly(ctx, lo, "translationGlyphCount", JS_NewUint32(ctx, l->translationGlyphs.count));
        FoliaDefineReadOnly(ctx, lo, "firstGrapheme", JS_NewUint32(ctx, l->graphemes.first));
        FoliaDefineReadOnly(ctx, lo, "graphemeCount", JS_NewUint32(ctx, l->graphemes.count));
        FoliaDefineReadOnly(ctx, lo, "enter", JS_NewFloat64(ctx, l->enter));
        FoliaDefineReadOnly(ctx, lo, "exit", JS_NewFloat64(ctx, l->exit));
        FoliaDefineReadOnly(ctx, lo, "hold", JS_NewFloat64(ctx, l->hold));
        FoliaDefineReadOnly(ctx, lo, "width", JS_NewFloat64(ctx, l->width));
        FoliaDefineReadOnly(ctx, lo, "translationWidth", JS_NewFloat64(ctx, l->translationWidth));
        FoliaDefineReadOnly(ctx, lo, "timingMode", JS_NewUint32(ctx, l->timingMode));
        FoliaDefineReadOnly(ctx, lo, "wordSynced", JS_NewBool(ctx, (l->flags & FOLIA_LINE_WORD_SYNCED) != 0));
        FoliaDefineReadOnly(ctx, lo, "isChorus", JS_NewBool(ctx, (l->flags & FOLIA_LINE_IS_CHORUS) != 0));
        JS_PreventExtensions(ctx, lo);
        JS_SetPropertyUint32(ctx, linesArr, i, lo);
    }
    FoliaDefineReadOnly(ctx, root, "lines", linesArr);

    JSValue wordsArr = JS_NewArray(ctx);
    for (uint32_t i = 0; i < song->wordCount; ++i) {
        const FoliaScriptWord *w = &song->words[i];
        JSValue wo = JS_NewObject(ctx);
        FoliaDefineReadOnly(ctx, wo, "index", JS_NewUint32(ctx, i));
        FoliaDefineReadOnly(ctx, wo, "start", JS_NewFloat64(ctx, w->start));
        FoliaDefineReadOnly(ctx, wo, "end", JS_NewFloat64(ctx, w->end));
        FoliaDefineReadOnly(ctx, wo, "text", MakeStringFromRef(ctx, song, w->text));
        FoliaDefineReadOnly(ctx, wo, "firstGlyph", JS_NewUint32(ctx, w->glyphs.first));
        FoliaDefineReadOnly(ctx, wo, "glyphCount", JS_NewUint32(ctx, w->glyphs.count));
        JS_PreventExtensions(ctx, wo);
        JS_SetPropertyUint32(ctx, wordsArr, i, wo);
    }
    FoliaDefineReadOnly(ctx, root, "words", wordsArr);

    JSValue glyphsArr = JS_NewArray(ctx);
    for (uint32_t i = 0; i < song->glyphCount; ++i) {
        const FoliaScriptGlyph *g = &song->glyphs[i];
        JSValue go = JS_NewObject(ctx);
        FoliaDefineReadOnly(ctx, go, "index", JS_NewUint32(ctx, i));
        FoliaDefineReadOnly(ctx, go, "text", MakeStringFromRef(ctx, song, g->text));
        FoliaDefineReadOnly(ctx, go, "wordIndex", JS_NewUint32(ctx, g->wordIndex));
        FoliaDefineReadOnly(ctx, go, "indexInLine", JS_NewUint32(ctx, g->indexInLine));
        FoliaDefineReadOnly(ctx, go, "start", JS_NewFloat64(ctx, g->start));
        FoliaDefineReadOnly(ctx, go, "end", JS_NewFloat64(ctx, g->end));
        FoliaDefineReadOnly(ctx, go, "offset", JS_NewFloat64(ctx, g->offset));
        FoliaDefineReadOnly(ctx, go, "normal", MakeMetricJsObject(ctx, &song->metrics[g->normalMetric]));
        uint32_t itIdx = g->italicMetric != FOLIA_INVALID_INDEX ? g->italicMetric : g->normalMetric;
        FoliaDefineReadOnly(ctx, go, "italic", MakeMetricJsObject(ctx, &song->metrics[itIdx]));
        FoliaDefineReadOnly(ctx, go, "hasItalic", JS_NewBool(ctx, (g->flags & FOLIA_GLYPH_HAS_REAL_ITALIC) != 0));
        bool hasCol = (g->flags & FOLIA_GLYPH_HAS_ACTIVE_COLOR) != 0;
        FoliaDefineReadOnly(ctx, go, "hasActiveColor", JS_NewBool(ctx, hasCol));
        FoliaDefineReadOnly(ctx, go, "activeR", JS_NewFloat64(ctx, g->activeR));
        FoliaDefineReadOnly(ctx, go, "activeG", JS_NewFloat64(ctx, g->activeG));
        FoliaDefineReadOnly(ctx, go, "activeB", JS_NewFloat64(ctx, g->activeB));
        JS_PreventExtensions(ctx, go);
        JS_SetPropertyUint32(ctx, glyphsArr, i, go);
    }
    FoliaDefineReadOnly(ctx, root, "glyphs", glyphsArr);

    JSValue graphArr = JS_NewArray(ctx);
    for (uint32_t i = 0; i < song->graphemeCount; ++i) {
        const FoliaScriptGrapheme *gr = &song->graphemes[i];
        JSValue gro = JS_NewObject(ctx);
        FoliaDefineReadOnly(ctx, gro, "utf16Start", JS_NewUint32(ctx, gr->utf16Start));
        FoliaDefineReadOnly(ctx, gro, "utf16Length", JS_NewUint32(ctx, gr->utf16Length));
        uint32_t mi = gr->normalMetric;
        double adv = mi < song->metricCount ? song->metrics[mi].planAdvance : 0.6;
        FoliaDefineReadOnly(ctx, gro, "planAdvance", JS_NewFloat64(ctx, adv));
        JS_PreventExtensions(ctx, gro);
        JS_SetPropertyUint32(ctx, graphArr, i, gro);
    }
    FoliaDefineReadOnly(ctx, root, "graphemes", graphArr);

    JS_PreventExtensions(ctx, root);
    return root;
}

/* --- Prepare API --- */

static bool CheckPrepareActive(JSContext *ctx, FoliaScriptSession *s)
{
    if (!s || !s->inPrepare) {
        JS_ThrowTypeError(ctx, "Prepare API can only be used during onPrepare.");
        return false;
    }
    return true;
}

static JSValue JsApiRequestItalic(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPrepareActive(ctx, s)) return JS_EXCEPTION;
    if ((s->config.capabilityFlags & FOLIA_CAP_ITALIC_GLYPHS) == 0)
        return JS_ThrowTypeError(ctx, "requestItalic() requires capabilities.needsItalicGlyphs = true.");
    uint32_t glyphIndex = 0;
    if (argc < 1 || !FoliaStrictUInt32(ctx, argv[0], &glyphIndex)) return JS_EXCEPTION;
    if (!FoliaAddItalicRequest(s, glyphIndex))
        return JS_ThrowRangeError(ctx, "requestItalic() index out of range.");
    return JS_UNDEFINED;
}

static JSValue JsApiGraphemeOffsets(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPrepareActive(ctx, s)) return JS_EXCEPTION;
    if (argc < 1 || !JS_IsString(argv[0]))
        return JS_ThrowTypeError(ctx, "graphemeOffsets() expects a string.");
    if (!s->config.callbacks.segmentText)
        return JS_ThrowInternalError(ctx, "Text segmentation callback unavailable.");

    size_t len = 0;
    const uint16_t *u16 = JS_ToCStringLenUTF16(ctx, &len, argv[0]);
    if (!u16) return JS_EXCEPTION;
    if (len == 0) {
        JS_FreeCStringUTF16(ctx, u16);
        return JS_NewArray(ctx);
    }
    int32_t cap = (int32_t)(len + 1);
    int32_t *offsets = (int32_t *)malloc((size_t)cap * sizeof(int32_t));
    if (!offsets) {
        JS_FreeCStringUTF16(ctx, u16);
        return JS_ThrowOutOfMemory(ctx);
    }
    int32_t count = s->config.callbacks.segmentText(u16, (int32_t)len, offsets, cap);
    JS_FreeCStringUTF16(ctx, u16);
    if (count < 0) {
        free(offsets);
        return JS_ThrowInternalError(ctx, "Text segmentation failed.");
    }
    JSValue arr = JS_NewArray(ctx);
    for (int32_t i = 0; i < count; ++i)
        JS_SetPropertyUint32(ctx, arr, (uint32_t)i, JS_NewInt32(ctx, offsets[i]));
    free(offsets);
    return arr;
}

static JSValue JsApiPlanFloat(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPrepareActive(ctx, s)) return JS_EXCEPTION;
    double v = 0.0;
    if (argc < 1 || !FoliaStrictDouble(ctx, argv[0], &v)) return JS_EXCEPTION;
    float f = (float)v;
    if (s->config.callbacks.planFromSingle)
        return JS_NewFloat64(ctx, s->config.callbacks.planFromSingle(f));
    return JS_NewFloat64(ctx, (double)f);
}

static JSValue JsApiPlanToSingle(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPrepareActive(ctx, s)) return JS_EXCEPTION;
    double v = 0.0;
    if (argc < 1 || !FoliaStrictDouble(ctx, argv[0], &v)) return JS_EXCEPTION;
    if (s->config.callbacks.planToSingle)
        return JS_NewFloat64(ctx, (double)s->config.callbacks.planToSingle(v));
    return JS_NewFloat64(ctx, (double)(float)v);
}

static JSValue JsApiClassifyCodeUnit(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPrepareActive(ctx, s)) return JS_EXCEPTION;
    uint32_t cu = 0;
    if (argc < 1 || !FoliaStrictUInt32(ctx, argv[0], &cu)) return JS_EXCEPTION;
    if (cu > 0xFFFFu) cu = 0;
    if (!s->config.callbacks.classifyCodeUnit) return JS_NewUint32(ctx, 0);
    return JS_NewUint32(ctx, s->config.callbacks.classifyCodeUnit((uint16_t)cu));
}

static bool IsFoliaWhitespace(uint16_t c)
{
    return (c >= 0x0009 && c <= 0x000D)
        || c == 0x0020 || c == 0x00A0 || c == 0x1680
        || (c >= 0x2000 && c <= 0x200A)
        || c == 0x2028 || c == 0x2029 || c == 0x202F || c == 0x205F
        || c == 0x3000 || c == 0xFEFF;
}

static JSValue JsApiIsWhitespace(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPrepareActive(ctx, s)) return JS_EXCEPTION;
    uint32_t cu = 0;
    if (argc < 1 || !FoliaStrictUInt32(ctx, argv[0], &cu)) return JS_EXCEPTION;
    return JS_NewBool(ctx, cu <= 0xFFFFu && IsFoliaWhitespace((uint16_t)cu));
}

static JSValue JsApiIsWordStart(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPrepareActive(ctx, s)) return JS_EXCEPTION;
    uint32_t cu = 0;
    if (argc < 1 || !FoliaStrictUInt32(ctx, argv[0], &cu)) return JS_EXCEPTION;
    if (cu > 0xFFFFu || !s->config.callbacks.classifyCodeUnit) return JS_NewBool(ctx, false);
    uint32_t flags = s->config.callbacks.classifyCodeUnit((uint16_t)cu);
    return JS_NewBool(ctx, (flags & FOLIA_CHAR_WORD_START) != 0);
}

static JSValue JsApiUnicodeCategory(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPrepareActive(ctx, s)) return JS_EXCEPTION;
    uint32_t cu = 0;
    if (argc < 1 || !FoliaStrictUInt32(ctx, argv[0], &cu)) return JS_EXCEPTION;
    if (cu > 0xFFFFu || !s->config.callbacks.classifyCodeUnit) return JS_NewUint32(ctx, 0);
    uint32_t flags = s->config.callbacks.classifyCodeUnit((uint16_t)cu);
    return JS_NewUint32(ctx, (flags >> FOLIA_CHAR_CATEGORY_SHIFT) & FOLIA_CHAR_CATEGORY_MASK);
}

JSValue FoliaBuildPrepareApiJsObject(FoliaScriptSession *s)
{
    JSContext *ctx = s->ctx;
    JSValue api = JS_NewObject(ctx);
    if (JS_IsException(api)) return api;
    FoliaDefineReadOnly(ctx, api, "math", JS_DupValue(ctx, s->mathObj));
    FoliaDefineMethod(ctx, api, "requestItalic", JsApiRequestItalic, 1);
    FoliaDefineMethod(ctx, api, "graphemeOffsets", JsApiGraphemeOffsets, 1);
    FoliaDefineMethod(ctx, api, "planFloat", JsApiPlanFloat, 1);
    FoliaDefineMethod(ctx, api, "planToSingle", JsApiPlanToSingle, 1);
    FoliaDefineMethod(ctx, api, "classifyCodeUnit", JsApiClassifyCodeUnit, 1);
    FoliaDefineMethod(ctx, api, "isWhitespace", JsApiIsWhitespace, 1);
    FoliaDefineMethod(ctx, api, "isWordStart", JsApiIsWordStart, 1);
    FoliaDefineMethod(ctx, api, "unicodeCategory", JsApiUnicodeCategory, 1);
    JS_PreventExtensions(ctx, api);
    return api;
}

void FoliaInvalidatePrepareApi(FoliaScriptSession *s, JSValue apiObj)
{
    (void)s;
    (void)apiObj;
    /* Runtime flag s->inPrepare = false already blocks every Prepare API call cleanly. */
}

/* --- Frame object (reused zero-alloc every frame) --- */

static JSValue JsFrameGetProp(JSContext *ctx, JSValueConst this_val, int magic)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!s || !s->inFrame || !s->activeFrame)
        return JS_ThrowTypeError(ctx, "Frame object can only be read during onFrame.");
    const FoliaScriptFrameInput *f = s->activeFrame;
    switch (magic) {
        case 0: return JS_NewFloat64(ctx, f->position);
        case 1: return JS_NewFloat64(ctx, f->stagePosition);
        case 2: return JS_NewFloat64(ctx, f->animationTime);
        case 3: return JS_NewFloat64(ctx, f->ambientTime);
        case 4: return JS_NewFloat64(ctx, f->handoffTime);
        case 5: return JS_NewFloat64(ctx, f->deltaTime);
        case 6: return JS_NewInt32(ctx, f->anchorLine);
        case 7: return JS_NewInt32(ctx, f->activeLine);
        case 8: return JS_NewBool(ctx, (f->flags & FOLIA_FRAME_PLAYING) != 0);
        case 9: return JS_NewBool(ctx, (f->flags & FOLIA_FRAME_LYRICS_VISIBLE) != 0);
        case 10: return JS_NewBool(ctx, (f->flags & FOLIA_FRAME_LYRICS_PENDING) != 0);
        case 11: return JS_NewBool(ctx, (f->flags & FOLIA_FRAME_SEEK) != 0);
        case 12: return JS_NewBool(ctx, (f->flags & FOLIA_FRAME_LAYOUT_RESET) != 0);
        case 13: return JS_NewFloat64(ctx, f->widthDip);
        case 14: return JS_NewFloat64(ctx, f->heightDip);
        case 15: return JS_NewFloat64(ctx, f->fontScale);
        case 16: return JS_NewFloat64(ctx, f->bottomInsetDip);
        case 17: return JS_NewFloat64(ctx, f->pixelsPerDip);
        case 18: return JS_NewFloat64(ctx, f->energy);
        case 19: return JS_NewFloat64(ctx, f->bass);
        case 20: return JS_NewBool(ctx, (f->flags & FOLIA_FRAME_HDR_ENABLED) != 0);
        case 21: return JS_NewUint32(ctx, f->renderWidth);
        case 22: return JS_NewUint32(ctx, f->renderHeight);
        case 23: return JS_NewBool(ctx, (f->flags & FOLIA_FRAME_HAS_COVER) != 0);
        case 24: return JS_NewBool(ctx, (f->flags & FOLIA_FRAME_LIGHT_THEME) != 0);
        default: return JS_UNDEFINED;
    }
}

static JSValue JsFrameBand(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!s || !s->inFrame || !s->activeFrame)
        return JS_ThrowTypeError(ctx, "frame.band() can only be called during onFrame.");
    uint32_t idx = 0;
    if (argc < 1) return JS_ThrowTypeError(ctx, "frame.band() requires an index.");
    if (!FoliaStrictUInt32(ctx, argv[0], &idx)) return JS_EXCEPTION;
    if ((s->config.capabilityFlags & FOLIA_CAP_AUDIO) == 0 || !s->activeFrame->bands || idx >= s->activeFrame->bandCount)
        return JS_NewFloat64(ctx, 0.0);
    return JS_NewFloat64(ctx, s->activeFrame->bands[idx]);
}

static JSValue JsFrameFeature(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!s || !s->inFrame || !s->activeFrame)
        return JS_ThrowTypeError(ctx, "frame.feature() can only be called during onFrame.");
    uint32_t idx = 0;
    if (argc < 1) return JS_ThrowTypeError(ctx, "frame.feature() requires an index.");
    if (!FoliaStrictUInt32(ctx, argv[0], &idx)) return JS_EXCEPTION;
    /* Sonic shares the shader feature vector. Keep the existing lyrics/scene ABI at 0..17. */
    if ((s->config.capabilityFlags & FOLIA_CAP_AUDIO) == 0 || !s->activeFrame->features || idx >= s->activeFrame->featureCount ||
        (idx > 17u && (s->config.capabilityFlags & FOLIA_CAP_SONIC) == 0))
        return JS_NewFloat64(ctx, 0.0);
    return JS_NewFloat64(ctx, s->activeFrame->features[idx]);
}

static JSValue JsFrameParam(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!s || !s->inFrame || !s->activeFrame)
        return JS_ThrowTypeError(ctx, "frame.param() can only be called during onFrame.");
    uint32_t slot = 0;
    int32_t comp = 0;
    if (argc < 1) return JS_ThrowTypeError(ctx, "frame.param() requires an index.");
    if (!FoliaStrictUInt32(ctx, argv[0], &slot)) return JS_EXCEPTION;
    if (argc >= 2 && !JS_IsUndefined(argv[1]) && !FoliaStrictInt32(ctx, argv[1], &comp)) return JS_EXCEPTION;
    if (!s->activeFrame->parameters || slot >= s->activeFrame->parameterCount)
        return JS_NewFloat64(ctx, 0.0);
    FoliaFloat4 p = s->activeFrame->parameters[slot];
    switch (comp) {
        case 0: return JS_NewFloat64(ctx, p.x);
        case 1: return JS_NewFloat64(ctx, p.y);
        case 2: return JS_NewFloat64(ctx, p.z);
        case 3: return JS_NewFloat64(ctx, p.w);
        default: return JS_NewFloat64(ctx, 0.0);
    }
}

static JSValue JsFramePalette(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!s || !s->inFrame || !s->activeFrame)
        return JS_ThrowTypeError(ctx, "frame.palette() can only be called during onFrame.");
    uint32_t idx = 0;
    int32_t comp = 0;
    if (argc < 2 || !FoliaStrictUInt32(ctx, argv[0], &idx) || !FoliaStrictInt32(ctx, argv[1], &comp))
        return JS_EXCEPTION;
    if (s->paletteCount == 0) return JS_NewFloat64(ctx, 0.0);
    FoliaFloat4 c = s->palette[idx % s->paletteCount];
    switch (comp) {
        case 0: return JS_NewFloat64(ctx, c.x);
        case 1: return JS_NewFloat64(ctx, c.y);
        case 2: return JS_NewFloat64(ctx, c.z);
        case 3: return JS_NewFloat64(ctx, c.w);
        default: return JS_NewFloat64(ctx, 0.0);
    }
}

static float LinearToSrgbChannel(float c)
{
    c = FoliaClampF(c, 0.0f, 1.0f);
    return c <= 0.0031308f ? c * 12.92f : 1.055f * powf(c, 1.0f / 2.4f) - 0.055f;
}

static JSValue JsFrameColorSrgb(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!s || !s->inFrame || !s->activeFrame)
        return JS_ThrowTypeError(ctx, "frame.colorSrgb() can only be called during onFrame.");
    uint32_t slot = 0;
    int32_t comp = 0;
    if (argc < 2 || !FoliaStrictUInt32(ctx, argv[0], &slot) || !FoliaStrictInt32(ctx, argv[1], &comp))
        return JS_EXCEPTION;
    if (!s->activeFrame->parameters || slot >= s->activeFrame->parameterCount)
        return JS_NewFloat64(ctx, 0.0);
    FoliaFloat4 p = s->activeFrame->parameters[slot];
    switch (comp) {
        case 0: return JS_NewFloat64(ctx, LinearToSrgbChannel(p.x));
        case 1: return JS_NewFloat64(ctx, LinearToSrgbChannel(p.y));
        case 2: return JS_NewFloat64(ctx, LinearToSrgbChannel(p.z));
        case 3: return JS_NewFloat64(ctx, FoliaClampF(p.w, 0.0f, 1.0f));
        default: return JS_NewFloat64(ctx, 0.0);
    }
}

bool FoliaRegisterFrameObject(FoliaScriptSession *s)
{
    JSContext *ctx = s->ctx;
    JSValue obj = JS_NewObject(ctx);
    if (JS_IsException(obj)) return false;

    const char *props[] = {
        "position", "stagePosition", "animationTime", "ambientTime", "handoffTime", "deltaTime",
        "anchorLine", "activeLine", "playing", "lyricsVisible", "lyricsPending", "seek", "layoutReset",
        "width", "height", "scale", "bottomInset", "pixelsPerDip", "energy", "bass", "hdr",
        "renderWidth", "renderHeight", "hasCover", "lightTheme"
    };
    bool sonic = (s->config.capabilityFlags & FOLIA_CAP_SONIC) != 0;
    bool rayscape = (s->config.capabilityFlags & (FOLIA_CAP_RAYSCAPE | FOLIA_CAP_SONIC)) != 0;
    if (rayscape) {
        props[3] = "time";
        props[5] = "delta";
    }
    for (int i = 0; i < 25; ++i) {
        if (sonic) {
            if (i == 1) props[i] = "pulse";
            if (i == 2) props[i] = "meteor";
            if (i != 1 && i != 2 && i != 3 && i != 5 && i != 12 && i != 21 && i != 22) continue;
        } else if (rayscape && i != 0 && i != 3 && i != 5 && i != 8) continue;
        JSAtom atom = JS_NewAtom(ctx, props[i]);
        JSValue getter = JS_NewCFunctionMagic(ctx, (JSCFunctionMagic *)JsFrameGetProp, props[i], 0, JS_CFUNC_getter_magic, i);
        JS_DefinePropertyGetSet(ctx, obj, atom, getter, JS_UNDEFINED, JS_PROP_ENUMERABLE);
        JS_FreeAtom(ctx, atom);
    }

    FoliaDefineReadOnly(ctx, obj, "math", JS_DupValue(ctx, s->mathObj));
    FoliaDefineMethod(ctx, obj, "band", JsFrameBand, 1);
    FoliaDefineMethod(ctx, obj, "feature", JsFrameFeature, 1);
    FoliaDefineMethod(ctx, obj, "param", JsFrameParam, 2);
    if (!rayscape) {
        FoliaDefineMethod(ctx, obj, "palette", JsFramePalette, 2);
        FoliaDefineMethod(ctx, obj, "colorSrgb", JsFrameColorSrgb, 2);
    }

    JS_PreventExtensions(ctx, obj);
    s->frameObj = obj;
    return true;
}
