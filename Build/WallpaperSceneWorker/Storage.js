// Snapshots cross the sandbox only as bounded JSON. Keep serialized values
// so a caller can mutate neither a previous set() nor a subsequent get().
(function (persistent, ready, unsupported) {
    'use strict';
    const parse = JSON.parse, stringify = JSON.stringify;
    const limit = 100000;
    function byteLength(text) {
        // The host validates the complete object with a depth limit of 64.
        // Reject a single too-deep value before it can poison a snapshot.
        let bytes = 0, depth = 1, quoted = false, escaped = false;
        for (let i = 0; i < text.length && bytes <= limit; ++i) {
            const c = text.charCodeAt(i);
            if (escaped) escaped = false;
            else if (quoted && c === 92) escaped = true;
            else if (c === 34) quoted = !quoted;
            else if (!quoted) {
                if (c === 91 || c === 123) {
                    if (++depth > 64) throw new RangeError('Storage depth.');
                } else if (c === 93 || c === 125) --depth;
            }
            if (c < 128) ++bytes;
            else if (c < 2048) bytes += 2;
            else if (c >= 0xd800 && c <= 0xdbff) { ++i; bytes += 4; }
            else bytes += 3;
        }
        return bytes;
    }
    function location() {
        const entries = new Map();
        let size = 2, dirty = false;
        function set(key, value) {
            const encoded = stringify(value);
            if (encoded === undefined) throw new TypeError('Value must be JSON.');
            const previous = entries.get(key);
            if (previous?.encoded === encoded) return;
            const name = stringify(key);
            const bytes = byteLength(name) + 1 + byteLength(encoded);
            const next = size + bytes - (previous?.bytes ?? 0) + (!previous && entries.size ? 1 : 0);
            if (next > limit) throw new RangeError('Storage limit.');
            entries.set(key, { name, encoded, bytes });
            size = next;
            dirty = true;
        }
        function clear() {
            if (entries.size) dirty = true;
            entries.clear();
            size = 2;
            return true;
        }
        return {
            set, clear,
            get(key) {
                const entry = entries.get(key);
                return entry && parse(entry.encoded);
            },
            delete(key) {
                const item = entries.get(key);
                if (!item) return false;
                entries.delete(key);
                size -= item.bytes + (entries.size ? 1 : 0);
                dirty = true;
                return true;
            },
            restore(json) {
                clear();
                for (const [key, value] of Object.entries(parse(json))) set(key, value);
                dirty = false;
            },
            drain() {
                if (!dirty) return;
                dirty = false;
                const pairs = [];
                for (const entry of entries.values()) pairs.push(entry.name + ':' + entry.encoded);
                return '{' + pairs.join(',') + '}';
            }
        };
    }
    const stores = [location(), location()];
    function select(where) {
        if (!ready()) throw new Error('Storage is unavailable during module initialization.');
        if (!persistent) unsupported(64);
        return stores[where === 'global' ? 1 : 0];
    }
    return {
        api: Object.freeze({
            LOCATION_SCREEN: 'screen', LOCATION_GLOBAL: 'global',
            get(key, where) { return select(where).get(String(key)); },
            set(key, value, where) { select(where).set(String(key), value); },
            remove(key, where) { select(where).delete(String(key)); },
            delete(key, where) { return select(where).delete(String(key)); },
            clear(where) { return select(where).clear(); }
        }),
        restore(index, json) { stores[index].restore(json); },
        drain(index) { return stores[index].drain(); }
    };
})
