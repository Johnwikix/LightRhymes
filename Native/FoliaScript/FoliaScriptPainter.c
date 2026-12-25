#include "FoliaScriptInternal.h"

#define FOLIA_PI 3.14159265358979323846
#define FOLIA_TWO_PI 6.28318530717958647692

static float BezierCoord(float a, float b, float t)
{
    float inv = 1.0f - t;
    return 3.0f * inv * inv * t * a + 3.0f * inv * t * t * b + t * t * t;
}

/* Exact 12-iteration bisection port of Effects/Folia/FoliaMotion.cs */
static float FoliaBezier(float x1, float y1, float x2, float y2, float value)
{
    float target = FoliaClampF(value, 0.0f, 1.0f);
    if (target == 0.0f || target == 1.0f) return target;
    float low = 0.0f, high = 1.0f, t = target;
    for (int i = 0; i < 12; ++i) {
        float x = BezierCoord(x1, x2, t);
        if (x < target) low = t;
        else high = t;
        t = (low + high) * 0.5f;
    }
    return BezierCoord(y1, y2, t);
}

static float FoliaRandom(double seed, double offset)
{
    double v = sin(seed + offset) * 10000.0;
    return (float)(v - floor(v));
}

static float PackColorRgb24(float r, float g, float b)
{
    float cr = FoliaClampF(r, 0.0f, 1.0f) * 255.0f;
    float cg = FoliaClampF(g, 0.0f, 1.0f) * 255.0f;
    float cb = FoliaClampF(b, 0.0f, 1.0f) * 255.0f;
    int ri = (int)roundf(cr);
    int gi = (int)roundf(cg);
    int bi = (int)roundf(cb);
    return (float)(1 + ((ri << 16) | (gi << 8) | bi));
}

static bool ValidateCoord(const FoliaPainterState *p, double x)
{
    if (!isfinite(x)) return false;
    double maxDim = (double)(p->widthDip > p->heightDip ? p->widthDip : p->heightDip);
    if (maxDim < 64.0) maxDim = 64.0;
    double limit = maxDim * 32.0;
    return fabs(x) <= limit;
}

static bool CheckPainterActive(JSContext *ctx, FoliaScriptSession *s)
{
    if (!s || !s->inFrame || !s->painter.active) {
        JS_ThrowTypeError(ctx, "FoliaPainter can only be used during onFrame.");
        return false;
    }
    return true;
}

static bool CheckMutationBudget(JSContext *ctx, FoliaPainterState *p, uint32_t add)
{
    if (p->mutations > p->maxMutations || add > p->maxMutations - p->mutations) {
        JS_ThrowRangeError(ctx, "Frame instance mutation budget exceeded.");
        p->faulted = true;
        return false;
    }
    p->mutations += add;
    return true;
}

/* --- FoliaMath --- */

static JSValue JsMathClamp(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    double x, lo, hi;
    if (argc < 3) return JS_ThrowTypeError(ctx, "math.clamp() requires a value and two bounds.");
    if (!FoliaStrictDouble(ctx, argv[0], &x) || !FoliaStrictDouble(ctx, argv[1], &lo) || !FoliaStrictDouble(ctx, argv[2], &hi))
        return JS_EXCEPTION;
    if (x < lo) return JS_NewFloat64(ctx, lo);
    if (x > hi) return JS_NewFloat64(ctx, hi);
    return JS_NewFloat64(ctx, x);
}

static JSValue JsMathEase(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    double x;
    if (argc < 1) return JS_ThrowTypeError(ctx, "math.ease() requires a value.");
    if (!FoliaStrictDouble(ctx, argv[0], &x)) return JS_EXCEPTION;
    float f = FoliaClampF((float)x, 0.0f, 1.0f);
    return JS_NewFloat64(ctx, (double)(f * f * (3.0f - 2.0f * f)));
}

static JSValue JsMathBezier(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    double x1, y1, x2, y2, v;
    if (argc < 5) return JS_ThrowTypeError(ctx, "math.bezier() requires two control points and a value.");
    if (!FoliaStrictDouble(ctx, argv[0], &x1)
        || !FoliaStrictDouble(ctx, argv[1], &y1)
        || !FoliaStrictDouble(ctx, argv[2], &x2)
        || !FoliaStrictDouble(ctx, argv[3], &y2)
        || !FoliaStrictDouble(ctx, argv[4], &v))
        return JS_EXCEPTION;
    return JS_NewFloat64(ctx, (double)FoliaBezier((float)x1, (float)y1, (float)x2, (float)y2, (float)v));
}

static JSValue JsMathRandom(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    double seed, offset = 0.0;
    if (argc < 1) return JS_ThrowTypeError(ctx, "math.random() requires a seed.");
    if (!FoliaStrictDouble(ctx, argv[0], &seed) || !FoliaOptDouble(ctx, argc, argv, 1, 0.0, &offset))
        return JS_EXCEPTION;
    return JS_NewFloat64(ctx, (double)FoliaRandom(seed, offset));
}

static JSValue JsMathFRound(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    double v;
    if (argc < 1) return JS_ThrowTypeError(ctx, "math.fround() requires a value.");
    if (!FoliaStrictDouble(ctx, argv[0], &v)) return JS_EXCEPTION;
    return JS_NewFloat64(ctx, (double)(float)v);
}

bool FoliaRegisterMathObject(FoliaScriptSession *s)
{
    JSContext *ctx = s->ctx;
    JSValue m = JS_NewObject(ctx);
    if (JS_IsException(m)) return false;
    FoliaDefineMethod(ctx, m, "clamp", JsMathClamp, 3);
    FoliaDefineMethod(ctx, m, "ease", JsMathEase, 1);
    FoliaDefineMethod(ctx, m, "bezier", JsMathBezier, 5);
    FoliaDefineMethod(ctx, m, "random", JsMathRandom, 2);
    FoliaDefineMethod(ctx, m, "fround", JsMathFRound, 1);
    JS_PreventExtensions(ctx, m);
    s->mathObj = m;
    return true;
}

/* --- Internal instance writers (exact port of Effects/Folia/FoliaPainter.cs) --- */

