export const deg2rad = Math.PI / 180;
export const rad2deg = 180 / Math.PI;
export function mix(a, b, value) {
    return a + (b - a) * value;
}
export function smoothStep(min, max, value) {
    const t = Math.min(1, Math.max(0, (value - min) / (max - min)));
    return t * t * (3 - 2 * t);
}
