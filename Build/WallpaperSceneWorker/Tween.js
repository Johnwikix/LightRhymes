// Private scheduler. Elapsed time comes exclusively from accepted scene frames.
(function (Vector, context, invoke, valid, sceneObject) {
    'use strict';
    const options = Object.freeze({
        EASING_LINEAR: 'linear', EASING_EASE_IN: 'easeIn',
        EASING_EASE_OUT: 'easeOut', EASING_EASE_IN_OUT: 'easeInOut'
    });
    const easings = new Map([
        [options.EASING_LINEAR, x => x],
        [options.EASING_EASE_IN, x => x*x],
        [options.EASING_EASE_OUT, x => x*(2-x)],
        [options.EASING_EASE_IN_OUT, x => x < .5 ? 2*x*x : 1-2*(1-x)*(1-x)]
    ]);
    const active = new Set(), keys = new WeakMap();
    // A completed tween owns its endpoint for this frame. Delay, failure and
    // cancellation leave the property's independently advancing track free.
    const endpoints = [], dispatch = [], advancing = [];
    function overrides(target, key) {
        const item = keys.get(target)?.get(key);
        return item?.written && !item.slot.failed && !item.slot.destroyed;
    }
    let changes = 0, pendingCallbacks = 0;
    function snapshot(value) {
        if (typeof value === 'number' && Number.isFinite(value)) return value;
        if (value instanceof Vector && value.isFinite()) return value.copy();
        throw new TypeError('Expected a finite animation endpoint.');
    }
    function release(item) {
        const properties = keys.get(item.target);
        if (properties?.get(item.key) === item) properties.delete(item.key);
    }
    function finish(item, complete, animationFailure = false) {
        if (!active.delete(item)) return false;
        item.completed = complete;
        item.animationFailure = animationFailure;
        if (complete && item.owned) endpoints.push(item);
        else release(item);
        // Replacement and cancellation cannot re-enter the caller. A handle
        // may register a continuation until the dispatch batch completes.
        if (complete || item.cancelled) dispatch.push(item);
        else {
            pendingCallbacks -= item.callbacks.length;
            item.callbacks = item.done = null;
        }
        return true;
    }
    function timing(config, delay) {
        let value = delay ? config?.delaymilliseconds : config?.milliseconds;
        if (value === undefined) {
            const seconds = delay ? config?.delayseconds : config?.seconds;
            if (seconds !== undefined) value = Number.isFinite(seconds) ? seconds * 1000 : NaN;
            else value = delay ? config?.delay : config?.duration;
        }
        if (value === undefined && delay) return 0;
        if (!Number.isFinite(value) || value < 0) throw new RangeError('Invalid animation timing.');
        return value;
    }
    function animate(target, key, from, to, config) {
        const {slot, now} = context();
        if (!slot || slot.destroyed) throw new TypeError('Animation outside an event.');
        if (++changes > 512) throw new RangeError('Animation change limit.');
        const explicit = arguments.length === 5;
        if (!explicit) {
            config = to;
            to = from;
            from = undefined;
        }
        const pair = typeof target === 'function' && typeof key === 'function';
        if (!pair && (!target || typeof target !== 'object' || typeof key !== 'string' || !(key in target)))
            throw new TypeError('Invalid animation target.');
        const owned = !pair && sceneObject(target);
        if (owned && !valid(target)) throw new TypeError('Removed animation target.');
        const duration = timing(config, false);
        const delay = timing(config, true);
        const ease = easings.get(config.easing ?? options.EASING_LINEAR);
        const done = config.onComplete, cancelled = config.onCancelled;
        if (!ease || (done != null && typeof done !== 'function') ||
            (cancelled != null && typeof cancelled !== 'function')) throw new TypeError('Animation options.');
        let start = explicit ? snapshot(from) : undefined;
        const end = snapshot(to);
        function begin() {
            start ??= snapshot(pair ? target() : target[key]);
            if (typeof start !== typeof end || start.dimension !== end.dimension)
                throw new TypeError('Mismatched animation endpoints.');
        }
        if (explicit || !delay) begin();
        let properties = keys.get(target);
        if (!properties) keys.set(target, properties = new Map());
        const previous = properties.get(key);
        if (active.size >= 256 && !active.has(previous)) throw new RangeError('Animation limit.');
        function write(t) {
            if (start === undefined) begin();
            if (!active.has(item)) return;
            let value = t >= 1 ? end : t <= 0 ? start : typeof start === 'number'
                ? start + (end - start) * ease(t) : start.mix(end, ease(t));
            value = snapshot(value);
            if (pair) key(value);
            else {
                target[key] = value;
                item.written = true;
            }
        }
        const item = { slot, target, key, owned, time: now + delay, duration, done, cancelled, write, written: false,
            hold: explicit && delay > 0, completed: undefined, callbacks: [] };
        const cancel = () => finish(item, false);
        cancel.then = callback => {
            if (item.completed === false || slot.destroyed || slot.failed) return cancel;
            if (typeof callback !== 'function') throw new TypeError('Invalid completion callback.');
            if (!item.callbacks) callback();
            else {
                if (item.callbacks.length >= 32 || pendingCallbacks >= 256)
                    throw new RangeError('Completion callback limit.');
                item.callbacks.push(callback);
                ++pendingCallbacks;
            }
            return cancel;
        };
        properties.set(key, item);
        active.add(item);
        if (previous) finish(previous, false);
        if (explicit && delay === 0) {
            try { write(0); }
            catch (error) {
                finish(item, false, true);
                throw error;
            }
        }
        return cancel;
    }
    function advance(now) {
        changes = 0;
        for (const item of endpoints) release(item);
        endpoints.length = 0;
        // New animations created inside a setter or callback start at this
        // instant. They cannot recursively consume the remainder of this frame.
        for (const item of active) advancing.push(item);
        for (const item of advancing) {
            if (!active.has(item)) continue;
            const {slot, target, owned, time, duration, write} = item;
            if (slot.failed || slot.destroyed || (owned && !valid(target))) {
                finish(item, false);
                continue;
            }
            if (now < time) continue;
            const t = item.hold ? 0 : duration ? Math.min(1, (now - time) / duration) : 1;
            if (item.hold) {
                item.hold = false;
                item.time = now;
            }
            invoke(slot, write, t);
            if (slot.failed || t >= 1) finish(item, !slot.failed, slot.failed);
        }
        advancing.length = 0;
        // Dispatch only the old batch. Work enqueued by callbacks starts on
        // the next tick, and callbacks never receive scheduler-owned objects.
        const count = dispatch.length;
        for (let i = 0; i < count; ++i) {
            const item = dispatch[i], {slot, completed, done, cancelled, callbacks} = item;
            const fn = completed ? done : cancelled;
            if (!slot.failed || item.animationFailure) {
                if (fn) invoke(slot, fn, undefined, false, true);
                if (completed) for (const callback of callbacks) invoke(slot, callback, undefined, false, true);
            }
            pendingCallbacks -= callbacks.length;
            item.callbacks = item.done = item.cancelled = null;
        }
        dispatch.copyWithin(0, count);
        dispatch.length -= count;
    }
    return {options, animate, advance, overrides};
})
