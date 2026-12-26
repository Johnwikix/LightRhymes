float4 cloudNoise(float2 p) {
    return input1.SampleLevel(linearWrap, p / 128, 0);
}

float pinpricks(float2 p, float density) {
    float2 grid = p * density;
    float4 seed = input1.Load(int3(int2(floor(grid)) & 127, 0));
    float2 d = frac(grid) - 0.15 - 0.70 * seed.xy;
    float a = max(0.038, density / min(viewport.x, viewport.y));
    // Dim the more densely sampled field before its stars merge in a small window.
    float coverage = min(1, 0.06 / a);
    float r = dot(d, d) / (a * a);
    float brightness = seed.z * seed.z * seed.z * seed.z;
    return brightness * (coverage * coverage) * (0.72 + 0.28 * sin(seed.w * 31 + clockData.x))
        * (exp2(-r * 1.5) + 0.055 * exp2(-r * 0.13));
}

float3 nebula(float2 q) {
    float radius = length(q);
    float u = saturate((radius - 0.046) / 0.515);
    float4 spiral = input0.SampleLevel(linearClamp, float2(u, 0.5), 0);
    float2 tangent = spiral.xz;
    float2 local = float2(dot(q, tangent), dot(q, float2(-tangent.y, tangent.x)));
    // Curl the noise field along the arms, then break it into dust lanes.
    float2 p = 4 * local + 7 * q;
    float2 warp = cloudNoise(p * 1.7).xy + 0.42 * cloudNoise(p * 5).xy;
    p += warp;
    float4 mist = 0.44 * cloudNoise(p * 2.4) + 0.27 * cloudNoise(p * 5.1)
        + 0.16 * cloudNoise(p * 11.3) + 0.09 * cloudNoise(p * 24) + 0.04 * cloudNoise(p * 51);
    float lane = (local.y + 0.09 * (warp.y - 0.71) + 0.09 * (mist.x - 0.5))
        / (0.039 + 0.12 * radius);
    float cloud = exp2(-lane * lane) + 0.24 * exp2(-0.12 * lane * lane);
    float dust = saturate(mist.y * 2 - 0.51) * (0.13 + smoothstep(0.28, 0.7, mist.z));
    float side = smoothstep(-0.12, 0.12, local.x);
    float3 color = lerp(float3(0.42, 0.08, 0.25), float3(0.12, 0.065, 0.38), side);
    color = lerp(color, float3(0.019, 0.135, 0.38), smoothstep(0.32, 0.87, u));
    float3 gas = color * cloud * (0.11 + dust * 1.55) * (0.76 + 0.86 * spiral.y);
    gas += float3(0.011, 0.014, 0.058) * mist.w * mist.w;
    return gas;
}

float3 photosphere(float2 p) {
    float bass = saturate(2.5 * feature(1));
    float radius = 0.038 + 0.013 * bass;
    float r = length(p);
    float2 normal = p / max(r, 0.0001);
    float outside = max(0, r - radius);
    float time = clockData.x;
    float2 gas = cloudNoise(normal * 8 + p * 14 + time * 0.56).xy;
    float rays = gas.x * 0.58 + 0.27 * cloudNoise(normal * 32 + gas.y).r
        + 0.15 * cloudNoise(normal * 88).g;
    float flare = 0.25 + 3.9 * rays * rays;
    float3 gold = float3(1.0, 0.39, 0.085);
    float3 corona = gold * (1.5 * exp(-outside * 85) + 0.17 * exp(-outside * 9));
    corona += float3(1.0, 0.53, 0.17) * flare * exp(-outside * 54 / flare);
    float limb = 1 - smoothstep(radius - 0.002, radius + 0.002, r);
    float3 star = float3(4.1, 2.7, 1.4) * limb + corona;
    float2 lineDist = abs(p);
    float spike = 0.68 * exp(-lineDist.y * 390 - r * 15) + 0.48 * exp(-lineDist.x * 470 - r * 13);
    spike += 0.42 * exp(-abs(lineDist.x - lineDist.y) * 320 - r * 12);
    return (star + spike * float3(1.17, 0.82, 0.37)) * (1 + 0.33 * bass);
}

float4 image(float2 uv) {
    float2 xy = (uv - 0.5) * float2(1, -1);
    float2 p = xy * viewport.xy / min(viewport.x, viewport.y);
    float turn = 1.5707963 * smoothstep(0.38, 0.62, viewport.y / (viewport.x + viewport.y));
    float2 q = xy * cos(turn) + float2(xy.y, -xy.x) * sin(turn);
    float3 sky = float3(0.0009, 0.0017, 0.0067) + nebula(q);
    float stars = pinpricks(p, 29) + 0.36 * pinpricks(p, 61);
    sky += float3(0.64, 0.77, 1.0) * stars * param(2);
    return float4(sky + photosphere(p), 1);
}
