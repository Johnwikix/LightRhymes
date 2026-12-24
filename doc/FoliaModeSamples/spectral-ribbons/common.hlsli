// Shared helpers for Spectral Ribbons sample plugin shaders.

float RibbonWave(float2 uv, float time, float phase, float energy, int style)
{
    float freq = style == 2 ? 7.5 : (style == 1 ? 3.2 : 4.5);
    float speed = style == 1 ? 2.4 : 1.1;
    float y = 0.5 + 0.16 * sin(uv.x * freq + time * speed + phase) * (0.6 + energy * 0.9);
    float dist = abs(uv.y - y);
    float width = 0.025 + energy * 0.03;
    return exp(-dist * dist / max(width * width, 1e-5));
}
