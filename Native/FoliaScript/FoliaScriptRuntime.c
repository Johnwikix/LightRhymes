#include "FoliaScriptInternal.h"

/* Ensure malloc usable size works reliably with MSVC UCRT. */
#include <malloc.h>

static void *FoliaMalloc(void *opaque, size_t size)
{
    FoliaAllocState *a = (FoliaAllocState *)opaque;
    if (size == 0) size = 1;
    if (a->limitBytes != 0 && (size > a->limitBytes || a->currentBytes > a->limitBytes - size)) {
        InterlockedExchange(&a->oomHit, 1);
        return NULL;
    }
    void *ptr = malloc(size);
    if (!ptr) {
        InterlockedExchange(&a->oomHit, 1);
        return NULL;
    }
    size_t usable = _msize(ptr);
    if (a->limitBytes != 0 && usable > a->limitBytes - a->currentBytes) {
        free(ptr);
        InterlockedExchange(&a->oomHit, 1);
        return NULL;
    }
    a->currentBytes += usable;
    if (a->currentBytes > a->peakBytes) a->peakBytes = a->currentBytes;
    a->allocCount++;
    return ptr;
}

static void *FoliaCalloc(void *opaque, size_t count, size_t size)
{
    if (count != 0 && size > SIZE_MAX / count) return NULL;
    size_t total = count * size;
    void *ptr = FoliaMalloc(opaque, total);
    if (ptr && total > 0) memset(ptr, 0, total);
    return ptr;
}

static void FoliaFree(void *opaque, void *ptr)
{
    FoliaAllocState *a = (FoliaAllocState *)opaque;
    if (!ptr) return;
    size_t usable = _msize(ptr);
    if (a->currentBytes >= usable) a->currentBytes -= usable;
    else a->currentBytes = 0;
    a->freeCount++;
    free(ptr);
}

static void *FoliaRealloc(void *opaque, void *ptr, size_t size)
{
    FoliaAllocState *a = (FoliaAllocState *)opaque;
    if (!ptr) return FoliaMalloc(opaque, size);
    if (size == 0) {
        FoliaFree(opaque, ptr);
        return NULL;
    }
    size_t oldUsable = _msize(ptr);
    if (size > oldUsable && a->limitBytes != 0) {
        size_t grow = size - oldUsable;
        if (grow > a->limitBytes || a->currentBytes > a->limitBytes - grow) {
            InterlockedExchange(&a->oomHit, 1);
            return NULL;
        }
    }
    void *next = realloc(ptr, size);
    if (!next) {
        InterlockedExchange(&a->oomHit, 1);
        return NULL;
    }
    size_t newUsable = _msize(next);
    if (newUsable >= oldUsable) {
        a->currentBytes += (newUsable - oldUsable);
        if (a->currentBytes > a->peakBytes) a->peakBytes = a->currentBytes;
    } else {
        size_t shrink = oldUsable - newUsable;
        if (a->currentBytes >= shrink) a->currentBytes -= shrink;
        else a->currentBytes = 0;
    }
    return next;
}

static size_t FoliaMallocUsableSize(const void *ptr)
{
    return ptr ? _msize((void *)ptr) : 0;
}

static const JSMallocFunctions g_mallocFuncs = {
    FoliaCalloc,
    FoliaMalloc,
    FoliaFree,
    FoliaRealloc,
    FoliaMallocUsableSize
};

const JSMallocFunctions *FoliaGetMallocFunctions(void)
{
    return &g_mallocFuncs;
}

void FoliaUtf8CopyTrunc(char *dst, size_t dstSize, const char *src, size_t srcLen)
{
    if (!dst || dstSize == 0) return;
    if (!src || srcLen == 0) {
        dst[0] = '\0';
        return;
    }
    size_t maxCopy = dstSize - 1;
    if (srcLen > maxCopy) {
        srcLen = maxCopy;
        /* Walk back to a valid UTF-8 character boundary. */
        while (srcLen > 0 && ((unsigned char)src[srcLen] & 0xC0u) == 0x80u)
            srcLen--;
    }
    memcpy(dst, src, srcLen);
    dst[srcLen] = '\0';
}

void FoliaClearError(FoliaScriptSession *s)
{
    memset(&s->lastError, 0, sizeof(s->lastError));
    InterlockedExchange(&s->alloc.oomHit, 0);
}

void FoliaSetError(FoliaScriptSession *s, int32_t code, uint32_t phase, int32_t line, int32_t column, const char *file, const char *message)
{
    s->lastError.code = code;
    s->lastError.phase = phase;
    s->lastError.line = line;
    s->lastError.column = column;
    FoliaUtf8CopyTrunc(s->lastError.file, sizeof(s->lastError.file), file ? file : s->scriptFileName, file ? strlen(file) : strlen(s->scriptFileName));
    FoliaUtf8CopyTrunc(s->lastError.message, sizeof(s->lastError.message), message ? message : "", message ? strlen(message) : 0);
    s->lastError.stack[0] = '\0';
}

