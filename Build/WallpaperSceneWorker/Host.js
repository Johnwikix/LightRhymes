// The only ambient state shared across independently compiled modules is this
// scene's API. No path, arbitrary import, native function or IPC handle is exposed.
(function (data, inputBuffer, outputBuffer, createGraph, matrices, createTweens, createCameras, compatibility,
    createStorage, persistentStorage) {
    'use strict';
    const frame = new Float64Array(inputBuffer);
    const output = new Float64Array(outputBuffer);
    const { bindings } = data;
    const firstText = data.limit ?? 0;
    const textStart = 8 + 7 * bindings.length + (data.movable?.length ?? 0) + firstText * 32;
    const characters = new Uint16Array(outputBuffer, textStart * 8);
    // The wire header bounds the allocation. Verify its shape against the
    // actual projected bindings before running any project module.
    const staticSlots = bindings.reduce((count, entry) => count + (entry.width < 0 ? 1 : 0), 0);
    const needsText = staticSlots > 0 || data.templates?.some(t => t.kind === 2);
    if (characters.length !== (needsText ? (firstText + staticSlots) * 256 : 0))
        throw new RangeError('Text slot mismatch.');
    let nextText = firstText;
    function writeText(index, value) {
        if (value.length === 0) return true;
        if (value.length > 256 || (index + 1) * 256 > characters.length) return false;
        for (let i = 0; i < value.length; ++i) {
            const c = value.charCodeAt(i);
            if ((c < 32 && c !== 9 && c !== 10 && c !== 13) || (c >= 127 && c < 160)) return false;
            if (c >= 0xd800 && c <= 0xdbff && !(value.charCodeAt(i+1) >= 0xdc00 && value.charCodeAt(i+1) <= 0xdfff)) return false;
            if (c >= 0xdc00 && c <= 0xdfff && !(value.charCodeAt(i-1) >= 0xd800 && value.charCodeAt(i-1) <= 0xdbff)) return false;
        }
        for (let i = 0; i < value.length; ++i)
            characters[index * 256 + i] = value.charCodeAt(i);
        return true;
    }
    const axes = ['x', 'y', 'z', 'w'];
    const finite = Number.isFinite;
    const clamp = (a, lo, hi) => Math.min(Math.max(a, lo), hi);
    let current = null, started = false, elapsed = 0;
    const scripts = [], timers = new Set(), audio = new Map(), animations = [];
    const localTimelines = [];
    const targets = new WeakMap();
    // Keep failure, source line and original state bits intact. The upper
    // exact integer bits of the same double identify optional adaptations.
    const status = (slot, bits) => {
        if (slot.clone) return;
        const index = 8 + 6 * bindings.length + slot.index;
        const state = (output[index] & 0x7fffffff) | bits;
        output[index] = state + (slot.adaptation ?? 0) * 2147483648;
    };
    const unsupported = (flag = 1) => { output[2] |= flag; };
    function adapted(slot, flag) {
        slot.adaptation = (slot.adaptation ?? 0) | flag;
        status(slot, 0);
        unsupported(2048);
    }
    // Transmit bounded numeric categories only. Errors may contain untrusted
    // source, media metadata or arbitrary thrown objects with user getters.
    function classify(error, slot) {
        try {
            const text = typeof error?.message === 'string' ? error.message.slice(0, 256) : '';
            const trace = typeof error?.stack === 'string' ? error.stack.slice(0, 1024) : '';
            const location = /scene\/(\d+):(\d+)/.exec(trace);
            // One line of host declarations precedes each ES module. Match only
            // known API tokens at the throw site, never export the line itself.
            if (location) {
                if (+location[1] === slot.index) status(slot, clamp(+location[2] - 1, 0, 65535) << 15);
                const binding = bindings[+location[1]];
                const source = binding?.original ?? binding?.source;
                const line = source?.split('\n')[+location[2] - 2] ?? '';
                if (/createLayer|duplicateLayer|sortLayer|registerAsset/.test(line)) return 1;
                if (/getTextureAnimation/.test(line)) return 15;
                if (/getAnimationLayer/.test(line)) return 16;
                if (/getAnimation|setFrame|isPlaying/.test(line)) return 2;
                if (/Bone|Transform|Mat4/.test(line)) return 3;
                if (/registerAudioBuffers/.test(line)) return 8;
                if (/getLayer|getParent/.test(line)) return 17;
                if (/getEffect|getMaterial/.test(line)) return 18;
                if (/Video|[sS]ound/.test(line)) return 19;
                if (/Vec\d|\.add\(|\.multiply\(|\.copy/.test(line)) return 20;
                if (/scriptProperties|addSlider|addCombo|addColor|addText|addCheckbox/.test(line)) return 21;
                if (/media|[tT]humbnail|[pP]layback/.test(line)) return 4;
                if (/shared\./.test(line)) return 22;
                if (/engine\./.test(line)) return 23;
            }
            if (/createLayer/.test(slot.source) && /null|undefined/.test(text)) return 24;
            if (/createLayer|duplicateLayer|sortLayer|registerAsset/.test(text)) return 1;
            if (/Animation|setFrame|isPlaying|\.play|\.stop/.test(text)) return 2;
            if (/Bone|Transform|Mat4/.test(text)) return 3;
            if (/media|Thumbnail/.test(text)) return 4;
            if (/Timer|interval/.test(text)) return 5;
            if (/Dynamic code|built-in SceneScript/.test(text)) return 6;
            if (/vector|scalar|Numeric/.test(text)) return 7;
            if (/audio/i.test(text)) return 8;
            if (error instanceof ReferenceError) return 9;
            if (error instanceof SyntaxError) return 10;
            if (error instanceof RangeError) return 11;
            if (error instanceof TypeError && /null|undefined/.test(text)) return 12;
            if (error instanceof TypeError) return 13;
        } catch {}
        return 14;
    }
    function fail(slot, reason, error) {
        if (slot.failed) return;
        if (slot.clone) {
            slot.failed = true;
            for (const timer of timers)
                if (timer.slot === slot) timers.delete(timer);
            unsupported(256);
            return;
        }
        status(slot, reason === 1 ? 64 : reason === 3 ? 128 : 256);
        status(slot, classify(error, slot) << 10);
        if (!output[0]++) {
            output[1] = slot.index;
            output[3] = reason;
        }
        slot.failed = true;
    }

    class Vector {
        constructor(n, args) {
            let values = args;
            if (args.length === 1) {
                const value = args[0];
                if (typeof value === 'string') values = value.trim().split(/\s+/);
                else if (typeof value === 'object') values = axes.map(k => value?.[k]);
                else values = [value, value, value, value];
            }
            const missing = args.length === 1 && typeof args[0] === 'string' ? NaN : 0;
            for (let i = 0; i < n; ++i) this[axes[i]] = Number(values[i] ?? missing);
        }
        components() { return axes.slice(0, this.dimension).map(k => this[k]); }
        apply(v, op) {
            const nums = this.components().map((a, i) =>
                typeof v === 'number' ? op(a, v) : v?.[axes[i]] == null ? a : op(a, v[axes[i]]));
            return new this.constructor(...nums);
        }
        copy() { return new this.constructor(this); }
        copyVec2() { return new Vec2(this); }
        copyVec3() { return new Vec3(this); }
        copyVec4() { return new Vec4(this); }
        equals(v) { return this.components().every((a, i) => a === v[axes[i]]); }
        add(v) { return this.apply(v, (a, b) => a + b); }
        subtract(v) { return this.apply(v, (a, b) => a - b); }
        multiply(v) { return this.apply(v, (a, b) => a * b); }
        divide(v) { return this.apply(v, (a, b) => a / b); }
        min(v) { return this.apply(v, Math.min); }
        max(v) { return this.apply(v, Math.max); }
        clamp(lo, hi) { return this.max(lo).min(hi); }
        abs() { return this.apply(0, Math.abs); }
        sign() { return this.apply(0, Math.sign); }
        round() { return this.apply(0, Math.round); }
        floor() { return this.apply(0, Math.floor); }
        ceil() { return this.apply(0, Math.ceil); }
        fract() { return this.subtract(this.floor()); }
        isFinite() { return this.components().every(finite); }
        negate() { return this.multiply(-1); }
        mod(value) { return this.apply(value, (x,y) => x - y * Math.floor(x / y)); }
        step(edge) { return this.apply(edge, (x,y) => x < y ? 0 : 1); }
        smoothStep(min, max) {
            const low = new this.constructor(min);
            const range = new this.constructor(max).subtract(low);
            return this.subtract(low).divide(range).clamp(0, 1).apply(0, t => t*t*(3-2*t));
        }
        mix(other, amount) { return this.add(new this.constructor(other).subtract(this).multiply(amount)); }
        dot(v) { return this.components().reduce((s, a, i) => s + a * v[axes[i]], 0); }
        lengthSqr() { return this.dot(this); }
        length() { return Math.sqrt(this.lengthSqr()); }
        normalize() { return this.divide(this.length()); }
        distance(v) { return this.subtract(v).length(); }
        distanceSqr(v) { return this.subtract(v).lengthSqr(); }
        project(v) { return v.multiply(this.dot(v) / (v.lengthSqr() || 1)); }
        reflect(v) { return this.subtract(v.multiply(2 * this.dot(v))); }
        refract(normal, eta) {
            const dot = this.dot(normal), k = 1 - eta * eta * (1 - dot * dot);
            if (k < 0) return new this.constructor();
            return this.multiply(eta).subtract(normal.multiply(eta * dot + Math.sqrt(k)));
        }
        angleBetween(v) {
            const length = this.length() * v.length();
            return length ? Math.acos(clamp(this.dot(v) / length, -1, 1)) * 180 / Math.PI : 0;
        }
        toString() { return this.components().join(' '); }
    }
    class Vec2 extends Vector {
        constructor(...args) { super(2, args); }
        get dimension() { return 2; }
        perpendicular() { return new Vec2(-this.y, this.x); }
        rotate(angle) {
            const a = angle * Math.PI / 180, c = Math.cos(a), s = Math.sin(a);
            return new Vec2(this.x * c - this.y * s, this.x * s + this.y * c);
        }
    }
    class Vec3 extends Vector {
        constructor(...args) { super(3, args); }
        get dimension() { return 3; }
        cross(v) {
            return new Vec3(this.y * v.z - this.z * v.y, this.z * v.x - this.x * v.z, this.x * v.y - this.y * v.x);
        }
        static fromSpherical(r, theta, phi) {
            theta *= Math.PI / 180;
            phi *= Math.PI / 180;
            return new Vec3(r * Math.sin(theta) * Math.cos(phi), r * Math.cos(theta), r * Math.sin(theta) * Math.sin(phi));
        }
        toSpherical() {
            const r = this.length();
            return r ? new Vec3(r, Math.acos(clamp(this.y / r, -1, 1)) * 180 / Math.PI,
                Math.atan2(this.z, this.x) * 180 / Math.PI) : new Vec3();
        }
    }
    class Vec4 extends Vector {
        constructor(...args) { super(4, args); }
        get dimension() { return 4; }
    }
    const {Mat3, Mat4} = matrices(Vec2, Vec3, Vec4);
    let frameReady = false;
    function boneMatrix(rig, bone, model) {
        if (!frameReady || rig.pose === undefined) return planar(model ? bone.model : bone.local);
        const offset = rig.pose + 12 * rig.bones.indexOf(bone) + (model ? 6 : 0);
        return planar(frame.subarray(offset, offset + 6));
    }
    function planar([a,b,c,d,x,y]) {
        return new Mat4([a,b,0,0,c,d,0,0,0,0,1,0,x,y,0,1]);
    }
    function attachment(rig, key) {
        const points = rig?.attachments;
        if (typeof key === 'string') return points?.find(p => p.name === key);
        if (Number.isSafeInteger(key)) return points && key >= 0 && key < points.length ? points[key] : undefined;
        unsupported();
    }
    // The same local attachment transform precedes the layer's own transform
    // both for an attached child and a direct world-space query. Read the
    // submitted bone snapshot, never advance the animation here.
    function attach(rig, joint, value) {
        const local = planar(joint.local).multiply(value);
        return joint.parent < 0 ? local : boneMatrix(rig, rig.bones[joint.parent], true).multiply(local);
    }
    function worldMatrix(layer, joint, angleQuery = false, prototype) {
        let value = new Mat4();
        for (let depth = 0; layer && depth < 32; ++depth) {
            const entry = depth === 0 && prototype ? prototype : data.layers[originals.indexOf(layer)];
            if (joint) value = attach(entry, joint, value);
            const {origin:p, scale:s, angles:r} = layer;
            if (angleQuery && (s.x <= 0 || s.y <= 0 || s.z <= 0)) unsupported();
            value = Mat4.compose(p, r, s).multiply(value);
            layer = layer.getParent();
            joint = undefined;
            if (layer && entry?.attachment) {
                joint = attachment(data.layers[originals.indexOf(layer)], entry.attachment);
                if (!joint) unsupported();
            }
        }
        return value;
    }
    function attachmentAngles(layer, joint) {
        if (!joint && !layer.getParent()) return layer.angles;
        const world = worldMatrix(layer, joint, true);
        const [a,b,az,,c,d,cz,,fx,fy] = world.m;
        if (az || cz || fx || fy) {
            const euler = world.extractEuler();
            if (finite(euler.x) && finite(euler.y) && finite(euler.z)) return euler;
            unsupported();
            return layer.angles;
        }
        const width = Math.hypot(a,b), height = Math.hypot(c,d);
        // Use the planar Z angle from Mat4.decompose. Mark a reflected,
        // sheared or singular basis as approximate but keep a usable Vec3.
        if (!(a*d-b*c > 0 && Math.abs(a*c+b*d) <= 1e-6*width*height)) unsupported();
        if (width > 0 && finite(width)) return new Vec3(0, 0, Math.atan2(b, a) * 180 / Math.PI);
        if (height > 0 && finite(height)) return new Vec3(0, 0, Math.atan2(-c, d) * 180 / Math.PI);
        return layer.angles;
    }
    const vectors = [null, null, Vec2, Vec3, Vec4];
    function markWritten(object, key) {
        const slots = targets.get(object)?.get(key);
        if (slots) for (const slot of slots) {
            if (slot.sampling) continue;
            if (slot.localPose) slot.poseWritten = true;
            status(slot, 32);
        }
    }
    function field(object, key, width, value, normalize) {
        let stored;
        function set(v) {
            if (width > 1) {
                const Type = vectors[width];
                const vector = Array.isArray(v) ? new Type(...v) : new Type(v);
                if (!vector.components().every(finite)) throw new RangeError('Invalid vector.');
                stored = vector;
            } else if (width === 0) stored = Boolean(v);
            else if (width < 0) stored = String(v).slice(0, 4096);
            else if (finite(+v)) stored = +v;
            else throw new RangeError('Invalid scalar.');
            if (normalize) stored = normalize(stored);
            markWritten(object, key);
        }
        set(value);
        Object.defineProperty(object, key, {
            enumerable: true,
            get() { return width > 1 ? stored.copy() : stored; },
            set
        });
    }

    // Store valid channels from the loader. Sample by seconds, expose a fractional frame.
    // Match WallpaperAnimation's integer-frame sampling before subframe blending.
    function bezier(a, b, c, d, t) {
        const u = 1 - t;
        return u*u*u*a + 3*u*u*t*b + 3*u*t*t*c + t*t*t*d;
    }
    function sampleKey(keys, lo, frame) {
        const hi = lo + 7, length = keys[hi] - keys[lo];
        const a = keys[lo + 1], b = keys[hi + 1];
        if (frame >= length) return b;
        if (frame === 0 || keys[hi + 6] || (a === b && keys[lo + 5] === 0 && keys[hi + 3] === 0)) return a;
        let t = 0, step = .4995;
        for (let i = 0; i < 35; ++i) {
            const x = bezier(0, .5 * keys[lo + 4], 1 + .5 * keys[hi + 2], 1, t) * length;
            if (Math.abs(x - frame) < .01) break;
            t += x > frame ? -step : step;
            step *= .5;
        }
        return bezier(a, a + keys[lo + 5], b + keys[hi + 3], b, t);
    }
    function sample(curve, t) {
        if (curve.fps > 0) {
            const keys = curve.keys, frame = t * curve.fps;
            let lo = 0, hi = keys.length - 7;
            if (frame <= keys[0]) return keys[1];
            if (frame >= keys[hi]) return keys[hi + 1];
            while (hi - lo > 7) {
                const mid = Math.floor((lo + hi) / 14) * 7;
                if (frame < keys[mid]) hi = mid;
                else lo = mid;
            }
            const x = frame - keys[lo], lower = Math.floor(x);
            let value = sampleKey(keys, lo, lower);
            if (lower < x) value += (sampleKey(keys, lo, lower + 1) - value) * (x - lower);
            return curve.opacity ? clamp(value, 0, 1) : value;
        }
        let lo = 0, hi = curve.length - 2;
        if (t <= curve[0]) return curve[1];
        if (t >= curve[hi]) return curve[hi + 1];
        while (hi - lo > 2) {
            const mid = ((lo + hi) >> 2) * 2;
            if (t < curve[mid]) hi = mid;
            else lo = mid;
        }
        const f = (t - curve[lo]) / (curve[hi] - curve[lo]);
        return curve[lo + 1] + f * (curve[hi + 1] - curve[lo + 1]);
    }
    const eventListeners = new WeakMap();
    let eventBudget = 0;
    function timelineMarkers(slot) {
        const {duration, fps, mirror, loop} = slot;
        const period = mirror ? 2 * duration : duration;
        const points = [];
        for (const {frame, name} of slot.markers) {
            const offset = Math.min(frame / fps, duration);
            points.push({offset, frame, name});
            if (mirror && offset > 0 && offset < duration)
                points.push({offset: period - offset, frame, name});
        }
        points.sort((a,b) => a.offset - b.offset);
        return (from, to, first) => {
            const listeners = eventListeners.get(slot.layerObject);
            if (!listeners || !points.length) return;
            const direction = to < from ? -1 : 1;
            // Open at the previous position, closed at the new one. Include
            // frame zero once when starting, and once per subsequent loop.
            const cycles = loop ? Math.abs(Math.floor(to / period)) + 1 : 1;
            for (let cycle = 0; cycle < Math.min(64, cycles); ++cycle) {
                for (let j = 0; j < points.length; j++) {
                    const marker = points[direction > 0 ? j : points.length - 1 - j];
                    const t = marker.offset + direction * cycle * period;
                    const travelled = direction * (t - from);
                    if ((first ? travelled < -1e-10 : travelled <= 1e-10) || direction * (t - to) > 1e-10)
                        continue;
                    for (const recipient of listeners) {
                        if (recipient.destroyed || recipient.failed) continue;
                        if (eventBudget <= 0) { unsupported(2); return; }
                        eventBudget--;
                        invoke(recipient, 'animationEvent', { name: marker.name, frame: marker.frame }, true);
                    }
                }
            }
            if (cycles > 64) unsupported(2);
        };
    }
    // An ended callback can register its successor. Retain the listener
    // order for this dispatch and reclaim stale slots before charging the cap.
    function subscribeEnded(events, callback) {
        if (!current || typeof callback !== 'function') throw new TypeError('Invalid ended callback.');
        if (current.destroyed) return events;
        if (events.length >= 32) {
            events = events.filter(e => !e.slot.failed && !e.slot.destroyed);
            if (events.length >= 32) throw new RangeError('Ended callback limit.');
        }
        events.push({ slot: current, callback });
        return events;
    }
    function timeline(slot, clip = false) {
        const { duration, fps, paused, tracks, loop, mirror, name } = slot;
        let events = [];
        const dispatch = slot.markers?.length ? timelineMarkers(slot) : null;
        let first = true;
        let time = 0, rate = clip ? clamp(slot.value[1], -256, 256) : 1, running = !paused;
        let sampled = false;
        function position() { return mirror && time > duration ? 2 * duration - time : time; }
        function apply() {
            if (clip) return;
            const value = slot.owner[slot.key];
            for (let i = 0; i < tracks.length; ++i) {
                if (!tracks[i]) continue;
                const v = sample(tracks[i], position());
                if (slot.width === 1) slot.owner[slot.key] = v;
                else value[axes[i]] = v;
            }
            if (slot.width > 1) slot.owner[slot.key] = value;
        }
        const handle = {
            name, fps, duration, frameCount: duration * fps,
            get rate() { return rate; },
            set rate(v) {
                if (!finite(v)) return;
                slot.localPose = false;
                rate = clamp(v, -256, 256);
                if (clip) markWritten(handle, 'rate');
            },
            play() {
                if (!duration) { unsupported(2); return; }
                slot.localPose = false;
                if (!loop && time >= duration && rate >= 0) { time = 0; first = true; apply(); }
                running = true;
            },
            stop() { slot.localPose = false; running = false; time = 0; first = true; apply(); },
            pause() { slot.localPose = false; running = false; },
            isPlaying() { return running; },
            setFrame(n) {
                if (!duration) { unsupported(2); return; }
                if (finite(n)) {
                    slot.localPose = false;
                    time = clamp(n / fps, 0, duration);
                    first = false;
                    apply();
                }
            },
            getFrame() { return position() * fps; }
        };
        if (clip) {
            if (!duration) { running = false; unsupported(2); }
            field(handle, 'name', -1, slot.clipName);
            field(handle, 'additive', 0, slot.additive ?? false);
            handle.addEndedCallback = function (fn) {
                if (!removed.has(handle)) events = subscribeEnded(events, fn);
            };
            field(handle, 'visible', 0, slot.value[3]);
            field(handle, 'blend', 1, slot.value[2], v => clamp(v, 0, 1));
            slot.owner = handle;
            slot.sample = () => new Vec4(position(), rate, handle.blend,
                removed.has(handle) || !handle.visible ? 0 : handle.additive ? 2 : 1);
            clipInfo.set(handle, slot);
        }
        Object.freeze(handle);
        // An unmodified pose belongs to the renderer's clock. Expose this
        // frame to readers without sending a stale value back next frame.
        if (slot.localPose) localTimelines.push(() => {
            if (!slot.localPose) return;
            const period = mirror ? 2 * duration : duration;
            time = loop ? frame[0] % period : Math.min(duration, frame[0]);
            running = loop || time < duration;
            sampled = true;
            slot.sampling = true;
            try { apply(); } finally { slot.sampling = false; }
        });
        animations.push({ owner: slot.owner, key: slot.key, aliases: slot.aliases, handle,
        advance(dt) {
            // Playback control may be taken over from update(). The current
            // interval was already sampled before the script ran.
            if (sampled) { sampled = false; return; }
            if (!running || removed.has(handle)) return;
            const previous = time;
            let next = time + dt * rate;
            if (dispatch && loop) {
                const boundary = Math.round(next / duration) * duration;
                if (Math.abs(next - boundary) < 1e-10) next = boundary;
            }
            time = next;
            const period = mirror ? 2 * duration : duration;
            const ended = rate > 0 && time >= period || rate < 0 && time <= 0;
            if (loop) {
                if (time < 0 || time >= period) time = ((time % period) + period) % period;
            } else if (ended) {
                time = clamp(time, 0, duration);
                running = false;
            }
            let overridden = tweens.overrides(slot.owner, slot.key);
            if (slot.aliases) for (const name of slot.aliases) overridden ||= tweens.overrides(slot.owner, name);
            if (!overridden) apply();
            if (dispatch) {
                const starting = first;
                first = false;
                dispatch(previous, loop ? next : time, starting);
            }
            if (ended) {
                const listeners = events, count = listeners.length;
                for (let i = 0; i < count && !removed.has(handle); ++i)
                    invoke(listeners[i].slot, listeners[i].callback);
                if (slot.once) destroyClip(slot.layer, handle);
            }
        }});
        return handle;
    }
    function findAnimation(owner, name) {
        const match = animations.find(a => !removed.has(a.handle) &&
            (!owner || owner === a.owner || owner.instance === a.owner) &&
            (name === undefined ? current?.key === a.key : name === a.key || a.aliases?.includes(name) || name === a.handle.name));
        if (!match) unsupported(2);
        return match?.handle ?? null;
    }
    function find(items, index) {
        if (typeof index === 'number') return items[index] ?? null;
        return items.find(v => v?.name === index) ?? items.find(v => v?.id != null && String(v.id) === index) ?? null;
    }
    const newObject = (id, name) => ({ id, name, getAnimation(key) { return findAnimation(this, key); } });
    const clips = data.layers.map(() => []);
    const clipInfo = new WeakMap();
    const runtimeClips = data.layers.map(() => []);
    let retiredClips = false, createdClips = 0;
    function destroyClip(index, key) {
        const list = clips[index];
        const handle = typeof key === 'object' ? key : find(list, key);
        const pos = list.indexOf(handle);
        if (!handle || pos < 0) return false;
        list.splice(pos, 1);
        const active = runtimeClips[index];
        const runtime = active.indexOf(handle);
        if (runtime >= 0) active.splice(runtime, 1);
        handle.stop();
        owners.delete(handle);
        retiredClips = true;
        removeScripts(handle);
        return true;
    }
    function createClip(index, animation, config, once) {
        const layer = data.layers[index];
        const options = typeof animation === 'object' && animation ? animation : config ?? {};
        const key = options.animation ?? animation;
        const bank = layer.animationBank;
        if (!bank || runtimeClips[index].length >= layer.animationSlots || createdClips >= 128 ||
            options.blendin || options.blendout) { unsupported(2); return null; }
        let selected = bank.findIndex(entry => entry.name === key);
        if (selected < 0) selected = bank.findIndex(entry => entry.id === key || String(entry.id) === key);
        if (selected < 0) { unsupported(2); return null; }
        const entry = bank[selected];
        const rate = Number(options.rate ?? 1), blend = Number(options.blend ?? 1);
        if (!finite(rate) || !finite(blend)) return null;
        if (layer.animationHostOnly) unsupported(128);
        ++createdClips;
        const slot = {
            layer: index, selected, once, clipName: String(options.name ?? entry.name).slice(0, 256),
            key: 'visible', paused: !!options.startpaused, additive: !!options.additive,
            duration: entry.duration, fps: entry.fps, loop: !once && entry.mode !== 'single',
            mirror: !once && entry.mode === 'mirror',
            value: [0, rate, blend, options.visible ?? true]
        };
        const handle = timeline(slot, true);
        owners.set(handle, index);
        clips[index].push(handle);
        runtimeClips[index].push(handle);
        return handle;
    }
    const overrides = data.layers.map(() => newObject(0, 'instanceoverride'));
    const textures = new Map();
    // An opaque binding index identifies a pre-admitted texture. Only its
    // clock crosses the worker boundary, never a filename or media buffer.
    const videos = new Map();
    function videoTimeline(slot) {
        const duration = slot.videoDuration;
        let events = [];
        // Reserve 2^24 for a terminal sample (WallpaperVideoReader.Stopped).
        // A repeating transport can also visit zero on every other frame.
        const stopped = 1 << 24;
        let seconds = 0, running = true, rate = 1, loop = true, epoch = 0, terminal = false;
        function seek(time) {
            if (time !== seconds) epoch = (epoch + 1) & (stopped - 1);
            seconds = time;
            terminal = false;
        }
        const handle = Object.freeze({
            duration,
            get rate() { return rate; },
            set rate(n) { if (finite(n)) rate = clamp(n, 0, 16); },
            get loop() { return loop; },
            set loop(value) { loop = !!value; },
            play() {
                if (!running && seconds >= duration) seek(0);
                terminal = false;
                running = true;
            },
            pause() { running = false; },
            stop() { running = false; seek(0); terminal = true; },
            isPlaying() { return running; },
            getCurrentTime() { return seconds; },
            setCurrentTime(n) { if (finite(n)) seek(clamp(n, 0, duration)); },
            addEndedCallback(callback) {
                events = subscribeEnded(events, callback);
            }
        });
        videos.set(slot.index, { handle, advance(dt) {
            if (!running || !(dt > 0) || !rate) return;
            seconds += dt * rate;
            if (seconds + 1e-10 < duration) return;
            const loops = loop ? Math.floor((seconds + 1e-10) / duration) : 1;
            if (loop) seek(Math.max(0, seconds - loops * duration));
            else { seconds = duration; running = false; terminal = true; }
            const listeners = events, count = listeners.length;
            if (!count) return;
            for (let n = 0; n < loops; ++n) {
                let delivered = false;
                for (let i = 0; i < count; ++i) {
                    const recipient = listeners[i];
                    if (recipient.slot.destroyed || recipient.slot.failed) continue;
                    if (eventBudget <= 0) { unsupported(2); return; }
                    eventBudget--;
                    delivered = true;
                    invoke(recipient.slot, recipient.callback);
                }
                if (!delivered) break;
            }
        }});
        slot.sample = () => new Vec2(seconds, terminal ? stopped : epoch);
    }
    function videoTexture(index) { return videos.get(index)?.handle ?? null; }
    function textureTimeline(slot) {
        const ends = slot.atlas, count = ends.length, duration = ends[count - 1];
        let seconds = 0, running = true, rate = 1;
        let sharedTime = 0;
        const handle = Object.freeze({
            duration, frameCount: count, fps: count / duration,
            get rate() { return rate; },
            set rate(n) { if (finite(n)) rate = clamp(n, -256, 256); },
            play() { running = true; },
            pause() { running = false; },
            stop() { running = false; seconds = 0; },
            join() { running = true; seconds = sharedTime; rate = 1; },
            isPlaying() { return running; },
            getFrame() {
                let lo = 0, hi = count - 1;
                while (lo < hi) {
                    const mid = (lo + hi) >> 1;
                    if (seconds < ends[mid]) hi = mid;
                    else lo = mid + 1;
                }
                return lo;
            },
            setFrame(n) {
                if (!finite(n)) return;
                n = clamp(n, 0, count - 1);
                const i = Math.floor(n);
                seconds = i ? ends[i - 1] : 0;
            }
        });
        textures.set(slot.layer, handle);
        slot.sample = () => seconds;
        animations.push({ owner: slot.owner, key: slot.key, handle, advance(dt) {
            sharedTime = (sharedTime + dt) % duration;
            if (running) {
                seconds = (seconds + dt * rate) % duration;
                if (seconds < 0) seconds += duration;
            }
        }});
    }
    const ISoundLayer = Object.freeze({
        PLAYBACK_LOOP: 'loop', PLAYBACK_RANDOM: 'random', PLAYBACK_SINGLE: 'single'
    });
    const sounds = new Map();
    // The transport advances even when the user has disabled audio output.
    // Export only a bounded clip index, playback epoch, position and gain.
    function soundTransport(object, config, byId, parent) {
        const clips = config.durations;
        const chain = [object];
        while (parent != null && chain.length <= 32) {
            const i = byId.get(parent);
            if (i === undefined || chain.includes(originals[i])) break;
            chain.push(originals[i]);
            parent = data.layers[i].parent;
        }
        const available = parent == null && clips.length > 0;
        if (!available) unsupported(1024);
        const visible = () => chain.every(o => o.visible !== false && !removed.has(o));
        field(object, 'volume', 1, config.volume, n => clamp(n, 0, 1));
        for (const key of ['mintime', 'maxtime', 'mindistance', 'attenuation'])
            field(object, key, 1, config[key], n => clamp(n, 0, 1e15));
        field(object, 'playbackmode', -1, config.playbackmode, mode => {
            if (mode === 'loop' || mode === 'single' || mode === 'random') return mode;
            unsupported(1024);
            return '';
        });
        let waiting = false, paused = false, remaining = 0, selected = 0, epoch = 0;
        function start() {
            paused = waiting = false;
            selected = available ? Math.floor(Math.random() * clips.length) : 0;
            remaining = available && object.playbackmode ? clips[selected] : 0;
            epoch = epoch % 0x7fffffff + 1;
        }
        function stop() {
            paused = waiting = false;
            remaining = 0;
        }
        const playing = () => remaining > 0 && !paused && !waiting && visible();
        if (config.slot !== undefined)
            bindings[config.slot].sample = () => playing()
                ? new Vec4(selected, epoch, Math.max(0, clips[selected] - remaining), object.volume)
                : new Vec4();
        else if (available) unsupported(512);
        Object.assign(object, {
            play() {
                if (paused) paused = false;
                else if (!remaining || object.playbackmode !== 'random') start();
            },
            pause() { if (remaining) paused = true; },
            stop,
            isPlaying: playing
        });
        if (!config.startsilent) start();
        sounds.set(object, dt => {
            if (paused || !remaining || !visible() || !(dt > 0)) return;
            const mode = object.playbackmode;
            if (!mode) { stop(); return; }
            for (let i = 0; i < 64; ++i) {
                if (dt + 1e-12 < remaining) { remaining -= dt; return; }
                dt = Math.max(0, dt - remaining);
                if (waiting) start();
                else if (mode === 'single') { stop(); return; }
                else if (mode === 'loop') {
                    if (clips.length === 1) dt %= clips[0];
                    start();
                } else {
                    const lo = object.mintime, hi = Math.max(lo, object.maxtime);
                    remaining = lo + (hi - lo) * Math.random();
                    waiting = true;
                }
            }
            // Do not spin on tiny durations with a large catch-up interval.
            unsupported(1024);
            stop();
        });
    }
    const owners = new WeakMap();
    // A missing color is different from explicitly setting white. Only the
    // latter replaces the preset's random color initializer.
    const instanceColors = new WeakMap();
    function particleInstance(layer, options = {}, instance) {
        const alias = !!instance;
        instance ??= newObject(0, 'instanceoverride');
        Object.defineProperty(layer, 'instance', { value: instance });
        for (const key of ['count', 'size', 'brightness', 'rate', 'alpha']) {
            if (alias && (key === 'rate' || key === 'alpha') && Object.hasOwn(layer, key)) {
                Object.defineProperty(instance, key, Object.getOwnPropertyDescriptor(layer, key));
                continue;
            }
            const initial = options[key]?.value ?? options[key] ?? 1;
            field(instance, key, 1, initial, n => clamp(n, 0, key === 'alpha' ? 1 : 100));
        }
        let assigned;
        let color = options.colorn?.value ?? options.colorn;
        if (typeof color === 'string') color = color.trim().split(/\s+/, 3).map(Number);
        field(instance, 'colorn', 3, color ?? 1, v => {
            assigned = true;
            return new Vec3(clamp(v.x, 0, 1), clamp(v.y, 0, 1), clamp(v.z, 0, 1));
        });
        assigned = color != null;
        const sample = () => assigned ? instance.colorn : new Vec3(-1, -1, -1);
        instanceColors.set(instance, sample);
        return sample;
    }
    const modelMaterials = new Map();
    // Changing solid to false ends a gesture even if another callback turns
    // it back on before the next input frame.
    const pointerEpoch = new WeakMap();
    function normalizeSolid(layer) {
        return solid => {
            if (!solid) pointerEpoch.set(layer, (pointerEpoch.get(layer) ?? 0) + 1);
            return solid;
        };
    }
    // Optional event-style compatibility for static scene controllers. A
    // subscription owns no input region. It borrows a pre-projected sprite
    // slot and uses the same grants and press lifetime as cursorClick.
    const clickTargets = new WeakMap(), clicks = [], loads = [];
    function subscribe(list, callback, layer = null) {
        const slot = current;
        if (!slot || slot.destroyed || typeof callback !== 'function')
            throw new TypeError('Invalid event subscription.');
        if (list.length >= 128) throw new RangeError('Event subscription limit.');
        const entry = { slot, callback, layer, index: clickTargets.get(layer) };
        list.push(entry);
        adapted(slot, 8);
        return () => { entry.callback = null; };
    }
    // Keep this index order in sync with WallpaperTextAnchor. Scripts always
    // see strings, but a render binding needs just one numeric word.
    const anchorConstants = {
        ANCHOR_NONE: 'none', ANCHOR_CENTER: 'center', ANCHOR_TOP: 'top', ANCHOR_TOP_RIGHT: 'topright',
        ANCHOR_RIGHT: 'right', ANCHOR_BOTTOM_RIGHT: 'bottomright', ANCHOR_BOTTOM: 'bottom',
        ANCHOR_BOTTOM_LEFT: 'bottomleft', ANCHOR_LEFT: 'left', ANCHOR_TOP_LEFT: 'topleft'
    };
    const anchorNames = Object.values(anchorConstants);
    const textAnchor = {
        normalize: value => anchorNames.includes(value) ? value : 'none',
        index: value => Math.max(0, anchorNames.indexOf(value))
    };
    function buildEffects(layer, index) {
        return layer.effects.map(fx => {
            const materials = fx.materials.map((material, i) => {
                const object = newObject(i, material.name ?? '');
                owners.set(object, index);
                for (const [key, value] of Object.entries(material.fields ?? {}))
                    if (!Object.hasOwn(object, key))
                        field(object, key, Array.isArray(value) ? value.length : 1, value);
                // Fixed PSO state is queryable. Writes cannot change a
                // precompiled pipeline or masquerade as uniform updates.
                for (const [key, value] of Object.entries(material.settings ?? {}))
                    if (!Object.hasOwn(object, key)) Object.defineProperty(object, key, { value, enumerable: true });
                return object;
            });
            const effect = newObject(fx.id, fx.name);
            owners.set(effect, index);
            field(effect, 'visible', 0, fx.visible);
            return Object.assign(effect, {
                getMaterial(i = 0) { return find(materials, i); },
                getMaterialCount() { return materials.length; },
                setMaterialProperty(key, value) {
                    let found = false;
                    for (const material of materials) if (Object.getOwnPropertyDescriptor(material, key)?.set) {
                        material[key] = value;
                        found = true;
                    }
                    if (!found) unsupported();
                }
            });
        });
    }
    const layers = data.layers.map((layer, index) => {
        if (layer.modelMaterials) {
            const materials = new Map();
            for (const [key, properties] of Object.entries(layer.modelMaterials)) {
                const material = newObject(+key, '');
                owners.set(material, index);
                for (const [name, value] of Object.entries(properties)) {
                    if (Object.hasOwn(material, name)) continue;
                    field(material, name, Array.isArray(value) ? value.length : 1, value);
                }
                materials.set(+key, material);
            }
            modelMaterials.set(index, materials);
        }
        const effects = buildEffects(layer, index);
        const bones = layer.bones ?? [];
        const object = Object.assign(newObject(layer.id, layer.name), {
            getParent() { return layer.parent == null ? null : layers.find(o => o.id === layer.parent) ?? null; },
            getChildren() { return graph.children(object); },
            getEffect(i) { return find(effects, i); },
            getEffectCount() { return effects.length; },
            getAnimationLayer(i) { return find(clips[index], i); },
            getAnimationLayerCount() { return clips[index].length; },
            createAnimationLayer(animation, config) { return createClip(index, animation, config, false); },
            playSingleAnimation(animation, config) { return createClip(index, animation, config, true); },
            destroyAnimationLayer(key) { return destroyClip(index, key); },
            getTextureAnimation() {
                if (!textures.has(index) && layer.animatedTexture !== false) unsupported(2);
                return textures.get(index) ?? null;
            },
            getAttachmentIndex(name) {
                if (typeof name !== 'string') { unsupported(); return -1; }
                return layer.attachments?.findIndex(p => p.name === name) ?? -1;
            },
            getAttachmentMatrix(key) { return worldMatrix(object, attachment(layer, key)); },
            getAttachmentOrigin(key) { return worldMatrix(object, attachment(layer, key)).translation(); },
            getAttachmentAngles(key) { return attachmentAngles(object, attachment(layer, key)); },
            getBoneCount() { return bones.length; },
            getBoneIndex(name) { return bones.findIndex(b => b.name === name); },
            getBoneParentIndex(key) { return find(bones, key)?.parent ?? -1; },
            getBoneTransform(key) {
                const bone = find(bones, key);
                return bone ? this.getTransformMatrix().multiply(boneMatrix(layer, bone, true)) : null;
            },
            getLocalBoneTransform(key) {
                const bone = find(bones, key);
                return bone ? boneMatrix(layer, bone, false) : null;
            },
            getTransformMatrix() { return worldMatrix(object); }
        });
        // Keep unresolved sources visible in diagnostics. Admitted still
        // images and atlases have no video controller and return null.
        if (layer.animatedTexture !== undefined) object.getVideoTexture = () => {
            if (layer.animatedTexture === null && !textures.has(index)) unsupported();
            return videoTexture(layer.video);
        };
        if (layer.animatedTexture !== undefined) object.on = (event, fn) => {
            if (event !== 'click' || !clickTargets.has(object) || !layers.includes(object))
                throw new TypeError('No projected click target.');
            return subscribe(clicks, fn, object);
        };
        for (const [key, value] of Object.entries(layer.fields)) {
            if (key === 'font') {
                Object.defineProperty(object, key, { value, enumerable: true });
                continue;
            }
            const width = Array.isArray(value) ? value.length : typeof value === 'boolean' ? 0 :
                typeof value === 'string' ? -1 : 1;
            field(object, key, width, value, key === 'anchor' ? textAnchor.normalize :
                key === 'solid' ? normalizeSolid(object) : undefined);
        }
        if (layer.instance) particleInstance(object, layer.instance, overrides[index]);
        return object;
    });
    const originals = layers.slice();
    for (let i = 0; i < originals.length; ++i) owners.set(overrides[i], i);
    const removed = new WeakSet();
    if (data.layers.some(o => o.sound)) {
        const byId = new Map();
        data.layers.forEach(({id}, i) => { if (id != null && !byId.has(id)) byId.set(id, i); });
        data.layers.forEach(({sound, parent}, i) => {
            if (sound) soundTransport(originals[i], sound, byId, parent);
        });
    }
    const waiting = [];
    function bindClone(layer, prototype, {layerSlots, materialSlots}, original) {
        pointerLayers.set(layer, { offsets: [], handlers: [], over: false, dynamic: true });
        if (!materialSlots && !layerSlots) return;
        const effects = buildEffects(prototype, layer);
        layer.getEffect = i => find(effects, i);
        layer.getEffectCount = () => effects.length;
        layer.getAnimation = key => findAnimation(layer, key);
        const slots = [], materials = [];
        let lane = 0;
        function bind(id, material) {
            const source = bindings[id];
            const { effect, pass, key, width, value, alias, options, tracks, duration, fps,
                loop, mirror, paused, name, markers } = source;
            const owner = material ? effects[effect]?.getMaterial(pass) : layer;
            if (!owner || data.layers[source.layer] !== prototype ||
                !source.cloneFactory && !tracks) throw new TypeError('Invalid clone binding.');
            const slot = { clone: true, index: id, layerObject: layer, owner, pass, key,
                width, value, alias, options, requests: 0, lane, tracks, duration, fps,
                loop, mirror, paused, name, markers };
            bindField(slot);
            if (material) {
                lane += materialSlots.length <= 2 ? 3 : width;
                if (width < 1 || width > 3 || lane > 6) throw new RangeError('Clone material limit.');
                materials.push(slot);
                if (original) owner[key] = original.getEffect(effect).getMaterial(pass)[key];
            }
            if (tracks) {
                slot.handle = timeline(slot);
                owners.set(slot.handle, layer);
            }
            slots.push(slot);
        }
        if (layerSlots) for (const id of layerSlots) bind(id, false);
        if (materialSlots) for (const id of materialSlots) bind(id, true);
        // Set up all handles before the first script can query a sibling.
        // Module-level spawns have to wait until all factories are installed.
        for (const slot of slots) {
            if (!bindings[slot.index].cloneFactory) continue;
            waiting.push(slot);
            if (started) initializeClone(slot);
        }
        return materials.length ? materials : undefined;
    }
    function initializeClone(slot) {
        slot.module = instantiate(slot, bindings[slot.index].instantiate);
        if (!slot.module) return;
        invoke(slot, 'init', null, true);
    }
    function activateClones(afterMedia = false, update = false) {
        if (!waiting.length) return;
        // Creation inside a callback cannot extend this dispatch indefinitely.
        // A child created during activation joins the next activation batch.
        const batch = waiting.splice(0);
        for (const slot of batch) {
            if (removed.has(slot.layerObject) || slot.failed && !slot.module) continue;
            if (!slot.module) initializeClone(slot);
            if (!slot.module) continue;
            registerModule(slot, slot.module);
            slot.initialMedia = (slot.requests & 1) !== 0;
            if (slot.loads) {
                for (const {callback} of slot.loads)
                    if (callback) invoke(slot, callback);
                slot.loads = null;
            }
            invoke(slot, 'applyUserProperties', { ...userProperties });
            invoke(slot, 'applyGeneralSettings', { language });
            // A pointer or update callback can spawn a layer after the media
            // broadcast. Seed it from this authorized frame before first draw.
            if (afterMedia && slot.initialMedia && (frame[19] & 1)) {
                slot.initialMedia = false;
                invoke(slot, 'mediaStatusChanged', { enabled: mediaEnabled });
                if (lastMedia) deliverMedia(slot, lastMedia);
            }
        }
        if (update) for (const slot of batch)
            if (slot.module) invoke(slot, 'update', null, true);
    }
    function publishClone(slots, offset) {
        for (let i = 0; i < slots.length; i++) {
            const slot = slots[i];
            if (!slot.module && !slot.tracks || slot.failed || slot.destroyed) continue;
            try {
                const value = slot.owner[slot.key];
                const first = offset + slot.lane;
                for (let j = 0; j < slot.width; j++) {
                    const n = slot.width === 1 ? value : value[axes[j]];
                    if (!finite(n) || Math.abs(n) > 1e8) throw new RangeError('Invalid clone value.');
                    output[first + j] = n;
                }
                output[offset + 6] |= 1 << i;
            } catch (error) {
                output.fill(0, offset + slot.lane, offset + slot.lane + slot.width);
                fail(slot, 4, error);
            }
        }
    }
    function destroySlot(slot) {
        if (slot.destroyed) return;
        // Mark before dispatch. A destructor can remove its own parent.
        slot.destroyed = true;
        invoke(slot, 'destroy');
    }
    function removeScripts(object) {
        for (const slot of scripts) {
            if (slot.layerObject === object || slot.owner === object) destroySlot(slot);
        }
        for (const slot of waiting)
            if (slot.layerObject === object && slot.module) destroySlot(slot);
        removed.add(object);
        sounds.delete(object);
        pointerLayers.delete(object);
        eventListeners.delete(object);
        cameraListeners.delete(object);
        for (const animation of animations) {
            if (owners.get(animation.handle) !== object && animation.owner !== object) continue;
            removed.add(animation.handle);
            retiredClips = true;
        }
        for (const timer of timers)
            if (timer.slot.destroyed || timer.slot.failed) timers.delete(timer);
        for (let i = scripts.length - 1; i >= 0; --i)
            if (scripts[i].clone && scripts[i].destroyed) scripts.splice(i, 1);
    }
    function particlePlayback(object) {
        let epoch = 0, state = 1, requested = 0;
        Object.assign(object, {
            play() { state = 1; },
            pause() { if (state === 1) state = 2; },
            stop() {
                if (epoch === 2147483647) throw new RangeError('Stop limit.');
                ++epoch;
                state = 0;
                requested = 0;
            },
            isPlaying() { return state === 1; },
            emitParticles(n = 1) {
                if (!Number.isInteger(n) || n < 0 || n > 4096 || requested >= 2147483647 - n)
                    throw new RangeError('Emission limit.');
                requested += n || 1;
            }
        });
        return () => new Vec3(epoch, state, requested);
    }
    const graph = createGraph(data, layers, output, field, () => current, unsupported, removeScripts,
        particlePlayback, particleInstance, worldMatrix, videoTexture, textAnchor, bindClone, publishClone, normalizeSolid);
    const sceneApi = {
        ...graph.api,
        getLayer(i) { return find(layers, i); },
        getSprite(name) {
            if (current) adapted(current, 8);
            if (typeof name !== 'string') return null;
            const target = layers.find(layer => layer.name === name);
            return target && typeof target.on === 'function' ? target : null;
        },
        getLayerCount() { return layers.length; },
        enumerateLayers() { return layers.slice(); },
        getLayerIndex(layer) { return layers.indexOf(typeof layer === 'object' ? layer : find(layers, layer)); },
        getAnimation(name) { return findAnimation(null, name); }
    };
    // General properties share one owner. They never contribute a layer to
    // enumeration, hit testing or the render order.
    const general = { getAnimation(key) { return findAnimation(this, key); } };
    for (const [key, value] of Object.entries(data.general ?? {})) {
        // Share the same backing accessor for thisScene, scene-bound thisObject
        // and animation writes. Fog switches require a new shader variant.
        if (key === 'fogdistance' || key === 'fogheight')
            Object.defineProperty(general, key, { enumerable: true, get() { return value; } });
        else field(general, key, Array.isArray(value) ? value.length : typeof value === 'boolean' ? 0 : 1, value);
        Object.defineProperty(sceneApi, key, Object.getOwnPropertyDescriptor(general, key));
    }
    const cameras = createCameras(data.camera, layers, general, sceneApi, Vec3, field, worldMatrix, unsupported);
    const thisScene = Object.freeze(sceneApi);
    const cameraListeners = new Map();
    function emitCameraEvent(camera, event) {
        const listeners = cameraListeners.get(camera);
        if (listeners) for (const slot of listeners) invoke(slot, 'cameraEvent', event, true);
    }
    function bindField(slot) {
        // A material's old label and its uniform name share the backing
        // accessor, including writes from another layer and timeline samples.
        const alias = slot.pass >= 0 || slot.meshPart !== undefined ? slot.alias : undefined;
        const key = alias && Object.hasOwn(slot.owner, alias) && !Object.hasOwn(slot.owner, slot.key)
            ? alias : slot.key;
        if (!Object.hasOwn(slot.owner, key) || slot.owner === general &&
            !Object.getOwnPropertyDescriptor(general, key).get)
            field(slot.owner, key, slot.width, slot.value);
        if (key === 'anchor' && slot.width === 1 && slot.owner === slot.layerObject)
            slot.sample = () => textAnchor.index(slot.owner.anchor);
        if (alias) {
            // Keep the pass's exact two spellings and their editor labels.
            // Never overwrite a distinct uniform already declared on this material.
            const prefix = 'ui_editor_properties_';
            const descriptor = Object.getOwnPropertyDescriptor(slot.owner, key);
            slot.aliases = [];
            for (const label of [slot.key, alias]) {
                const other = label.startsWith(prefix) ? label.slice(prefix.length) : prefix + label;
                for (const name of [label, other]) {
                    if (!Object.hasOwn(slot.owner, name)) Object.defineProperty(slot.owner, name, descriptor);
                    if (name !== slot.key && !slot.aliases.includes(name) &&
                        Object.getOwnPropertyDescriptor(slot.owner, name).get === descriptor.get)
                        slot.aliases.push(name);
                }
            }
        }
        // The loader sampled complete paused channels before rendering the
        // first frame. Seed existing material accessors before module init,
        // once only, so a later script write survives until playback resumes.
        if (!slot.clone && slot.paused && slot.tracks) slot.owner[key] = slot.value;
        let fields = targets.get(slot.owner);
        if (!fields) targets.set(slot.owner, fields = new Map());
        if (!fields.has(key)) fields.set(key, []);
        fields.get(key).push(slot);
    }
    const animationOffsets = data.layers.map(() => 0);
    const pointerLayers = new WeakMap();
    const pointerOrder = new Array(layers.length + firstText);
    for (const [index, slot] of bindings.entries()) {
        if (slot.width < 0) slot.textIndex = nextText++;
        slot.index = index;
        slot.layerObject = layers[slot.layer];
        if (slot.layerObject) {
            let target = pointerLayers.get(slot.layerObject);
            if (!target) {
                target = { offsets: [], handlers: [], over: false };
                pointerLayers.set(slot.layerObject, target);
            }
            target.offsets.push(2048 + 3 * index);
        }
        if (slot.clickTarget && slot.layerObject) clickTargets.set(slot.layerObject, index);
        const effect = slot.effect >= 0 ? slot.layerObject.getEffect(slot.effect) : null;
        slot.owner = slot.layer === -1 ? general :
            slot.pass >= 0 ? effect?.getMaterial(slot.pass) : effect ?? slot.layerObject;
        if (slot.sample && slot.layer === -1 && slot.key === 'sound') continue;
        if (slot.meshPart !== undefined) slot.owner = modelMaterials.get(slot.layer)?.get(slot.meshPart);
        if (slot.animationSlot) {
            const order = animationOffsets[slot.layer]++;
            slot.sample = () => {
                const handle = runtimeClips[slot.layer][order];
                if (!handle) return new Vec4();
                const animation = clipInfo.get(handle);
                const state = animation.sample();
                status(slot, 32);
                return new Vec4(state.x, animation.selected, state.z, state.w);
            };
            continue;
        }
        if (slot.cameraChannel !== undefined) {
            slot.sample = () => cameras.sample(slot.cameraChannel);
            continue;
        }
        if (slot.videoDuration !== undefined) {
            videoTimeline(slot);
            continue;
        }
        if (slot.override) slot.owner = overrides[slot.layer];
        // The transport is projected before its optional scalar modules.
        // All three setters feed the same packed state sampled after update.
        if (slot.clipTarget !== undefined) slot.owner = clips[slot.layer][slot.clipTarget];
        if (slot.override && slot.key === 'colorn') slot.sample = instanceColors.get(slot.owner);
        if (slot.atlas) textureTimeline(slot);
        if (!slot.owner) { fail(slot, 2); continue; }
        if (slot.playback) {
            slot.sample = particlePlayback(slot.owner);
            continue;
        }
        if (slot.clip !== undefined) {
            slot.duration ??= 0;
            slot.fps ??= 0;
            clips[slot.layer][slot.clip] = timeline(slot, true);
        }
        bindField(slot);
        if (slot.hostOnly) unsupported(128);
        if (slot.tracks) timeline(slot);
    }

    for (const {owner, handle} of animations) {
        const index = owners.get(owner) ?? originals.indexOf(owner);
        if (index >= 0) owners.set(handle, index);
    }
    for (const slot of bindings)
        if (slot.clip !== undefined && slot.owner) owners.set(slot.owner, slot.layer);
    compatibility(data, targets, adapted);

    function readText(offset) {
        return String.fromCharCode(...frame.subarray(offset + 1, offset + 1 + frame[offset]));
    }
    const userProperties = {}, propertyNames = [];
    for (const [name, prop] of Object.entries(data.properties)) {
        propertyNames[prop.index] = name;
        if (prop.type === 'color') prop.value = new Vec3(prop.value);
        Object.defineProperty(userProperties, name, { enumerable: true,
            get() { return prop.type === 'color' ? prop.value.copy() : prop.value; } });
    }
    Object.freeze(userProperties);
    let language;
    function settings() {
        const changes = Object.create(null);
        let changed = false;
        for (let i = 0; i < frame[18]; i++) {
            const p = 1040 + 126 * i, name = propertyNames[frame[p]], type = frame[p + 1];
            const prop = data.properties[name];
            if (!prop) { unsupported(1); continue; }
            const value = type === -1 ? readText(p + 2) : type === 3
                ? new Vec3(frame[p + 2], frame[p + 3], frame[p + 4])
                : prop.type === 'bool' ? Boolean(frame[p + 2]) : frame[p + 2];
            if ((prop.type === 'color') !== (type === 3) ||
                prop.type !== 'combo' && typeof value !== typeof prop.value) {
                unsupported(1);
                continue;
            }
            if (type === 3 ? prop.value.equals(value) : prop.value === value) continue;
            prop.value = value;
            changes[name] = true;
            changed = true;
        }
        if (!started) {
            started = true;
            for (const slot of scripts) invoke(slot, 'init', null, true);
            for (const {slot, callback} of loads)
                if (callback && !graph.pending.has(slot.layerObject)) invoke(slot, callback);
            loads.length = 0;
            for (const slot of scripts) invoke(slot, 'applyUserProperties', { ...userProperties });
        } else {
            if (changed) {
                const keys = Object.keys(changes);
                for (const slot of scripts) invoke(slot, 'applyUserProperties',
                    Object.fromEntries(keys.map(key => [key, userProperties[key]])));
            }
            if (oldWidth !== frame[6] || oldHeight !== frame[7])
                for (const slot of scripts) invoke(slot, 'resizeScreen', engine.screenResolution);
        }
        let code = (readText(1015) || data.language || 'en-us').toLowerCase();
        if (['zh-cn','zh-sg','zh-hans'].includes(code)) code = 'zh-chs';
        if (['zh-tw','zh-hk','zh-mo','zh-hant'].includes(code)) code = 'zh-cht';
        if (language !== code) {
            language = code;
            for (const slot of scripts) invoke(slot, 'applyGeneralSettings', { language });
        }
    }
    function properties(settings) {
        const result = {};
        let count = 0;
        function add(config, convert) {
            if (++count > 128 || typeof config.name !== 'string') throw new RangeError('Property limit.');
            const item = Object.hasOwn(settings, config.name) ? settings[config.name] : undefined;
            const binding = item?.user;
            if (convert === Boolean && typeof binding?.name === 'string' && typeof binding.condition === 'string' &&
                Object.hasOwn(data.properties, binding.name) && data.properties[binding.name].type === 'combo') {
                Object.defineProperty(result, config.name, { enumerable: true,
                    get() { return userProperties[binding.name] === binding.condition; } });
            } else if (typeof binding === 'string' && Object.hasOwn(userProperties, binding)) {
                Object.defineProperty(result, config.name, { enumerable: true,
                    get() { return convert(userProperties[binding]); } });
            } else {
                Object.defineProperty(result, config.name, { enumerable: true, writable: true,
                    value: convert(item?.value ?? item ?? config.value) });
            }
            return builder;
        }
        const builder = Object.freeze({
            addCheckbox(config) { return add(config, Boolean); },
            addSlider(config) { return add(config, Number); },
            addColor(config) { return add(config, v => new Vec3(v)); },
            addText(config) { return add(config, String); },
            addCombo(config) { return add(config, v => v); },
            finish() { return result; }
        });
        return builder;
    }
    function schedule(callback, delay, repeat) {
        if (!started || !current || typeof callback !== 'function') throw new TypeError('Timer outside an event.');
        if (current.destroyed) return noop;
        if (timers.size >= 256) throw new RangeError('Timer limit.');
        if (!finite(delay) || (repeat && delay <= 0)) return null;
        const timer = { callback, slot: current, delay: Math.max(0, delay), due: elapsed + Math.max(0, delay), repeat };
        timers.add(timer);
        return () => timers.delete(timer);
    }
    function updateAudio(buffers) {
        const n = buffers.average.length, stride = 64 / n;
        for (let i = 0; i < n; ++i) {
            let a = 0, l = 0, r = 0;
            for (let k = 0; k < stride; ++k) {
                const j = i * stride + k;
                a = Math.max(a, frame[800 + j]);
                l = Math.max(l, frame[864 + j]);
                r = Math.max(r, frame[928 + j]);
            }
            buffers.average[i] = a;
            buffers.left[i] = l;
            buffers.right[i] = r;
        }
    }
    function audioBuffers(n) {
        return Object.freeze({
            left: new Float32Array(n), right: new Float32Array(n), average: new Float32Array(n)
        });
    }
    // Typed arrays are writable even when their containing object is frozen.
    // Downsample once, then refresh independent views before any callback runs.
    function copyAudio(target, source) {
        // Don't call methods on arrays exposed to a module.
        for (let i = 0; i < source.average.length; i++) {
            target.left[i] = source.left[i];
            target.right[i] = source.right[i];
            target.average[i] = source.average[i];
        }
    }
    function isObjectValid(object) {
        if (object === thisScene || object === general) return true;
        if (!object || typeof object !== 'object') return false;
        const parent = owners.get(object);
        return layers.includes(parent === undefined ? object : typeof parent === 'number' ? originals[parent] : parent);
    }
    const tweens = createTweens(Vector, () => ({slot: started ? current : null, now: elapsed}), invoke,
        isObjectValid, object => owners.has(object) || removed.has(object) || graph.owns(object));
    function portrait() {
        if (!started) throw new TypeError('Resolution unavailable during module loading.');
        return frame[7] > frame[6];
    }
    const engine = Object.freeze({
        on(event, fn) {
            if (event !== 'load') throw new TypeError('Unsupported engine event.');
            if (current?.loadingClone) return subscribe(current.loads ??= [], fn);
            if (started) throw new TypeError('Unsupported engine event.');
            return subscribe(loads, fn);
        },
        get runtime() { return frame[0]; },
        get frametime() { return frame[1]; },
        get timeOfDay() { return frame[3]; },
        get canvasSize() { return new Vec2(frame[4], frame[5]); },
        get screenResolution() { return new Vec2(frame[6], frame[7]); },
        isDesktopDevice() { return true; },
        isMobileDevice() { return false; },
        isWallpaper() { return true; },
        isPortrait: portrait,
        isLandscape() { return !portrait(); },
        isObjectValid,
        animate: tweens.animate,
        openUserShortcut() { unsupported(); return false; },
        isScreensaver() { return false; },
        isRunningInEditor() { return false; },
        userProperties,
        AUDIO_RESOLUTION_16: 16, AUDIO_RESOLUTION_32: 32, AUDIO_RESOLUTION_64: 64,
        registerAudioBuffers(n = 16) {
            // Only reuse a buffer already registered by this module at startup.
            const reuse = current?.loadingClone && bindings[current.index].audio?.has(n);
            if (!current || started && !reuse || ![16, 32, 64].includes(n)) throw new RangeError('Audio registration.');
            current.requests |= 8;
            if (!audio.has(n)) {
                const buffers = audioBuffers(n);
                updateAudio(buffers);
                audio.set(n, buffers);
            }
            const views = current.audio ??= new Map();
            if (!views.has(n)) {
                const buffers = audioBuffers(n);
                copyAudio(buffers, audio.get(n));
                views.set(n, buffers);
            }
            return views.get(n);
        },
        setTimeout(fn, ms = 0) { return schedule(fn, ms, false); },
        setInterval(fn, ms) { return schedule(fn, ms, true); },
        registerAsset(path) {
            if (started) throw new TypeError('Registration after startup.');
            return graph.registerAsset(path);
        }
    });
    const input = Object.freeze({
        get cursorScreenPosition() {
            if (current) current.requests |= 16;
            return new Vec2(frame[992], frame[993]);
        },
        get cursorWorldPosition() {
            if (current) current.requests |= 16;
            return new Vec3(frame[8], frame[9], 0);
        },
        get cursorLeftDown() {
            if (current) current.requests |= 4 | 16;
            if ((frame[19] & 4) && frame[11] < 0) unsupported(4);
            return frame[11] > 0;
        }
    });
    const NativeDate = Date;
    class SceneDate extends NativeDate {
        constructor(...args) { super(...(args.length ? args : [frame[2]])); }
        static now() { return frame[2]; }
    }
    const noop = () => {};
    const storage = createStorage(persistentStorage, () => frameReady, unsupported);
    const localStorage = storage.api;
    const globals = {
        engine, input, thisScene, Vec2, Vec3, Vec4, Mat3, Mat4, localStorage, Date: SceneDate, IScene: graph.IScene,
        IEngineAnimationOptions: tweens.options,
        IMaterial: Object.freeze({
            BLEND_NORMAL: 'normal', BLEND_TRANSLUCENT: 'translucent', BLEND_ADDITIVE: 'additive',
            BLEND_ALPHA_TO_COVERAGE: 'alphatocoverage', BLEND_SCREEN: 'screen', BLEND_MULTIPLY: 'multiply',
            BLEND_SUBTRACTIVE: 'subtractive', BLEND_EXCLUSION: 'exclusion', BLEND_LIGHTEN: 'lighten',
            BLEND_DARKEN: 'darken', BLEND_MODULATE_2X: 'modulate2x', BLEND_NEGATIVE_TINT: 'negativetint',
            BLEND_INVERSE_MULTIPLY: 'inversemultiply', BLEND_MODULATED_ADDITIVE: 'modulatedadditive',
            COLOR_WRITE_ENABLED: 'enabled', COLOR_WRITE_DISABLED: 'disabled', DEPTH_TEST_ENABLED: 'enabled',
            DEPTH_TEST_DISABLED: 'disabled', DEPTH_WRITE_ENABLED: 'enabled', DEPTH_WRITE_DISABLED: 'disabled',
            CULL_NORMAL: 'normal', CULL_NO_CULL: 'nocull'
        }),
        ICamera: cameras.ICamera, CameraEvent: cameras.CameraEvent,
        IImageLayer: Object.freeze({
            ALIGN_CENTER: 'center', ALIGN_TOP: 'top', ALIGN_TOP_RIGHT: 'topright',
            ALIGN_RIGHT: 'right', ALIGN_BOTTOM_RIGHT: 'bottomright', ALIGN_BOTTOM: 'bottom',
            ALIGN_BOTTOM_LEFT: 'bottomleft', ALIGN_LEFT: 'left', ALIGN_TOP_LEFT: 'topleft'
        }),
        ITextLayer: Object.freeze({
            DEPTH_TEST_DISABLED: 'disabled', DEPTH_TEST_ENABLED: 'enabled',
            HORIZONTAL_ALIGN_LEFT: 'left', HORIZONTAL_ALIGN_CENTER: 'center', HORIZONTAL_ALIGN_RIGHT: 'right',
            VERTICAL_ALIGN_CENTER: 'center', VERTICAL_ALIGN_TOP: 'top', VERTICAL_ALIGN_BOTTOM: 'bottom',
            ...anchorConstants
        }),
        ILightLayer: Object.freeze({ TYPE_POINT: 'lpoint', TYPE_SPOT: 'lspot', TYPE_TUBE: 'ltube', TYPE_DIRECTIONAL: 'ldirectional' }),
        ISoundLayer,
        AnimationEvent: Object.freeze({ LIFECYCLE_ENTER: 'enter', LIFECYCLE_EXIT: 'exit' }),
        MediaPlaybackEvent: Object.freeze({ PLAYBACK_STOPPED: 0, PLAYBACK_PLAYING: 1, PLAYBACK_PAUSED: 2 })
    };
    let shared = {};
    Object.defineProperty(globalThis, 'shared', {
        get() { return shared; },
        set(value) {
            if (!value || typeof value !== 'object') throw new TypeError('Expected shared object.');
            shared = value;
        }
    });
    // Scripts commonly mute console.log. Keep their replacements module-local
    // and never forward strings, errors or object getters to the outer process.
    const silent = Object.freeze({ log: noop, error: noop, warn: noop });
    Object.defineProperty(globalThis, 'console', {
        get() { return current ? current.logger ??= { ...silent } : silent; }
    });
    for (const key of ['eval', 'Function', 'SharedArrayBuffer', 'Atomics', 'WeakRef', 'FinalizationRegistry'])
        delete globalThis[key];
    for (const [key, value] of Object.entries(globals))
        Object.defineProperty(globalThis, key, { value, writable: false, configurable: false });
    for (const type of [Object, Array, Number, String, Vector, Vec2, Vec3, Vec4, Mat3, Mat4, SceneDate, NativeDate,
        WeakMap, WeakSet,
        Map, Set, Float32Array, Float64Array, Object.getPrototypeOf(noop).constructor]) {
        Object.freeze(type.prototype);
        Object.freeze(type);
    }
    Object.freeze(Math);
    Object.freeze(globalThis);

    function prepare(index) {
        const slot = bindings[index];
        current = slot;
        return scopeFor(slot);
    }
    function scopeFor(slot) {
        return Object.freeze({ thisLayer: slot.layerObject, thisObject: slot.owner, thisProperty: slot.key,
            createScriptProperties: () => properties(slot.options ?? {}) });
    }
    function install(index, module, error) {
        const slot = bindings[index];
        current = null;
        if (!module) { fail(slot, 1, error); return; }
        if (slot.cloneFactory) {
            slot.instantiate = module.default;
            module = instantiate(slot, slot.instantiate);
            if (!module) return;
        }
        slot.module = module;
        if (removed.has(slot.layerObject) || removed.has(slot.owner)) {
            destroySlot(slot);
            return;
        }
        registerModule(slot, module);
    }
    function registerModule(slot, module) {
        if (typeof module.animationEvent === 'function' && slot.layerObject) {
            let listeners = eventListeners.get(slot.layerObject);
            if (!listeners) eventListeners.set(slot.layerObject, listeners = []);
            listeners.push(slot);
        }
        // Camera selection and path events belong to that camera only.
        // An image may export the same library callback without subscribing.
        if (typeof module.cameraEvent === 'function' && cameras.has?.(slot.layerObject)) {
            let listeners = cameraListeners.get(slot.layerObject);
            if (!listeners) cameraListeners.set(slot.layerObject, listeners = []);
            listeners.push(slot);
        }
        requestMedia(slot, module);
        slot.buttons = typeof module.cursorDown === 'function' || typeof module.cursorUp === 'function' ||
            typeof module.cursorClick === 'function';
        slot.pointer = slot.buttons || typeof module.cursorMove === 'function' ||
            typeof module.cursorEnter === 'function' || typeof module.cursorLeave === 'function';
        if (slot.pointer) {
            slot.requests |= slot.buttons ? 4 | 16 : 16;
            if (slot.layerObject) pointerLayers.get(slot.layerObject).handlers.push(slot);
        }
        status(slot, 1);
        scripts.push(slot);
    }
    function requestMedia(slot, module) {
        if (typeof module.mediaPropertiesChanged === 'function') slot.requests |= 1 | 32;
        if (typeof module.mediaThumbnailChanged === 'function') slot.requests |= 1 | 2;
        if (typeof module.mediaStatusChanged === 'function' || typeof module.mediaPropertiesChanged === 'function' ||
            typeof module.mediaPlaybackChanged === 'function' || typeof module.mediaTimelineChanged === 'function')
            slot.requests |= 1;
    }
    // Only factories compiled once by the native loader can create material
    // modules. No dynamic source or host bookkeeping enters their scope.
    function instantiate(slot, factory) {
        const previous = current;
        current = slot;
        slot.loadingClone = !!slot.clone;
        try { return factory(scopeFor(slot)); }
        catch (error) { fail(slot, 1, error); return null; }
        finally {
            slot.loadingClone = false;
            current = previous;
        }
    }
    function invoke(slot, event, arg, write = false, continuation = false) {
        if (event !== 'destroy' && (slot.failed && !continuation || slot.destroyed ||
            continuation && graph.pending.has(slot.layerObject))) return;
        const previous = current;
        current = slot;
        try {
            const fn = typeof event === 'string' ? slot.module[event] : event;
            if (typeof fn !== 'function') return;
            status(slot, event === 'init' ? 2 : event === 'update' ? 4 : event === 'applyUserProperties' ? 8 : 16);
            const key = event === 'init' || event === 'update' ? slot.callbackKey ?? slot.key : slot.key;
            const value = event === 'animationEvent' || event === 'cameraEvent' ? fn(arg, slot.owner[key]) :
                fn(write ? slot.owner[key] : arg);
            if (write && !slot.destroyed && value !== undefined) {
                if (slot.callbackKey && typeof value === 'boolean') slot.owner[slot.key] = value;
                else slot.owner[key] = value;
            }
        } catch (error) { fail(slot, 3, error); }
        finally { current = previous; }
    }
    let oldX, oldY, oldWidth, oldHeight, pressed = false, lastMedia, mediaEnabled;
    function acceptsPointer(slot) {
        const layer = slot.layerObject;
        return !slot.failed && !slot.destroyed && !graph.pending.has(layer) &&
            layer.solid && pointerEpoch.get(layer) === slot.pointerEpoch;
    }
    // Freeze the hit stack before callbacks can reorder or destroy layers.
    // Click propagation is independent of hover and captured drag releases.
    let pointerFrame = 0;
    function dispatchPointer() {
        pointerFrame++;
        if (frame[19] & 16) {
            for (let i = frame.length - 3 * firstText; i < frame.length && frame[i]; i += 3) {
                const target = pointerLayers.get(graph.instance(Math.abs(frame[i])));
                if (!target?.dynamic) continue;
                target.offsets[0] = i;
                target.frame = pointerFrame;
            }
        }
        // Only button edges need the full draw order. Leave ordinary hover,
        // motion and cancellation in their original script order.
        if ((frame[19] & 20) !== 20 || frame[11] < 0 || (frame[11] > 0) === pressed) {
            for (const slot of scripts) pointer(slot, false);
            return;
        }
        let blocked = false, count = 0;
        for (let i = layers.length - 1; i >= 0; --i) {
            const layer = layers[i], target = pointerLayers.get(layer);
            if (!target) continue;
            pointerOrder[count++] = target;
            target.over = false;
            if (blocked || !layer.solid || !layer.visible || graph.pending.has(layer) ||
                target.dynamic && target.frame !== pointerFrame) continue;
            for (const offset of target.offsets) {
                if (frame[offset] <= 0) continue;
                target.over = true;
                blocked = layer.disablepropagation;
                break;
            }
        }
        for (let i = 0; i < count; ++i) {
            const target = pointerOrder[i];
            for (const slot of target.handlers) pointer(slot, target.over);
            pointerOrder[i] = null;
        }
    }
    function pointer(slot, buttonHit) {
        const layer = slot.layerObject;
        if (!slot.pointer || !layer || slot.failed || slot.destroyed || graph.pending.has(layer)) return;
        if (!(frame[19] & 16)) {
            slot.down = slot.over = false;
            return;
        }
        const epoch = pointerEpoch.get(layer);
        if (epoch !== slot.pointerEpoch || !layer.solid) slot.down = false;
        slot.pointerEpoch = epoch;
        const target = slot.clone ? pointerLayers.get(layer) : null;
        const i = target ? target.frame === pointerFrame ? target.offsets[0] : -1 : 2048 + 3 * slot.index;
        const over = layer.solid && layer.visible && i >= 0 && frame[i] > 0;
        if (!over && !slot.over && !slot.down) return;
        const uv = i < 0 ? new Vec2() : new Vec2(frame[i + 1], frame[i + 2]);
        const event = { worldPosition: input.cursorWorldPosition, uv,
            localPosition: new Vec3(uv.multiply(layer.size ?? 0)) };
        if (over !== !!slot.over) invoke(slot, over ? 'cursorEnter' : 'cursorLeave', event);
        slot.over = over;
        if (!acceptsPointer(slot)) return;
        // An adapted drag controller may still hold its own stale dragging
        // flag after a revoked press. Require a fresh authorized capture.
        const dragging = slot.down && frame[11] > 0 && frame[10];
        if ((dragging || over && !slot.callbackKey) && (oldX !== frame[8] || oldY !== frame[9]))
            invoke(slot, 'cursorMove', event);
        if (!slot.buttons || !acceptsPointer(slot)) return;
        const hit = over && buttonHit;
        if (frame[11] < 0) {
            slot.down = false;
            if (frame[19] & 4) unsupported(4);
        } else if (hit && frame[11] && !pressed) {
            slot.down = true;
            invoke(slot, 'cursorDown', event);
        } else if (!frame[11] && pressed && (hit || slot.down)) {
            const clicked = hit && slot.down;
            slot.down = false;
            invoke(slot, 'cursorUp', event);
            if (clicked && acceptsPointer(slot)) invoke(slot, 'cursorClick', event);
        }
    }
    function dispatchClicks() {
        const count = clicks.length;
        for (let i = 0; i < count; ++i) {
            const entry = clicks[i], {layer, slot, index, callback} = entry;
            if (!callback || slot.failed || slot.destroyed || graph.pending.has(slot.layerObject) ||
                graph.pending.has(layer)) continue;
            const epoch = pointerEpoch.get(layer), offset = 2048 + 3 * index;
            if (frame[1032] || epoch !== entry.epoch || frame[11] < 0) entry.down = false;
            entry.epoch = epoch;
            if ((frame[19] & 20) !== 20 || !layer.solid || !layer.visible) {
                entry.down = false;
                continue;
            }
            const over = pointerLayers.get(layer).over && frame[offset] > 0;
            if (frame[11] > 0 && !pressed) entry.down = over;
            if (!frame[11] && pressed && entry.down) {
                entry.down = false;
                if (!over) continue;
                const uv = new Vec2(frame[offset + 1], frame[offset + 2]);
                invoke(slot, callback, { worldPosition: input.cursorWorldPosition, uv,
                    localPosition: new Vec3(uv.multiply(layer.size ?? 0)) });
            }
        }
    }
    function pruneClicks() {
        let retained = 0;
        for (const entry of clicks)
            if (entry.callback && !entry.slot.failed && !entry.slot.destroyed && !removed.has(entry.layer))
                clicks[retained++] = entry;
        clicks.length = retained;
        if (retained) output[5] |= 4 | 16;
    }
    function media() {
        if (!(frame[19] & 1)) {
            lastMedia = mediaEnabled = undefined;
            return;
        }
        const changed = mediaEnabled !== !!frame[12];
        mediaEnabled = !!frame[12];
        for (const slot of scripts) {
            if (changed || slot.initialMedia) invoke(slot, 'mediaStatusChanged', { enabled: mediaEnabled });
            if (!mediaEnabled) slot.initialMedia = false;
        }
        if (!frame[12]) {
            lastMedia = undefined;
            if (scripts.some(s => !s.destroyed && !s.failed && (s.requests & 1))) unsupported(8);
            return;
        }
        const state = frame[13], position = frame[14], duration = frame[15], revision = frame[16];
        const title = readText(20), artist = readText(276), albumTitle = readText(532);
        const previous = lastMedia;
        lastMedia = { state, position, duration, revision, title, artist, albumTitle };
        for (const slot of scripts) {
            if (!(slot.requests & 1)) continue;
            deliverMedia(slot, lastMedia, slot.initialMedia ? undefined : previous);
            slot.initialMedia = false;
        }
    }
    function deliverMedia(slot, { state, position, duration, revision, title, artist, albumTitle }, previous) {
        if (slot.destroyed || slot.failed) return;
        if (previous?.title !== title || previous.artist !== artist || previous.albumTitle !== albumTitle)
            invoke(slot, 'mediaPropertiesChanged', { title, artist, albumTitle,
                subTitle: '', contentType: '', albumArtist: '', genres: '' });
        if (previous?.state !== state) invoke(slot, 'mediaPlaybackChanged', { state });
        if (previous?.position !== position || previous.duration !== duration)
            invoke(slot, 'mediaTimelineChanged', { position, duration });
        if (!slot.destroyed && slot.module.mediaThumbnailChanged && previous?.revision !== revision) {
            const hasThumbnail = !!frame[17];
            const color = i => hasThumbnail ? new Vec3(frame[i], frame[i + 1], frame[i + 2]) : new Vec3();
            if (revision && !hasThumbnail) unsupported(16);
            invoke(slot, 'mediaThumbnailChanged', {
                hasThumbnail, primaryColor: color(1000), secondaryColor: color(1003),
                tertiaryColor: color(1006), textColor: color(1009), highContrastColor: color(1012)
            });
        }
    }
    function exportValue(slot) {
        const offset = 8 + 6 * slot.index;
        output[offset] = 0;
        if (slot.localPose) {
            if (!slot.poseWritten) return;
            slot.poseWritten = false;
        }
        // A failed visibility callback cannot invalidate another module's
        // play/seek/rate/blend changes on the same clip.
        if (slot.failed && !(slot.clip !== undefined && slot.sample)) return;
        try {
            const value = slot.sample ? slot.sample() : slot.owner[slot.key];
            const n = slot.width;
            if (n < 0) {
                if (!writeText(slot.textIndex, value)) { status(slot, 512); unsupported(32); return; }
                output.fill(0, offset + 2, offset + 6);
                output[offset + 1] = -value.length - 1;
            } else {
                output[offset + 1] = Math.max(1, n);
                for (let i = 0; i < Math.max(1, n); ++i) {
                    const number = n <= 1 ? Number(value) : value[axes[i]];
                    if (!finite(number) || Math.abs(number) > 1e15) { fail(slot, 4); return; }
                    output[offset + 2 + i] = number;
                }
            }
            output[offset] = 1;
        } catch { fail(slot, 4); }
    }
    function tick() {
        frameReady = true;
        eventBudget = 256;
        for (const sampleLocal of localTimelines) sampleLocal();
        for (const advance of sounds.values()) advance(frame[1]);
        elapsed += frame[1] * 1000;
        for (const buffers of audio.values()) updateAudio(buffers);
        for (const slot of scripts)
            if (slot.audio && !slot.failed && !slot.destroyed)
                for (const [n, buffers] of slot.audio) copyAudio(buffers, audio.get(n));
        tweens.advance(elapsed);
        settings();
        activateClones();
        oldWidth = frame[6];
        oldHeight = frame[7];
        for (const timer of Array.from(timers)) {
            if (!timers.has(timer) || timer.due > elapsed) continue;
            if (timer.repeat && !timer.slot.failed) timer.due = elapsed + timer.delay;
            else timers.delete(timer);
            invoke(timer.slot, timer.callback);
        }
        media();
        // Suspension may stop frames before the previous press can be canceled.
        // Drop its capture before processing any new edges on reauthorization.
        if (frame[1032]) {
            pressed = false;
            for (const slot of scripts) slot.down = false;
        }
        dispatchPointer();
        if (clicks.length) dispatchClicks();
        oldX = frame[8];
        oldY = frame[9];
        pressed = frame[11] > 0;
        activateClones(true);
        for (const slot of scripts) invoke(slot, 'update', null, true);
        activateClones(true, true);
        for (const video of videos.values()) video.advance(frame[1]);
        // An ended callback may create its successor. Its clock begins at
        // the transition, so it must not consume this same interval twice.
        const count = animations.length;
        for (let i = 0; i < count; ++i) animations[i].advance(frame[1]);
        cameras.update?.(frame[1], emitCameraEvent);
        activateClones(true);
        createdClips = 0;
        // Deleted layers, failed bindings and shorter values must not leave
        // old media metadata or property input in the next snapshot.
        characters.fill(0);
        graph.publish(writeText);
        if (retiredClips) {
            for (let i = animations.length - 1; i >= 0; --i)
                if (removed.has(animations[i].handle)) animations.splice(i, 1);
            retiredClips = false;
        }
        for (const slot of bindings) exportValue(slot);
        output[5] = 0;
        if (clicks.length) pruneClicks();
        for (const slot of scripts)
            if (!slot.failed && !slot.destroyed) output[5] |= slot.requests;
    }
    function close() {
        for (const slot of scripts) destroySlot(slot);
        for (const slot of waiting)
            if (slot.module) destroySlot(slot);
        timers.clear();
        clicks.length = 0;
    }
    return [prepare, install, tick, close, storage.restore, storage.drain];
})
