let phase = 0;
let crest = 0;

function onFrame(frame, output) {
    if (frame.layoutReset) {
        phase = 0;
        crest = 0;
    }
    // Integrate speed so editing it never jumps to a different part of the wave.
    phase = (phase + frame.delta * frame.param(1)) % (20 * Math.PI);
    crest = Math.max(Math.min(frame.pulse, 1), crest * Math.exp(-4 * frame.delta));
    output.uniform(0, phase, crest, 0, 0);
}
