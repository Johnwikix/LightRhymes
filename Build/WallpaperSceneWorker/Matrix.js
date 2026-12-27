// Internal factory only. These types share the vector classes used by layer
// properties and bone transforms. Matrices act on column vectors, in degrees.
(function (Vec2, Vec3, Vec4) {
    'use strict';
    const radians = Math.PI / 180;
    const columns = [null, null, Vec2, Vec3, Vec4];
    class Matrix {
        constructor(n, source) {
            this.m = source ? Array.from(source) :
                Array.from({ length: n * n }, (_, i) => +(i % (n + 1) === 0));
        }
        static identity() { return new this(); }
        static fromTranslation(v) {
            const result = new this();
            result.translation(v);
            return result;
        }
        static fromScale(v) {
            const result = new this(), n = result.size;
            for (let i = 0; i < n - 1; i++)
                result.m[(n + 1) * i] = typeof v === 'number' ? v : v['xyz'[i]];
            return result;
        }
        translation(v) {
            const n = this.size, offset = n * (n - 1);
            if (v === undefined) return this.column(n - 1);
            this.m[offset] = v.x;
            this.m[offset + 1] = v.y;
            if (n === 4) this.m[offset + 2] = v.z ?? 0;
        }
        column(i) {
            const n = this.size;
            return new columns[n - 1](...this.m.slice(i * n, i * n + n - 1));
        }
        copy() { return new this.constructor(this.m); }
        equals(other) {
            return other instanceof this.constructor &&
                this.m.every((v, i) => Math.abs(v - other.m[i]) <= 1e-6);
        }
        toString() { return this.m.join(' '); }
        add(other) { return new this.constructor(this.m.map((v, i) => v + other.m[i])); }
        subtract(other) { return new this.constructor(this.m.map((v, i) => v - other.m[i])); }
        multiply(other) {
            const n = this.size;
            if (typeof other === 'number') return new this.constructor(this.m.map(v => v * other));
            const vector = other instanceof columns[n];
            if (!vector && !(other instanceof this.constructor)) throw new TypeError('Matrix dimensions.');
            const right = vector ? other.components() : other.m;
            const result = new Array(vector ? n : n*n);
            for (let col = 0; col < (vector ? 1 : n); col++)
                for (let row = 0; row < n; row++) {
                    let sum = 0;
                    for (let k = 0; k < n; k++) sum += this.m[k*n + row] * right[col*n + k];
                    result[col*n + row] = sum;
                }
            return vector ? new columns[n](...result) : new this.constructor(result);
        }
        translate(v) { return this.multiply(this.constructor.fromTranslation(v)); }
        rotate(angle, axis) { return this.multiply(this.constructor.fromRotation(angle, axis)); }
        scale(v) { return this.multiply(this.constructor.fromScale(v)); }
        transformPoint(v) { return this.project(v, 1); }
        transformDirection(v) { return this.project(v, 0); }
        transpose() {
            const n = this.size;
            return new this.constructor(this.m.map((_, i) => this.m[(i % n) * n + Math.floor(i / n)]));
        }
        determinant() { return this.eliminate(false); }
        inverse() { return this.eliminate(true); }
        eliminate(invert) {
            // Partial pivoting with the identity appended on the right.
            const n = this.size, work = this.m.slice();
            if (invert) work.push(...new this.constructor().m);
            let det = 1;
            for (let k = 0; k < n; k++) {
                let best = k;
                for (let r = k + 1; r < n; r++)
                    if (Math.abs(work[k*n + r]) > Math.abs(work[k*n + best])) best = r;
                if (best !== k) {
                    for (let c = k*n; c < work.length; c += n)
                        [work[c + k], work[c + best]] = [work[c + best], work[c + k]];
                    det *= -1;
                }
                const pivot = work[k*n + k];
                if (!pivot) {
                    if (!invert) return pivot;
                    throw new RangeError('Singular matrix.');
                }
                det *= pivot;
                for (let c = k*n; c < work.length; c += n) work[c + k] /= pivot;
                for (let r = 0; r < n; r++) {
                    if (r === k) continue;
                    const factor = work[k*n + r];
                    for (let c = k*n; c < work.length; c += n) work[c + r] -= factor * work[c + k];
                }
            }
            return invert ? new this.constructor(work.slice(n*n)) : det;
        }
    }

    class Mat3 extends Matrix {
        constructor(source) { super(3, source); }
        get size() { return 3; }
        static fromRotation(angle) {
            const a = angle * radians, c = Math.cos(a), s = Math.sin(a);
            return new Mat3([c,s,0,-s,c,0,0,0,1]);
        }
        static fromBasis(right, up) {
            return new Mat3([right.x,right.y,0,up.x,up.y,0,0,0,1]);
        }
        static fromMat4({m}) {
            return new Mat3([m[0],m[1],m[2],m[4],m[5],m[6],m[8],m[9],m[10]]);
        }
        static compose(t, angle, scale) { return Mat3.fromTranslation(t).rotate(angle).scale(scale); }
        angle() { return Math.atan2(this.m[1], this.m[0]) / radians; }
        project({x,y}, w) {
            const m = this.m;
            return new Vec2(m[0]*x + m[3]*y + w*m[6], m[1]*x + m[4]*y + w*m[7]);
        }
        decompose() {
            const x = this.column(0), y = this.column(1);
            const rotation = x.lengthSqr() ? this.angle() : Math.atan2(-y.x, y.y) / radians;
            const scale = new Vec2(x.length(), y.length() * (this.determinant() < 0 ? -1 : 1));
            return { translation: this.translation(), rotation, scale };
        }
    }

    class Mat4 extends Matrix {
        constructor(source) { super(4, source); }
        get size() { return 4; }
        static fromRotation(angle, axis) {
            const {x,y,z} = axis.normalize();
            const a = radians * angle, c = Math.cos(a), s = Math.sin(a), t = 1 - c;
            return new Mat4([
                t*x*x+c, t*x*y+s*z, t*x*z-s*y, 0,
                t*x*y-s*z, t*y*y+c, t*y*z+s*x, 0,
                t*x*z+s*y, t*y*z-s*x, t*z*z+c, 0,
                0,0,0,1
            ]);
        }
        static fromEuler(x,y,z) {
            if (typeof x === 'object') ({x,y,z} = x);
            // Rz * Ry * Rx. Keep extraction and composition on the same axes.
            return Mat4.fromRotation(z, new Vec3(0,0,1))
                .rotate(y, new Vec3(0,1,0)).rotate(x, new Vec3(1,0,0));
        }
        static fromBasis(r,u,f) {
            return new Mat4([r.x,r.y,r.z,0,u.x,u.y,u.z,0,f.x,f.y,f.z,0,0,0,0,1]);
        }
        static lookAt(eye, center, up) {
            const back = eye.subtract(center).normalize();
            const right = up.cross(back).normalize();
            return Mat4.fromBasis(right, back.cross(right), back).transpose().translate(eye.negate());
        }
        static compose(t, rotation, scale) {
            return Mat4.fromTranslation(t).multiply(Mat4.fromEuler(rotation)).scale(scale);
        }
        right() { return this.column(0); }
        up() { return this.column(1); }
        forward() { return this.column(2); }
        project({x,y,z = 0}, w) {
            const m = this.m;
            return new Vec3(m[0]*x + m[4]*y + m[8]*z + w*m[12],
                m[1]*x + m[5]*y + m[9]*z + w*m[13], m[2]*x + m[6]*y + m[10]*z + w*m[14]);
        }
        transform(v) { return this.transformPoint(v); }
        normalMatrix() { return Mat3.fromMat4(this).inverse().transpose(); }
        extractEuler() { return this.decompose().rotation; }
        decompose() {
            const r = this.right(), u = this.up(), f = this.forward();
            const scale = new Vec3(r.length(), u.length(), f.length() * (this.determinant() < 0 ? -1 : 1));
            const c = Math.hypot(r.x, r.y);
            const y = Math.atan2(-r.z, c);
            const x = c > 1e-8 * scale.x ? Math.atan2(u.z / scale.y, f.z / scale.z) : 0;
            const z = c > 1e-8 * scale.x ? Math.atan2(r.y, r.x) : Math.atan2(-u.x, u.y);
            return { translation: this.translation(), rotation: new Vec3(x,y,z).divide(radians), scale };
        }
    }
    Object.freeze(Matrix.prototype);
    Object.freeze(Matrix);
    return {Mat3, Mat4};
})
