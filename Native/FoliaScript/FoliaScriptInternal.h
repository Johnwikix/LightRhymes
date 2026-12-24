#pragma once

#include "FoliaScript.h"
#include "quickjs.h"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <stdbool.h>
#include <math.h>
#include <string.h>
#include <stdio.h>
#include <stdlib.h>

#define FOLIA_DEFAULT_MEMORY_LIMIT (32ULL * 1024ULL * 1024ULL)
#define FOLIA_DEFAULT_STACK_LIMIT (256ULL * 1024ULL)
#define FOLIA_DEFAULT_GC_THRESHOLD (4ULL * 1024ULL * 1024ULL)
#define FOLIA_DEFAULT_COMPILE_TIMEOUT_MS 500u
#define FOLIA_DEFAULT_PREPARE_TIMEOUT_MS 1000u
#define FOLIA_DEFAULT_FRAME_SOFT_BUDGET_US 2000u
#define FOLIA_DEFAULT_FRAME_HARD_TIMEOUT_MS 8u
#define FOLIA_DEFAULT_MAX_MUTATIONS 65536u
#define FOLIA_MAX_SOURCE_BYTES (512u * 1024u)
#define FOLIA_MIN_STACK_HEADROOM (64u * 1024u)

#define FOLIA_MAX_LINES 4096u
#define FOLIA_MAX_WORDS 65536u
#define FOLIA_MAX_GLYPHS 131072u
#define FOLIA_MAX_METRICS 131072u
#define FOLIA_MAX_GRAPHEMES 262144u
#define FOLIA_MAX_TEXT_UNITS 1048576u

typedef struct FoliaScriptInterrupt {
    volatile LONG cancelled;
    volatile LONG timedOut;
    int64_t deadlineTicks;
} FoliaScriptInterrupt;

typedef struct FoliaAllocState {
    uint64_t currentBytes;
    uint64_t peakBytes;
    uint64_t allocCount;
    uint64_t freeCount;
    uint64_t limitBytes;
    volatile LONG oomHit;
} FoliaAllocState;

typedef struct FoliaMetricCopy {
    uint32_t metricCount;
    FoliaScriptMetric *metrics;
} FoliaMetricCopy;

typedef struct FoliaSongSnapshot {
    uint32_t lineCount;
    uint32_t wordCount;
    uint32_t glyphCount;
    uint32_t metricCount;
    uint32_t graphemeCount;
    uint32_t textLength;
    uint32_t paletteCount;
    uint32_t parameterCount;
    double duration;
    float widthDip;
    float heightDip;
    float fontScale;
    float bottomInsetDip;
    double planWidth;
    double planFontScale;
    FoliaStringRef title;
    FoliaStringRef artist;
    uint16_t *text;
    FoliaScriptLine *lines;
    FoliaScriptWord *words;
    FoliaScriptGlyph *glyphs;
    FoliaScriptMetric *metrics;
    FoliaScriptGrapheme *graphemes;
    FoliaFloat4 *palette;
    FoliaFloat4 *parameters;
} FoliaSongSnapshot;

typedef struct FoliaPainterState {
    bool active;
    uint32_t currentLayer;
    uint32_t counts[4];
    uint32_t capacities[4];
    FoliaInstance *slices[4];
    uint32_t mutations;
    uint32_t maxMutations;
    uint32_t rejectedWrites;
    float widthDip;
    float heightDip;
    float bottomInsetDip;
    float usableHeightDip;
    float bloomStrength;
    bool bloomAllowed;
    bool faulted;
} FoliaPainterState;

struct FoliaScriptSession {
    FoliaAllocState alloc;
    FoliaScriptConfig config;
    FoliaScriptInterrupt interrupt;
    FoliaScriptError lastError;

    JSRuntime *rt;
    JSContext *ctx;
    JSValue onPrepareFn;
    JSValue onFrameFn;
    JSValue mathObj;
    JSValue frameObj;
    JSValue painterObj;

    bool compiled;
    bool prepared;
    bool faulted;
    bool inPrepare;
    bool inFrame;
    bool sandboxLocked;
    char scriptFileName[260];

    FoliaSongSnapshot song;
    const FoliaScriptFrameInput *activeFrame;
    FoliaPainterState painter;

    /* Deduplicated glyph indices requested via api.requestItalic(glyphIndex) during onPrepare */
    uint32_t *italicRequests;
    uint32_t italicRequestCount;
    uint32_t italicRequestCapacity;
    uint8_t *italicSeenBitmap;
    uint32_t italicSeenBytes;

    /* Reusable palette cache (sRGB) for frame.palette(i, c) */
    FoliaFloat4 palette[10];
    uint32_t paletteCount;

    int64_t qpcFreq;
    uint64_t lastFrameUs;
    uint64_t frameCount;
};

/* FoliaScriptRuntime.c */
void FoliaUtf8CopyTrunc(char *dst, size_t dstSize, const char *src, size_t srcLen);
void FoliaClearError(FoliaScriptSession *s);
void FoliaSetError(FoliaScriptSession *s, int32_t code, uint32_t phase, int32_t line, int32_t column, const char *file, const char *message);
void FoliaCaptureJsException(FoliaScriptSession *s, uint32_t phase, int32_t fallbackCode);
bool FoliaCheckThreadStack(const FoliaScriptSession *s);
void FoliaBeginTimeout(FoliaScriptSession *s, uint32_t timeoutMs);
void FoliaEndTimeout(FoliaScriptSession *s);
int FoliaInterruptHandler(JSContext *ctx, void *opaque);
const JSMallocFunctions *FoliaGetMallocFunctions(void);
int32_t FoliaClassifyInterruptError(FoliaScriptSession *s, uint32_t phase);

