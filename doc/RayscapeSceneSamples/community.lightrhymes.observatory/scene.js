// Actor indices follow the exported manifest. Rotations are in radians.
let phase = 0;
let bass = 0;
function onFrame(frame, scene) {
    const dt = Math.min(0.1, frame.delta);
    const decay = Math.exp(-6 * dt);
    bass = bass * decay + Math.min(1, frame.band(3)) * (1 - decay);
    phase = (phase + dt * frame.param(0) * (0.18 + 0.45 * bass)) % (2 * Math.PI);
    scene.rotate(0, phase);
    const lift = frame.param(1) * (0.12 * Math.sin(frame.time * 1.3) + 0.20 * bass);
    scene.translate(1, 0, lift, 0);  // Runtime Y is Blender Z.
}
