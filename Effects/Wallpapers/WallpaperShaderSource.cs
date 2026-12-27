namespace WinExSpectrumTest.Effects.Wallpapers;

internal static class WallpaperShaderSource
{
    internal const string SkinVertex = """
        cbuffer Layer : register(b0) { float4 rowX, rowY, parameters[6], rowZ, rowW; };
        StructuredBuffer<float4> corners : register(t4);
        struct Vertex { float4 position : SV_Position; float2 uv : TEXCOORD0; float2 clipZW : SV_ClipDistance0; };
        Vertex SkinVS(uint id : SV_VertexID)
        {
            float4 corner = corners[id];
            Vertex output;
            output.uv = corner.zw;
            float3 local = float3(corner.xy, 1);
            output.position = float4(dot(rowX.xyz, local), dot(rowY.xyz, local),
                dot(rowZ.xyz, local), dot(rowW.xyz, local));
            float w = output.position.w;
            output.clipZW = rowW.w > 0 ? float2(w - (rowZ.w < 0 ? 5 : rowZ.w), rowW.w - w)
                : float2(output.position.z, w - output.position.z);
            return output;
        }
        """;

    internal const string Code = """
        cbuffer Layer : register(b0)
        {
            float4 rowX; // clip-space row xyz, opacity w
            float4 rowY;
            float4 tint; // RGB tint. w bits: direct load, repeat t0, repeat t1.
            float4 effect; // selector, phase/pulse, mask enabled, phase map enabled
            float4 motion;
            float4 low;
            float4 high;
            float4 frame; // Atlas: normalized offset and extent. Source: pixel origin, -width, height.
            float4 rowZ, rowW;
        };
        Texture2D<float4> image : register(t0);
        Texture2D<float4> mask : register(t1);
        Texture2D<float4> phaseMap : register(t2);
        Texture2D<float4> opacityMap : register(t3);
        Texture2D<float4> backdrop : register(t5);
        SamplerState linearClamp : register(s0);
        SamplerState linearWrap : register(s1);

        struct Vertex
        {
            float4 position : SV_Position;
            float2 uv : TEXCOORD0;
            float2 clipZW : SV_ClipDistance0;
        };

        Vertex LayerVS(uint id : SV_VertexID)
        {
            Vertex output;
            output.uv = float2(id & 1, id >> 1);
            float3 local = float3(output.uv - 0.5, 1);
            output.position = float4(dot(rowX.xyz, local), dot(rowY.xyz, local),
                dot(rowZ.xyz, local), dot(rowW.xyz, local));
            float w = output.position.w;
            output.clipZW = rowW.w > 0 ? float2(w - (rowZ.w < 0 ? 5 : rowZ.w), rowW.w - w)
                : float2(output.position.z, w - output.position.z);
            return output;
        }

        float2 MappedUv(float2 uv, Texture2D<float4> tex, float4 rect)
        {
            if (rect.z > 0)
            {
                uint width, height;
                tex.GetDimensions(width, height);
                float2 margin = 0.5 / float2(width, height);
                uv = rect.xy + clamp(uv * rect.zw, margin, rect.zw - margin);
            }
            else if (rect.z < 0)
            {
                // The crop keeps one transparent guard texel at every cut edge. Clamping
                // those edges reconstructs the removed transparent area for bilinear reads.
                uint width, height;
                tex.GetDimensions(width, height);
                // Match the D3D subtexel grid before changing coordinate systems. Otherwise
                // the same point in a cropped and a full texture can round to opposite taps.
                precise float2 logical = uv * float2(-rect.z, rect.w);
                uv = (round(logical * 256) / 256 - rect.xy) / float2(width, height);
            }
            return uv;
        }

        // Every logical view has its own sampler, even when successive versions
        // reuse the same committed texture. Native R/RG views read missing RGB
        // channels as zero and missing alpha as one.
        float4 Primary(float2 uv)
        {
            [branch] if (((uint)tint.w & 2u) != 0) return image.SampleLevel(linearWrap, uv, 0);
            return image.SampleLevel(linearClamp, uv, 0);
        }

        float4 Secondary(float2 uv)
        {
            [branch] if (((uint)tint.w & 4u) != 0) return mask.SampleLevel(linearWrap, uv, 0);
            return mask.SampleLevel(linearClamp, uv, 0);
        }

        float4 ReadImage(float2 uv)
        {
            return Primary(MappedUv(uv, image, frame));
        }

        float3 HslComponents(float3 rgb)
        {
            float hi = max(rgb.r, max(rgb.g, rgb.b));
            float lo = min(rgb.r, min(rgb.g, rgb.b));
            float range = hi - lo;
            float lightness = 0.5 * (hi + lo);
            if (range <= 1e-6) return float3(0, 0, lightness);
            float hue = hi == rgb.r ? (rgb.g - rgb.b) / range :
                hi == rgb.g ? 2 + (rgb.b - rgb.r) / range : 4 + (rgb.r - rgb.g) / range;
            return float3(frac(hue / 6), range / max(1e-6, 1 - abs(2 * lightness - 1)), lightness);
        }

        float3 BlendRgb(float3 a, float3 b, float mode)
        {
            if (mode == 1) return min(a, b);
            if (mode == 2) return a * b;
            if (mode == 6) return max(a, b);
            if (mode == 7) return a + b - a * b;
            if (mode == 9) return saturate(a + b);
            if (mode == 11) return lerp(2 * a * b, 1 - 2 * (1 - a) * (1 - b), step(0.5, a));
            if (mode == 12)
                return a + (2 * b - 1) * lerp(a * (1 - a), sqrt(a) - a, step(0.5, b));
            if (mode == 14)
            {
                float3 burn = saturate(1 - (1 - a) / max(2 * b, 1e-6)) * sign(b);
                float3 dodge = max(step(1, b), saturate(a / max(2 - 2 * b, 1e-6)));
                return lerp(burn, dodge, step(0.5, b));
            }
            if (mode == 22) return max(step(1, a), saturate(b * b / max(1e-6, 1 - a)));
            if (mode >= 26 && mode <= 29)
            {
                float3 hsl = HslComponents(a);
                float3 other = HslComponents(b);
                if (mode == 26 || mode == 28) hsl.x = other.x;
                if (mode == 27 || mode == 28) hsl.y = other.y;
                if (mode == 29) hsl.z = other.z;
                float3 rgb = saturate(abs(frac(hsl.x + float3(0, 2, 1) / 3) * 6 - 3) - 1);
                return hsl.z + (rgb - 0.5) * (1 - abs(2 * hsl.z - 1)) * hsl.y;
            }
            if (mode == 30) return max(a.r, max(a.g, a.b)) * b;
            if (mode == 31) return a + b;
            if (mode == 32) return a * (1 + b);
            return b;
        }

        float2 EyePosition(float t)
        {
            return sin(1.9 * t) + sin(2.5 * t + float2(1, 2));
        }

        float4 Advect(float2 uv, float2 drift, float cycle)
        {
            float blend = smoothstep(0.5 - motion.z, 0.5 + motion.z, abs(cycle * 2 - 1));
            return lerp(ReadImage(uv + (cycle - 0.5) * drift),
                ReadImage(uv + (frac(cycle + 0.5) - 0.5) * drift), blend);
        }

        static const float4 WindFrequencies = float4(1, -0.16161616, 0.0083333, -0.00019841);

        float WindSum(float4 angles, float power)
        {
            float4 waves = sin(angles);
            return dot(sign(waves), pow(abs(waves), power));
        }

        float2 Rotate(float2 position, float2 axis)
        {
            return position * axis.x + float2(-position.y, position.x) * axis.y;
        }

        float4 BlurTap(float2 uv, float distance)
        {
            float2 tap = uv + distance * motion.xy;
            if (effect.x == 17 && effect.w != 0) tap = MappedUv(tap, image, frame);
            return Primary(tap);
        }

        float4 Gaussian(float2 uv)
        {
            // Adjacent Gaussian taps are combined into linear samples at their weighted centers.
            if (effect.z == 2)
                return (BlurTap(uv, -1) + BlurTap(uv, 1) + 2 * BlurTap(uv, 0)) * 0.25;
            if (effect.z == 1)
                return BlurTap(uv, -3) * 0.07130343 + BlurTap(uv, -1.4091999) * 0.32139335 +
                    BlurTap(uv, 0.46943378) * 0.40448566 + BlurTap(uv, 2.3515644) * 0.20281755;
            float4 blurred = BlurTap(uv, 0) * 0.19764065;
            blurred += (BlurTap(uv, -1.4091999) + BlurTap(uv, 1.4091999)) * 0.29598551;
            blurred += (BlurTap(uv, -3.2979348) + BlurTap(uv, 3.2979348)) * 0.09353336;
            blurred += (BlurTap(uv, -5.2062901) + BlurTap(uv, 5.2062901)) * 0.01166081;
            return blurred;
        }

        float4 CombineBlur(float2 uv)
        {
            // t1 retains the input to the effect, even when t0 is several draws newer.
            float4 src = Secondary(MappedUv(uv, mask, frame));
            float2 at = uv + high.xy;
            float4 b = effect.z < 0 ? Primary(at) : Gaussian(at);
            float3 original = src.rgb / max(src.a, 1e-6);
            float3 color = b.rgb / max(b.a, 1e-6);
            float coverage = effect.w == 0 ? 1 : phaseMap.SampleLevel(linearClamp, uv, 0).r;
            float alpha = high.z == 0 ? src.a : b.a;
            if (motion.w == 0)
                return lerp(src, float4(color * alpha, alpha), coverage);
            color = high.w == 0 ? color * low.rgb : low.rgb;
            float amount = saturate(coverage * low.a * alpha);
            if (motion.w == 2) // Premultiplied blurred layer behind the original.
                return src + (1 - src.a) * float4(color, 1) * amount;
            if (motion.w == 3)
                return float4(color, 1) * amount * (1 - src.a);
            float3 blended = BlendRgb(original, color, motion.z);
            return lerp(src, float4(blended, 1), amount);
        }

        float4 BlendLayer(float2 uv)
        {
            float4 a = ReadImage(uv);
            float4 b = Secondary(MappedUv(uv, mask, high));
            float amount = saturate(motion.x);
            if (effect.w != 0)
            {
                float gradient = phaseMap.SampleLevel(linearWrap, uv, 0).r;
                // Clip the transition interval at each end of the mask's range.
                float2 bounds = saturate(gradient + float2(-low.x, low.x));
                amount = smoothstep(bounds.x, bounds.y, amount);
            }
            if (effect.z != 0) amount *= opacityMap.SampleLevel(linearClamp, uv, 0).r;
            if (motion.w != 0) return lerp(a, b, amount);
            float3 original = a.rgb / max(a.a, 1e-6);
            float3 color = b.rgb / max(b.a, 1e-6);
            return float4(lerp(a.rgb, BlendRgb(original, color, motion.z) * a.a, amount * b.a), a.a);
        }

        float4 SampleFilter(float2 uv)
        {
            if (effect.x == 16)
            {
                // Four bilinear reads integrate a 4x4 source footprint.
                float2 d = motion.xy;
                return 0.25 * (ReadImage(uv - d) + ReadImage(uv + d) +
                    ReadImage(uv + float2(d.x, -d.y)) + ReadImage(uv + float2(-d.x, d.y)));
            }
            return Gaussian(uv);
        }

        float4 SampleLayer(float2 uv)
        {
            if (effect.x == 0) return ReadImage(uv);
            if (effect.x == 15) return CombineBlur(uv);
            if (effect.x == 16 || effect.x == 17) return SampleFilter(uv);
            if (effect.x == 18) return BlendLayer(uv);
            if (effect.x == 20)
            {
                // Fold the distance to the pulse center. Smooth the pulse and
                // retain only its bright core before storing the tile.
                float seed = phaseMap.SampleLevel(linearWrap, uv * 5, 0).r;
                float distance = abs(frac(100 * seed + effect.y) * 2 - 1);
                float light = 1 - smoothstep(0, motion.x, distance);
                float core = smoothstep(0.5, 1, light);
                return float4(core.xxx, 1);
            }
            if (effect.x == 21)
            {
                float4 base = ReadImage(uv);
                float glow = Secondary(uv * motion.xy).r;
                float opacity = effect.z == 0 ? 1 : phaseMap.SampleLevel(linearClamp, uv, 0).r;
                float3 color = BlendRgb(base.rgb / max(base.a, 1e-6), low.rgb * glow, motion.z);
                return float4(lerp(base.rgb, color * base.a, opacity * motion.w), base.a);
            }
            if (effect.x == 19)
            {
                float4 now = ReadImage(uv);
                if (effect.y > 0) return now;
                float4 prior = mask.SampleLevel(linearClamp, uv, 0);
                if (effect.y < 0) return prior;
                float coverage = effect.z == 0 ? 1 : phaseMap.SampleLevel(linearClamp, uv, 0).r;
                return lerp(now, prior, coverage * (1 - motion.x));
            }
            float4 control = Secondary(uv);
            float weight = effect.z == 0 ? 1 : control.r;
            float phase = effect.y;
            float offset = 0;
            if (effect.x <= 2 && effect.w != 0) offset = phaseMap.Sample(linearClamp, uv).r * 6.28318530718;

            if (effect.x == 1)
            {
                // Water travels along the declared direction and displaces perpendicular to it.
                float impulse = sin(phase + offset + motion.z * dot(motion.xy, uv));
                float drift = pow(abs(impulse), motion.w) * sign(impulse) * low.w;
                if (high.w != 0)
                {
                    float secondary = sin(low.x + offset + high.z * dot(high.xy, uv));
                    drift *= pow(abs(secondary), high.w) * sign(secondary);
                }
                return ReadImage(uv + drift * weight * float2(motion.y, -motion.x));
            }
            if (effect.x == 2)
            {
                // The direction map stores signed RG offsets with nominal zero at 127/255.
                float displacement;
                if (low.z != 0)
                {
                    float4 angles = phase * WindFrequencies + offset;
                    float4 wave = 0.5 + 0.498 * sin(angles);
                    float4 shaped = lerp(1 - pow(1 - wave, motion.x), pow(wave, motion.y), step(0, cos(angles)));
                    displacement = dot(shaped, 0.5);
                }
                else
                {
                    displacement = 0.5 + 0.498 * sin(phase + offset);
                    displacement = cos(phase + offset) < 0 ? 1 - pow(1 - displacement, motion.x) : pow(displacement, motion.y);
                }
                displacement = saturate((displacement - motion.z) / (motion.w - motion.z));
                if (low.x == 0) displacement = 2 * displacement - 1;
                if (low.x == 2) displacement -= 1;
                float2 moved = uv + (control.rg - 0.498) * (2 * displacement * low.w);
                float4 result = ReadImage(moved);
                if (low.y != 0) result = lerp(ReadImage(uv), result, opacityMap.Sample(linearClamp, moved).r);
                return result;
            }

            if (effect.x == 4)
            {
                float alpha = motion.x * effect.y * weight;
                if (effect.w != 0) alpha *= phaseMap.Sample(linearClamp, uv).r;
                if (motion.y != 0) alpha *= opacityMap.Sample(linearClamp, uv).r;
                return ReadImage(uv) * alpha;
            }
            if (effect.x == 5)
            {
                float4 texel = ReadImage(uv);
                float3 baseColor = texel.rgb / max(1e-6, texel.a);
                float3 blended = BlendRgb(baseColor, low.rgb, motion.x);
                float outAlpha = motion.x == 0 ? 1 : texel.a;
                return float4(lerp(baseColor, blended, low.w * weight) * outAlpha, outAlpha);
            }
            if (effect.x == 6)
            {
                float transition = smoothstep(1 - motion.z, 1, 0.5 - 0.5 * cos(3.14159265 * frac(phase)));
                float2 position = lerp(EyePosition(floor(phase)), EyePosition(floor(phase) + 1), transition);
                position += motion.w * float2(sin(phase), cos(phase));
                return ReadImage(uv + position * motion.xy * weight);
            }
            if (effect.x == 7)
            {
                float2 flow = (control.rg - 0.498) * 2;
                float cycle = smoothstep(0.2, 0.8, phaseMap.Sample(linearWrap, uv * motion.y).r);
                float4 a = Advect(uv, flow * motion.x, frac(phase));
                float4 b = Advect(uv, flow * motion.x, frac(phase + 0.25));
                return lerp(ReadImage(uv), lerp(a, b, cycle), length(flow));
            }
            if (effect.x == 8)
            {
                float2 current = phase * low.xy;
                float2 first = (uv + current + phase * low.z) * motion.xy;
                float2 second = (uv * 1.333 + current - phase * low.z) * motion.xy;
                float3 a = phaseMap.Sample(linearWrap, first).rgb * 2 - 1;
                float2 b = phaseMap.Sample(linearWrap, second).rg * 2 - 1;
                float3 waveNormal = float3(a.xy + b, a.z);
                float2 displacement = waveNormal.xy * rsqrt(max(1e-8, dot(waveNormal, waveNormal)));
                return ReadImage(uv + displacement * weight * motion.z);
            }
            if (effect.x == 9)
            {
                float noise = phaseMap.Sample(linearWrap, uv * motion.z).g;
                float origin = (6.28318530718 * noise + dot(uv, low.xy)) * low.z;
                float2 bend;
                bend.x = WindSum(origin + phase * WindFrequencies, motion.w);
                bend.y = WindSum(origin + 0.4 + phase * float4(-0.5, 0.041666666, -0.0013888889, 0.000024801587), motion.w);
                return ReadImage(uv + bend * motion.xy * weight);
            }
            if (effect.x == 10)
            {
                float2 scale = float2(motion.z, 1);
                float2 local = Rotate((uv - motion.xy) * scale, low.xy);
                local.x *= motion.w;
                float coverage = 1 - smoothstep(high.x, high.y, length(local));
                float2 rotated = Rotate(local, low.zw);
                rotated.x /= motion.w;
                rotated = motion.xy + Rotate(rotated, float2(low.x, -low.y)) / scale;
                if (high.z != 0) rotated = frac(rotated);
                return lerp(ReadImage(uv), ReadImage(rotated), coverage * weight);
            }
            if (effect.x == 11)
            {
                // The light buffer retains intensity and coverage separately, unlike image layers.
                float4 base = ReadImage(uv);
                float3 original = base.rgb / max(base.a, 1e-6);
                if (motion.x == 0) return float4(control.rgb * control.a, control.a);
                float3 lit = lerp(original, BlendRgb(original, control.rgb, motion.x), control.a);
                float coverage = saturate(base.a + control.a);
                return float4(lit * coverage, coverage);
            }
            if (motion.x > 0)
            {
                float noise = phaseMap.Sample(linearWrap, float2(3, 1) * motion.y).r;
                phase = pow(phase + noise * motion.x, motion.z);
            }
            float4 source = ReadImage(uv);
            float3 color = source.rgb / max(source.a, 1e-6);
            if (high.w != 0)
            {
                float3 baseColor = color * low.rgb;
                float3 pulseColor = lerp(baseColor, BlendRgb(baseColor, color * high.rgb, motion.w), phase);
                color = max(0, lerp(color, pulseColor, weight));
            }
            float alpha = saturate(source.a * (low.w != 0 ? lerp(1, phase, weight) : 1));
            return float4(color * alpha, alpha);
        }

        float4 EffectPS(Vertex input) : SV_Target
        {
            return SampleLayer(input.uv);
        }

        float4 DirectEffectPS(Vertex input) : SV_Target
        {
            return ReadImage(input.uv);
        }

        float4 FilterPS(Vertex input) : SV_Target
        {
            return SampleFilter(input.uv);
        }

        float4 CapturePS(Vertex input) : SV_Target
        {
            float3 local = float3(input.uv - 0.5, 1);
            float w = dot(local, motion.xyz);
            if (w <= 0) return 0;
            float2 uv = float2(dot(local, low.xyz), dot(local, high.xyz)) / w * float2(0.5, -0.5) + 0.5;
            float4 scene = image.SampleLevel(linearClamp, uv, 0);
            float3 c = saturate(scene.rgb / max(scene.a, 1e-6));
            float3 srgb = lerp(c * 12.92, 1.055 * pow(c, 1.0 / 2.4) - 0.055, step(0.0031308, c));
            return float4(srgb * scene.a, scene.a);
        }

        // Four half-resolution passes, with light intensity independent of alpha throughout.
        float4 RayPS(Vertex input) : SV_Target
        {
            float2 uv = input.uv;
            if (effect.x == 12)
            {
                float4 scene = ReadImage(uv);
                float coverage = step(motion.x, dot(scene.rgb, float3(0.11, 0.59, 0.30)));
                if (effect.z != 0) coverage *= mask.Sample(linearClamp, uv).r;
                float noise = 1;
                if (effect.w != 0)
                {
                    float2 a = (uv + effect.y) * motion.y;
                    float2 b = (uv * 0.633 - 0.5 * effect.y) * float2(-motion.y, motion.y);
                    float clouds = phaseMap.Sample(linearWrap, a).r * phaseMap.Sample(linearWrap, b).r;
                    noise = smoothstep(0.5 - motion.w, 0.5 + motion.w, scene.a * lerp(1, clouds, motion.z));
                }
                return float4(scene.rgb, noise) * coverage;
            }
            if (effect.x == 13)
            {
                float2 delta = (motion.xy - (1 - motion.w) * uv) * motion.z;
                float4 sum = 0;
                int count = (int)effect.z;
                [loop] for (int i = 1; i < count; ++i)
                {
                    float fraction = (float)i / (count - 1);
                    sum += Primary(uv + delta * (1 - fraction)) * fraction;
                }
                return sum * float4(low.rgb, 1) * low.w;
            }
            return Gaussian(uv);
        }

        float3 SrgbToLinear(float3 value)
        {
            return lerp(value / 12.92, pow((value + 0.055) / 1.055, 2.4), step(0.04045, value));
        }

        // Passes 0/1 extract LDR/HDR bright areas, 2/3 resample the
        // HDR pyramid, 4/5 blur along the LDR vertical/horizontal axes.
        float4 BloomPS(Vertex input) : SV_Target
        {
            float2 uv = input.uv;
            float2 texel = effect.yz;
            if (effect.x >= 4)
            {
                float2 axis = effect.x == 4 ? float2(0, texel.y) : float2(texel.x, 0);
                // Bilinear sample pairs approximate a nine-tap Gaussian.
                float3 blurred = image.SampleLevel(linearClamp, uv, 0).rgb * 0.227027;
                blurred += 0.316216 * (image.SampleLevel(linearClamp, uv + axis * 1.384615, 0).rgb
                    + image.SampleLevel(linearClamp, uv - axis * 1.384615, 0).rgb);
                blurred += 0.070270 * (image.SampleLevel(linearClamp, uv + axis * 3.230769, 0).rgb
                    + image.SampleLevel(linearClamp, uv - axis * 3.230769, 0).rgb);
                return float4(blurred, 0);
            }
            float2 d = texel * (effect.x == 0 ? 1 : 0.5);
            float3 value = 0.25 * (image.SampleLevel(linearClamp, uv + d, 0).rgb
                + image.SampleLevel(linearClamp, uv - d, 0).rgb
                + image.SampleLevel(linearClamp, uv + float2(d.x, -d.y), 0).rgb
                + image.SampleLevel(linearClamp, uv + float2(-d.x, d.y), 0).rgb);
            if (effect.x >= 2) return float4(min(value * effect.w, 8192), 0);
            value = clamp(value, 0, 16);
            if (effect.x == 0)
                value = lerp(12.92 * value, 1.055 * pow(value, 1.0 / 2.4) - 0.055, step(0.0031308, value));
            float peak = max(value.x, max(value.y, value.z));
            float excess = peak - motion.y;
            float knee = clamp(excess + motion.z, 0, 2 * motion.z);
            float soft = knee * knee / (4 * motion.z + 1e-5);
            float weight = effect.x == 0 ? saturate(excess) : max(soft, excess) / max(peak, 1e-5);
            float3 glow = value * weight * motion.x * tint.rgb;
            return float4(effect.x == 0 ? SrgbToLinear(saturate(glow)) : glow, 0);
        }

        struct ParticleInstance
        {
            float4 x, y; // affine rows xyz, opacity and atlas blend in w
            float4 color; // tint rgb and texture encoding
            float4 first, second;
            float4 projection; // z row and focal length. Negative selects scene camera view space.
            float4 tangents; // screen projections of normalized particle right/up
        };
        StructuredBuffer<ParticleInstance> particles : register(t4);

        struct ParticleVertex
        {
            float4 position : SV_Position;
            float2 uv : TEXCOORD0;
            nointerpolation float4 color : TEXCOORD1;
            nointerpolation float4 first : TEXCOORD2;
            nointerpolation float4 second : TEXCOORD3;
            nointerpolation float2 weights : TEXCOORD4;
            nointerpolation float4 tangents : TEXCOORD5;
        };

        ParticleVertex ParticleVS(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
        {
            ParticleInstance sprite = particles[instanceId];
            ParticleVertex output;
            output.uv = float2(vertexId & 1, vertexId >> 1);
            float3 local = float3(output.uv - 0.5, 1);
            float z = dot(sprite.projection.xyz, local);
            float focal = sprite.projection.w;
            float2 xy = float2(dot(sprite.x.xyz, local), dot(sprite.y.xyz, local));
            if (focal < 0)
            {
                // Use the same view-space Z to clip-space Z,W mapping as the meshes.
                output.position = float4(xy, z * rowY.xy + rowY.zw);
            }
            else if (focal > 0)
            {
                // Perspective division is performed by the rasterizer, including interpolation
                // of UVs and clipping at the near plane for tilted quads.
                float w = 1 - z / focal;
                float farPlane = max(15000, focal + 1000);
                float depth = (w - 5 / focal) * farPlane / (farPlane - 5);
                output.position = float4(xy, depth, w);
            }
            else output.position = float4(xy, (z - rowY.z) * rowY.x + rowY.y, 1);
            output.tangents = sprite.tangents;
            output.color = sprite.color;
            output.first = sprite.first;
            output.second = sprite.second;
            output.weights = float2(sprite.x.w, sprite.y.w);
            return output;
        }

        float4 ReadParticle(float2 uv, float4 tile, float2 margin, float encoding)
        {
            float2 coordinate = tile.xy + clamp(uv * tile.zw, margin, tile.zw - margin);
            float4 texel = image.Sample(linearClamp, coordinate);
            if (encoding == 1) return float4(1, 1, 1, texel.r);
            if (encoding == 2) return float4(texel.rrr, texel.g);
            return float4(texel.rgb / max(1e-6, texel.a), texel.a);
        }

        float4 ParticleColor(ParticleVertex input, bool refractScene)
        {
            uint width, height;
            image.GetDimensions(width, height);
            float2 margin = 0.5 / float2(width, height);
            float4 value = ReadParticle(input.uv, input.first, margin, input.color.a);
            if (input.weights.y > 0)
                value = lerp(value, ReadParticle(input.uv, input.second, margin, input.color.a), input.weights.y);
            float alpha = saturate(value.a * input.weights.x);
            if (refractScene)
            {
                // t1 holds the unassociated normal and t3 holds the previous scene in linear FP16.
                float2 offset = 0;
                if (rowX.w >= 0)
                {
                    float2 st = input.first.xy + input.uv * input.first.zw;
                    float4 texel = mask.Sample(linearClamp, st);
                    float2 n = rowX.w == 8 ? texel.rg : texel.ag;
                    float coverage = rowX.w == 8 ? 1 : texel.r;
                    float bias = rowX.w >= 3 && rowX.w <= 7 ? 0.965 : 1;
                    n = n * 2 - float2(bias, 1);
                    offset = (n.x * input.tangents.xy + n.y * input.tangents.zw)
                        * (coverage * input.weights.x * rowX.z);
                }
                float3 under = max(opacityMap.Sample(linearClamp, input.position.xy * rowX.xy + offset).rgb, 0);
                value.rgb *= lerp(under * 12.92, 1.055 * pow(under, 1.0 / 2.4) - 0.055, step(0.0031308, under));
            }
            float3 light = SrgbToLinear(value.rgb * saturate(input.color.rgb)) * max(input.color.rgb, 1);
            return float4(light * alpha, alpha);
        }

        float4 ParticlePS(ParticleVertex input) : SV_Target { return ParticleColor(input, false); }
        float4 DistanceSpritePS(ParticleVertex input) : SV_Target
        {
            float distance = image.Sample(linearClamp, input.uv).r;
            float2 edge = input.tangents.xy;
            float coverage = edge.y <= edge.x ? step(edge.x, distance) : smoothstep(edge.x, edge.y, distance);
            float weight = saturate(coverage * input.weights.x);
            return float4(SrgbToLinear(saturate(input.color.rgb)) * weight, weight);
        }
        float4 RefractPS(ParticleVertex input) : SV_Target { return ParticleColor(input, true); }

        struct RopeVertex
        {
            float4 position : SV_Position;
            float2 uv : TEXCOORD0;
            float4 rgba : COLOR0;
            nointerpolation float encoding : TEXCOORD1;
        };

        RopeVertex RopeVS(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
        {
            // Each end stores a center and a signed half-width vector in clip space.
            ParticleInstance strip = particles[instanceId];
            bool end = vertexId >= 2;
            float u = vertexId & 1;
            float4 edge = end ? strip.y : strip.x;
            RopeVertex result;
            result.position = float4(edge.xy + (2 * u - 1) * edge.zw, 0, 1);
            result.uv = float2(u, end ? strip.color.y : strip.color.x);
            result.rgba = end ? strip.second : strip.first;
            result.encoding = strip.color.z;
            return result;
        }

        float4 RopePS(RopeVertex input) : SV_Target
        {
            float4 value = ReadParticle(input.uv, float4(0, 0, 1, 1), float2(0, 0), input.encoding);
            float alpha = saturate(value.a * input.rgba.a);
            float3 light = SrgbToLinear(value.rgb * saturate(input.rgba.rgb)) * max(input.rgba.rgb, 1);
            return float4(light * alpha, alpha);
        }

        float4 Composite(Vertex input, float3 srgb, float alpha)
        {
            uint flags = (uint)rowY.w;
            [branch] if (flags >= 2u)
            {
                // Sample at the rasterized destination, independent of local UV,
                // atlas crop, depth projection and clipping. The scene starts
                // opaque. Apply authored alpha once, in the shader's RGB space.
                float3 base = max(backdrop.Load(int3(input.position.xy, 0)).rgb, 0);
                float3 under = lerp(base * 12.92, 1.055 * pow(base, 1.0 / 2.4) - 0.055, step(0.0031308, base));
                float3 rgb = lerp(under, BlendRgb(under, srgb, flags >> 1), alpha);
                return float4(min(65504, SrgbToLinear(max(rgb, 0))), 1);
            }
            return float4(min(65504, SrgbToLinear(srgb)) * alpha, alpha);
        }

        float4 FinishLayer(Vertex input, float4 texel)
        {
            // Source pixels are premultiplied in sRGB. Tint straight color before linear premultiplication.
            uint flags = (uint)rowY.w;
            if ((flags & 1u) != 0) texel *= opacityMap.Sample(linearClamp, input.uv).r;
            float3 srgb = saturate(texel.rgb * tint.rgb / max(texel.a, 1e-6));
            return Composite(input, srgb, texel.a * rowX.w);
        }

        float4 LayerPS(Vertex input) : SV_Target
        {
            return FinishLayer(input, SampleLayer(input.uv));
        }

        // Keep direct reads out of the effect dispatcher. On WARP a plain
        // sample in that large program can return a coordinate or zero.
        float4 DirectLayerPS(Vertex input) : SV_Target
        {
            float4 texel;
            [branch] if (tint.w == 1)
                texel = image.Load(int3(int2(input.position.xy) + int2(motion.xy), 0));
            else texel = ReadImage(input.uv);
            return FinishLayer(input, texel);
        }
        """;