static bool WriteGlyphInternal(
    FoliaPainterState *p,
    const FoliaScriptMetric *g,
    float x, float y, float font,
    float r, float gCol, float b, float alpha,
    float rotation, float blur, float glow, float shear,
    float reveal, float revealSoftness,
    bool outline, float outlineWidth,
    bool hasGlowColor, float gr, float gg, float gb,
    float emission, float paperWhite, float difference)
{
    if (alpha <= 0.001f || font < 0.1f || reveal <= 0.0f) return false;
    uint32_t layer = p->currentLayer;
    if (p->counts[layer] >= p->capacities[layer]) {
        p->rejectedWrites++;
        return false;
    }
    float w = g->width * font;
    float h = g->height * font;
    float px = x + g->bearingX * font;
    float py = y + g->bearingY * font;
    if (!isfinite(px) || !isfinite(py) || !isfinite(w) || !isfinite(h)) return false;
    if (px + w < -p->widthDip || py + h < -p->heightDip || px > p->widthDip * 2.0f || py > p->heightDip * 2.0f)
        return false;

    float effectX = 1.0f;
    if (reveal < 1.0f) {
        if (g->width > 1e-6f)
            effectX = FoliaClampF((g->advance * reveal - g->bearingX) / g->width, 0.0f, 1.0f);
        else
            effectX = 0.0f;
    }

    FoliaInstance inst;
    inst.rect.x = px;
    inst.rect.y = py;
    inst.rect.z = w;
    inst.rect.w = h;

    inst.uv.x = g->u;
    inst.uv.y = g->v;
    inst.uv.z = g->uw;
    inst.uv.w = g->vh;

    inst.color.x = FoliaClampF(r, 0.0f, 8.0f);
    inst.color.y = FoliaClampF(gCol, 0.0f, 8.0f);
    inst.color.z = FoliaClampF(b, 0.0f, 8.0f);
    inst.color.w = FoliaClampF(alpha, 0.0f, 1.0f);

    inst.transform.x = rotation;
    inst.transform.y = shear;
    inst.transform.z = FoliaClampF(blur, 0.0f, 256.0f);
    inst.transform.w = FoliaClampF(glow, 0.0f, 16.0f);

    inst.shape.x = 0.0f;
    inst.shape.y = 0.0f;
    inst.shape.z = 0.0f;
    inst.shape.w = 0.0f;

    inst.effect.x = effectX;
    inst.effect.y = reveal >= 1.0f ? 0.0f : revealSoftness;
    inst.effect.z = outline ? outlineWidth : 0.0f;
    inst.effect.w = difference;

    inst.glyphData.x = (float)g->page;
    inst.glyphData.y = -paperWhite;
    inst.glyphData.z = hasGlowColor ? PackColorRgb24(gr, gg, gb) : 0.0f;
    inst.glyphData.w = FoliaClampF(emission, 0.0f, 8.0f);

    p->slices[layer][p->counts[layer]++] = inst;
    p->mutations++;
    return true;
}

static bool WriteShapeInternal(
    FoliaPainterState *p,
    int kind,
    float x, float y, float w, float h,
    float r, float gCol, float b, float alpha,
    float rotation, float stroke, float radius, float phase,
    FoliaFloat4 uv, float emission, bool lightCore, float flash)
{
    if (alpha <= 0.001f || w <= 0.0f || h <= 0.0f) return false;
    uint32_t layer = p->currentLayer;
    if (p->counts[layer] >= p->capacities[layer]) {
        p->rejectedWrites++;
        return false;
    }
    FoliaInstance inst;
    inst.rect.x = x; inst.rect.y = y; inst.rect.z = w; inst.rect.w = h;
    inst.uv = uv;
    inst.color.x = FoliaClampF(r, 0.0f, 8.0f);
    inst.color.y = FoliaClampF(gCol, 0.0f, 8.0f);
    inst.color.z = FoliaClampF(b, 0.0f, 8.0f);
    inst.color.w = FoliaClampF(alpha, 0.0f, 1.0f);
    inst.transform.x = rotation; inst.transform.y = 0.0f; inst.transform.z = 0.0f; inst.transform.w = 0.0f;
    inst.shape.x = (float)kind; inst.shape.y = stroke; inst.shape.z = radius; inst.shape.w = phase;
    inst.effect.x = 1.0f; inst.effect.y = 0.0f; inst.effect.z = 0.0f; inst.effect.w = 0.0f;
    inst.glyphData.x = 0.0f; inst.glyphData.y = lightCore ? -1.0f : 0.0f; inst.glyphData.z = flash; inst.glyphData.w = FoliaClampF(emission, 0.0f, 8.0f);
    p->slices[layer][p->counts[layer]++] = inst;
    p->mutations++;
    return true;
}

/* --- FoliaPainter getters --- */

static JSValue JsPainterGetProp(JSContext *ctx, JSValueConst this_val, int magic)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPainterActive(ctx, s)) return JS_EXCEPTION;
    FoliaPainterState *p = &s->painter;
    switch (magic) {
        case 0: return JS_NewFloat64(ctx, p->widthDip);
        case 1: return JS_NewFloat64(ctx, p->heightDip);
        case 2: return JS_NewFloat64(ctx, p->bottomInsetDip);
        case 3: return JS_NewFloat64(ctx, p->usableHeightDip);
        case 4: return JS_NewUint32(ctx, p->counts[p->currentLayer]);
        case 5: return JS_NewUint32(ctx, p->capacities[p->currentLayer] - p->counts[p->currentLayer]);
        default: return JS_UNDEFINED;
    }
}

/* --- FoliaPainter methods --- */

static JSValue JsPainterLayer(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPainterActive(ctx, s)) return JS_EXCEPTION;
    if (argc < 1 || !JS_IsString(argv[0]))
        return JS_ThrowTypeError(ctx, "layer() expects a string.");
    const char *name = JS_ToCString(ctx, argv[0]);
    if (!name) return JS_EXCEPTION;
    uint32_t target = UINT32_MAX;
    if (strcmp(name, "background") == 0) target = FOLIA_LAYER_BACKGROUND;
    else if (strcmp(name, "bloom") == 0) target = FOLIA_LAYER_BLOOM;
    else if (strcmp(name, "main") == 0) target = FOLIA_LAYER_MAIN;
    else if (strcmp(name, "hud") == 0) target = FOLIA_LAYER_HUD;
    JS_FreeCString(ctx, name);

    if (target == UINT32_MAX)
        return JS_ThrowRangeError(ctx, "Unknown layer name.");
    if (target == FOLIA_LAYER_BLOOM && !s->painter.bloomAllowed)
        return JS_ThrowTypeError(ctx, "Bloom layer requires capabilities.usesBloom = true.");
    s->painter.currentLayer = target;
    return JS_UNDEFINED;
}

