#include "FoliaScriptInternal.h"

FOLIA_SCRIPT_EXPORT uint32_t FOLIA_SCRIPT_CALL FoliaScript_GetAbiVersion(void)
{
    return FOLIA_ABI_VERSION;
}

FOLIA_SCRIPT_EXPORT const char * FOLIA_SCRIPT_CALL FoliaScript_GetEngineVersion(void)
{
    return JS_GetVersion();
}

FOLIA_SCRIPT_EXPORT int32_t FOLIA_SCRIPT_CALL FoliaScript_Create(
    const FoliaScriptConfig *config,
    FoliaScriptSession **outSession)
{
    if (!config || !outSession) return FOLIA_ERR_INVALID_ARG;
    *outSession = NULL;
    if (config->abiVersion != FOLIA_ABI_VERSION || config->structSize != sizeof(FoliaScriptConfig))
        return FOLIA_ERR_ABI_MISMATCH;

    FoliaScriptSession *s = (FoliaScriptSession *)calloc(1, sizeof(FoliaScriptSession));
    if (!s) return FOLIA_ERR_OOM;

    s->config = *config;
    if (s->config.memoryLimitBytes == 0) s->config.memoryLimitBytes = FOLIA_DEFAULT_MEMORY_LIMIT;
    if (s->config.stackLimitBytes == 0) s->config.stackLimitBytes = FOLIA_DEFAULT_STACK_LIMIT;
    if (s->config.gcThresholdBytes == 0) s->config.gcThresholdBytes = FOLIA_DEFAULT_GC_THRESHOLD;
    if (s->config.compileTimeoutMs == 0) s->config.compileTimeoutMs = FOLIA_DEFAULT_COMPILE_TIMEOUT_MS;
    if (s->config.prepareTimeoutMs == 0) s->config.prepareTimeoutMs = FOLIA_DEFAULT_PREPARE_TIMEOUT_MS;
    if (s->config.frameSoftBudgetUs == 0) s->config.frameSoftBudgetUs = FOLIA_DEFAULT_FRAME_SOFT_BUDGET_US;
    if (s->config.frameHardTimeoutMs == 0) s->config.frameHardTimeoutMs = FOLIA_DEFAULT_FRAME_HARD_TIMEOUT_MS;
    if (s->config.maxFrameMutations == 0) s->config.maxFrameMutations = FOLIA_DEFAULT_MAX_MUTATIONS;

    s->alloc.limitBytes = s->config.memoryLimitBytes;
    s->interrupt.deadlineTicks = INT64_MAX;
    s->onPrepareFn = JS_UNDEFINED;
    s->onFrameFn = JS_UNDEFINED;
    s->mathObj = JS_UNDEFINED;
    s->frameObj = JS_UNDEFINED;
    s->painterObj = JS_UNDEFINED;

    LARGE_INTEGER freq;
    QueryPerformanceFrequency(&freq);
    s->qpcFreq = freq.QuadPart;

    if (!FoliaCheckThreadStack(s)) {
        free(s);
        return FOLIA_ERR_STACK_OVERFLOW;
    }

    s->rt = JS_NewRuntime2(FoliaGetMallocFunctions(), &s->alloc);
    if (!s->rt) {
        free(s);
        return FOLIA_ERR_OOM;
    }

    JS_SetMemoryLimit(s->rt, (size_t)s->config.memoryLimitBytes);
    JS_SetGCThreshold(s->rt, (size_t)s->config.gcThresholdBytes);
    JS_SetMaxStackSize(s->rt, (size_t)s->config.stackLimitBytes);
    JS_UpdateStackTop(s->rt);
    JS_SetInterruptHandler(s->rt, FoliaInterruptHandler, s);

    s->ctx = JS_NewContext(s->rt);
    if (!s->ctx) {
        JS_FreeRuntime(s->rt);
        free(s);
        return FOLIA_ERR_OOM;
    }
    JS_SetContextOpaque(s->ctx, s);

    if (!FoliaInstallSandbox(s)
        || !FoliaRegisterMathObject(s)
        || !FoliaRegisterFrameObject(s)
        || !FoliaRegisterPainterObject(s)) {
        FoliaScript_Destroy(s);
        return FOLIA_ERR_OOM;
    }

    *outSession = s;
    return FOLIA_OK;
}

