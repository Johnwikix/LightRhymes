// Sample every log bin under a smooth bell. Skipping bins gives a loud,
// narrow note a staircase silhouette, especially in portrait.
float swell(float t) {
    float sum = 0;
    float weights = 0;
    for (int i = -18; i <= 18; i++) {
        float s = i / 19.0;
        float w = (1 - s * s) * (1 - s * s);
        float u = abs(t + i / 128.0);
        sum += w * input0.SampleLevel(linearClamp, float2(u, 0.5), 0).x;
        weights += w;
    }
    return sum / weights;
}

// Store the crest in normalized screen coordinates and its camera-space depth.
float4 update(uint2 id, uint2 size) {
    float x = (float)id.x / (size.x - 1) * 1.24 - 0.12;
    float row = id.y;
    float phase = uniforms[0].x;
    float energy = swell(2 * x - 1);

    float w = x * 8.2 - 0.7 * phase + 2.45 * row;
    float ridge = 0.5 + 0.5 * sin(w + 0.47 * cos(14 * x + 0.3 * phase));
    float crest = 0.5 + 0.5 * sin(17 * x + 2.3 * row + 0.9 * phase);
    float wave = 0.077 + 0.164 * ridge * ridge + 0.052 * crest;
    wave += 0.014 * sin(31 * x - 1.1 * phase + row);
    // Leave space above the tallest crests, even at maximum gain.
    float headroom = 0.275 - 0.62 * wave;
    float pressure = param(0) * (energy * (0.34 + 0.072 * crest) + 0.028 * uniforms[0].y);
    wave += headroom * (1 - exp(-pressure / headroom));
    wave *= 1 - 0.21 * row;

    float lean = (0.016 + 0.045 * ridge) * sin(5 * x + row * 2.6 - 0.6 * phase);
    float z = 14.2 - 3.9 * row;
    return float4(x + lean, wave, z, energy);
}