    internal const string LitImage = Code + "\n" + WallpaperMeshShaderSource.LightLayout +
        "\ncbuffer Scene : register(b1)\n" + WallpaperMeshShaderSource.CameraLayout + "\n" +
        WallpaperMeshShaderSource.Normalize + "\n" + WallpaperMeshShaderSource.Lighting + "\n" +
        WallpaperMeshShaderSource.LegacyImage + "\n" + """
        float4 ReflectionMipPS(Vertex input) : SV_Target
        {
            float3 c = max(0, image.SampleLevel(linearClamp, input.uv, 0).rgb);
            if (effect.x == 0)
                c = lerp(c * 12.92, 1.055 * pow(c, 1.0 / 2.4) - .055, step(.0031308, c));
            return float4(c, 1);
        }

        float4 LitLayerPS(Vertex input) : SV_Target
        {
            float4 texel = ReadImage(input.uv);
            float3 albedo = max(texel.rgb * tint.rgb / max(texel.a, 1e-6), 0);
            float3 position = high.xyz + (input.uv.x - .5) * motion.xyz + (.5 - input.uv.y) * low.xyz;
            uint flags = (uint)high.w;
            float3 n = Unit(cross(motion.xyz, low.xyz));
            if (flags & 16u) n = -n;
            if (flags & 64u)
            {
                float3 legacy = LegacyImageLight(position, n, albedo, motion.w, low.w, ambientHdr, lights, (int)skyCount.w);
                return Composite(input, ambientHdr.w ? legacy : saturate(legacy), texel.a * rowX.w);
            }
            float3 view = (flags & 32u) ? Unit(eyeTime.xyz - position) : float3(0,0,1);
            bool reflective = (flags & 128u) != 0;
            if (reflective)
            {
                float2 encoded = phaseMap.SampleLevel(linearClamp, input.uv, 0).rg * 2 - 1;
                float3 local = Unit(float3(encoded, sqrt(saturate(1 - dot(encoded, encoded)))));
                float sign = (flags & 16u) ? -1 : 1;
                float3 tangent = Unit(cross(low.xyz, n)) * sign;
                float3 bitangent = Unit(cross(n, motion.xyz)) * sign;
                n = local.x * tangent + local.y * bitangent + local.z * n;
            }
            float4 channels = 0;
            if (flags & 15u) channels = mask.SampleLevel(linearClamp, input.uv, 0);
            float metal = (flags & 1u) ? channels.r : motion.w;
            float rough = (flags & 2u) ? channels.g : low.w;
            float3 light = 0;
            [loop] for (int i = 0; i < (int)skyCount.w; ++i)
            {
                MeshLight source = lights[i];
                float3 l;
                float attenuation;
                float3 energy = Incident(source, position, reflective, l, attenuation);
                float nl = dot(n, l);
                if (attenuation <= 0 || nl <= 0) continue;
                energy *= reflective ? attenuation : pow(attenuation, source.directionExponent.w);
                light += energy * ShadeSurface(n, view, Unit(view + l), albedo, metal, rough, 1, nl, saturate(nl), false, 0);
            }
            float glow = (flags & 8u) ? channels.a : 0;
            light = max(light, albedo * effect.rgb * (glow * effect.w));
            float3 color = ambientHdr.rgb * albedo + light;
            if (ambientHdr.w)
            {
                float intensity = length(light);
                color = saturate(color) + light * (.5 * saturate(intensity - 2) / max(.01, intensity));
                color *= 1 + effect.rgb * (glow * max(0, effect.w - 1));
            }
            if (reflective)
            {
                float f = max(.001, dot(n, view));
                float3 offset = Unit(mul(float4(n,0), viewProjection).xyz);
                float aspect = viewport.x / viewport.y;
                float2 uv = input.position.xy * viewport.zw + offset.xy * float2(.6, -.6 * aspect) * (f*f*f*f);
                float3 previous = 0;
                [branch] if (flags & 256u)
                    previous = opacityMap.SampleLevel(linearClamp, uv, rough * effect.y).rgb;
                float3 reflected = previous * ((1 - f) * effect.x);
                color += saturate(pow(max(.001, reflected), 2 - metal)) * f;
            }
            return Composite(input, ambientHdr.w ? color : saturate(color), texel.a * rowX.w);
        }
        """;