FOLIA_SCRIPT_EXPORT int32_t FOLIA_SCRIPT_CALL FoliaScript_Compile(
    FoliaScriptSession *s,
    const uint8_t *utf8Source,
    uint32_t sourceLength,
    const uint8_t *utf8FileName)
{
    if (!s || !s->rt || !s->ctx || !utf8Source) return FOLIA_ERR_INVALID_ARG;
    if (s->compiled || s->faulted) return FOLIA_ERR_STATE;
    if (sourceLength > FOLIA_MAX_SOURCE_BYTES) {
        FoliaSetError(s, FOLIA_ERR_COMPILE, FOLIA_PHASE_COMPILE, 0, 0, (const char *)utf8FileName, "Script source exceeds 512 KiB limit.");
        return FOLIA_ERR_COMPILE;
    }
    if (!FoliaCheckThreadStack(s)) {
        FoliaSetError(s, FOLIA_ERR_STACK_OVERFLOW, FOLIA_PHASE_COMPILE, 0, 0, (const char *)utf8FileName, "Insufficient native thread stack.");
        s->faulted = true;
        return FOLIA_ERR_STACK_OVERFLOW;
    }

    FoliaClearError(s);
    JS_UpdateStackTop(s->rt);
    FoliaUtf8CopyTrunc(s->scriptFileName, sizeof(s->scriptFileName),
        utf8FileName ? (const char *)utf8FileName : "mode.js",
        utf8FileName ? strlen((const char *)utf8FileName) : 7);

    /* Ensure null-terminated buffer for JS_Eval. */
    char *buf = (char *)malloc((size_t)sourceLength + 1u);
    if (!buf) {
        FoliaSetError(s, FOLIA_ERR_OOM, FOLIA_PHASE_COMPILE, 0, 0, s->scriptFileName, "Out of memory allocating script buffer.");
        return FOLIA_ERR_OOM;
    }
    if (sourceLength > 0) memcpy(buf, utf8Source, sourceLength);
    buf[sourceLength] = '\0';

    FoliaBeginTimeout(s, s->config.compileTimeoutMs);
    JSValue result = JS_Eval(s->ctx, buf, sourceLength, s->scriptFileName, JS_EVAL_TYPE_GLOBAL | JS_EVAL_FLAG_STRICT);
    free(buf);

    if (JS_IsException(result)) {
        FoliaEndTimeout(s);
        int32_t fallback = FoliaClassifyInterruptError(s, FOLIA_PHASE_COMPILE);
        FoliaCaptureJsException(s, FOLIA_PHASE_COMPILE, fallback);
        if (s->lastError.code == FOLIA_ERR_OOM || s->lastError.code == FOLIA_ERR_TIMEOUT || s->lastError.code == FOLIA_ERR_STACK_OVERFLOW)
            s->faulted = true;
        return s->lastError.code;
    }

    if (JS_IsPromise(result)) {
        FoliaEndTimeout(s);
        JS_FreeValue(s->ctx, result);
        FoliaSetError(s, FOLIA_ERR_PROMISE_NOT_ALLOWED, FOLIA_PHASE_COMPILE, 0, 0, s->scriptFileName, "Top-level Promise is not permitted in Folia plugins.");
        return FOLIA_ERR_PROMISE_NOT_ALLOWED;
    }
    JS_FreeValue(s->ctx, result);

    /* Script-defined entry getters share the deadline with top-level evaluation. */
    bool rayscape = (s->config.capabilityFlags & (FOLIA_CAP_RAYSCAPE | FOLIA_CAP_SONIC)) != 0;
    JSValue global = JS_GetGlobalObject(s->ctx);
    JSValue prep = rayscape ? JS_UNDEFINED : JS_GetPropertyStr(s->ctx, global, "onPrepare");
    JSValue frame = JS_IsException(prep) ? JS_UNDEFINED : JS_GetPropertyStr(s->ctx, global, "onFrame");
    JS_FreeValue(s->ctx, global);
    FoliaEndTimeout(s);

    if (JS_IsException(prep) || JS_IsException(frame)) {
        JS_FreeValue(s->ctx, prep);
        JS_FreeValue(s->ctx, frame);
        FoliaCaptureJsException(s, FOLIA_PHASE_COMPILE, FoliaClassifyInterruptError(s, FOLIA_PHASE_COMPILE));
        s->faulted = true;
        return s->lastError.code;
    }

    if (!JS_IsUndefined(prep) && !JS_IsFunction(s->ctx, prep)) {
        JS_FreeValue(s->ctx, prep);
        JS_FreeValue(s->ctx, frame);
        FoliaSetError(s, FOLIA_ERR_MISSING_ENTRY, FOLIA_PHASE_COMPILE, 0, 0, s->scriptFileName, "onPrepare must be a function when defined.");
        return FOLIA_ERR_MISSING_ENTRY;
    }
    if (!JS_IsFunction(s->ctx, frame)) {
        JS_FreeValue(s->ctx, prep);
        JS_FreeValue(s->ctx, frame);
        FoliaSetError(s, FOLIA_ERR_MISSING_ENTRY, FOLIA_PHASE_COMPILE, 0, 0, s->scriptFileName,
            (s->config.capabilityFlags & FOLIA_CAP_SONIC) ? "Required function onFrame(frame, output) is missing." :
            rayscape ? "Required function onFrame(frame, scene) is missing." : "Required function onFrame(frame, painter) is missing.");
        return FOLIA_ERR_MISSING_ENTRY;
    }
    if (JS_IsAsyncFunction(frame) || (!JS_IsUndefined(prep) && JS_IsAsyncFunction(prep))) {
        JS_FreeValue(s->ctx, prep);
        JS_FreeValue(s->ctx, frame);
        FoliaSetError(s, FOLIA_ERR_PROMISE_NOT_ALLOWED, FOLIA_PHASE_COMPILE, 0, 0, s->scriptFileName, "async onPrepare/onFrame functions are not permitted.");
        return FOLIA_ERR_PROMISE_NOT_ALLOWED;
    }

    s->onPrepareFn = prep;
    s->onFrameFn = frame;
    s->compiled = true;
    /* A scene has no lyric atlas or onPrepare song snapshot. */
    if (rayscape) s->prepared = true;
    return FOLIA_OK;
}

