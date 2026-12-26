// The nearest sheet meets the lake at z=6.4. Only the water quad reads
// back scene color, including the actual silhouettes of all three crests.
SonicVertex vertex(uint id, uint instance) {
    float x = float(id == 1 || id == 4 || id == 5);
    float front = float(id == 2 || id == 3 || id == 5);
    float z = lerp(6.4, 1.25, front);
    float y = -0.67 / tan(0.5 * lens.z);
    float depth = (z - lens.x) * lens.y / (lens.y - lens.x);
    SonicVertex v = (SonicVertex)0;
    v.clip = float4((2 * x - 1) * z, y - 0.036 * z, depth, z);
    v.previous = v.clip;
    return v;
}

float4 chop(float2 p) {
    return input0.SampleLevel(linearWrap, p / 128, 0);
}

float4 pixel(SonicVaryings v) {
    float2 uv = v.position.xy / viewport.xy;
    float shore = 0.518 + 0.335 / (6.4 * tan(0.5 * lens.z));
    shore += lens.w > 0.5 ? jitter.y / viewport.y : 0;
    float d = max(0, uv.y - shore);
    float phase = uniforms[0].x;
    float2 p = float2(uv.x - 0.5, 3.0 * d) / (0.22 + d);
    float2 shift = float2(sin(0.6 * phase), cos(0.6 * phase));
    float2 swell = chop(p * float2(3.7, 26) + shift).xy;
    float2 ripple = p * float2(9, 74) + 1.4 * swell;
    float4 small = chop(ripple + shift);
    float4 waves = 0.58 * small + 0.26 * chop(ripple * 2.1 - shift) + 0.16 * chop(ripple * 4.6);
    float2 distortion = (waves.xy - 0.5) * float2(0.082, 0.131) * smoothstep(0, 0.19, d);
    float2 reflected = float2(uv.x + distortion.x, shore - d * 1.08 + distortion.y);
    float3 glass = sceneColor.SampleLevel(linearClamp, reflected, 0).rgb;
    float3 water = float3(0.001, 0.014, 0.031) * smoothstep(0, 0.19, d);
    water += glass * float3(0.84, 0.96, 1.0) * exp(-5.7 * d) * (0.68 + 0.47 * waves.z);
    float glint = smoothstep(0.74, 0.94, waves.w) * exp(-6 * abs(uv.x - 0.37));
    float foam = smoothstep(0, 0.014, d) * exp(-43 * d);
    glint += 0.54 * smoothstep(0.52, 0.94, waves.z) * foam;
    water += float3(0.01, 0.16, 0.19) * foam * waves.y;
    water += float3(1.1, 0.67, 0.26) * glint * param(2);
    return float4(water, 0.18);
}
