#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <wchar.h>
#include <string.h>
#include "quickjs.h"

// See WallpaperScriptSession. The worker never maps IPC memory into JavaScript.
// Every byte received from the interpreter is untrusted at the rendering end.
enum { StorageOffset = 5 << 20, StorageLimit = 100000, Capacity = StorageOffset + 2 * StorageLimit,
       FrameOffset = 4 << 20, MaxBindings = 1024 };
typedef struct {
    uint32_t magic, version, generation, bytes, count, request, response, fault;
    uint32_t reserved[8];
} Header;

typedef struct {
    ULONGLONG deadline;
    unsigned remaining;
    int interrupted;
} Budget;

static int interrupt(JSContext *ctx, void *opaque)
{
    (void)ctx;
    Budget *budget = opaque;
    if (!budget->remaining || GetTickCount64() >= budget->deadline)
        return budget->interrupted = 1;
    budget->remaining--;
    return 0;
}

static int no_code(JSContext *ctx, const JSCompileInfo *info, void *opaque)
{
    (void)info;
    (void)opaque;
    JS_ThrowTypeError(ctx, "Dynamic code disabled.");
    return -1;
}

static JSValue asset(JSContext *ctx, int id, const char *name, int flags)
{
    HRSRC resource = FindResourceW(NULL, MAKEINTRESOURCEW(id), MAKEINTRESOURCEW(10));
    HGLOBAL data = resource ? LoadResource(NULL, resource) : NULL;
    DWORD bytes = resource ? SizeofResource(NULL, resource) : 0;
    void *source = data ? LockResource(data) : NULL;
    if (!source || !bytes || bytes > 128 * 1024) return JS_ThrowInternalError(ctx, "Invalid library.");
    char *text = js_strndup(ctx, source, bytes);
    if (!text) return JS_EXCEPTION;
    JSValue value = JS_Eval(ctx, text, bytes, name, flags);
    js_free(ctx, text);
    return value;
}

static int library_id(const char *name)
{
    if (!strcmp(name, "WEMath")) return 102;
    if (!strcmp(name, "WEColor")) return 103;
    if (!strcmp(name, "WEVector")) return 104;
    return 0;
}

static char *normalize(JSContext *ctx, const char *base, const char *name, void *opaque)
{
    (void)base;
    (void)opaque;
    // Also reject lookups which would hit another scene module in QuickJS's cache.
    if (library_id(name)) return js_strdup(ctx, name);
    JS_ThrowReferenceError(ctx, "Only built-in SceneScript libraries are available.");
    return NULL;
}

static JSModuleDef *load(JSContext *ctx, const char *name, void *opaque)
{
    (void)opaque;
    int id = library_id(name);
    if (!id) return NULL;
    JSValue module = asset(ctx, id, name, JS_EVAL_TYPE_MODULE | JS_EVAL_FLAG_COMPILE_ONLY);
    if (JS_IsException(module)) return NULL;
    JSModuleDef *result = JS_VALUE_GET_PTR(module);
    JS_FreeValue(ctx, module);
    return result;
}

static int jobs(JSRuntime *rt)
{
    JSContext *ctx;
    for (int i = 0; i < 128; i++) {
        int result = JS_ExecutePendingJob(rt, &ctx);
        if (result <= 0) return result == 0;
    }
    return !JS_IsJobPending(rt);
}