FOLIA_SCRIPT_EXPORT int32_t FOLIA_SCRIPT_CALL FoliaScript_Prepare(
    FoliaScriptSession *s,
    const FoliaScriptSongData *song)
{
    if (!s || !s->rt || !s->ctx || !song) return FOLIA_ERR_INVALID_ARG;
    if (song->abiVersion != FOLIA_ABI_VERSION || song->structSize != sizeof(FoliaScriptSongData))
        return FOLIA_ERR_ABI_MISMATCH;
    if (!s->compiled || s->faulted) return FOLIA_ERR_STATE;
    if (!FoliaCheckThreadStack(s)) {
        FoliaSetError(s, FOLIA_ERR_STACK_OVERFLOW, FOLIA_PHASE_PREPARE, 0, 0, s->scriptFileName, "Insufficient native thread stack.");
        s->faulted = true;
        return FOLIA_ERR_STACK_OVERFLOW;
    }

    FoliaClearError(s);
    JS_UpdateStackTop(s->rt);

    if (!FoliaCopySongSnapshot(s, song)) {
        FoliaSetError(s, FOLIA_ERR_INVALID_ARG, FOLIA_PHASE_PREPARE, 0, 0, s->scriptFileName, "Invalid or oversized song snapshot.");
        return FOLIA_ERR_INVALID_ARG;
    }

    if (JS_IsUndefined(s->onPrepareFn)) {
        s->prepared = true;
        return FOLIA_OK;
    }

    s->inPrepare = true;
    FoliaBeginTimeout(s, s->config.prepareTimeoutMs);

    JSValue songObj = FoliaBuildSongJsObject(s);
    JSValue apiObj = FoliaBuildPrepareApiJsObject(s);
    if (JS_IsException(songObj) || JS_IsException(apiObj)) {
        FoliaEndTimeout(s);
        s->inPrepare = false;
        JS_FreeValue(s->ctx, songObj);
        JS_FreeValue(s->ctx, apiObj);
        int32_t fallback = FoliaClassifyInterruptError(s, FOLIA_PHASE_PREPARE);
        FoliaCaptureJsException(s, FOLIA_PHASE_PREPARE, fallback);
        if (s->lastError.code == FOLIA_ERR_OOM || s->lastError.code == FOLIA_ERR_TIMEOUT)
            s->faulted = true;
        return s->lastError.code;
    }

    JSValue args[2] = { songObj, apiObj };
    JSValue ret = JS_Call(s->ctx, s->onPrepareFn, JS_UNDEFINED, 2, args);
    FoliaEndTimeout(s);
    s->inPrepare = false;
    FoliaInvalidatePrepareApi(s, apiObj);
    JS_FreeValue(s->ctx, songObj);
    JS_FreeValue(s->ctx, apiObj);

    if (JS_IsException(ret)) {
        int32_t fallback = FoliaClassifyInterruptError(s, FOLIA_PHASE_PREPARE);
        FoliaCaptureJsException(s, FOLIA_PHASE_PREPARE, fallback);
        if (s->lastError.code == FOLIA_ERR_OOM || s->lastError.code == FOLIA_ERR_TIMEOUT || s->lastError.code == FOLIA_ERR_STACK_OVERFLOW)
            s->faulted = true;
        return s->lastError.code;
    }
    if (JS_IsPromise(ret)) {
        JS_FreeValue(s->ctx, ret);
        FoliaSetError(s, FOLIA_ERR_PROMISE_NOT_ALLOWED, FOLIA_PHASE_PREPARE, 0, 0, s->scriptFileName, "onPrepare must not return a Promise.");
        return FOLIA_ERR_PROMISE_NOT_ALLOWED;
    }
    JS_FreeValue(s->ctx, ret);
    s->prepared = true;
    return FOLIA_OK;
}

