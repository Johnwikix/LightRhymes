namespace WinExSpectrumTest.Effects.Wallpapers;

internal static class WallpaperShaderSource
{
    internal const string Code = """
        cbuffer Layer : register(b0)
        {
            float4 rowX; // clip-space affine row xyz, opacity w
            float4 rowY;
            float4 tint;
            float4 effect; // selector, phase/pulse, mask enabled, phase map enabled
            float4 motion;
            float4 low;
            float4 high;
            float4 frame; // Atlas: normalized offset and extent. Source: pixel origin, -width, height.
        };
        Texture2D<float4> image : register(t0);
        Texture2D<float4> mask : register(t1);
        Texture2D<float4> phaseMap : register(t2);
        Texture2D<float4> opacityMap : register(t3);
        SamplerState linearClamp : register(s0);
        SamplerState linearWrap : register(s1);

        struct Vertex
        {
            float4 position : SV_Position;
            float2 uv : TEXCOORD0;
        };

        Vertex LayerVS(uint id : SV_VertexID)
        {
            Vertex output;
            output.uv = float2(id & 1, id >> 1);
            float3 local = float3(output.uv - 0.5, 1);
            output.position = float4(dot(rowX.xyz, local), dot(rowY.xyz, local), 0, 1);
            return output;
        }

        float4 ReadImage(float2 uv)
        {
            if (frame.z > 0)
            {
                uint width, height;
                image.GetDimensions(width, height);
                float2 margin = 0.5 / float2(width, height);
                uv = frame.xy + clamp(uv * frame.zw, margin, frame.zw - margin);
            }
            else if (frame.z < 0)
            {
                // The crop keeps one transparent guard texel at every cut edge. Clamping
                // those edges reconstructs the removed transparent area for bilinear reads.
                uint width, height;
                image.GetDimensions(width, height);
                // Match the D3D subtexel grid before changing coordinate systems. Otherwise
                // the same point in a cropped and a full texture can round to opposite taps.
                precise float2 logical = uv * float2(-frame.z, frame.w);
                uv = (round(logical * 256) / 256 - frame.xy) / float2(width, height);
            }
            return image.Sample(linearClamp, uv);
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

        float4 SampleLayer(float2 uv)
        {
            if (effect.x == 0) return ReadImage(uv);
            float4 control = mask.Sample(linearClamp, uv);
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

        float4 BlurTap(float2 uv, float distance)
        {
            return image.SampleLevel(linearClamp, uv + distance * motion.xy, 0);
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
                    sum += image.SampleLevel(linearClamp, uv + delta * (1 - fraction), 0) * fraction;
                }
                return sum * float4(low.rgb, 1) * low.w;
            }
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

        float3 SrgbToLinear(float3 value)
        {
            return lerp(value / 12.92, pow((value + 0.055) / 1.055, 2.4), step(0.04045, value));
        }

        struct ParticleInstance
        {
            float4 x, y; // affine rows xyz, opacity and atlas blend in w
            float4 color; // tint rgb and texture encoding
            float4 first, second;
            float4 projection; // local UV to world Z, focal length (zero for orthographic)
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
            if (focal > 0)
            {
                // Perspective division is performed by the rasterizer, including interpolation
                // of UVs and clipping at the near plane for tilted quads.
                float w = 1 - z / focal;
                float farPlane = max(15000, focal + 1000);
                float depth = (w - 5 / focal) * farPlane / (farPlane - 5);
                output.position = float4(xy, depth, w);
            }
            else output.position = float4(xy, saturate(0.5 - z / 20000), 1);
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

        float4 LayerPS(Vertex input) : SV_Target
        {
            // Source pixels are premultiplied in sRGB. Tint straight color before linear premultiplication.
            float4 texel = tint.w == 1 ? image.Load(int3(int2(input.position.xy) + int2(motion.xy), 0)) : SampleLayer(input.uv);
            if (rowY.w != 0) texel *= opacityMap.Sample(linearClamp, input.uv).r;
            float3 srgb = saturate(texel.rgb * tint.rgb / max(texel.a, 1e-6));
            float3 linearColor = SrgbToLinear(srgb);
            float alpha = texel.a * rowX.w;
            return float4(linearColor * alpha, alpha);
        }
        """;
}
