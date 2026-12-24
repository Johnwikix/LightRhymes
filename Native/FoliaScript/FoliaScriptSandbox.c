#include "FoliaScriptInternal.h"

static int FoliaDenyDynamicCode(JSContext *ctx, const JSCompileInfo *info, void *opaque)
{
    (void)info;
    FoliaScriptSession *s = (FoliaScriptSession *)opaque;
    if (!s || !s->sandboxLocked)
        return 0;
    JSValue err = JS_NewTypeError(ctx, "Dynamic code compilation (eval/Function) is disabled in Folia plugins.");
    if (JS_IsObject(err)) {
        JS_SetPropertyStr(ctx, err, "name", JS_NewString(ctx, "SecurityError"));
    }
    JS_Throw(ctx, err);
    return -1;
}

static JSValue FoliaThrowSecurityError(JSContext *ctx, JSValueConst this_val, int argc, JSValueConst *argv)
{
    (void)this_val;
    (void)argc;
    (void)argv;
    JSValue err = JS_NewTypeError(ctx, "Dynamic code compilation (eval/Function) is disabled in Folia plugins.");
    if (JS_IsObject(err)) {
        JS_SetPropertyStr(ctx, err, "name", JS_NewString(ctx, "SecurityError"));
    }
    return JS_Throw(ctx, err);
}

static void DeleteGlobal(JSContext *ctx, JSValueConst global, const char *name)
{
    JSAtom atom = JS_NewAtom(ctx, name);
    if (atom != JS_ATOM_NULL) {
        JS_DeleteProperty(ctx, global, atom, 0);
        JS_FreeAtom(ctx, atom);
    }
}

static void BlockConstructor(JSContext *ctx, JSValueConst proto, const char *propName)
{
    if (!JS_IsObject(proto)) return;
    JSValue blocker = JS_NewCFunction(ctx, FoliaThrowSecurityError, propName, 0);
    if (!JS_IsException(blocker)) {
        JS_DefinePropertyValueStr(ctx, proto, propName, blocker, 0);
    }
}

bool FoliaInstallSandbox(FoliaScriptSession *s)
{
    JSContext *ctx = s->ctx;
    JSRuntime *rt = s->rt;

    /* Install TC39 dynamic code hook on the runtime so eval/Function/GeneratorFunction/AsyncFunction
       are rejected even if reached through any prototype chain. */
    JSDynamicCodeHooks hooks;
    memset(&hooks, 0, sizeof(hooks));
    hooks.ensure_can_compile = FoliaDenyDynamicCode;
    JS_SetDynamicCodeHooks(rt, &hooks, s);

    JSValue global = JS_GetGlobalObject(ctx);

    /* Remove dangerous globals not needed by lyric modes. */
    DeleteGlobal(ctx, global, "WebAssembly");
    DeleteGlobal(ctx, global, "SharedArrayBuffer");
    DeleteGlobal(ctx, global, "Atomics");
    DeleteGlobal(ctx, global, "WeakRef");
    DeleteGlobal(ctx, global, "FinalizationRegistry");
    DeleteGlobal(ctx, global, "std");
    DeleteGlobal(ctx, global, "os");
    DeleteGlobal(ctx, global, "Worker");
    DeleteGlobal(ctx, global, "globalThis"); /* Re-add read-only? Keep standard globalThis reference intact. */
    JS_DefinePropertyValueStr(ctx, global, "globalThis", JS_DupValue(ctx, global), 0);

    /* Replace eval and Function globals directly with non-configurable blockers. */
    {
        JSValue blocker = JS_NewCFunction(ctx, FoliaThrowSecurityError, "eval", 0);
        JS_DefinePropertyValueStr(ctx, global, "eval", blocker, 0);
    }
    {
        JSValue blocker = JS_NewCFunction(ctx, FoliaThrowSecurityError, "Function", 0);
        JS_DefinePropertyValueStr(ctx, global, "Function", blocker, 0);
    }

    /* Block Function.prototype.constructor as well as generator / async function constructors. */
    JSValue fnProto = JS_GetFunctionProto(ctx);
    BlockConstructor(ctx, fnProto, "constructor");

    const char *probeExprs[] = {
        "(function*(){}).constructor",
        "(async function(){}).constructor",
        "(async function*(){}).constructor"
    };
    s->sandboxLocked = false;
    for (size_t i = 0; i < sizeof(probeExprs) / sizeof(probeExprs[0]); ++i) {
        JSValue ctor = JS_Eval(ctx, probeExprs[i], strlen(probeExprs[i]), "<sandbox>", JS_EVAL_TYPE_GLOBAL | JS_EVAL_FLAG_STRICT);
        if (!JS_IsException(ctor) && JS_IsObject(ctor)) {
            JSValue proto = JS_GetPropertyStr(ctx, ctor, "prototype");
            if (JS_IsObject(proto)) {
                BlockConstructor(ctx, proto, "constructor");
            }
            JS_FreeValue(ctx, proto);
        }
        if (JS_HasException(ctx)) {
            JSValue exc = JS_GetException(ctx);
            JS_FreeValue(ctx, exc);
        }
        JS_FreeValue(ctx, ctor);
    }

    /* Lock sandbox AFTER probing generator/async prototypes. */
    s->sandboxLocked = true;
    JS_SetCanBlock(rt, false);

    JS_FreeValue(ctx, global);
    return true;
}