static JSValue JsPainterGlyph(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPainterActive(ctx, s)) return JS_EXCEPTION;
    if (argc < 8) return JS_ThrowTypeError(ctx, "glyph() requires at least 8 arguments.");

    uint32_t glyphIndex;
    double x, y, font, r, g, b, alpha;
    bool italic = false;
    double rotation = 0, blur = 0, glow = 0, shear = 0, reveal = 1, paperWhite = 0;

    if (!FoliaStrictUInt32(ctx, argv[0], &glyphIndex)
        || !FoliaStrictDouble(ctx, argv[1], &x)
        || !FoliaStrictDouble(ctx, argv[2], &y)
        || !FoliaStrictDouble(ctx, argv[3], &font)
        || !FoliaStrictDouble(ctx, argv[4], &r)
        || !FoliaStrictDouble(ctx, argv[5], &g)
        || !FoliaStrictDouble(ctx, argv[6], &b)
        || !FoliaStrictDouble(ctx, argv[7], &alpha)
        || !FoliaOptBool(ctx, argc, argv, 8, false, &italic)
        || !FoliaOptDouble(ctx, argc, argv, 9, 0.0, &rotation)
        || !FoliaOptDouble(ctx, argc, argv, 10, 0.0, &blur)
        || !FoliaOptDouble(ctx, argc, argv, 11, 0.0, &glow)
        || !FoliaOptDouble(ctx, argc, argv, 12, 0.0, &shear)
        || !FoliaOptDouble(ctx, argc, argv, 13, 1.0, &reveal)
        || !FoliaOptDouble(ctx, argc, argv, 14, 0.0, &paperWhite))
        return JS_EXCEPTION;

    if (glyphIndex >= s->song.glyphCount)
        return JS_ThrowRangeError(ctx, "glyphIndex out of range.");
    if (!ValidateCoord(&s->painter, x) || !ValidateCoord(&s->painter, y) || font > 4096.0)
        return JS_ThrowRangeError(ctx, "glyph() coordinate or font size out of range.");
    if (!CheckMutationBudget(ctx, &s->painter, 0)) return JS_EXCEPTION;

    const FoliaScriptGlyph *gl = &s->song.glyphs[glyphIndex];
    uint32_t metricIndex = italic ? gl->italicMetric : gl->normalMetric;
    if (metricIndex >= s->song.metricCount) metricIndex = gl->normalMetric;
    if (metricIndex >= s->song.metricCount)
        return JS_ThrowRangeError(ctx, "Glyph metric index out of range.");

    bool wrote = WriteGlyphInternal(&s->painter, &s->song.metrics[metricIndex],
        (float)x, (float)y, (float)font,
        (float)r, (float)g, (float)b, (float)alpha,
        (float)rotation, (float)blur, (float)glow, (float)shear,
        (float)reveal, 0.0f, false, 1.05f,
        false, 0.0f, 0.0f, 0.0f, 0.0f, (float)paperWhite, 0.0f);
    return JS_NewBool(ctx, wrote);
}

static JSValue JsPainterGlyphCentered(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPainterActive(ctx, s)) return JS_EXCEPTION;
    if (argc < 8) return JS_ThrowTypeError(ctx, "glyphCentered() requires at least 8 arguments.");

    uint32_t glyphIndex;
    double cx, cy, font, r, g, b, alpha;
    bool italic = false;
    double rotation = 0, glow = 0, letterSpacing = 0, paperWhite = 0;

    if (!FoliaStrictUInt32(ctx, argv[0], &glyphIndex)
        || !FoliaStrictDouble(ctx, argv[1], &cx)
        || !FoliaStrictDouble(ctx, argv[2], &cy)
        || !FoliaStrictDouble(ctx, argv[3], &font)
        || !FoliaStrictDouble(ctx, argv[4], &r)
        || !FoliaStrictDouble(ctx, argv[5], &g)
        || !FoliaStrictDouble(ctx, argv[6], &b)
        || !FoliaStrictDouble(ctx, argv[7], &alpha)
        || !FoliaOptBool(ctx, argc, argv, 8, false, &italic)
        || !FoliaOptDouble(ctx, argc, argv, 9, 0.0, &rotation)
        || !FoliaOptDouble(ctx, argc, argv, 10, 0.0, &glow)
        || !FoliaOptDouble(ctx, argc, argv, 11, 0.0, &letterSpacing)
        || !FoliaOptDouble(ctx, argc, argv, 12, 0.0, &paperWhite))
        return JS_EXCEPTION;

    if (glyphIndex >= s->song.glyphCount) return JS_ThrowRangeError(ctx, "glyphIndex out of range.");
    if (!ValidateCoord(&s->painter, cx) || !ValidateCoord(&s->painter, cy) || font > 4096.0)
        return JS_ThrowRangeError(ctx, "glyphCentered() coordinate or font size out of range.");
    if (!CheckMutationBudget(ctx, &s->painter, 0)) return JS_EXCEPTION;

    const FoliaScriptGlyph *gl = &s->song.glyphs[glyphIndex];
    uint32_t metricIndex = italic ? gl->italicMetric : gl->normalMetric;
    if (metricIndex >= s->song.metricCount) metricIndex = gl->normalMetric;
    if (metricIndex >= s->song.metricCount) return JS_ThrowRangeError(ctx, "Metric index out of range.");
    const FoliaScriptMetric *m = &s->song.metrics[metricIndex];

    float f = (float)font;
    float rot = (float)rotation;
    float localX = (m->bearingX + m->width * 0.5f - (m->advance + (float)letterSpacing) * 0.5f) * f;
    float localY = m->canvasCenterY * f;
    float c = cosf(rot), sn = sinf(rot);
    float px = (float)cx + localX * c - localY * sn - (m->bearingX + m->width * 0.5f) * f;
    float py = (float)cy + localX * sn + localY * c - (m->bearingY + m->height * 0.5f) * f;

    bool wrote = WriteGlyphInternal(&s->painter, m, px, py, f,
        (float)r, (float)g, (float)b, (float)alpha,
        rot, 0.0f, (float)glow, 0.0f, 1.0f, 0.0f, false, 1.05f,
        false, 0.0f, 0.0f, 0.0f, 0.0f, (float)paperWhite, 0.0f);
    return JS_NewBool(ctx, wrote);
}