FOLIA_SCRIPT_EXPORT int32_t FOLIA_SCRIPT_CALL FoliaScript_GetItalicRequests(
    FoliaScriptSession *s,
    uint32_t *glyphIndices,
    uint32_t capacity,
    uint32_t *outRequired)
{
    if (!s || !outRequired) return FOLIA_ERR_INVALID_ARG;
    *outRequired = s->italicRequestCount;
    if (s->italicRequestCount == 0) return FOLIA_OK;
    if (!glyphIndices || capacity < s->italicRequestCount)
        return FOLIA_ERR_BUFFER_TOO_SMALL;
    memcpy(glyphIndices, s->italicRequests, (size_t)s->italicRequestCount * sizeof(uint32_t));
    return FOLIA_OK;
}

FOLIA_SCRIPT_EXPORT int32_t FOLIA_SCRIPT_CALL FoliaScript_BindFinalAtlas(
    FoliaScriptSession *s,
    const FoliaScriptSongData *song)
{
    if (!s || !song) return FOLIA_ERR_INVALID_ARG;
    if (song->abiVersion != FOLIA_ABI_VERSION || song->structSize != sizeof(FoliaScriptSongData))
        return FOLIA_ERR_ABI_MISMATCH;
    if (!s->prepared || s->faulted) return FOLIA_ERR_STATE;
    if (!FoliaBindFinalSongMetrics(s, song)) {
        FoliaSetError(s, FOLIA_ERR_INVALID_ARG, FOLIA_PHASE_BIND_ATLAS, 0, 0, s->scriptFileName, "Final atlas metrics do not match prepared song indices.");
        return FOLIA_ERR_INVALID_ARG;
    }
    return FOLIA_OK;
}