static JSValue compile(JSContext *ctx, uint32_t index, JSValue scope, JSValue source)
{
    // Scope is module-local even when its callbacks later run as timers.
    static const char prefix[] = "const {thisLayer,thisObject,thisProperty,createScriptProperties}=import.meta.scope;\n";
    size_t length;
    const char *text = JS_ToCStringLen(ctx, &length, source);
    if (!text) return JS_EXCEPTION;
    if (length > 256 * 1024 || memchr(text, 0, length)) {
        JS_FreeCString(ctx, text);
        return JS_ThrowRangeError(ctx, "Source limit.");
    }
    char *code = js_malloc(ctx, sizeof(prefix) + length);
    if (!code) {
        JS_FreeCString(ctx, text);
        return JS_EXCEPTION;
    }
    memcpy(code, prefix, sizeof(prefix) - 1);
    memcpy(code + sizeof(prefix) - 1, text, length + 1);
    JS_FreeCString(ctx, text);
    char name[32];
    snprintf(name, sizeof(name), "scene/%u", index);
    JSValue compiled = JS_Eval(ctx, code, sizeof(prefix) - 1 + length, name,
        JS_EVAL_TYPE_MODULE | JS_EVAL_FLAG_COMPILE_ONLY);
    js_free(ctx, code);
    if (JS_IsException(compiled)) return JS_EXCEPTION;
    JSModuleDef *module = JS_VALUE_GET_PTR(compiled);
    JSValue meta = JS_GetImportMeta(ctx, module);
    if (JS_IsException(meta) || JS_DefinePropertyValueStr(ctx, meta, "scope", JS_DupValue(ctx, scope), 0) < 0) {
        JS_FreeValue(ctx, compiled);
        JS_FreeValue(ctx, meta);
        return JS_EXCEPTION;
    }
    JS_FreeValue(ctx, meta);
    JSValue promise = JS_EvalFunction(ctx, compiled);
    if (JS_IsException(promise)) return JS_EXCEPTION;
    int ok = jobs(JS_GetRuntime(ctx)) && JS_PromiseState(ctx, promise) == JS_PROMISE_FULFILLED;
    if (!ok && JS_PromiseState(ctx, promise) == JS_PROMISE_REJECTED) {
        JSValue reason = JS_PromiseResult(ctx, promise);
        JS_FreeValue(ctx, promise);
        return JS_Throw(ctx, reason);
    }
    JS_FreeValue(ctx, promise);
    if (!ok) return JS_ThrowInternalError(ctx, "Module failed.");
    return JS_GetModuleNamespace(ctx, module);
}

static int attach(JSContext *ctx, JSValue host, JSValue data, uint32_t count, Budget *budget)
{
    JSValue bindings = JS_GetPropertyStr(ctx, data, "bindings");
    JSValue prepare = JS_GetPropertyUint32(ctx, host, 0);
    JSValue install = JS_GetPropertyUint32(ctx, host, 1);
    int ok = !JS_IsException(bindings) && JS_IsFunction(ctx, prepare) && JS_IsFunction(ctx, install);
    for (uint32_t i = 0; ok && i < count; ++i) {
        JSValue binding = JS_GetPropertyUint32(ctx, bindings, i);
        JSValue src = JS_GetPropertyStr(ctx, binding, "source");
        JS_FreeValue(ctx, binding);
        if (JS_IsString(src)) {
            JSValue args[3] = { JS_NewUint32(ctx, i), JS_UNDEFINED, JS_UNDEFINED };
            JSValue scope = JS_Call(ctx, prepare, JS_UNDEFINED, 1, args);
            if (JS_IsException(scope)) ok = 0;
            else {
                args[1] = compile(ctx, i, scope, src);
                if (JS_IsException(args[1])) {
                    args[2] = JS_GetException(ctx);
                    args[1] = JS_NULL;
                }
                JSValue result = JS_Call(ctx, install, JS_UNDEFINED, 3, args);
                ok = !JS_IsException(result) && !budget->interrupted;
                JS_FreeValue(ctx, args[1]);
                JS_FreeValue(ctx, args[2]);
                JS_FreeValue(ctx, result);
            }
            JS_FreeValue(ctx, scope);
        }
        JS_FreeValue(ctx, src);
    }
    JS_FreeValue(ctx, install);
    JS_FreeValue(ctx, prepare);
    JS_FreeValue(ctx, bindings);
    return ok;
}

static int copy_frame(JSContext *ctx, JSValue buffer, void *frame, size_t length, int output)
{
    size_t actual;
    void *address = JS_GetArrayBuffer(ctx, &actual, buffer);
    if (!address || actual != length) return 0;
    if (output) memcpy(frame, address, length);
    else memcpy(address, frame, length);
    return 1;
}

// Two bounded snapshots, first window-local then project-wide. The owner of
// the frame also owns these slots. A zero length means no change this turn.
static int sync_storage(JSContext *ctx, Header *wire, JSValue fn, int sending)
{
    for (int i = 0; i < 2; ++i) {
        char *bytes = (char *)wire + StorageOffset + i * StorageLimit;
        uint32_t *slot = &wire->reserved[4 + i];
        uint32_t length = *slot;
        if (!sending && !length) continue;
        if (length > StorageLimit) return 0;
        JSValue args[2] = { JS_NewInt32(ctx, i), JS_UNDEFINED };
        if (!sending) {
            args[1] = JS_NewStringLen(ctx, bytes, length);
            if (JS_IsException(args[1])) return 0;
        }
        JSValue result = JS_Call(ctx, fn, JS_UNDEFINED, sending ? 1 : 2, args);
        JS_FreeValue(ctx, args[1]);
        if (JS_IsException(result)) return 0;
        *slot = 0;
        if (sending && !JS_IsUndefined(result)) {
            size_t size;
            const char *value = JS_ToCStringLen(ctx, &size, result);
            if (!value || !size || size > StorageLimit) {
                if (value) JS_FreeCString(ctx, value);
                JS_FreeValue(ctx, result);
                return 0;
            }
            memcpy(bytes, value, size);
            *slot = (uint32_t)size;
            JS_FreeCString(ctx, value);
        }
        JS_FreeValue(ctx, result);
    }
    return 1;
}