static JSValue JsPainterGlyphQuad(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPainterActive(ctx, s)) return JS_EXCEPTION;
    /* glyphQuad(glyphIndex, ax,ay, bx,by, dx,dy, ex,ey, wa,wb,wd,we, r,g,b,alpha, italic?, glow?, additive?, paperWhite?) */
    if (argc < 17) return JS_ThrowTypeError(ctx, "glyphQuad() requires at least 17 arguments.");

    uint32_t glyphIndex;
    double vals[16];
    bool italic = false, additive = false;
    double glow = 0, paperWhite = 0;

    if (!FoliaStrictUInt32(ctx, argv[0], &glyphIndex)) return JS_EXCEPTION;
    for (int i = 0; i < 16; ++i) {
        if (!FoliaStrictDouble(ctx, argv[1 + i], &vals[i])) return JS_EXCEPTION;
    }
    if (!FoliaOptBool(ctx, argc, argv, 17, false, &italic)
        || !FoliaOptDouble(ctx, argc, argv, 18, 0.0, &glow)
        || !FoliaOptBool(ctx, argc, argv, 19, false, &additive)
        || !FoliaOptDouble(ctx, argc, argv, 20, 0.0, &paperWhite))
        return JS_EXCEPTION;

    if (glyphIndex >= s->song.glyphCount) return JS_ThrowRangeError(ctx, "glyphIndex out of range.");
    if (!CheckMutationBudget(ctx, &s->painter, 0)) return JS_EXCEPTION;

    float alpha = (float)vals[15];
    if (alpha <= 0.001f) return JS_NewBool(ctx, false);
    uint32_t layer = s->painter.currentLayer;
    if (s->painter.counts[layer] >= s->painter.capacities[layer]) {
        s->painter.rejectedWrites++;
        return JS_NewBool(ctx, false);
    }

    const FoliaScriptGlyph *gl = &s->song.glyphs[glyphIndex];
    uint32_t metricIndex = italic ? gl->italicMetric : gl->normalMetric;
    if (metricIndex >= s->song.metricCount) metricIndex = gl->normalMetric;
    if (metricIndex >= s->song.metricCount) return JS_ThrowRangeError(ctx, "Metric index out of range.");
    const FoliaScriptMetric *m = &s->song.metrics[metricIndex];

    FoliaInstance inst;
    inst.rect = (FoliaFloat4){ (float)vals[0], (float)vals[1], (float)vals[2], (float)vals[3] };
    inst.transform = (FoliaFloat4){ (float)vals[4], (float)vals[5], (float)vals[6], (float)vals[7] };
    inst.uv = (FoliaFloat4){ m->u, m->v, m->uw, m->vh };
    inst.color = (FoliaFloat4){ FoliaClampF((float)vals[12], 0, 8), FoliaClampF((float)vals[13], 0, 8), FoliaClampF((float)vals[14], 0, 8), FoliaClampF(alpha, 0, 1) };
    inst.shape = (FoliaFloat4){ 25.0f, (float)vals[8], (float)vals[9], (float)vals[10] };
    inst.glyphData = (FoliaFloat4){ (float)m->page, additive ? 1.0f : -(float)paperWhite, 0.0f, 0.0f };
    inst.effect = (FoliaFloat4){ (float)vals[11], 0.0f, 0.0f, FoliaClampF((float)glow, 0, 16) };

    s->painter.slices[layer][s->painter.counts[layer]++] = inst;
    s->painter.mutations++;
    return JS_NewBool(ctx, true);
}

static JSValue JsPainterText(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPainterActive(ctx, s)) return JS_EXCEPTION;
    /* text(firstGlyph, count, x, y, font, r, g, b, alpha, spacing?, italic?) */
    if (argc < 9) return JS_ThrowTypeError(ctx, "text() requires at least 9 arguments.");
    uint32_t first, count;
    double x, y, font, r, g, b, alpha, spacing = 0.0;
    bool italic = false;
    if (!FoliaStrictUInt32(ctx, argv[0], &first)
        || !FoliaStrictUInt32(ctx, argv[1], &count)
        || !FoliaStrictDouble(ctx, argv[2], &x)
        || !FoliaStrictDouble(ctx, argv[3], &y)
        || !FoliaStrictDouble(ctx, argv[4], &font)
        || !FoliaStrictDouble(ctx, argv[5], &r)
        || !FoliaStrictDouble(ctx, argv[6], &g)
        || !FoliaStrictDouble(ctx, argv[7], &b)
        || !FoliaStrictDouble(ctx, argv[8], &alpha)
        || !FoliaOptDouble(ctx, argc, argv, 9, 0.0, &spacing)
        || !FoliaOptBool(ctx, argc, argv, 10, false, &italic))
        return JS_EXCEPTION;

    if (!FoliaRangeValid(first, count, s->song.glyphCount))
        return JS_ThrowRangeError(ctx, "text() glyph range out of bounds.");
    if (!CheckMutationBudget(ctx, &s->painter, 0)) return JS_EXCEPTION;

    float cursor = (float)x;
    float f = (float)font;
    float sp = (float)spacing;
    uint32_t written = 0;
    for (uint32_t i = 0; i < count; ++i) {
        if (s->painter.mutations >= s->painter.maxMutations) {
            JS_ThrowRangeError(ctx, "Frame instance mutation budget exceeded.");
            s->painter.faulted = true;
            return JS_EXCEPTION;
        }
        const FoliaScriptGlyph *gl = &s->song.glyphs[first + i];
        uint32_t metricIndex = italic ? gl->italicMetric : gl->normalMetric;
        if (metricIndex >= s->song.metricCount) metricIndex = gl->normalMetric;
        if (metricIndex >= s->song.metricCount) continue;
        const FoliaScriptMetric *m = &s->song.metrics[metricIndex];
        if (WriteGlyphInternal(&s->painter, m, cursor, (float)y, f,
                (float)r, (float)g, (float)b, (float)alpha,
                0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 0.0f, false, 1.05f,
                false, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f))
            written++;
        cursor += (m->advance + sp) * f;
    }
    return JS_NewUint32(ctx, written);
}

static JSValue JsPainterRect(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPainterActive(ctx, s)) return JS_EXCEPTION;
    if (argc < 8) return JS_ThrowTypeError(ctx, "rect() requires at least 8 arguments.");
    double x, y, w, h, r, g, b, alpha, radius = 0.0, rotation = 0.0;
    if (!FoliaStrictDouble(ctx, argv[0], &x)
        || !FoliaStrictDouble(ctx, argv[1], &y)
        || !FoliaStrictDouble(ctx, argv[2], &w)
        || !FoliaStrictDouble(ctx, argv[3], &h)
        || !FoliaStrictDouble(ctx, argv[4], &r)
        || !FoliaStrictDouble(ctx, argv[5], &g)
        || !FoliaStrictDouble(ctx, argv[6], &b)
        || !FoliaStrictDouble(ctx, argv[7], &alpha)
        || !FoliaOptDouble(ctx, argc, argv, 8, 0.0, &radius)
        || !FoliaOptDouble(ctx, argc, argv, 9, 0.0, &rotation))
        return JS_EXCEPTION;
    if (!ValidateCoord(&s->painter, x) || !ValidateCoord(&s->painter, y) || !ValidateCoord(&s->painter, w) || !ValidateCoord(&s->painter, h))
        return JS_ThrowRangeError(ctx, "rect() coordinates out of range.");
    if (!CheckMutationBudget(ctx, &s->painter, 0)) return JS_EXCEPTION;

    int kind = radius > 0.0 ? 3 : 1;
    bool wrote = WriteShapeInternal(&s->painter, kind, (float)x, (float)y, (float)w, (float)h,
        (float)r, (float)g, (float)b, (float)alpha, (float)rotation, 1.0f, (float)radius, 0.0f,
        (FoliaFloat4){ 0, 0, 0, 0 }, 0.0f, false, 0.0f);
    return JS_NewBool(ctx, wrote);
}

