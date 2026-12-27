// Runs only inside the scene's existing isolated interpreter. Paths expose
// timing metadata. The renderer retains all transforms and samples the selected
// key interval from its own immutable copy.
(function (config, layers, general, api, Vec3, field, worldMatrix, unsupported) {
    'use strict';
    const ICamera = Object.freeze({ QUEUE_RANDOM: 'random', QUEUE_SEQUENTIAL: 'sequential' });
    const CameraEvent = Object.freeze({
        TYPE_CAMERA_ACTIVATED: 'cameraactivated', TYPE_CAMERA_DEACTIVATED: 'cameradeactivated',
        TYPE_PATH_STARTED: 'pathstarted', TYPE_PATH_COMPLETED: 'pathcompleted',
        TYPE_ALL_PATHS_COMPLETED: 'allpathscompleted'
    });
    if (!config) return { ICamera, CameraEvent };
    const clamp = (n, min, max) => Math.max(min, Math.min(max, n));
    const angle = v => clamp(v, .1, 179.9);
    const zoom = v => clamp(v, .01, 100);
    let rootWritten = false, zoomWritten = false;
    const bounded = { fov: angle, zoom, perspectiveoverridefov: angle,
        nearz: v => clamp(v, .00001, 1e8), farz: v => clamp(v, .001, 1e8) };
    for (const [key, normalize] of Object.entries(bounded)) {
        field(general, key, 1, config[key], v => {
            if (key === 'zoom') zoomWritten = true;
            return normalize(v);
        });
        Object.defineProperty(api, key, Object.getOwnPropertyDescriptor(general, key));
    }
    zoomWritten = false;
    const rest = {};
    for (const name of ['eye', 'center', 'up']) field(rest, name, 3, config[name]);
    let selected = null, active = null;
    const states = new Map(), queue = [];
    function event(camera, type, path) {
        if (queue.length >= 128) { unsupported(2); return; }
        const value = path ? { type, path: path.handle.name, pathid: path.handle.id } : { type };
        queue.push({ camera, value: Object.freeze(value) });
    }
    function available(camera) {
        if (!camera || !states.has(camera) || !layers.includes(camera)) return false;
        for (let i = 0; camera && i < 32; ++i) {
            if (!camera.visible) return false;
            camera = camera.getParent();
        }
        return !camera;
    }
    function choose() {
        if (selected && !available(selected)) selected = null;
        if (selected) return selected;
        for (let i = layers.length - 1; i >= 0; --i)
            if (states.has(layers[i]) && available(layers[i])) return layers[i];
        return null;
    }
    function activate() {
        const camera = choose();
        if (active === camera) return;
        if (active) event(active, CameraEvent.TYPE_CAMERA_DEACTIVATED);
        active = camera;
        if (active) event(active, CameraEvent.TYPE_CAMERA_ACTIVATED);
    }
    Object.assign(api, {
        getActiveCamera: choose,
        setActiveCamera(value) {
            const camera = typeof value === 'string' ? layers.find(l => states.has(l) && l.name === value) : value;
            if (camera !== null && !available(camera)) return false;
            selected = camera;
            activate();
            return true;
        },
        getCameraTransforms() { return { ...rest, zoom: general.zoom }; },
        setCameraTransforms(value) {
            if (!value || typeof value !== 'object') return false;
            for (const name of ['eye', 'center', 'up']) if (value[name] !== undefined) {
                rest[name] = value[name];
                rootWritten = true;
            }
            if (value.zoom !== undefined) general.zoom = value.zoom;
            return true;
        }
    });

    function bind(def, index) {
        const camera = layers[def.index];
        field(camera, 'fov', 1, def.fov, angle);
        field(camera, 'zoom', 1, def.zoom, zoom);
        field(camera, 'queuemode', -1, def.random ? 'random' : 'sequential',
            v => v === 'random' ? 'random' : 'sequential');
        field(camera, 'repeatsequence', 0, def.repeat);
        field(camera, 'disableaftercompletion', 0, def.disable);
        field(camera, 'backgroundplay', 0, def.background);
        let current = null, queued = null, finished = false;
        const paths = def.paths.map((source, i) => {
            const p = { index: i, mode: source.mode, seconds: 0, running: false, direction: 1, used: false };
            const { id, fps, duration } = source;
            const handle = { id, fps, duration, frameCount: duration * fps,
                play() { if (current === p && !finished) p.running = true; else start(p, false); },
                pause() { p.running = false; },
                stop() { p.seconds = 0; p.direction = 1; p.running = false; },
                reset() { p.seconds = 0; p.direction = 1; },
                restart() { start(p, true); },
                isPlaying() { return current === p && p.running && !finished && (active === camera || camera.backgroundplay); },
                getFrame() { return p.seconds * fps; },
                setFrame(frame) { if (Number.isFinite(frame)) p.seconds = clamp(frame / fps, 0, duration); }
            };
            field(handle, 'name', -1, source.name);
            field(handle, 'visible', 0, source.visible);
            field(handle, 'rate', 1, 1, v => clamp(v, -100, 100));
            p.handle = Object.freeze(handle);
            return p;
        });
        function find(value) {
            if (Number.isInteger(value)) return paths[value];
            return paths.find(p => p.handle === value || p.handle.name === value);
        }
        function start(p, restart) {
            if (!p || !p.handle.visible) return false;
            if (current) current.running = false;
            current = p;
            finished = false;
            p.running = true;
            p.used = true;
            if (restart) p.handle.reset();
            event(camera, CameraEvent.TYPE_PATH_STARTED, p);
            return true;
        }
        function next() {
            if (queued) {
                const chosen = queued;
                queued = null;
                if (start(chosen, true)) return;
            }
            let options = paths.filter(p => p.handle.visible && !p.used);
            if (!options.length && camera.repeatsequence) {
                for (const p of paths) p.used = false;
                options = paths.filter(p => p.handle.visible);
            }
            if (options.length) {
                const i = camera.queuemode === 'random' ? Math.floor(Math.random() * options.length) : 0;
                const path = options[i];
                start(path, true);
                if (def.paths[path.index].paused) path.handle.pause();
            } else if (current && !finished) {
                current.running = false;
                finished = true;
                event(camera, CameraEvent.TYPE_ALL_PATHS_COMPLETED);
                if (camera.disableaftercompletion && !camera.repeatsequence) camera.visible = false;
            }
        }
        function skip() {
            if (finished) return;
            if (current) {
                current.running = false;
                event(camera, CameraEvent.TYPE_PATH_COMPLETED, current);
            }
            next();
        }
        Object.assign(camera, {
            getPathCount() { return paths.length; },
            getPath(value) { return find(value)?.handle ?? null; },
            getCurrentPath() { return current?.handle ?? null; },
            playPath(value) { return start(find(value), true); },
            queuePath(value) {
                const p = find(value);
                if (finished || !p?.handle.visible) return false;
                queued = p;
                return true;
            },
            skipPath: skip,
            restartSequence() {
                for (const p of paths) { p.handle.stop(); p.used = false; }
                current = queued = null;
                finished = false;
                next();
            },
            isSequenceFinished() { return finished; }
        });
        function advance(dt) {
            if (!paths.length || finished || !available(camera) || (!camera.backgroundplay && camera !== active)) return;
            if (!current) next();
            if (current && !current.handle.visible) skip();
            // Carry a fractional frame across cuts. Bound event work even for
            // extremely short paths, fast playback, and long suspended frames.
            for (let i = 0; dt > 0 && i < 64; i++) {
                if (!current?.running || finished) return;
                const p = current, speed = p.direction * p.handle.rate;
                if (!speed) return;
                const limit = speed > 0 ? p.handle.duration : 0;
                const remaining = (limit - p.seconds) / speed;
                if (remaining > dt) { p.seconds += dt * speed; return; }
                p.seconds = limit;
                dt -= remaining;
                if (queued || p.mode === 'single') skip();
                else if (p.mode === 'mirror') p.direction *= -1;
                else p.seconds = speed > 0 ? 0 : p.handle.duration;
            }
            if (dt > 0) unsupported(2);
        }
        states.set(camera, { index, advance, path: () => current });
    }
    config.layers.forEach(bind);
    const values = [];
    function update(dt, emit) {
        activate();
        for (const state of states.values()) state.advance(dt);
        activate();
        // Each callback may change the camera or restart a path.
        for (let i = 0; i < Math.min(128, queue.length); ++i) {
            emit(queue[i].camera, queue[i].value);
            activate();
        }
        queue.length = 0;
        const state = states.get(active);
        const p = state?.path();
        if (state) {
            const m = worldMatrix(active);
            values[0] = m.translation();
            values[1] = m.transformPoint(new Vec3(0, 0, -1));
            values[2] = m.transformDirection(new Vec3(0, 1, 0));
        } else {
            values[0] = rest.eye;
            values[1] = rest.center;
            values[2] = rest.up;
        }
        values[3] = new Vec3(active?.fov ?? general.fov, general.nearz, general.farz);
        values[4] = new Vec3(active?.zoom ?? general.zoom, general.perspectiveoverridefov,
            (rootWritten ? 1 : 0) | (zoomWritten ? 2 : 0));
        values[5] = new Vec3(state?.index ?? -1, p?.index ?? -1, p?.seconds ?? 0);
    }
    return { ICamera, CameraEvent, update, sample: channel => values[channel], has: l => states.has(l) };
})
