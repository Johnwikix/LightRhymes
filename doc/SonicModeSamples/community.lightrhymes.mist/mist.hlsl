float4 image(float2 uv) {
    float d = sceneDepth.SampleLevel(pointClamp, uv, 0);
    // Invert conventional perspective depth without subtracting nearly equal large values.
    float z = lens.x * lens.y / (lens.y * (1 - d) + lens.x * d);
    // Scale the fog to the active camera. The far plane can differ by orders of magnitude.
    float fogAmount = 1 - exp(-z / (lens.y * param(0)));
    float opacity = param(1) * fogAmount * fogAmount;
    // The built-in terrain fades to its clear color before the square grid ends.
    // Continue the same haze across the sky without exposing the grid silhouette.
    float radius = length(builtinView[0].xyz);
    if (radius > 0) {
        float horizon = 1 - exp(-radius / (lens.y * param(0)));
        opacity = lerp(opacity, param(1) * horizon * horizon, smoothstep(radius, 1.55 * radius, z));
    } else if (d >= 1) {
        opacity = 0;
    }
    float3 fog = lerp(float3(0.14, 0.31, 0.53), float3(0.52, 0.29, 0.59), saturate(uv.y + feature(9)));
    return float4(fog, opacity);
}