static JSValue JsPainterCircle(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPainterActive(ctx, s)) return JS_EXCEPTION;
    if (argc < 7) return JS_ThrowTypeError(ctx, "circle() requires at least 7 arguments.");
    double cx, cy, rad, r, g, b, alpha;
    if (!FoliaStrictDouble(ctx, argv[0], &cx)
        || !FoliaStrictDouble(ctx, argv[1], &cy)
        || !FoliaStrictDouble(ctx, argv[2], &rad)
        || !FoliaStrictDouble(ctx, argv[3], &r)
        || !FoliaStrictDouble(ctx, argv[4], &g)
        || !FoliaStrictDouble(ctx, argv[5], &b)
        || !FoliaStrictDouble(ctx, argv[6], &alpha))
        return JS_EXCEPTION;
    if (!ValidateCoord(&s->painter, cx) || !ValidateCoord(&s->painter, cy) || !ValidateCoord(&s->painter, rad))
        return JS_ThrowRangeError(ctx, "circle() coordinates out of range.");
    if (!CheckMutationBudget(ctx, &s->painter, 0)) return JS_EXCEPTION;

    float d = (float)(rad * 2.0);
    bool wrote = WriteShapeInternal(&s->painter, 16, (float)(cx - rad), (float)(cy - rad), d, d,
        (float)r, (float)g, (float)b, (float)alpha, 0.0f, 1.0f, 0.0f, 0.0f,
        (FoliaFloat4){ 0, 0, 0, 0 }, 0.0f, false, 0.0f);
    return JS_NewBool(ctx, wrote);
}

static JSValue JsPainterRing(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPainterActive(ctx, s)) return JS_EXCEPTION;
    if (argc < 8) return JS_ThrowTypeError(ctx, "ring() requires at least 8 arguments.");
    double cx, cy, rad, stroke, r, g, b, alpha;
    if (!FoliaStrictDouble(ctx, argv[0], &cx)
        || !FoliaStrictDouble(ctx, argv[1], &cy)
        || !FoliaStrictDouble(ctx, argv[2], &rad)
        || !FoliaStrictDouble(ctx, argv[3], &stroke)
        || !FoliaStrictDouble(ctx, argv[4], &r)
        || !FoliaStrictDouble(ctx, argv[5], &g)
        || !FoliaStrictDouble(ctx, argv[6], &b)
        || !FoliaStrictDouble(ctx, argv[7], &alpha))
        return JS_EXCEPTION;
    if (!ValidateCoord(&s->painter, cx) || !ValidateCoord(&s->painter, cy) || !ValidateCoord(&s->painter, rad))
        return JS_ThrowRangeError(ctx, "ring() coordinates out of range.");
    if (!CheckMutationBudget(ctx, &s->painter, 0)) return JS_EXCEPTION;

    float d = (float)(rad * 2.0);
    bool wrote = WriteShapeInternal(&s->painter, 2, (float)(cx - rad), (float)(cy - rad), d, d,
        (float)r, (float)g, (float)b, (float)alpha, 0.0f, (float)stroke, 0.0f, 0.0f,
        (FoliaFloat4){ 0, 0, 0, 0 }, 0.0f, false, 0.0f);
    return JS_NewBool(ctx, wrote);
}

static JSValue JsPainterLine(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPainterActive(ctx, s)) return JS_EXCEPTION;
    if (argc < 9) return JS_ThrowTypeError(ctx, "line() requires at least 9 arguments.");
    double x1, y1, x2, y2, thickness, r, g, b, alpha;
    if (!FoliaStrictDouble(ctx, argv[0], &x1)
        || !FoliaStrictDouble(ctx, argv[1], &y1)
        || !FoliaStrictDouble(ctx, argv[2], &x2)
        || !FoliaStrictDouble(ctx, argv[3], &y2)
        || !FoliaStrictDouble(ctx, argv[4], &thickness)
        || !FoliaStrictDouble(ctx, argv[5], &r)
        || !FoliaStrictDouble(ctx, argv[6], &g)
        || !FoliaStrictDouble(ctx, argv[7], &b)
        || !FoliaStrictDouble(ctx, argv[8], &alpha))
        return JS_EXCEPTION;
    if (!CheckMutationBudget(ctx, &s->painter, 0)) return JS_EXCEPTION;

    float dx = (float)(x2 - x1), dy = (float)(y2 - y1);
    float len = sqrtf(dx * dx + dy * dy);
    float st = (float)thickness;
    bool wrote = WriteShapeInternal(&s->painter, 1,
        ((float)x1 + (float)x2 - len) * 0.5f,
        ((float)y1 + (float)y2 - st) * 0.5f,
        len, st,
        (float)r, (float)g, (float)b, (float)alpha,
        atan2f(dy, dx), st, 0.0f, 0.0f,
        (FoliaFloat4){ 0, 0, 0, 0 }, 0.0f, false, 0.0f);
    return JS_NewBool(ctx, wrote);
}

