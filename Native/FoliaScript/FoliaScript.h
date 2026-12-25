#pragma once

#include <stdint.h>
#include <stddef.h>

#ifdef __cplusplus
extern "C" {
#endif

#if defined(_WIN32)
#define FOLIA_SCRIPT_EXPORT __declspec(dllexport)
#define FOLIA_SCRIPT_CALL __cdecl
#else
#define FOLIA_SCRIPT_EXPORT
#define FOLIA_SCRIPT_CALL
#endif

#define FOLIA_ABI_VERSION 1u
#define FOLIA_INVALID_INDEX UINT32_MAX
#define FOLIA_MAX_PARAMETERS 32u
#define FOLIA_MAX_TEXTURES 4u

/* Status / error codes */
#define FOLIA_OK 0
#define FOLIA_ERR_INVALID_ARG (-1)
#define FOLIA_ERR_ABI_MISMATCH (-2)
#define FOLIA_ERR_OOM (-3)
#define FOLIA_ERR_COMPILE (-4)
#define FOLIA_ERR_RUNTIME (-5)
#define FOLIA_ERR_TIMEOUT (-6)
#define FOLIA_ERR_CANCELLED (-7)
#define FOLIA_ERR_STACK_OVERFLOW (-8)
#define FOLIA_ERR_SECURITY (-9)
#define FOLIA_ERR_PROMISE_NOT_ALLOWED (-10)
#define FOLIA_ERR_MISSING_ENTRY (-11)
#define FOLIA_ERR_INVALID_OUTPUT (-12)
#define FOLIA_ERR_STATE (-13)
#define FOLIA_ERR_SOFT_BUDGET (-14)
#define FOLIA_ERR_BUFFER_TOO_SMALL (-15)

/* Error phases */
#define FOLIA_PHASE_NONE 0u
#define FOLIA_PHASE_CREATE 1u
#define FOLIA_PHASE_COMPILE 2u
#define FOLIA_PHASE_PREPARE 3u
#define FOLIA_PHASE_BIND_ATLAS 4u
#define FOLIA_PHASE_FRAME 5u

/* Capability flags in FoliaScriptConfig.capabilityFlags */
#define FOLIA_CAP_AUDIO (1u << 0)
#define FOLIA_CAP_ARTWORK (1u << 1)
#define FOLIA_CAP_PALETTE (1u << 2)
#define FOLIA_CAP_ITALIC_GLYPHS (1u << 3)
#define FOLIA_CAP_SHARED_BG (1u << 4)
#define FOLIA_CAP_SUBTITLE (1u << 5)
#define FOLIA_CAP_LINE_HANDOFF (1u << 6)
#define FOLIA_CAP_BLOOM (1u << 7)
#define FOLIA_CAP_RAYSCAPE (1u << 8)
#define FOLIA_CAP_SONIC (1u << 9)

/* FoliaScriptLine.flags */
#define FOLIA_LINE_WORD_SYNCED (1u << 0)
#define FOLIA_LINE_IS_CHORUS (1u << 1)
#define FOLIA_LINE_HAS_TRANSLATION (1u << 2)

/* FoliaScriptGlyph.flags */
#define FOLIA_GLYPH_HAS_ACTIVE_COLOR (1u << 0)
#define FOLIA_GLYPH_HAS_REAL_ITALIC (1u << 1)
#define FOLIA_GLYPH_TRANSLATION (1u << 2)

/* FoliaScriptFrameInput.flags */
#define FOLIA_FRAME_PLAYING (1u << 0)
#define FOLIA_FRAME_LYRICS_VISIBLE (1u << 1)
#define FOLIA_FRAME_LYRICS_PENDING (1u << 2)
#define FOLIA_FRAME_AUDIO_ENABLED (1u << 3)
#define FOLIA_FRAME_SEEK (1u << 4)
#define FOLIA_FRAME_LAYOUT_RESET (1u << 5)
#define FOLIA_FRAME_HDR_ENABLED (1u << 6)
#define FOLIA_FRAME_TEMPORAL_ENABLED (1u << 7)
#define FOLIA_FRAME_LIGHT_THEME (1u << 8)
#define FOLIA_FRAME_HAS_COVER (1u << 9)

/* ClassifyCodeUnit return bit flags */
#define FOLIA_CHAR_WHITESPACE (1u << 0)
#define FOLIA_CHAR_WORD_START (1u << 1)
#define FOLIA_CHAR_HAS_CJK (1u << 2)
#define FOLIA_CHAR_CATEGORY_SHIFT 8u
#define FOLIA_CHAR_CATEGORY_MASK 0xFFu

/* Layer identifiers */
#define FOLIA_LAYER_BACKGROUND 0u
#define FOLIA_LAYER_BLOOM 1u
#define FOLIA_LAYER_MAIN 2u
#define FOLIA_LAYER_HUD 3u

#pragma pack(push, 8)

typedef struct FoliaFloat4 {
    float x;
    float y;
    float z;
    float w;
} FoliaFloat4;

typedef struct FoliaStringRef {
    uint32_t offset;
    uint32_t length;
} FoliaStringRef;

typedef struct FoliaRange {
    uint32_t first;
    uint32_t count;
} FoliaRange;

typedef struct FoliaInstance {
    FoliaFloat4 rect;
    FoliaFloat4 uv;
    FoliaFloat4 color;
    FoliaFloat4 transform;
    FoliaFloat4 shape;
    FoliaFloat4 effect;
    FoliaFloat4 glyphData;
} FoliaInstance;

typedef struct FoliaScriptMetric {
    float u;
    float v;
    float uw;
    float vh;

    float width;
    float height;
    float advance;
    float bearingX;

    float bearingY;
    float canvasCenterY;
    float lineHeight;
    float alphabeticBaseline;

    uint32_t page;
    uint32_t flags;

    double planAdvance;
} FoliaScriptMetric;

typedef struct FoliaScriptGlyph {
    double start;
    double end;

    uint32_t normalMetric;
    uint32_t italicMetric;
    uint32_t wordIndex;
    uint32_t indexInLine;

    FoliaStringRef text;

    float offset;
    float activeR;
    float activeG;
    float activeB;

    uint32_t flags;
    uint32_t reserved;
} FoliaScriptGlyph;

typedef struct FoliaScriptWord {
    double start;
    double end;

    FoliaStringRef text;
    FoliaRange glyphs;
} FoliaScriptWord;

typedef struct FoliaScriptGrapheme {
    uint32_t utf16Start;
    uint32_t utf16Length;
    uint32_t normalMetric;
    uint32_t flags;
} FoliaScriptGrapheme;

typedef struct FoliaScriptLine {
    double start;
    double end;
    double renderEnd;

    FoliaStringRef text;
    FoliaStringRef translation;

    FoliaRange words;
    FoliaRange glyphs;
    FoliaRange translationGlyphs;
    FoliaRange graphemes;

    float enter;
    float exit;
    float hold;
    float width;
    float translationWidth;

    uint32_t timingMode;
    uint32_t flags;
    uint32_t reserved;
} FoliaScriptLine;

typedef struct FoliaScriptSongData {
    uint32_t abiVersion;
    uint32_t structSize;

    double duration;

    FoliaStringRef title;
    FoliaStringRef artist;

    const uint16_t *text;
    uint32_t textLength;
    uint32_t flags;

    const FoliaScriptLine *lines;
    uint32_t lineCount;
    uint32_t reserved0;

    const FoliaScriptWord *words;
    uint32_t wordCount;
    uint32_t reserved1;

    const FoliaScriptGlyph *glyphs;
    uint32_t glyphCount;
    uint32_t reserved2;

    const FoliaScriptMetric *metrics;
    uint32_t metricCount;
    uint32_t reserved3;

    const FoliaScriptGrapheme *graphemes;
    uint32_t graphemeCount;
    uint32_t reserved4;

    const FoliaFloat4 *palette;
    uint32_t paletteCount;
    uint32_t reserved5;

    const FoliaFloat4 *parameters;
    uint32_t parameterCount;
    uint32_t reserved6;

    float widthDip;
    float heightDip;
    float fontScale;
    float bottomInsetDip;

    double planWidth;
    double planFontScale;
} FoliaScriptSongData;

typedef struct FoliaScriptFrameInput {
    uint32_t abiVersion;
    uint32_t structSize;
    uint32_t flags;
    uint32_t frameIndex;

    double position;
    double stagePosition;
    double animationTime;
    double ambientTime;
    double handoffTime;
    double deltaTime;

    int32_t anchorLine;
    int32_t activeLine;
    uint32_t renderWidth;
    uint32_t renderHeight;

    float widthDip;
    float heightDip;
    float pixelsPerDip;
    float bottomInsetDip;

    float fontScale;
    float energy;
    float bass;
    float hdrPeakToWhite;

    const float *bands;
    uint32_t bandCount;
    uint32_t reserved0;

    const float *features;
    uint32_t featureCount;
    uint32_t reserved1;

    const FoliaFloat4 *parameters;
    uint32_t parameterCount;
    uint32_t reserved2;
} FoliaScriptFrameInput;

typedef struct FoliaScriptSlice {
    FoliaInstance *items;
    uint32_t capacity;
    uint32_t reserved;
} FoliaScriptSlice;

typedef struct FoliaScriptFrameBuffers {
    FoliaScriptSlice background;
    FoliaScriptSlice bloom;
    FoliaScriptSlice main;
    FoliaScriptSlice hud;
} FoliaScriptFrameBuffers;

typedef struct FoliaScriptFrameOutput {
    uint32_t abiVersion;
    uint32_t structSize;
    uint32_t flags;
    uint32_t rejectedWrites;

    uint32_t backgroundCount;
    uint32_t bloomCount;
    uint32_t mainCount;
    uint32_t hudCount;

    float bloomStrength;
    float reserved0;
    float reserved1;
    float reserved2;
} FoliaScriptFrameOutput;

typedef int32_t (FOLIA_SCRIPT_CALL *FoliaSegmentTextFn)(
    const uint16_t *text,
    int32_t length,
    int32_t *offsets,
    int32_t capacity);

typedef double (FOLIA_SCRIPT_CALL *FoliaPlanFromSingleFn)(float value);
typedef float (FOLIA_SCRIPT_CALL *FoliaPlanToSingleFn)(double value);
typedef uint32_t (FOLIA_SCRIPT_CALL *FoliaClassifyCodeUnitFn)(uint16_t codeUnit);

typedef struct FoliaScriptPrepareCallbacks {
    FoliaSegmentTextFn segmentText;
    FoliaPlanFromSingleFn planFromSingle;
    FoliaPlanToSingleFn planToSingle;
    FoliaClassifyCodeUnitFn classifyCodeUnit;
} FoliaScriptPrepareCallbacks;

typedef struct FoliaScriptConfig {
    uint32_t abiVersion;
    uint32_t structSize;
    uint32_t capabilityFlags;
    uint32_t maxFrameMutations;

    uint64_t memoryLimitBytes;
    uint64_t stackLimitBytes;
    uint64_t gcThresholdBytes;

    uint32_t compileTimeoutMs;
    uint32_t prepareTimeoutMs;
    uint32_t frameSoftBudgetUs;
    uint32_t frameHardTimeoutMs;

    float defaultBloomStrength;
    uint32_t reserved0;

    FoliaScriptPrepareCallbacks callbacks;
} FoliaScriptConfig;

typedef struct FoliaScriptError {
    int32_t code;
    uint32_t phase;
    int32_t line;
    int32_t column;
    char file[260];
    char message[1024];
    char stack[4096];
} FoliaScriptError;

typedef struct FoliaScriptStats {
    uint64_t currentAllocBytes;
    uint64_t peakAllocBytes;
    uint64_t allocCount;
    uint64_t freeCount;
    uint64_t lastFrameUs;
    uint64_t frameCount;
} FoliaScriptStats;

typedef struct FoliaScriptSession FoliaScriptSession;

#pragma pack(pop)

_Static_assert(sizeof(FoliaFloat4) == 16, "FoliaFloat4 size");
_Static_assert(sizeof(FoliaInstance) == 112, "FoliaInstance size");
_Static_assert(sizeof(FoliaScriptMetric) == 64, "FoliaScriptMetric size");
_Static_assert(sizeof(FoliaScriptGlyph) == 64, "FoliaScriptGlyph size");
_Static_assert(sizeof(FoliaScriptWord) == 32, "FoliaScriptWord size");
_Static_assert(sizeof(FoliaScriptGrapheme) == 16, "FoliaScriptGrapheme size");
_Static_assert(sizeof(FoliaScriptLine) == 104, "FoliaScriptLine size");
_Static_assert(sizeof(FoliaScriptSongData) == 192, "FoliaScriptSongData size");
_Static_assert(sizeof(FoliaScriptFrameInput) == 160, "FoliaScriptFrameInput size");
_Static_assert(sizeof(FoliaScriptSlice) == 16, "FoliaScriptSlice size");
_Static_assert(sizeof(FoliaScriptFrameBuffers) == 64, "FoliaScriptFrameBuffers size");
_Static_assert(sizeof(FoliaScriptFrameOutput) == 48, "FoliaScriptFrameOutput size");

FOLIA_SCRIPT_EXPORT uint32_t FOLIA_SCRIPT_CALL FoliaScript_GetAbiVersion(void);
FOLIA_SCRIPT_EXPORT const char * FOLIA_SCRIPT_CALL FoliaScript_GetEngineVersion(void);

FOLIA_SCRIPT_EXPORT int32_t FOLIA_SCRIPT_CALL FoliaScript_Create(
    const FoliaScriptConfig *config,
    FoliaScriptSession **outSession);

FOLIA_SCRIPT_EXPORT int32_t FOLIA_SCRIPT_CALL FoliaScript_Compile(
    FoliaScriptSession *session,
    const uint8_t *utf8Source,
    uint32_t sourceLength,
    const uint8_t *utf8FileName);

FOLIA_SCRIPT_EXPORT int32_t FOLIA_SCRIPT_CALL FoliaScript_Prepare(
    FoliaScriptSession *session,
    const FoliaScriptSongData *song);

FOLIA_SCRIPT_EXPORT int32_t FOLIA_SCRIPT_CALL FoliaScript_GetItalicRequests(
    FoliaScriptSession *session,
    uint32_t *glyphIndices,
    uint32_t capacity,
    uint32_t *outRequired);

FOLIA_SCRIPT_EXPORT int32_t FOLIA_SCRIPT_CALL FoliaScript_BindFinalAtlas(
    FoliaScriptSession *session,
    const FoliaScriptSongData *song);

FOLIA_SCRIPT_EXPORT int32_t FOLIA_SCRIPT_CALL FoliaScript_Frame(
    FoliaScriptSession *session,
    const FoliaScriptFrameInput *input,
    const FoliaScriptFrameBuffers *buffers,
    FoliaScriptFrameOutput *output);

FOLIA_SCRIPT_EXPORT int32_t FOLIA_SCRIPT_CALL FoliaScript_GetLastError(
    FoliaScriptSession *session,
    FoliaScriptError *outError);

FOLIA_SCRIPT_EXPORT int32_t FOLIA_SCRIPT_CALL FoliaScript_GetStats(
    FoliaScriptSession *session,
    FoliaScriptStats *outStats);

FOLIA_SCRIPT_EXPORT void FOLIA_SCRIPT_CALL FoliaScript_RequestCancel(
    FoliaScriptSession *session);

FOLIA_SCRIPT_EXPORT void FOLIA_SCRIPT_CALL FoliaScript_Destroy(
    FoliaScriptSession *session);

#ifdef __cplusplus
}
#endif
