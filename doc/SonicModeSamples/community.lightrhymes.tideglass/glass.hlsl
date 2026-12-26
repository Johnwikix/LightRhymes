// Three sheets of sea glass. The foot is on a plane 0.67 below the eye.
// At the crest the sheet curls sideways, exposing a different set of facets.
float4 projectWave(float4 crest, float baseX, float h) {
    float scale = 1 / tan(0.5 * lens.z);
    float z = crest.z - 0.27 * sin(h * 3.1415927);
    float x = lerp(baseX, crest.x, h * h);
    float y = h * crest.y * 2 * z / scale - 0.67;
    float depth = (z - lens.x) * lens.y / (lens.y - lens.x);
    return float4((2 * x - 1) * z, y * scale - 0.036 * z, depth, z);
}

SonicVertex vertex(uint id, uint instance) {
    uint k = id % 6;
    uint col = instance % 192 + uint(k == 1 || k == 4 || k == 5);
    uint row = instance / 192;
    float h = (float(id / 6) + float(k == 2 || k == 3 || k == 5)) / 12;
    float x = col * (1.24 / 192) - 0.12;
    int3 address = int3(col, row, 0);
    float4 crest = input0.Load(address);
    SonicVertex v = (SonicVertex)0;
    v.clip = projectWave(crest, x, h);
    v.previous = projectWave(input1.Load(address), x, h);
    v.a = float4(x, h, row, crest.w);
    v.b = float4(col, crest.y, 0, 0);
    return v;
}

float4 pixel(SonicVaryings v) {
    float x = v.a.x;
    float h = v.a.y;
    float row = v.a.z;
    float energy = v.a.w;
    float phase = uniforms[0].x;
    float2 flow = float2(x * 7 - h * 0.81, h * 2 + row * 7 + 0.21 * sin(x * 16 + phase));
    float4 light = input2.SampleLevel(linearWrap, flow / 128, 0);
    float crossWave = cos(x * 15 + row * 3 - phase + 1.2 * h);
    float curve = h + 0.16 * crossWave + 0.14 * light.x;
    float fold = cos(9.4 * curve + 1.2 * sin(11 * x + phase));
    float glint = 0.5 + 0.5 * cos(5.8 * x + row + 0.5 * phase + 2 * h);
    float caustic = 0.5 + 0.5 * sin(curve * 38 + 6 * light.z);
    float facet = input2.Load(int3((uint)floor(v.b.x) % 128, (uint)row, 0)).x;

    float3 body = lerp(float3(0.008, 0.102, 0.15), float3(0.001, 0.015, 0.062), row * 0.5);
    float3 edge = lerp(float3(0.057, 0.68, 0.51), float3(0.011, 0.31, 0.49), row * 0.5);
    float refraction = 0.49 + 0.22 * fold + 0.33 * glint + 0.12 * facet;
    float3 color = body * refraction + edge * h * h * refraction * (0.64 + 0.68 * energy);
    color += float3(0.13, 0.65, 0.61) * pow(saturate(caustic), 9) * h * glint * 0.37;
    color += float3(0.39, 0.79, 0.74) * pow(saturate(fold), 8) * h * h * 0.26;
    float fine = abs(frac(24 * curve) - 0.5);
    float detail = 1 - smoothstep(0.012, 0.039, fwidth(curve));
    color += float3(0.12, 0.61, 0.69) * (1 - smoothstep(0, 0.14, fine)) * glint * detail * 0.085;
    float beam = pow(saturate(0.5 + 0.5 * cos(x * 44 + h * 3 + 4 * light.z)), 10);
    color += float3(0.29, 0.68, 0.55) * beam * glint * h * (0.22 + 0.53 * energy);

    float lip = (1 - h) * v.b.y;
    float gilding = exp(-lip * 540) + 0.54 * exp(-abs(lip - 0.009) * 690);
    float luster = 0.84 + 0.52 * energy + 0.72 * light.y;
    float3 gold = float3(1.78, 0.71, 0.135) * param(2) * luster;
    color *= 1 - saturate(gilding * param(2));
    color += gold * (gilding + 0.32 * exp(-lip * 110) + 0.22 * energy * exp(-lip * 57));
    return float4(color, 1 - saturate(0.21 * energy + 0.74 * gilding));
}