static int run(JSRuntime *rt, JSContext *ctx, Budget *budget, Header *wire, HANDLE request, HANDLE response)
{
    const uint32_t generation = wire->generation, count = wire->count, length = wire->bytes;
    uint32_t layers = wire->reserved[0], limit = wire->reserved[1];
    uint32_t bones = wire->reserved[2], text_slots = wire->reserved[3];
    const uint32_t persistent = wire->reserved[6];
    if (wire->magic != 0x57455343 || wire->version != 7 || !generation || layers > 4096 || limit > 128 || bones > 2048 ||
        persistent > 1 || wire->reserved[7] ||
        !count || count > MaxBindings || (text_slots && text_slots < limit) || text_slots > count + limit ||
        !length || length >= FrameOffset - sizeof(Header)) return 2;
    const size_t input = (2048 + 3 * count + 12 * bones + 3 * limit) * sizeof(double);
    const size_t output = (8 + 7 * count + layers + limit * 32) * sizeof(double) + text_slots * 256 * sizeof(uint16_t);
    if (input + output > StorageOffset - FrameOffset) return 2;
    uint8_t *frame = (uint8_t *)wire + FrameOffset;
    JSValue args[] = { JS_ParseJSON(ctx, (const char *)(wire + 1), length, "scene"),
        JS_NewArrayBufferCopy(ctx, frame, input), JS_NewArrayBufferCopy(ctx, frame + input, output),
        asset(ctx, 105, "graph", JS_EVAL_TYPE_GLOBAL | JS_EVAL_FLAG_STRICT),
        asset(ctx, 106, "matrix", JS_EVAL_TYPE_GLOBAL | JS_EVAL_FLAG_STRICT),
        asset(ctx, 107, "tween", JS_EVAL_TYPE_GLOBAL | JS_EVAL_FLAG_STRICT),
        asset(ctx, 108, "camera", JS_EVAL_TYPE_GLOBAL | JS_EVAL_FLAG_STRICT),
        asset(ctx, 109, "compatibility", JS_EVAL_TYPE_GLOBAL | JS_EVAL_FLAG_STRICT),
        asset(ctx, 110, "storage", JS_EVAL_TYPE_GLOBAL | JS_EVAL_FLAG_STRICT),
        JS_NewBool(ctx, persistent) };
    const int argc = (int)(sizeof(args) / sizeof(args[0]));
    JSValue factory = asset(ctx, 101, "host", JS_EVAL_TYPE_GLOBAL | JS_EVAL_FLAG_STRICT);
    JSValue host = JS_UNDEFINED, tick = JS_UNDEFINED, close = JS_UNDEFINED;
    JSValue restore = JS_UNDEFINED, drain = JS_UNDEFINED;
    int code = 3;
    if (JS_IsException(factory)) goto cleanup;
    for (int i = 0; i < argc; ++i)
        if (JS_IsException(args[i])) goto cleanup;
    host = JS_Call(ctx, factory, JS_UNDEFINED, argc, args);
    if (JS_IsException(host) || !attach(ctx, host, args[0], count, budget)) goto cleanup;
    tick = JS_GetPropertyUint32(ctx, host, 2);
    close = JS_GetPropertyUint32(ctx, host, 3);
    restore = JS_GetPropertyUint32(ctx, host, 4);
    drain = JS_GetPropertyUint32(ctx, host, 5);
    if (!JS_IsFunction(ctx, tick) || !JS_IsFunction(ctx, close)) goto cleanup;
    uint32_t sequence = 1;
    for (;;) {
        code = 4;
        if (wire->generation != generation || wire->request != sequence) break;
        if (persistent && !sync_storage(ctx, wire, restore, 0)) break;
        JSValue result = JS_Call(ctx, tick, JS_UNDEFINED, 0, NULL);
        int ok = !JS_IsException(result) && jobs(rt) && !budget->interrupted;
        JS_FreeValue(ctx, result);
        if (!ok || !copy_frame(ctx, args[2], frame + input, output, 1)) break;
        if (persistent && !sync_storage(ctx, wire, drain, 1)) break;
        wire->response = sequence++;
        if (!SetEvent(response) || WaitForSingleObject(request, INFINITE) != WAIT_OBJECT_0) break;
        *budget = (Budget){ GetTickCount64() + 80, 1024, 0 };
        if (!wire->request) {
            JSValue final = JS_Call(ctx, close, JS_UNDEFINED, 0, NULL);
            int closed = !JS_IsException(final);
            JS_FreeValue(ctx, final);
            if (!closed || (persistent && !sync_storage(ctx, wire, drain, 1))) break;
            wire->reserved[7] = 1;
            code = 0;
            break;
        }
        if (!copy_frame(ctx, args[1], frame, input, 0)) break;
    }
cleanup:
    JS_FreeValue(ctx, drain);
    JS_FreeValue(ctx, restore);
    JS_FreeValue(ctx, close);
    JS_FreeValue(ctx, tick);
    JS_FreeValue(ctx, host);
    JS_FreeValue(ctx, factory);
    for (int i = 0; i < argc; ++i) JS_FreeValue(ctx, args[i]);
    return budget->interrupted ? 5 : code;
}