static void ParseLocationFromStack(const char *stack, const char *defaultFile, int32_t *outLine, int32_t *outCol, char *outFile, size_t outFileSize)
{
    *outLine = 0;
    *outCol = 0;
    FoliaUtf8CopyTrunc(outFile, outFileSize, defaultFile ? defaultFile : "", defaultFile ? strlen(defaultFile) : 0);
    if (!stack || !*stack) return;

    /* QuickJS stack lines look like:
       "    at func (file.js:12:34)"
       "    at file.js:12:34" */
    const char *p = stack;
    while (*p) {
        const char *nl = strchr(p, '\n');
        const char *lineEnd = nl ? nl : p + strlen(p);
        while (lineEnd > p && (lineEnd[-1] == '\r' || lineEnd[-1] == ' ' || lineEnd[-1] == '\t'))
            lineEnd--;

        const char *spanStart = NULL;
        const char *spanEnd = NULL;

        const char *open = strchr(p, '(');
        if (open && open < lineEnd) {
            const char *close = strchr(open + 1, ')');
            if (close && close <= lineEnd) {
                spanStart = open + 1;
                spanEnd = close;
            }
        } else {
            const char *at = strstr(p, "at ");
            if (at && at + 3 < lineEnd) {
                spanStart = at + 3;
                while (spanStart < lineEnd && *spanStart == ' ') spanStart++;
                spanEnd = lineEnd;
            }
        }

        if (spanStart && spanEnd > spanStart) {
            const char *c1 = NULL;
            const char *c2 = NULL;
            for (const char *q = spanEnd - 1; q > spanStart; --q) {
                if (*q == ':') {
                    if (!c1) c1 = q;
                    else { c2 = q; break; }
                }
            }
            if (c1) {
                int line = 0, col = 0;
                const char *fileEnd = c1;
                if (c2) {
                    line = atoi(c2 + 1);
                    col = atoi(c1 + 1);
                    fileEnd = c2;
                } else {
                    line = atoi(c1 + 1);
                }
                if (line > 0) {
                    *outLine = line;
                    *outCol = col;
                    if (fileEnd > spanStart)
                        FoliaUtf8CopyTrunc(outFile, outFileSize, spanStart, (size_t)(fileEnd - spanStart));
                    return;
                }
            }
        }

        if (!nl) break;
        p = nl + 1;
    }
}

int32_t FoliaClassifyInterruptError(FoliaScriptSession *s, uint32_t phase)
{
    if (InterlockedCompareExchange(&s->interrupt.cancelled, 0, 0) != 0)
        return FOLIA_ERR_CANCELLED;
    if (InterlockedCompareExchange(&s->interrupt.timedOut, 0, 0) != 0)
        return FOLIA_ERR_TIMEOUT;
    if (phase == FOLIA_PHASE_COMPILE) return FOLIA_ERR_COMPILE;
    return FOLIA_ERR_RUNTIME;
}