    internal const string Canvas = Code + Rendering.ShaderCompiler.CanvasDepthCode + """
        float4 CanvasDirectLayerPS(Vertex input, out float depth : SV_Depth) : SV_Target
        {
            depth = CanvasDepth(input.position, -rowZ.w);
            return DirectLayerPS(input);
        }

        float4 CanvasLayerPS(Vertex input, out float depth : SV_Depth) : SV_Target
        {
            depth = CanvasDepth(input.position, -rowZ.w);
            return LayerPS(input);
        }

        float SpriteDepth(float4 position)
        {
            // Sprite vertices divide all four clip components by the focal
            // distance. Undo that normalization for clip W only.
            if (rowY.w > 0) position.w *= rowY.w;
            return CanvasDepth(position, rowY.w);
        }
        float4 CanvasParticlePS(ParticleVertex input, out float depth : SV_Depth) : SV_Target
        {
            depth = SpriteDepth(input.position);
            return ParticlePS(input);
        }
        float4 CanvasRefractPS(ParticleVertex input, out float depth : SV_Depth) : SV_Target
        {
            depth = SpriteDepth(input.position);
            return RefractPS(input);
        }
        float4 CanvasDistanceSpritePS(ParticleVertex input, out float depth : SV_Depth) : SV_Target
        {
            depth = SpriteDepth(input.position);
            return DistanceSpritePS(input);
        }
        """;

    internal const string CanvasLit = LitImage + Rendering.ShaderCompiler.CanvasDepthCode + """
        float4 CanvasLitLayerPS(Vertex input, out float depth : SV_Depth) : SV_Target
        {
            depth = CanvasDepth(input.position, -rowZ.w);
            return LitLayerPS(input);
        }
        """;
}
