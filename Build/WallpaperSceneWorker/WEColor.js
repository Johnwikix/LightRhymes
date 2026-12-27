export function rgb2hsv({ x: r, y: g, z: b }) {
    const high = Math.max(r, g, b), span = high - Math.min(r, g, b);
    if (!span) return new Vec3(0, 0, high);
    const hue = high === r ? (g - b) / span : high === g ? 2 + (b - r) / span : 4 + (r - g) / span;
    return new Vec3((hue + 6) % 6 / 6, high ? span / high : 0, high);
}
export function hsv2rgb({ x: h, y: s, z: v }) {
    function channel(offset) {
        const k = (offset + 6 * (h - Math.floor(h))) % 6;
        return v * (1 - s * Math.max(0, Math.min(1, k, 4 - k)));
    }
    return new Vec3(channel(5), channel(3), channel(1));
}
export function normalizeColor(rgb) { return new Vec3(rgb).divide(255); }
export function expandColor(rgb) { return new Vec3(rgb).multiply(255); }