static JSValue JsPainterTriangle(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPainterActive(ctx, s)) return JS_EXCEPTION;
    if (argc < 10) return JS_ThrowTypeError(ctx, "triangle() requires at least 10 arguments.");
    double ax, ay, bx, by, cx, cy, r, g, b, alpha;
    if (!FoliaStrictDouble(ctx, argv[0], &ax) || !FoliaStrictDouble(ctx, argv[1], &ay)
        || !FoliaStrictDouble(ctx, argv[2], &bx) || !FoliaStrictDouble(ctx, argv[3], &by)
        || !FoliaStrictDouble(ctx, argv[4], &cx) || !FoliaStrictDouble(ctx, argv[5], &cy)
        || !FoliaStrictDouble(ctx, argv[6], &r) || !FoliaStrictDouble(ctx, argv[7], &g)
        || !FoliaStrictDouble(ctx, argv[8], &b) || !FoliaStrictDouble(ctx, argv[9], &alpha))
        return JS_EXCEPTION;
    if (!CheckMutationBudget(ctx, &s->painter, 0)) return JS_EXCEPTION;
    if (alpha <= 0.001) return JS_NewBool(ctx, false);

    uint32_t layer = s->painter.currentLayer;
    if (s->painter.counts[layer] >= s->painter.capacities[layer]) {
        s->painter.rejectedWrites++;
        return JS_NewBool(ctx, false);
    }

    float minX = (float)fmin(ax, fmin(bx, cx));
    float minY = (float)fmin(ay, fmin(by, cy));
    float maxX = (float)fmax(ax, fmax(bx, cx));
    float maxY = (float)fmax(ay, fmax(by, cy));
    float sw = maxX - minX, sh = maxY - minY;
    if (sw < 0.001f || sh < 0.001f) return JS_NewBool(ctx, false);

    FoliaInstance inst;
    inst.rect = (FoliaFloat4){ minX, minY, sw, sh };
    inst.uv = (FoliaFloat4){ ((float)ax - minX) / sw, ((float)ay - minY) / sh, ((float)bx - minX) / sw, ((float)by - minY) / sh };
    inst.color = (FoliaFloat4){ FoliaClampF((float)r, 0, 8), FoliaClampF((float)g, 0, 8), FoliaClampF((float)b, 0, 8), FoliaClampF((float)alpha, 0, 1) };
    inst.transform = (FoliaFloat4){ 0, 0, 0, 0 };
    inst.shape = (FoliaFloat4){ 14.0f, 0, 0, 0 };
    inst.effect = (FoliaFloat4){ ((float)cx - minX) / sw, ((float)cy - minY) / sh, 0, 0 };
    inst.glyphData = (FoliaFloat4){ 0, 0, 0, 0 };
    s->painter.slices[layer][s->painter.counts[layer]++] = inst;
    s->painter.mutations++;
    return JS_NewBool(ctx, true);
}

static JSValue JsPainterCover(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPainterActive(ctx, s)) return JS_EXCEPTION;
    if (argc < 5) return JS_ThrowTypeError(ctx, "cover() requires at least 5 arguments.");
    double x, y, w, h, alpha, radius = 0.0;
    bool contain = false;
    if (!FoliaStrictDouble(ctx, argv[0], &x)
        || !FoliaStrictDouble(ctx, argv[1], &y)
        || !FoliaStrictDouble(ctx, argv[2], &w)
        || !FoliaStrictDouble(ctx, argv[3], &h)
        || !FoliaStrictDouble(ctx, argv[4], &alpha)
        || !FoliaOptDouble(ctx, argc, argv, 5, 0.0, &radius)
        || !FoliaOptBool(ctx, argc, argv, 6, false, &contain))
        return JS_EXCEPTION;
    if (!CheckMutationBudget(ctx, &s->painter, 0)) return JS_EXCEPTION;

    int kind = contain ? 11 : 10;
    bool wrote = WriteShapeInternal(&s->painter, kind, (float)x, (float)y, (float)w, (float)h,
        1.0f, 1.0f, 1.0f, (float)alpha, 0.0f, 1.0f, (float)radius, 0.0f,
        (FoliaFloat4){ 0, 0, 1, 1 }, 0.0f, false, 0.0f);
    return JS_NewBool(ctx, wrote);
}

static JSValue JsPainterTransformFrom(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPainterActive(ctx, s)) return JS_EXCEPTION;
    if (argc < 7) return JS_ThrowTypeError(ctx, "transformFrom() requires 7 arguments.");
    uint32_t first;
    double pivotX, pivotY, posX, posY, scale, rotation;
    if (!FoliaStrictUInt32(ctx, argv[0], &first)
        || !FoliaStrictDouble(ctx, argv[1], &pivotX)
        || !FoliaStrictDouble(ctx, argv[2], &pivotY)
        || !FoliaStrictDouble(ctx, argv[3], &posX)
        || !FoliaStrictDouble(ctx, argv[4], &posY)
        || !FoliaStrictDouble(ctx, argv[5], &scale)
        || !FoliaStrictDouble(ctx, argv[6], &rotation))
        return JS_EXCEPTION;

    FoliaPainterState *p = &s->painter;
    uint32_t layer = p->currentLayer;
    uint32_t count = p->counts[layer];
    if (first > count) return JS_ThrowRangeError(ctx, "transformFrom() index out of range.");
    uint32_t spanLen = count - first;
    if (spanLen == 0) return JS_UNDEFINED;
    if (!CheckMutationBudget(ctx, p, spanLen)) return JS_EXCEPTION;

    float sc = FoliaClampF((float)scale, 0.001f, 64.0f);
    float rot = (float)rotation;
    float c = cosf(rot), sn = sinf(rot);
    float px = (float)pivotX, py = (float)pivotY;
    float ox = (float)posX, oy = (float)posY;

    FoliaInstance *arr = p->slices[layer];
    for (uint32_t i = first; i < count; ++i) {
        FoliaInstance *inst = &arr[i];
        float cx = (inst->rect.x + inst->rect.z * 0.5f - px) * sc;
        float cy = (inst->rect.y + inst->rect.w * 0.5f - py) * sc;
        float rx = ox + (cx * c - cy * sn);
        float ry = oy + (cx * sn + cy * c);
        inst->rect.z *= sc;
        inst->rect.w *= sc;
        inst->rect.x = rx - inst->rect.z * 0.5f;
        inst->rect.y = ry - inst->rect.w * 0.5f;
        inst->transform.x += rot;
        inst->transform.z *= sc;
        inst->shape.y *= sc;
        inst->shape.z *= sc;
    }
    return JS_UNDEFINED;
}

