// A few gilded droplets ride each crest. Draw them at output resolution
// after reconstruction so their short lives do not leave a motion trail.
SonicVertex vertex(uint id, uint instance) {
    uint row = instance / (192 * 6);
    float4 seed = input1.Load(int3(instance % 128, instance / 128, 0));
    float col = instance % 192 + seed.x;
    float2 address = (float2(col, row) + 0.5) / float2(193, 3);
    float4 crest = input0.SampleLevel(linearClamp, address, 0);
    float energy = crest.w;
    float phase = uniforms[0].x / 6.2831853;
    float age = frac(seed.y + phase * (3 + floor(seed.w * 6)));
    float lift = 4 * age * (1 - age);
    float y = 0.518 + 0.335 / (crest.z * tan(0.5 * lens.z)) - crest.y;
    float2 center = float2(crest.x + 0.047 * (seed.x - 0.5) * age, y);
    center.y -= lift * (0.008 + 0.102 * seed.z * seed.z) * energy;

    float shortSide = min(viewport.z, viewport.w);
    float moon = length((center - float2(0.694, 0.14)) * viewport.zw) / shortSide;
    float visible = smoothstep(0.089, 0.146, moon) * smoothstep(0.03, 0.66, energy);
    float glint = smoothstep(0.94, 1, seed.w);
    // Conserve light when a small window forces a droplet up to the pixel floor.
    float ideal = shortSide * (0.0014 + 0.0035 * seed.w + 0.009 * glint);
    float radius = max(1.3, ideal);
    float coverage = ideal / radius;
    float2 corner = float2(id == 1 || id == 4 || id == 5, id == 2 || id == 3 || id == 5) * 2 - 1;
    float2 uv = center + corner * radius / viewport.zw;
    float flux = visible * (0.48 + 1.4 * seed.w + glint) * lift * param(2) * coverage * coverage;
    SonicVertex v = (SonicVertex)0;
    v.clip = float4(uv * float2(2, -2) + float2(-1, 1), 0.5, 1);
    v.previous = v.clip;
    v.a = float4(corner, glint, flux);
    return v;
}

float4 pixel(SonicVaryings v) {
    float2 p = abs(v.a.xy);
    float d = dot(p, p);
    float spot = exp2(-d * (21 + 68 * v.a.z)) + 0.11 * exp2(-6 * d);
    spot += v.a.z * exp2(-37 * min(p.x, p.y) - 6 * d);
    return float4(float3(1.38, 0.79, 0.24) * spot * v.a.w, 0);
}