FOLIA_SCRIPT_EXPORT int32_t FOLIA_SCRIPT_CALL FoliaScript_Frame(
    FoliaScriptSession *s,
    const FoliaScriptFrameInput *input,
    const FoliaScriptFrameBuffers *buffers,
    FoliaScriptFrameOutput *output)
{
    if (!s || !s->rt || !s->ctx || !input || !buffers || !output) return FOLIA_ERR_INVALID_ARG;
    memset(output, 0, sizeof(*output));
    output->abiVersion = FOLIA_ABI_VERSION;
    output->structSize = sizeof(*output);

    if (input->abiVersion != FOLIA_ABI_VERSION || input->structSize != sizeof(FoliaScriptFrameInput))
        return FOLIA_ERR_ABI_MISMATCH;
    if (!s->prepared || s->faulted) return FOLIA_ERR_STATE;

    if ((buffers->background.capacity > 0 && !buffers->background.items)
        || (buffers->bloom.capacity > 0 && !buffers->bloom.items)
        || (buffers->main.capacity > 0 && !buffers->main.items)
        || (buffers->hud.capacity > 0 && !buffers->hud.items))
        return FOLIA_ERR_INVALID_ARG;

    if (!FoliaCheckThreadStack(s)) {
        FoliaSetError(s, FOLIA_ERR_STACK_OVERFLOW, FOLIA_PHASE_FRAME, 0, 0, s->scriptFileName, "Insufficient native thread stack.");
        s->faulted = true;
        return FOLIA_ERR_STACK_OVERFLOW;
    }

    FoliaClearError(s);
    JS_UpdateStackTop(s->rt);

    LARGE_INTEGER t0, t1;
    QueryPerformanceCounter(&t0);

    s->activeFrame = input;
    s->inFrame = true;
    FoliaBeginPainterFrame(s, input, buffers);
    FoliaBeginTimeout(s, s->config.frameHardTimeoutMs);

    JSValue args[2] = { s->frameObj, s->painterObj };
    JSValue ret = JS_Call(s->ctx, s->onFrameFn, JS_UNDEFINED, 2, args);

    FoliaEndTimeout(s);
    s->inFrame = false;
    s->activeFrame = NULL;
    FoliaEndPainterFrame(s, output);

    QueryPerformanceCounter(&t1);
    if (s->qpcFreq > 0)
        s->lastFrameUs = (uint64_t)(((t1.QuadPart - t0.QuadPart) * 1000000LL) / s->qpcFreq);
    s->frameCount++;

    if (JS_IsException(ret)) {
        int32_t fallback = FoliaClassifyInterruptError(s, FOLIA_PHASE_FRAME);
        FoliaCaptureJsException(s, FOLIA_PHASE_FRAME, fallback);
        if (s->lastError.code == FOLIA_ERR_OOM || s->lastError.code == FOLIA_ERR_TIMEOUT
            || s->lastError.code == FOLIA_ERR_STACK_OVERFLOW || s->painter.faulted)
            s->faulted = true;
        output->backgroundCount = output->bloomCount = output->mainCount = output->hudCount = 0;
        return s->lastError.code;
    }
    if (JS_IsPromise(ret)) {
        JS_FreeValue(s->ctx, ret);
        FoliaSetError(s, FOLIA_ERR_PROMISE_NOT_ALLOWED, FOLIA_PHASE_FRAME, 0, 0, s->scriptFileName, "onFrame must not return a Promise.");
        s->faulted = true;
        output->backgroundCount = output->bloomCount = output->mainCount = output->hudCount = 0;
        return FOLIA_ERR_PROMISE_NOT_ALLOWED;
    }
    JS_FreeValue(s->ctx, ret);

    if (s->painter.faulted) {
        s->faulted = true;
        output->backgroundCount = output->bloomCount = output->mainCount = output->hudCount = 0;
        return FOLIA_ERR_INVALID_OUTPUT;
    }

    if (s->lastFrameUs > s->config.frameSoftBudgetUs)
        return FOLIA_ERR_SOFT_BUDGET;

    return FOLIA_OK;
}

FOLIA_SCRIPT_EXPORT int32_t FOLIA_SCRIPT_CALL FoliaScript_GetLastError(
    FoliaScriptSession *s,
    FoliaScriptError *outError)
{
    if (!s || !outError) return FOLIA_ERR_INVALID_ARG;
    *outError = s->lastError;
    return FOLIA_OK;
}

FOLIA_SCRIPT_EXPORT int32_t FOLIA_SCRIPT_CALL FoliaScript_GetStats(
    FoliaScriptSession *s,
    FoliaScriptStats *outStats)
{
    if (!s || !outStats) return FOLIA_ERR_INVALID_ARG;
    outStats->currentAllocBytes = s->alloc.currentBytes;
    outStats->peakAllocBytes = s->alloc.peakBytes;
    outStats->allocCount = s->alloc.allocCount;
    outStats->freeCount = s->alloc.freeCount;
    outStats->lastFrameUs = s->lastFrameUs;
    outStats->frameCount = s->frameCount;
    return FOLIA_OK;
}

FOLIA_SCRIPT_EXPORT void FOLIA_SCRIPT_CALL FoliaScript_RequestCancel(
    FoliaScriptSession *s)
{
    if (!s) return;
    InterlockedExchange(&s->interrupt.cancelled, 1);
}

FOLIA_SCRIPT_EXPORT void FOLIA_SCRIPT_CALL FoliaScript_Destroy(
    FoliaScriptSession *s)
{
    if (!s) return;
    if (s->rt) {
        JS_UpdateStackTop(s->rt);
        if (s->ctx) {
            JS_FreeValue(s->ctx, s->onPrepareFn);
            JS_FreeValue(s->ctx, s->onFrameFn);
            JS_FreeValue(s->ctx, s->mathObj);
            JS_FreeValue(s->ctx, s->frameObj);
            JS_FreeValue(s->ctx, s->painterObj);
            JS_FreeContext(s->ctx);
            s->ctx = NULL;
        }
        JS_FreeRuntime(s->rt);
        s->rt = NULL;
    }
    FoliaFreeSongSnapshot(s);
    free(s);
}