static JSValue JsPainterAffineFrom(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPainterActive(ctx, s)) return JS_EXCEPTION;
    /* affineFrom(first, m11, m12, m21, m22, m31, m32) */
    if (argc < 7) return JS_ThrowTypeError(ctx, "affineFrom() requires 7 arguments.");
    uint32_t first;
    double m11, m12, m21, m22, m31, m32;
    if (!FoliaStrictUInt32(ctx, argv[0], &first)
        || !FoliaStrictDouble(ctx, argv[1], &m11) || !FoliaStrictDouble(ctx, argv[2], &m12)
        || !FoliaStrictDouble(ctx, argv[3], &m21) || !FoliaStrictDouble(ctx, argv[4], &m22)
        || !FoliaStrictDouble(ctx, argv[5], &m31) || !FoliaStrictDouble(ctx, argv[6], &m32))
        return JS_EXCEPTION;

    FoliaPainterState *p = &s->painter;
    uint32_t layer = p->currentLayer;
    uint32_t count = p->counts[layer];
    if (first > count) return JS_ThrowRangeError(ctx, "affineFrom() index out of range.");
    uint32_t spanLen = count - first;
    if (spanLen == 0) return JS_UNDEFINED;
    if (!CheckMutationBudget(ctx, p, spanLen)) return JS_EXCEPTION;

    float fm11 = (float)m11, fm12 = (float)m12, fm21 = (float)m21, fm22 = (float)m22, fm31 = (float)m31, fm32 = (float)m32;
    FoliaInstance *arr = p->slices[layer];
    for (uint32_t i = first; i < count; ++i) {
        FoliaInstance *inst = &arr[i];
        float cx = inst->rect.x + inst->rect.z * 0.5f;
        float cy = inst->rect.y + inst->rect.w * 0.5f;
        float ncx = cx * fm11 + cy * fm21 + fm31;
        float ncy = cx * fm12 + cy * fm22 + fm32;

        float c = cosf(inst->transform.x), sn = sinf(inst->transform.x);
        float ux = c * fm11 + sn * fm21;
        float uy = c * fm12 + sn * fm22;
        float v0x = inst->transform.y * c - sn;
        float v0y = inst->transform.y * sn + c;
        float vx = v0x * fm11 + v0y * fm21;
        float vy = v0x * fm12 + v0y * fm22;

        float xScale = sqrtf(ux * ux + uy * uy);
        float invX = xScale > 0.000001f ? (1.0f / xScale) : 1000000.0f;
        ux *= invX; uy *= invX;
        float yScale = ux * vy - uy * vx;
        float denomY = fabsf(yScale) > 0.000001f ? yScale : (yScale < 0 ? -0.000001f : 0.000001f);
        float shear = (ux * vx + uy * vy) / denomY;

        inst->rect.z *= xScale;
        inst->rect.w *= yScale;
        inst->rect.x = ncx - inst->rect.z * 0.5f;
        inst->rect.y = ncy - inst->rect.w * 0.5f;
        inst->transform.x = atan2f(uy, ux);
        inst->transform.y = shear;
        float avg = sqrtf(fmaxf(0.0f, xScale * yScale));
        inst->transform.z *= avg;
        inst->effect.z *= avg;
    }
    return JS_UNDEFINED;
}

static JSValue JsPainterFadeFrom(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPainterActive(ctx, s)) return JS_EXCEPTION;
    if (argc < 2) return JS_ThrowTypeError(ctx, "fadeFrom() requires at least 2 arguments.");
    uint32_t first;
    double alpha, blur = 0.0;
    if (!FoliaStrictUInt32(ctx, argv[0], &first)
        || !FoliaStrictDouble(ctx, argv[1], &alpha)
        || !FoliaOptDouble(ctx, argc, argv, 2, 0.0, &blur))
        return JS_EXCEPTION;

    FoliaPainterState *p = &s->painter;
    uint32_t layer = p->currentLayer;
    uint32_t count = p->counts[layer];
    if (first > count) return JS_ThrowRangeError(ctx, "fadeFrom() index out of range.");
    uint32_t spanLen = count - first;
    if (spanLen == 0) return JS_UNDEFINED;
    if (!CheckMutationBudget(ctx, p, spanLen)) return JS_EXCEPTION;

    float a = (float)alpha;
    float b = (float)blur;
    FoliaInstance *arr = p->slices[layer];
    for (uint32_t i = first; i < count; ++i) {
        FoliaInstance *inst = &arr[i];
        inst->color.w = FoliaClampF(inst->color.w * a, 0.0f, 1.0f);
        if (inst->shape.x == 0.0f)
            inst->transform.z = FoliaClampF(inst->transform.z + b, 0.0f, 256.0f);
    }
    return JS_UNDEFINED;
}

static JSValue JsPainterRailMaskFrom(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPainterActive(ctx, s)) return JS_EXCEPTION;
    if (argc < 3) return JS_ThrowTypeError(ctx, "railMaskFrom() requires 3 arguments.");
    uint32_t first;
    double top, bottom;
    if (!FoliaStrictUInt32(ctx, argv[0], &first)
        || !FoliaStrictDouble(ctx, argv[1], &top)
        || !FoliaStrictDouble(ctx, argv[2], &bottom))
        return JS_EXCEPTION;

    FoliaPainterState *p = &s->painter;
    uint32_t layer = p->currentLayer;
    uint32_t count = p->counts[layer];
    if (first > count) return JS_ThrowRangeError(ctx, "railMaskFrom() index out of range.");
    uint32_t spanLen = count - first;
    if (spanLen == 0) return JS_UNDEFINED;
    if (!CheckMutationBudget(ctx, p, spanLen)) return JS_EXCEPTION;

    float ft = (float)top, fb = (float)bottom;
    FoliaInstance *arr = p->slices[layer];
    for (uint32_t i = first; i < count; ++i) {
        arr[i].shape.y = ft;
        arr[i].shape.z = fb;
        arr[i].shape.w = 1.0f;
    }
    return JS_UNDEFINED;
}

static JSValue JsPainterSetBloom(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPainterActive(ctx, s)) return JS_EXCEPTION;
    double strength;
    if (argc < 1 || !FoliaStrictDouble(ctx, argv[0], &strength)) return JS_EXCEPTION;
    s->painter.bloomStrength = FoliaClampF((float)strength, 0.0f, 3.0f);
    return JS_UNDEFINED;
}

/* Scene scripts own a fixed slot per exported actor. The existing native ABI
   carries xyz translation and rotation in the main slice's first float4. */
static JSValue ScenePose(JSContext *ctx, int argc, JSValueConst *argv, bool rotate)
{
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPainterActive(ctx, s)) return JS_EXCEPTION;
    if (argc < (rotate ? 2 : 4)) return JS_ThrowTypeError(ctx, "Missing actor transform arguments.");
    uint32_t index;
    if (!FoliaStrictUInt32(ctx, argv[0], &index)) return JS_EXCEPTION;
    if (index >= s->painter.capacities[2]) return JS_ThrowRangeError(ctx, "Invalid actor index.");
    if (!CheckMutationBudget(ctx, &s->painter, 1)) return JS_EXCEPTION;
    double values[3];
    for (int i = 0; i < (rotate ? 1 : 3); ++i) {
        if (!FoliaStrictDouble(ctx, argv[i + 1], &values[i])) return JS_EXCEPTION;
        if (fabs(values[i]) > (rotate ? 1000000.0 : 1000.0))
            return JS_ThrowRangeError(ctx, "Actor transform exceeds scene limits.");
    }
    FoliaFloat4 *pose = &s->painter.slices[2][index].rect;
    if (rotate) pose->w = (float)values[0];
    else {
        pose->x = (float)values[0];
        pose->y = (float)values[1];
        pose->z = (float)values[2];
    }
    return JS_UNDEFINED;
}

static JSValue JsSceneRotate(JSContext *ctx, JSValueConst self, int argc, JSValueConst *argv)
{
    (void)self;
    return ScenePose(ctx, argc, argv, true);
}