void FoliaCaptureJsException(FoliaScriptSession *s, uint32_t phase, int32_t fallbackCode)
{
    if (!s || !s->ctx) return;

    int32_t code = fallbackCode;
    if (InterlockedCompareExchange(&s->interrupt.cancelled, 0, 0) != 0) {
        JSValue exc = JS_GetException(s->ctx);
        JS_FreeValue(s->ctx, exc);
        FoliaSetError(s, FOLIA_ERR_CANCELLED, phase, 0, 0, s->scriptFileName, "Script execution was cancelled.");
        return;
    }
    if (InterlockedCompareExchange(&s->interrupt.timedOut, 0, 0) != 0) {
        JSValue exc = JS_GetException(s->ctx);
        JS_FreeValue(s->ctx, exc);
        FoliaSetError(s, FOLIA_ERR_TIMEOUT, phase, 0, 0, s->scriptFileName, "Script execution timed out.");
        return;
    }
    if (InterlockedCompareExchange(&s->alloc.oomHit, 0, 0) != 0) {
        JSValue exc = JS_GetException(s->ctx);
        JS_FreeValue(s->ctx, exc);
        FoliaSetError(s, FOLIA_ERR_OOM, phase, 0, 0, s->scriptFileName, "Script exceeded memory limit.");
        return;
    }

    JSValue exc = JS_GetException(s->ctx);
    const char *msg = NULL;
    const char *stack = NULL;
    size_t msgLen = 0, stackLen = 0;
    JSValue stackVal = JS_UNDEFINED;

    /* Error getters and toString can also execute authored code. */
    FoliaBeginTimeout(s, s->config.frameHardTimeoutMs);
    if (JS_IsObject(exc)) {
        JSValue nameVal = JS_GetPropertyStr(s->ctx, exc, "name");
        if (JS_IsString(nameVal)) {
            const char *nameStr = JS_ToCString(s->ctx, nameVal);
            if (nameStr) {
                if (strcmp(nameStr, "SecurityError") == 0) code = FOLIA_ERR_SECURITY;
                JS_FreeCString(s->ctx, nameStr);
            }
        }
        JS_FreeValue(s->ctx, nameVal);
        if (!JS_HasException(s->ctx))
            stackVal = JS_GetPropertyStr(s->ctx, exc, "stack");
        if (JS_IsString(stackVal))
            stack = JS_ToCStringLen(s->ctx, &stackLen, stackVal);
    }

    if (!JS_HasException(s->ctx))
        msg = JS_ToCStringLen(s->ctx, &msgLen, exc);
    FoliaEndTimeout(s);
    /* A script controls both strings. Bound all location scans to the ABI
       buffers, especially for multiline errors outside the VM interrupt loop. */
    FoliaUtf8CopyTrunc(s->lastError.message, sizeof(s->lastError.message), msg ? msg : "JavaScript error", msg ? msgLen : 16);
    FoliaUtf8CopyTrunc(s->lastError.stack, sizeof(s->lastError.stack), stack, stackLen);
    if (msg) JS_FreeCString(s->ctx, msg);
    if (stack) JS_FreeCString(s->ctx, stack);
    JS_FreeValue(s->ctx, stackVal);
    JS_FreeValue(s->ctx, exc);
    if (JS_HasException(s->ctx))
        JS_FreeValue(s->ctx, JS_GetException(s->ctx));
    if (InterlockedCompareExchange(&s->interrupt.timedOut, 0, 0) != 0) {
        FoliaSetError(s, FOLIA_ERR_TIMEOUT, phase, 0, 0, s->scriptFileName, "Script error handling timed out.");
        return;
    }

    msg = s->lastError.message;
    stack = s->lastError.stack;
    if (strstr(msg, "stack overflow") != NULL || strstr(msg, "Maximum call stack size exceeded") != NULL)
        code = FOLIA_ERR_STACK_OVERFLOW;
    else if (strstr(msg, "out of memory") != NULL)
        code = FOLIA_ERR_OOM;

    int32_t line = 0, col = 0;
    char file[260];
    ParseLocationFromStack(stack, s->scriptFileName, &line, &col, file, sizeof(file));

    /* QuickJS SyntaxError sometimes embeds "(file:line)" in message without a stack. */
    if (line == 0)
        ParseLocationFromStack(msg, s->scriptFileName, &line, &col, file, sizeof(file));

    s->lastError.code = code;
    s->lastError.phase = phase;
    s->lastError.line = line;
    s->lastError.column = col;
    FoliaUtf8CopyTrunc(s->lastError.file, sizeof(s->lastError.file), file, strlen(file));
}

bool FoliaCheckThreadStack(const FoliaScriptSession *s)
{
    ULONG_PTR low = 0, high = 0;
    GetCurrentThreadStackLimits(&low, &high);
    ULONG_PTR current = (ULONG_PTR)&low;
    if (current <= low) return false;
    ULONG_PTR available = current - low;
    size_t required = (size_t)s->config.stackLimitBytes + FOLIA_MIN_STACK_HEADROOM;
    return available >= required;
}

void FoliaBeginTimeout(FoliaScriptSession *s, uint32_t timeoutMs)
{
    InterlockedExchange(&s->interrupt.timedOut, 0);
    if (timeoutMs == 0 || s->qpcFreq <= 0) {
        s->interrupt.deadlineTicks = INT64_MAX;
        return;
    }
    LARGE_INTEGER now;
    QueryPerformanceCounter(&now);
    int64_t delta = (s->qpcFreq * (int64_t)timeoutMs) / 1000;
    if (delta < 1) delta = 1;
    s->interrupt.deadlineTicks = now.QuadPart + delta;
}

void FoliaEndTimeout(FoliaScriptSession *s)
{
    s->interrupt.deadlineTicks = INT64_MAX;
}

int FoliaInterruptHandler(JSContext *ctx, void *opaque)
{
    (void)ctx;
    FoliaScriptSession *s = (FoliaScriptSession *)opaque;
    if (!s) return 0;
    if (InterlockedCompareExchange(&s->interrupt.cancelled, 0, 0) != 0)
        return 1;
    if (s->interrupt.deadlineTicks != INT64_MAX) {
        LARGE_INTEGER now;
        QueryPerformanceCounter(&now);
        if (now.QuadPart >= s->interrupt.deadlineTicks) {
            InterlockedExchange(&s->interrupt.timedOut, 1);
            return 1;
        }
    }
    return 0;
}