static int isolated(void)
{
    DWORD returned = 0, value = 0;
    PROCESS_MITIGATION_DYNAMIC_CODE_POLICY policy;
    if (!GetProcessMitigationPolicy(GetCurrentProcess(), ProcessDynamicCodePolicy, &policy, sizeof(policy)) ||
        !policy.ProhibitDynamicCode) return 0;
    BOOL in_job = FALSE;
    if (!IsProcessInJob(GetCurrentProcess(), NULL, &in_job) || !in_job) return 0;
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits;
    const DWORD required = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_PROCESS_MEMORY |
        JOB_OBJECT_LIMIT_ACTIVE_PROCESS;
    if (!QueryInformationJobObject(NULL, JobObjectExtendedLimitInformation, &limits, sizeof(limits), NULL) ||
        (limits.BasicLimitInformation.LimitFlags & required) != required ||
        limits.BasicLimitInformation.ActiveProcessLimit != 1 || limits.ProcessMemoryLimit > 192 * 1024 * 1024)
        return 0;
    HANDLE token = GetCurrentProcessToken();
    if (!GetTokenInformation(token, TokenIsAppContainer, &value, sizeof(value), &returned) || !value) return 0;
    TOKEN_GROUPS groups;
    return GetTokenInformation(token, TokenCapabilities, &groups, sizeof(groups), &returned) && !groups.GroupCount;
}

int wmain(int argc, wchar_t **argv)
{
    if (argc != 4 || !isolated()) return 1;
    HANDLE section = (HANDLE)_wcstoui64(argv[1], NULL, 10);
    HANDLE request = (HANDLE)_wcstoui64(argv[2], NULL, 10);
    HANDLE response = (HANDLE)_wcstoui64(argv[3], NULL, 10);
    Header *wire = MapViewOfFile(section, FILE_MAP_WRITE, 0, 0, Capacity);
    if (!wire || WaitForSingleObject(request, 5000) != WAIT_OBJECT_0) return 2;
    JSRuntime *rt = JS_NewRuntime();
    if (!rt) return 3;
    JS_SetMemoryLimit(rt, 48 * 1024 * 1024);
    JS_SetMaxStackSize(rt, 384 * 1024);
    JS_SetCanBlock(rt, false);
    JSDynamicCodeHooks hooks = { NULL, no_code };
    JS_SetDynamicCodeHooks(rt, &hooks, NULL);
    JS_SetModuleLoaderFunc(rt, normalize, load, NULL);
    Budget budget = { GetTickCount64() + 1200, 8192, 0 };
    JS_SetInterruptHandler(rt, interrupt, &budget);
    JSContext *ctx = JS_NewContext(rt);
    int code = ctx ? run(rt, ctx, &budget, wire, request, response) : 3;
    wire->fault = (uint32_t)code;
    if (ctx) JS_FreeContext(ctx);
    JS_FreeRuntime(rt);
    UnmapViewOfFile(wire);
    return code;
}