/* FoliaScriptSandbox.c */
bool FoliaInstallSandbox(FoliaScriptSession *s);

/* FoliaScriptSong.c */
bool FoliaCopySongSnapshot(FoliaScriptSession *s, const FoliaScriptSongData *src);
void FoliaFreeSongSnapshot(FoliaScriptSession *s);
bool FoliaBindFinalSongMetrics(FoliaScriptSession *s, const FoliaScriptSongData *src);
bool FoliaAddItalicRequest(FoliaScriptSession *s, uint32_t glyphIndex);
JSValue FoliaBuildSongJsObject(FoliaScriptSession *s);
JSValue FoliaBuildPrepareApiJsObject(FoliaScriptSession *s);
void FoliaInvalidatePrepareApi(FoliaScriptSession *s, JSValue apiObj);
bool FoliaRegisterFrameObject(FoliaScriptSession *s);
bool FoliaRegisterMathObject(FoliaScriptSession *s);

/* FoliaScriptPainter.c */
bool FoliaRegisterPainterObject(FoliaScriptSession *s);
void FoliaBeginPainterFrame(FoliaScriptSession *s, const FoliaScriptFrameInput *input, const FoliaScriptFrameBuffers *buffers);
void FoliaEndPainterFrame(FoliaScriptSession *s, FoliaScriptFrameOutput *output);

/* Strict JS number / bool helpers that never invoke arbitrary user valueOf() */
static inline bool FoliaStrictDouble(JSContext *ctx, JSValueConst v, double *out)
{
    if (!JS_IsNumber(v)) {
        JS_ThrowTypeError(ctx, "Expected a number.");
        return false;
    }
    double d = 0.0;
    if (JS_ToFloat64(ctx, &d, v) != 0)
        return false;
    if (!isfinite(d)) {
        JS_ThrowRangeError(ctx, "Number must be finite.");
        return false;
    }
    *out = d;
    return true;
}

static inline bool FoliaStrictInt32(JSContext *ctx, JSValueConst v, int32_t *out)
{
    double d = 0.0;
    if (!FoliaStrictDouble(ctx, v, &d))
        return false;
    if (d < -2147483648.0 || d > 2147483647.0 || floor(d) != d) {
        JS_ThrowRangeError(ctx, "Expected an integer.");
        return false;
    }
    *out = (int32_t)d;
    return true;
}

static inline bool FoliaStrictUInt32(JSContext *ctx, JSValueConst v, uint32_t *out)
{
    double d = 0.0;
    if (!FoliaStrictDouble(ctx, v, &d))
        return false;
    if (d < 0.0 || d > 4294967295.0 || floor(d) != d) {
        JS_ThrowRangeError(ctx, "Expected a non-negative integer.");
        return false;
    }
    *out = (uint32_t)d;
    return true;
}

static inline bool FoliaStrictBool(JSContext *ctx, JSValueConst v, bool *out)
{
    if (!JS_IsBool(v)) {
        JS_ThrowTypeError(ctx, "Expected a boolean.");
        return false;
    }
    *out = JS_ToBool(ctx, v) != 0;
    return true;
}

static inline bool FoliaOptDouble(JSContext *ctx, int argc, JSValueConst *argv, int idx, double def, double *out)
{
    if (idx >= argc || JS_IsUndefined(argv[idx])) {
        *out = def;
        return true;
    }
    return FoliaStrictDouble(ctx, argv[idx], out);
}

static inline bool FoliaOptBool(JSContext *ctx, int argc, JSValueConst *argv, int idx, bool def, bool *out)
{
    if (idx >= argc || JS_IsUndefined(argv[idx])) {
        *out = def;
        return true;
    }
    return FoliaStrictBool(ctx, argv[idx], out);
}

static inline float FoliaClampF(float x, float lo, float hi)
{
    if (x < lo) return lo;
    if (x > hi) return hi;
    return x;
}

static inline bool FoliaRangeValid(uint32_t first, uint32_t len, uint32_t total)
{
    return first <= total && len <= total - first;
}

static inline bool FoliaDefineReadOnly(JSContext *ctx, JSValueConst obj, const char *name, JSValue val)
{
    return JS_DefinePropertyValueStr(ctx, obj, name, val, JS_PROP_ENUMERABLE) >= 0;
}

static inline bool FoliaDefineMethod(JSContext *ctx, JSValueConst obj, const char *name, JSCFunction *fn, int len)
{
    JSValue f = JS_NewCFunction(ctx, fn, name, len);
    if (JS_IsException(f)) return false;
    return JS_DefinePropertyValueStr(ctx, obj, name, f, JS_PROP_ENUMERABLE) >= 0;
}

static inline bool FoliaDefineMethodMagic(JSContext *ctx, JSValueConst obj, const char *name, JSCFunctionMagic *fn, int len, int magic)
{
    JSValue f = JS_NewCFunctionMagic(ctx, fn, name, len, JS_CFUNC_generic_magic, magic);
    if (JS_IsException(f)) return false;
    return JS_DefinePropertyValueStr(ctx, obj, name, f, JS_PROP_ENUMERABLE) >= 0;
}