static JSValue JsSceneTranslate(JSContext *ctx, JSValueConst self, int argc, JSValueConst *argv)
{
    (void)self;
    return ScenePose(ctx, argc, argv, false);
}

/* Sonic exposes a bounded float4 bank through the existing command ABI. */
static JSValue JsSonicUniform(JSContext *ctx, JSValueConst self, int argc, JSValueConst *argv)
{
    (void)self;
    FoliaScriptSession *s = (FoliaScriptSession *)JS_GetContextOpaque(ctx);
    if (!CheckPainterActive(ctx, s)) return JS_EXCEPTION;
    if (argc != 5) return JS_ThrowTypeError(ctx, "uniform(index, x, y, z, w) requires five arguments.");
    uint32_t index;
    if (!FoliaStrictUInt32(ctx, argv[0], &index)) return JS_EXCEPTION;
    if (index >= s->painter.capacities[2]) return JS_ThrowRangeError(ctx, "Invalid uniform index.");
    if (!CheckMutationBudget(ctx, &s->painter, 1)) return JS_EXCEPTION;
    double v[4];
    for (int i = 0; i < 4; ++i) {
        if (!FoliaStrictDouble(ctx, argv[i + 1], &v[i])) return JS_EXCEPTION;
        if (fabs(v[i]) > 1000000.0) return JS_ThrowRangeError(ctx, "Uniform out of range.");
    }
    FoliaFloat4 value = { (float)v[0], (float)v[1], (float)v[2], (float)v[3] };
    s->painter.slices[2][index].rect = value;
    return JS_UNDEFINED;
}

bool FoliaRegisterPainterObject(FoliaScriptSession *s)
{
    JSContext *ctx = s->ctx;
    JSValue obj = JS_NewObject(ctx);
    if (JS_IsException(obj)) return false;

    if (s->config.capabilityFlags & FOLIA_CAP_SONIC) {
        FoliaDefineMethod(ctx, obj, "uniform", JsSonicUniform, 5);
        JS_PreventExtensions(ctx, obj);
        s->painterObj = obj;
        return true;
    }
    if (s->config.capabilityFlags & FOLIA_CAP_RAYSCAPE) {
        FoliaDefineMethod(ctx, obj, "rotate", JsSceneRotate, 2);
        FoliaDefineMethod(ctx, obj, "translate", JsSceneTranslate, 4);
        JS_PreventExtensions(ctx, obj);
        s->painterObj = obj;
        return true;
    }

    const char *props[] = { "width", "height", "bottomInset", "usableHeight", "count", "remaining" };
    for (int i = 0; i < 6; ++i) {
        JSAtom atom = JS_NewAtom(ctx, props[i]);
        JSValue getter = JS_NewCFunctionMagic(ctx, (JSCFunctionMagic *)JsPainterGetProp, props[i], 0, JS_CFUNC_getter_magic, i);
        JS_DefinePropertyGetSet(ctx, obj, atom, getter, JS_UNDEFINED, JS_PROP_ENUMERABLE);
        JS_FreeAtom(ctx, atom);
    }

    FoliaDefineMethod(ctx, obj, "layer", JsPainterLayer, 1);
    FoliaDefineMethod(ctx, obj, "glyph", JsPainterGlyph, 15);
    FoliaDefineMethod(ctx, obj, "glyphCentered", JsPainterGlyphCentered, 13);
    FoliaDefineMethod(ctx, obj, "glyphQuad", JsPainterGlyphQuad, 21);
    FoliaDefineMethod(ctx, obj, "text", JsPainterText, 11);
    FoliaDefineMethod(ctx, obj, "rect", JsPainterRect, 10);
    FoliaDefineMethod(ctx, obj, "circle", JsPainterCircle, 7);
    FoliaDefineMethod(ctx, obj, "ring", JsPainterRing, 8);
    FoliaDefineMethod(ctx, obj, "line", JsPainterLine, 9);
    FoliaDefineMethod(ctx, obj, "triangle", JsPainterTriangle, 10);
    FoliaDefineMethod(ctx, obj, "cover", JsPainterCover, 7);
    FoliaDefineMethod(ctx, obj, "transformFrom", JsPainterTransformFrom, 7);
    FoliaDefineMethod(ctx, obj, "affineFrom", JsPainterAffineFrom, 7);
    FoliaDefineMethod(ctx, obj, "fadeFrom", JsPainterFadeFrom, 3);
    FoliaDefineMethod(ctx, obj, "railMaskFrom", JsPainterRailMaskFrom, 3);
    FoliaDefineMethod(ctx, obj, "setBloom", JsPainterSetBloom, 1);

    JS_PreventExtensions(ctx, obj);
    s->painterObj = obj;
    return true;
}

void FoliaBeginPainterFrame(FoliaScriptSession *s, const FoliaScriptFrameInput *input, const FoliaScriptFrameBuffers *buffers)
{
    FoliaPainterState *p = &s->painter;
    memset(p, 0, sizeof(*p));
    p->active = true;
    p->currentLayer = FOLIA_LAYER_MAIN;
    p->slices[0] = buffers->background.items; p->capacities[0] = buffers->background.capacity;
    p->slices[1] = buffers->bloom.items;      p->capacities[1] = buffers->bloom.capacity;
    p->slices[2] = buffers->main.items;       p->capacities[2] = buffers->main.capacity;
    p->slices[3] = buffers->hud.items;        p->capacities[3] = buffers->hud.capacity;
    p->maxMutations = s->config.maxFrameMutations ? s->config.maxFrameMutations : FOLIA_DEFAULT_MAX_MUTATIONS;
    p->widthDip = input->widthDip;
    p->heightDip = input->heightDip;
    float maxInset = fmaxf(0.0f, input->heightDip * 0.45f);
    p->bottomInsetDip = FoliaClampF(input->bottomInsetDip, 0.0f, maxInset);
    p->usableHeightDip = fmaxf(1.0f, input->heightDip - p->bottomInsetDip);
    p->bloomStrength = FoliaClampF(s->config.defaultBloomStrength, 0.0f, 3.0f);
    p->bloomAllowed = (s->config.capabilityFlags & FOLIA_CAP_BLOOM) != 0;
}

void FoliaEndPainterFrame(FoliaScriptSession *s, FoliaScriptFrameOutput *output)
{
    FoliaPainterState *p = &s->painter;
    output->abiVersion = FOLIA_ABI_VERSION;
    output->structSize = sizeof(*output);
    output->flags = 0;
    output->rejectedWrites = p->rejectedWrites;
    output->backgroundCount = p->counts[0];
    output->bloomCount = p->counts[1];
    output->mainCount = p->counts[2];
    output->hudCount = p->counts[3];
    output->bloomStrength = p->bloomStrength;
    p->active = false;
}
