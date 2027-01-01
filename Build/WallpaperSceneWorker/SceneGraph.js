// Runtime scene order is independent of the immutable source array. Every live
// replacement refers to one pre-admitted template. No script can ask for an IO.
(function (data, layers, output, field, current, unsupported, destroy, particlePlayback, particleInstance, worldMatrix,
    videoTexture, textAnchor, bindClone, publishClone, normalizeSolid) {
    'use strict';
    const originals = layers.slice();
    const indices = new Map(originals.map((object, i) => [object, i]));
    const dynamic = new Map(), pending = new Set(), configs = new WeakMap();
    const templates = data.templates ?? [], assets = new Map();
    const limit = data.limit ?? 0;
    const byId = new Map();
    originals.forEach((layer, i) => {
        const id = data.layers[i].id;
        if (id != null && !byId.has(id)) byId.set(id, layer);
    });
    function children(parent) {
        if (!indices.has(parent) || pending.has(parent) || !layers.includes(parent)) return [];
        const id = data.layers[indices.get(parent)].id;
        if (id == null) return [];
        return layers.filter(layer => (data.layers[indices.get(layer)] ?? dynamic.get(layer)?.prototype)?.parent === id);
    }
    const IScene = Object.freeze({ BEFORE: 'before', AFTER: 'after' });
    let nextId = -1, operations = 0;
    const reject = () => { unsupported(256); return null; };
    function resolve(arg) {
        if (typeof arg === 'object') return layers.includes(arg) ? arg : null;
        if (typeof arg === 'number') return layers[arg] ?? null;
        return layers.find(l => l.name === arg) ?? layers.find(l => String(l.id) === arg) ?? null;
    }
    function canMove(layer) {
        return dynamic.has(layer) || data.movable?.[indices.get(layer)];
    }
    function placement(index) {
        if (index === undefined) return layers.length;
        if (Number.isInteger(index)) return index < 0 ? layers.length : Math.min(index, layers.length);
        if (index !== IScene.BEFORE && index !== IScene.AFTER) return -1;
        const ref = layers.indexOf(current()?.layerObject);
        if (ref < 0) return -1;
        return ref + (index === IScene.AFTER ? 1 : 0);
    }
    function key(path) {
        return typeof path === 'string' ? path.replace(/\\/g, '/').toLowerCase() : '';
    }
    // A font selection is just a pre-admitted template index. No runtime
    // filename or font data crosses the worker boundary.
    const textStyles = new Map();
    templates.forEach((template, index) => {
        if (template.fontLayer == null) return;
        const name = key(data.layers[template.fontLayer].fields.font);
        if (name) textStyles.set(name, index);
    });
    function registerAsset(path) {
        const name = key(path);
        if (!name || !templates.some(t => key(t.key) === name)) return reject();
        if (!assets.has(name)) {
            const handle = Object.freeze({});
            configs.set(handle, { asset: name });
            assets.set(name, handle);
        }
        return assets.get(name);
    }
    function config(arg, live = false) {
        const layer = resolve(arg);
        if (!layer) return null;
        const original = data.layers[indices.get(layer)];
        const source = original ? original.fields : dynamic.get(layer).fields;
        const options = {};
        for (const [k, saved] of Object.entries(source)) {
            const v = live && Object.hasOwn(layer, k) ? layer[k] : saved;
            options[k] = Array.isArray(v) ? v.slice() : v?.copy?.() ?? v;
        }
        if (source.instanceoverride) options.instanceoverride = { ...source.instanceoverride };
        if (live) options.name = layer.name;
        else if (original) options.name = original.name;
        const prototype = original ?? dynamic.get(layer).prototype;
        if (prototype?.parent != null) options.parent = prototype.parent;
        if (prototype?.attachment) options.attachment = prototype.attachment;
        configs.set(options, original ? { source: original.id } : { template: dynamic.get(layer).template });
        return options;
    }
    function getTemplate(options) {
        const hint = configs.get(options);
        if (hint?.template != null) return hint.template;
        if (hint?.source != null) return templates.findIndex(t => t.source === hint.source);
        const asset = typeof options === 'string' ? options : options?.image ?? options?.particle;
        const path = hint?.asset ?? configs.get(asset)?.asset ?? key(asset);
        if (path) return templates.findIndex(t => key(t.key) === path);
        if (options === undefined || options?.color != null || options?.text != null) {
            const kind = options?.text != null ? 2 : 1;
            if (kind === 2 && options.font != null) {
                const name = options.font?.value ?? options.font;
                const style = typeof name === 'string' && name.length <= 256 ? textStyles.get(key(name)) : undefined;
                if (style !== undefined) return style;
                unsupported(32);
            }
            return templates.findIndex(t => t.source == null && t.kind === kind);
        }
        return -1;
    }
    let creationDepth = 0;
    function create(options, index, source) {
        if (dynamic.size >= limit || ++operations > 512 || creationDepth >= 8) return reject();
        const position = placement(index);
        if (position < 0) return reject();
        if (indices.has(options) || dynamic.has(options)) options = config(options);
        const template = getTemplate(options);
        if (template < 0) return reject();
        const def = templates[template];
        const parameters = typeof options === 'object' && options ? options : {};
        // Only the loader may fix a parent and joint. Keep local coordinates
        // on the wire even when a script queries a clone's world matrix.
        const prototype = data.layers[indices.get(byId.get(def.source))];
        const parent = prototype?.parent == null ? null : byId.get(prototype.parent);
        while (byId.has(nextId)) --nextId;
        if (parameters.effects || parameters.particle && def.kind !== 3 || parameters.sound || parameters.model ||
            parameters.parent !== prototype?.parent || parameters.attachment !== prototype?.attachment ||
            parent === undefined || parameters.script || nextId < -2147483647) return reject();
        const layer = {
            name: String(parameters.name ?? '').slice(0, 256),
            getParent() { return parent; },
            getChildren() { return []; },
            getTransformMatrix() { return worldMatrix(layer, undefined, false, prototype); },
            getEffect() { return null; },
            getEffectCount() { return 0; },
            getAnimation() { return null; }
        };
        Object.defineProperty(layer, 'id', { value: nextId-- });
        if (def.kind === 0 || def.kind === 1) {
            // Clones share the preloaded texture's video transport.
            layer.getVideoTexture = () => videoTexture(def.video);
            layer.getTextureAnimation = () => {
                if (def.animatedTexture) unsupported(2);
                return null;
            };
        }
        const values = {
            origin: [3, [0,0,0]], scale: [3, 1], angles: [3, 0], alpha: [1, 1],
            color: [3, 1], size: [2, [def.width, def.height]], parallaxDepth: [2, 1],
            alignment: [-1, 'center'], visible: [0, true], solid: [0, true],
            disablepropagation: [0, false], perspective: [0, false]
        };
        if (def.kind === 2) Object.assign(values, {
            text: [-1, ''], pointsize: [1, 32], anchor: [-1, 'none'], horizontalalign: [-1, 'center'], verticalalign: [-1, 'center'],
            limitwidth: [0, false], maxwidth: [1, 0], limitrows: [0, false], maxrows: [1, 16], limituseellipsis: [0, false]
        });
        const fields = { name: layer.name };
        if (def.kind === 2) {
            const font = def.fontLayer == null ? prototype?.fields.font : data.layers[def.fontLayer].fields.font;
            if (font != null) {
                Object.defineProperty(layer, 'font', { value: font, enumerable: true });
                fields.font = font;
            }
        }
        for (const [k, [width, fallback]] of Object.entries(values)) {
            const param = parameters[k];
            field(layer, k, width, param?.value ?? param ?? fallback, k === 'anchor' ? textAnchor.normalize :
                k === 'solid' ? normalizeSolid(layer) : undefined);
            fields[k] = layer[k];
        }
        // Reading the supplied options may itself have created layers.
        if (dynamic.size >= limit) return reject();
        if (def.kind === 3) {
            fields.instanceoverride = { ...(parameters.instanceoverride ?? parameters.instance ?? {}) };
            const color = particleInstance(layer, fields.instanceoverride);
            dynamic.set(layer, { template, fields, prototype, playback: particlePlayback(layer), color });
        } else dynamic.set(layer, { template, fields, prototype });
        byId.set(layer.id, layer);
        layers.splice(position, 0, layer);
        // Script init must observe the inserted index and the freshly copied
        // standard properties. A nested duplicate may itself insert siblings.
        if (def.kind === 0) {
            creationDepth++;
            try { dynamic.get(layer).slots = bindClone(layer, prototype, def, source); }
            finally { creationDepth--; }
        }
        return layer;
    }
    const api = {
        getLayerByID(id) {
            if (typeof id !== 'string' || id.length > 11) return null;
            const n = Number(id);
            if (!Number.isInteger(n) || String(n) !== id) return null;
            const layer = byId.get(n);
            return layer && layers.includes(layer) ? layer : null;
        },
        createLayer(options, index) { return create(options, index); },
        getInitialLayerConfig(arg) { return config(arg); },
        duplicateLayer(arg) {
            const layer = resolve(arg);
            if (!layer) return null;
            return create(config(layer, true), layers.indexOf(layer) + 1, layer);
        },
        sortLayer(arg, index) {
            const layer = resolve(arg);
            if (!layer || pending.has(layer) || !Number.isInteger(index)) return false;
            if (!canMove(layer) || dynamic.get(layer)?.prototype?.parent != null || ++operations > 512) {
                reject();
                return false;
            }
            layers.splice(layers.indexOf(layer), 1);
            layers.splice(index < 0 ? layers.length : Math.min(index, layers.length), 0, layer);
            return true;
        },
        destroyLayer(arg) {
            const layer = resolve(arg);
            if (!layer || pending.has(layer)) return false;
            if (!canMove(layer) || ++operations > 512) { reject(); return false; }
            pending.add(layer);
            return true;
        }
    };
    function publish(writeText) {
        if (!data.movable) return;
        // Keep the layer queryable through destroy. Destructors may enqueue
        // other layers, bounded by the same per-frame operation limit.
        for (const item of pending) {
            destroy(item);
            layers.splice(layers.indexOf(item), 1);
            if (dynamic.has(item)) byId.delete(item.id);
            dynamic.delete(item);
        }
        pending.clear();
        const base = 8 + 7 * data.bindings.length;
        output.fill(-1, base, base + originals.length);
        let count = 0;
        function xyz(i, vector) {
            output[i] = vector.x;
            output[i+1] = vector.y;
            output[i+2] = vector.z;
        }
        for (let index = 0; index < layers.length; ++index) {
            const layer = layers[index];
            if (indices.has(layer)) { output[base + indices.get(layer)] = index; continue; }
            const item = dynamic.get(layer);
            const i = base + originals.length + 32 * count++;
            output[i] = item.template;
            output[i+1] = index;
            xyz(i+2, layer.origin);
            xyz(i+5, layer.scale);
            xyz(i+8, layer.angles);
            output[i+11] = layer.size.x;
            output[i+12] = layer.size.y;
            xyz(i+13, layer.color);
            const a = layer.alignment;
            output[i+16] = a.includes('left') ? .5 : a.includes('right') ? -.5 : 0;
            output[i+17] = a.includes('bottom') ? .5 : a.includes('top') ? -.5 : 0;
            output[i+18] = layer.parallaxDepth.x;
            output[i+19] = layer.parallaxDepth.y;
            output[i+20] = Math.max(0, Math.min(1, layer.alpha));
            output[i+21] = Number(layer.visible);
            const label = templates[item.template].kind === 2;
            let text = label ? layer.text : '';
            if (!writeText(count - 1, text)) {
                unsupported(32);
                text = '';
                output[i+21] = 0;
            }
            output[i+22] = text.length;
            output.fill(0, i+23, i+30);
            if (item.slots) {
                publishClone(item.slots, i+23);
            } else if (item.playback) {
                // Protocol v5. Sprite dimensions and text are never consumed
                // by this template kind; keep the same fixed 32-double stride.
                const instance = layer.instance;
                output[i+11] = instance.rate;
                output[i+12] = instance.brightness;
                output[i+16] = instance.alpha;
                output[i+22] = instance.size;
                output[i+23] = instance.count;
                xyz(i+24, item.color());
                xyz(i+27, item.playback());
            }
            else {
                if (label) {
                    // Text has its own alignment and em metrics. The v5 image
                    // size and image anchor fields are unused for this kind.
                    output[i+11] = layer.limitwidth ? Math.max(0, Math.min(32768, layer.maxwidth)) : 0;
                    output[i+12] = layer.limitrows ? Math.max(1, Math.min(256, Math.trunc(layer.maxrows))) : 256;
                    output[i+16] = Number(layer.limituseellipsis);
                    output[i+17] = textAnchor.index(layer.anchor);
                }
                output[i+27] = layer.pointsize ?? 0;
                output[i+28] = layer.horizontalalign === 'left' ? 0 : layer.horizontalalign === 'right' ? 1 : .5;
                output[i+29] = layer.verticalalign === 'top' ? .5 : layer.verticalalign === 'bottom' ? -.5 : 0;
            }
            output[i+30] = -layer.id;
            output[i+31] = Number(layer.perspective);
        }
        output[4] = count;
        operations = 0;
    }
    return { api, IScene, publish, registerAsset, children, pending, instance: token => byId.get(-token),
        owns: o => indices.has(o) || dynamic.has(o) };
})
