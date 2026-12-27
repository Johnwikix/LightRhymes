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
    const endpoints = [];
    function overrides(target, key) {
        const item = keys.get(target)?.get(key);
        return item?.written && !item.slot.failed && !item.slot.destroyed;
    }
    let changes = 0;
    function snapshot(value) {
        if (typeof value === 'number' && Number.isFinite(value)) return value;
        if (value instanceof Vector && value.isFinite()) return value.copy();
        throw new TypeError('Expected a finite animation endpoint.');
    }
    function release(item) {
        const properties = keys.get(item.target);
        if (properties?.get(item.key) === item) properties.delete(item.key);
    }
    function finish(item, complete) {
        if (!active.delete(item)) return;
        const {slot, done, cancelled} = item;
        if (complete && item.owned) endpoints.push(item);
        else release(item);
        const fn = complete ? done : cancelled;
        // No implicit receiver and no internal scheduler state in callbacks.
        if (fn && !slot.failed && !slot.destroyed) invoke(slot, fn);
    }
    function animate(target, key, from, to, config) {
        const {slot, now} = context();
        if (!slot) throw new TypeError('Animation outside an event.');
        if (++changes > 512) throw new RangeError('Animation change limit.');
        if (arguments.length === 4) {
            config = to;
            to = from;
            from = undefined;
        }
        const pair = typeof target === 'function' && typeof key === 'function';
        if (!pair && (!target || typeof target !== 'object' || typeof key !== 'string' || !(key in target)))
            throw new TypeError('Invalid animation target.');
        const owned = !pair && sceneObject(target);
        if (owned && !valid(target)) throw new TypeError('Removed animation target.');
        const duration = config?.seconds != null ? config.seconds * 1000 : config?.milliseconds;
        const delay = config?.delayseconds != null ? config.delayseconds * 1000 : config?.delaymilliseconds ?? 0;
        if (!Number.isFinite(duration) || !Number.isFinite(delay) || duration < 0 || delay < 0)
            throw new RangeError('Invalid animation timing.');
        const ease = easings.get(config.easing ?? options.EASING_LINEAR);
        const done = config.onComplete, cancelled = config.onCancelled;
        if (!ease || (done != null && typeof done !== 'function') ||
            (cancelled != null && typeof cancelled !== 'function')) throw new TypeError('Animation options.');
        const start = snapshot(from === undefined ? (pair ? target() : target[key]) : from);
        const end = snapshot(to);
        if (typeof start !== typeof end || start.dimension !== end.dimension)
            throw new TypeError('Mismatched animation endpoints.');
        let properties = keys.get(target);
        if (!properties) keys.set(target, properties = new Map());
        const previous = properties.get(key);
        if (active.size >= 256 && !active.has(previous)) throw new RangeError('Animation limit.');
        function write(t) {
            let value = t >= 1 ? end : t <= 0 ? start : typeof start === 'number'
                ? start + (end - start) * ease(t) : start.mix(end, ease(t));
            value = snapshot(value);
            if (pair) key(value);
            else {
                target[key] = value;
                item.written = true;
            }
        }
        const item = { slot, target, key, owned, time: now + delay, duration, done, cancelled, write, written: false };
        properties.set(key, item);
        active.add(item);
        if (previous) finish(previous, false);
        if (active.has(item) && delay === 0) {
            try { write(duration === 0 ? 1 : 0); }
            catch (error) {
                active.delete(item);
                release(item);
                throw error;
            }
            if (duration === 0) finish(item, true);
        }
        return () => { finish(item, false); };
    }
    function advance(now) {
        changes = 0;
        for (const item of endpoints) release(item);
        endpoints.length = 0;
        // New animations created inside a setter or callback start at this
        // instant. They cannot recursively consume the remainder of this frame.
        for (const item of Array.from(active)) {
            if (!active.has(item)) continue;
            const {slot, target, owned, time, duration, write} = item;
            if (slot.failed || slot.destroyed || (owned && !valid(target))) {
                finish(item, false);
                continue;
            }
            if (now < time) continue;
            const t = duration ? Math.min(1, (now - time) / duration) : 1;
            invoke(slot, () => write(t));
            if (slot.failed || t >= 1) finish(item, !slot.failed);
        }
    }
    return {options, animate, advance, overrides};
})
