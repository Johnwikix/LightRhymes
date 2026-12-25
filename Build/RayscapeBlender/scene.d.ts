/** Optional editor declarations for a Rayscape v1 scene.js. */
interface RayscapeFrame {
    /** Elapsed scene time, in seconds. */
    readonly time: number
    /** Playback position, in seconds. May jump after a seek. */
    readonly position: number
    /** Elapsed frame time, in seconds. */
    readonly delta: number
    readonly playing: boolean
    /** Linear spectrum, indices 0 to 511. */
    band(index: number): number
    /** Stable analyzer features, indices 0 to 17. */
    feature(index: number): number
    /** Scalar value in manifest.parameters order, starting at 0. */
    param(index: number): number
    readonly math: {
        clamp(value: number, min: number, max: number): number
        ease(value: number): number
        bezier(x1: number, y1: number, x2: number, y2: number, value: number): number
        random(seed: number, offset?: number): number
        fround(value: number): number
    }
}

interface RayscapeScene {
    /** Additional angle around the exported axis and pivot for this frame. */
    rotate(actor: number, radians: number): void
    /** Additional world-space offset in metres for this frame. Positive Y points up. */
    translate(actor: number, x: number, y: number, z: number): void
}
