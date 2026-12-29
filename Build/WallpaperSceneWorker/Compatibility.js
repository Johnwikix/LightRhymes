// Optional recovery for common property snippets pasted outside their original
// hierarchy. Run once, before any scene module, under the normal worker budget.
// Keep line numbers, the public null contract and the original set of targets.
(function (data, targets, adapted) {
    'use strict';
    const name = /^[a-zA-Z_$][a-zA-Z_$0-9]*$/;
    const axes = ['x', 'y', 'z'];
    let remaining = 65536;
    function inspect(slot) {
        const source = slot.source;
        if (!source || source.length > 8192 || source.length > remaining ||
            slot.owner !== slot.layerObject || !slot.owner || slot.hostOnly ||
            !/getParent|enumerateLayers|cursorMove/.test(source)) return;
        remaining -= source.length;

        // Deliberately small grammar. Reject escapes, templates, patterns,
        // complex control flow and error handling instead of guessing scope.
        const lex = /\s+|\/\/[^\n\r\u2028\u2029]*|\/\*[\s\S]*?\*\/|'[^'\\\n\r]*'|"[^"\\\n\r]*"|[A-Za-z_$][\w$]*|\d+(?:\.\d+)?|=>|===?|!==?|>=|<=|\+\+|--|[-+*/]=|./gy;
        const tokens = [], offsets = [], stack = [], end = [], scope = [];
        let at = 0;
        while (at < source.length) {
            const match = lex.exec(source);
            if (!match || tokens.length > 1536) return;
            const word = match[0], index = tokens.length;
            at = lex.lastIndex;
            if (/^\s|^\/[/\*]/.test(word)) continue;
            if (word === '/' && (index < 3 || tokens[index-2] !== '.' || !axes.includes(tokens[index-1]))) return;
            if (/^[\\'"`?]$|^(?:try|catch|class|import|with|eval|async|yield)$/.test(word)) return;
            if (word.length === 1 && word.charCodeAt(0) > 127) return;
            scope.push(stack[stack.length-1]);
            if ('({['.includes(word)) {
                if (stack.length > 24) return;
                stack.push(index);
            } else if (')}]'.includes(word)) {
                const open = stack.pop();
                if (open === undefined || '({['.indexOf(tokens[open]) !== ')}]'.indexOf(word)) return;
                end[open] = index;
            }
            offsets.push(match.index);
            tokens.push(word);
        }
        if (stack.length) return;
        function matches(i, words) {
            for (let j = 0; j < words.length; ++j) if (tokens[i+j] !== words[j]) return false;
            return true;
        }
        function is(i, ...words) { return matches(i, words); }
        function find(from, until, ...words) {
            for (let i = from; i < until; ++i) if (matches(i, words)) return i;
            return -1;
        }
        function body(fn) {
            const i = find(0, tokens.length, 'export', 'function', fn, '(');
            if (i < 0 || scope[i] !== undefined) return null;
            const brace = end[i+3] + 1;
            if (tokens[brace] !== '{' || brace !== i+5 && (brace !== i+6 || !name.test(tokens[i+4]))) return null;
            return { start: brace+1, stop: end[brace], arg: tokens[i+4] };
        }
        const init = body('init'), update = body('update');
        if (!update) return;
        // Do not assume the host's init/update ordering if the module calls
        // or passes either callback itself.
        for (let i = 0; i < tokens.length; ++i)
            if ((tokens[i] === 'init' || tokens[i] === 'update') && !is(i-2,'export','function')) return;
        const edits = [];
        function insert(index, text) { edits.push([offsets[index], text]); }
        function declaration(i) {
            if (scope[i] !== undefined || ![';', ','].includes(tokens[i+1])) return false;
            while (i >= 2 && tokens[i-1] === ',' && name.test(tokens[i-2])) i -= 2;
            return tokens[i-1] === 'let' || tokens[i-1] === 'var';
        }
        function contains(fn, i) {
            return fn && i >= fn.start && i < fn.stop;
        }
        // Only an unconditional statement in init or update establishes a
        // value for later reads. A nested scope, early exit, or ASI-dependent
        // boundary is insufficient evidence for changing the original script.
        function straight(fn, i) {
            if (!contains(fn, i) || scope[i] !== fn.start-1 || i !== fn.start && tokens[i-1] !== ';') return false;
            for (let j = fn.start; j < i; ++j)
                if (['if','for','while','do','switch','return','throw','function','=>','{'].includes(tokens[j])) return false;
            return true;
        }
        function assignment(i) {
            const fn = contains(init, i) ? init : update;
            const local = ['let','var','const'].includes(tokens[i-1]);
            if (!straight(fn, local ? i-1 : i)) return null;
            return { fn, local, index: i };
        }
        function follows(write, i) {
            return contains(write.fn, i) && i > write.index ||
                !write.local && write.fn === init && contains(update, i);
        }
        function hostReference(id) {
            for (let i = 0; i < tokens.length; ++i)
                if (tokens[i] === id && (tokens[i-1] === '.' || tokens[i+1] !== '.')) return false;
            return true;
        }
        function axisRead(dot) {
            return tokens[dot] === '.' && axes.includes(tokens[dot+1]) &&
                [';', ')', ',', '+', '-', '*', '/', '>', '<', '>=', '<='].includes(tokens[dot+2]);
        }
        function operand(index) {
            return ['return', '=', '(', ',', '+', '-', '*', '/', '>', '<', '>=', '<='].includes(tokens[index-1]);
        }
        function parentScale() {
            if (data.layers[slot.layer].parent != null) return;
            const root = find(0, tokens.length, 'thisLayer', '.', 'getParent', '(', ')');
            if (root < 1 || tokens.indexOf('thisLayer') !== root || tokens.lastIndexOf('thisLayer') !== root ||
                !contains(update, root) && !contains(init, root)) return;
            let tail = root+5;
            while (is(tail, '.', 'getParent', '(', ')')) {
                insert(tail, '?');
                tail += 4;
            }
            if (is(tail, '.', 'scale') && axisRead(tail+2) && operand(root)) {
                insert(root, '(');
                insert(tail, '?');
                insert(tail+4, '??1)');
                return 1;
            }
            if (tokens[root-1] !== '=' || tokens[tail] !== ';' || root < 2) return;
            const id = tokens[root-2];
            const write = assignment(root-2);
            if (!name.test(id) || !write) return;
            const reads = [];
            let declared = write.local;
            for (let i = 0; i < tokens.length; ++i) {
                if (tokens[i] !== id || i === root-2) continue;
                if (!declared && declaration(i)) {
                    declared = true;
                    continue;
                }
                if (!follows(write, i) || !operand(i) || !is(i+1, '.', 'scale') || reads.length >= 8) return;
                if (tokens[i+3] === ';' && tokens[i-1] === '=' && name.test(tokens[i-2])) {
                    const alias = tokens[i-2];
                    const copy = assignment(i-2);
                    if (!copy) return;
                    let local = copy.local;
                    for (let j = 0; j < tokens.length; ++j)
                        if (tokens[j] === alias && j !== i-2 && !(follows(copy,j) && operand(j) && axisRead(j+1))) {
                            if (local || !declaration(j)) return;
                            local = true;
                        }
                    if (!local) return;
                } else if (!axisRead(i+3)) return;
                reads.push(i);
            }
            if (!declared || !reads.length) return;
            // Optional chaining on additional ancestors yields undefined.
            // Normalize just that expression, never an uninitialized alias.
            if (tail > root+5) insert(tail, '??null');
            for (const i of reads) {
                insert(i, '('+id+'===null?{x:1,y:1,z:1}:');
                insert(i+3, ')');
            }
            return 1;
        }
        // Accept a positive visibility test, optionally narrowed by a
        // conjunction. A negation or a disjunction could select hidden items.
        function visible(from, to, item) {
            if (!name.test(item)) return false;
            let found = false;
            for (let i = from; i < to; ++i) {
                if (['!', '|', '=', '=>', ';', '{', '}', ','].includes(tokens[i])) return false;
                if (scope[i] === scope[from] && is(i, item, '.', 'visible') && (i === from || is(i-2, '&', '&')) &&
                    (i+3 === to || is(i+3, '&', '&'))) found = true;
            }
            return found;
        }
        function visitsOnly(i) {
            // The third forEach parameter exposes the whole array. Unknown
            // callbacks can empty it for reasons unrelated to visibility.
            const j = i+4;
            if (name.test(tokens[j])) return tokens[j+1] === '=>';
            return tokens[j] === '(' && name.test(tokens[j+1]) &&
                (is(j+2,')','=>') || tokens[j+2] === ',' && name.test(tokens[j+3]) && is(j+4,')','=>'));
        }
        function visibleSelection() {
            const p = find(0, tokens.length, 'thisScene', '.', 'enumerateLayers', '(', ')');
            if (p < 0 || !hostReference('thisScene') || tokens.lastIndexOf('enumerateLayers') !== p+2) return;
            let list, write, selection;
            if (is(p+5, '.', 'filter', '(') && tokens[p-1] === '=' && tokens[p+9] === '=>') {
                if (!visible(p+10, end[p+7], tokens[p+8]) || tokens[end[p+7]+1] !== ';') return;
                write = p-2;
                list = tokens[write];
                selection = assignment(write);
            } else {
                let item, block, start;
                if (is(p+5, '.', 'forEach', '(') && is(p+9, '=>', '{')) {
                    item = tokens[p+8];
                    block = p+10;
                    start = p;
                } else if (is(p-5, 'for', '(') && ['let','const','var'].includes(tokens[p-3]) &&
                    tokens[p-1] === 'of' && is(p+5, ')', '{')) {
                    item = tokens[p-2];
                    block = p+6;
                    start = p-5;
                } else return;
                const fn = contains(init, start) ? init : update;
                if (!straight(fn,start)) return;
                if (!is(block+1, 'if', '(')) return;
                const brace = end[block+2]+1;
                if (tokens[brace] !== '{' || !visible(block+3, brace-1, item)) return;
                for (let i = brace+1; i < end[brace]; ++i) {
                    if (['return','break','continue','throw','function','=>'].includes(tokens[i]) ||
                        tokens[i] === item && !['.',')'].includes(tokens[i+1])) return;
                    if (scope[i] !== brace || !is(i+1, '.', 'push', '(', item, ')', ';')) continue;
                    if (i !== brace+1 && ![';', '}'].includes(tokens[i-1])) return;
                    if (list) return;
                    list = tokens[i];
                    write = i;
                }
                selection = { fn, local: false, index: end[block] };
            }
            if (!selection || !list || !name.test(list)) return;
            let declared = selection.local, reads = 0;
            for (let i = 0; i < tokens.length; ++i) {
                if (tokens[i] !== list || i === write) continue;
                if (tokens[i-1] === '.') return;
                if (!declared && ['let','var','const'].includes(tokens[i-1]) &&
                    (is(i+1, '=', '[', ']', ';') || tokens[i+1] === ';' && write === p-2) &&
                    (scope[i] === undefined || straight(selection.fn, i-1) && i < write))
                    declared = true;
                else if (!follows(selection,i)) return;
                else if (is(i+1, '.', 'forEach', '(') && visitsOnly(i)) continue;
                else if (i >= update.start && i < update.stop && ['=', 'return'].includes(tokens[i-1]) &&
                    is(i+1, '[', '0', ']', '.') && ['alpha','visible'].includes(tokens[i+5]) && tokens[i+6] === ';') {
                    if (++reads > 8) return;
                    // Do not coalesce undefined fields on a nonempty group.
                    const fallback = tokens[i+5] === 'visible' ? 'false' : '0';
                    insert(i, '('+list+'.length===0?'+fallback+':');
                    insert(i+6, ')');
                } else return;
            }
            if (declared && reads) return 2;
        }
        // A boolean property can legitimately share a helper with a vector
        // property. Account for every use of its argument, including the
        // optional module-local copy carried from init to update.
        function vectorCallback(fn, updating) {
            const arg = fn.arg;
            if (!name.test(arg)) return null;
            let mask = 0, alias, returned = false;
            for (let i = fn.start; i < fn.stop; ++i) {
                const token = tokens[i];
                if (['function','=>','typeof','instanceof','arguments'].includes(token) ||
                    mask !== 7 && ['if','for','while','switch','do','return','throw','{'].includes(token)) return null;
                if (token !== arg) continue;
                if (tokens[i-1] === 'return' && tokens[i+1] === ';') {
                    returned = true;
                    continue;
                }
                // A direct call to the host's silent console does not consume
                // the value. Reject a local console or a replaced log method.
                if (mask === 7 && is(i-4,'console','.', 'log','(',arg,')')) continue;
                const axis = axes.indexOf(tokens[i+2]);
                if (tokens[i+1] === '.' && axis >= 0) {
                    // Clamping or snapping an established vector may happen
                    // conditionally, after all components have been written.
                    if (updating && mask === 7 && tokens[i+3] === '=' && ['{',';'].includes(tokens[i-1])) continue;
                    if (scope[i] === fn.start-1 && (updating ?
                        tokens[i+3] === '=' && (i === fn.start || tokens[i-1] === ';') :
                        tokens[i-1] === '=' && name.test(tokens[i-2]))) mask |= 1 << axis;
                    else if (!updating || !operand(i) || !axisRead(i+1)) return null;
                    continue;
                }
                if (alias || mask || scope[i] !== fn.start-1) return null;
                const start = updating ? i : i-2;
                if (tokens[start+1] !== '=' || !name.test(tokens[start]) || !name.test(tokens[start+2]) ||
                    start !== fn.start && tokens[start-1] !== ';' ||
                    tokens[start+3] !== ';' && !/[\n\r]/.test(source.slice(offsets[start+2],offsets[start+3]))) return null;
                alias = tokens[updating ? start+2 : start];
            }
            return mask === 7 && (!updating || returned) ? { alias } : null;
        }
        function originCopy(alias, move) {
            let declared = false;
            for (let i = 0; i < tokens.length; ++i) {
                if (tokens[i] !== alias) continue;
                if (!declared && scope[i] === undefined && ['var','let'].includes(tokens[i-1])) {
                    declared = true;
                    continue;
                }
                if (contains(init,i) && is(i+1,'=',init.arg) ||
                    contains(update,i) && is(i-2,update.arg,'=') ||
                    contains(move,i) && is(i+1,'=','thisLayer','.','origin',';')) continue;
                return false;
            }
            return declared;
        }
        function dragOrigin() {
            const move = body('cursorMove');
            const origin = targets.get(slot.owner)?.get('origin');
            if (slot.key !== 'visible' || slot.width !== 0 || !init || !move || !body('cursorDown') ||
                !body('cursorUp') || !origin || origin.length !== 1 ||
                origin[0].source || origin[0].hostOnly || origin[0].tracks || origin[0].width !== 3 ||
                tokens.includes('thisProperty') || tokens.includes('thisObject') || !hostReference('thisLayer')) return;
            for (let i = 0; i < tokens.length; ++i)
                if (tokens[i] === 'console' && (tokens[i-1] === '.' || !is(i+1,'.','log','('))) return;
            if (find(move.start, move.stop, 'thisLayer', '.', 'origin', '=', move.arg, '.', 'worldPosition') < 0 ||
                find(move.start, move.stop, 'function') >= 0 || find(move.start, move.stop, '=>') >= 0) return;
            const seed = vectorCallback(init, false), result = vectorCallback(update, true);
            if (!seed || !result || seed.alias !== result.alias || seed.alias && !originCopy(seed.alias, move)) return;
            for (const axis of axes)
                if (find(move.start, move.stop, 'thisLayer', '.', 'origin', '.', axis) < 0) return;
            // Only redirect a callback to the existing, unanimated Vec3
            // explicitly written by this controller. Keep visibility separate.
            slot.callbackKey = 'origin';
            return 4;
        }
        const mode = tokens.includes('getParent') ? parentScale() :
            tokens.includes('enumerateLayers') ? visibleSelection() : dragOrigin();
        if (!mode || edits.length > 32) return;
        slot.original = source;
        edits.sort((a,b) => b[0]-a[0]);
        for (const [i, text] of edits) slot.source = slot.source.slice(0,i) + text + slot.source.slice(i);
        adapted(slot, mode);
    }
    for (const slot of data.bindings) inspect(slot);
})
