using WinExSpectrumTest.Rendering;

namespace WinExSpectrumTest.Effects.Wallpapers;

// Fixed input contract shared by the asset renderer and the shader precompiler.
// Scene textures are straight RGBA. Convert only the completed source to the
// host's linear premultiplied FP16 convention, after testing coverage.
internal static partial class WallpaperMeshShaderSource
{
    // Identical layout for the model and image views of the render worker's
    // per-camera upload. Only the root register differs.
    internal const string LightLayout = """
        struct MeshLight
        {
            float4 positionType;
            float4 radianceRadius;
            float4 directionExponent;
            float4 cones;
        };
        """;
    internal const string CameraLayout = """
        {
            row_major float4x4 viewProjection;
            float4 eyeTime;
            float4 viewport;
            float4 ambientHdr;
            float4 skyCount;
            MeshLight lights[16];
            uint maxCoverage;
            float delta;
            float coverageScale;
            float padding;
        };
        """;

    internal const string Normalize = """
        float3 Unit(float3 v)
        {
            return v * rsqrt(max(dot(v,v), 1e-18));
        }
        """;

    internal const string Lighting = """
        float3 Incident(MeshLight source, float3 position, bool legacy, out float3 l, out float attenuation)
        {
            bool directional = source.positionType.w == 2;
            float3 delta = source.positionType.xyz - position;
            if (source.positionType.w == 3)
            {
                float3 segment = source.directionExponent.xyz - source.positionType.xyz;
                float t = saturate(-dot(delta, segment) / max(1e-12, dot(segment, segment)));
                delta += t * segment;
            }
            l = directional ? -source.directionExponent.xyz : Unit(delta);
            float distanceRatio = directional ? 0 : length(delta) / max(1e-6, source.radianceRadius.w);
            attenuation = saturate(1 - distanceRatio);
            if (!directional && legacy)
                attenuation = rcp(max(1e-6, distanceRatio * distanceRatio));
            if (attenuation <= 0) return 0;
            float3 energy = source.radianceRadius.rgb;
            if (source.positionType.w == 1)
            {
                float cone = dot(-l, source.directionExponent.xyz);
                float range = max(1e-6, source.cones.x - source.cones.y);
                float weight = saturate((cone - source.cones.y) / range);
                energy *= weight * weight * (3 - 2 * weight);
            }
            return energy;
        }

        float3 ShadeSurface(float3 n, float3 v, float3 h, float3 base, float metal, float rough, float3 gloss,
            float nl, float3 weight, bool rim, float2 rimControl)
        {
            float nv = saturate(dot(n,v)), nh = saturate(dot(n,h));
            float alpha4 = max(1e-6, rough * rough * rough * rough);
            float nh2 = nh * nh;
            float denominator = (1 - nh2) + nh2 * alpha4;
            float distribution = alpha4 * .318309886 / (denominator * denominator);
            float k = (rough + 1) * (rough + 1) * .125;
            float2 d = max(float2(nl, nv), .001);
            float2 visibility = d / lerp(d, 1, k);
            float3 fresnel = lerp(lerp(.04, base, metal), 1, pow(max(.001, 1 - saturate(dot(h,v))), 5));
            float3 highlight = gloss * fresnel * (distribution * visibility.x * visibility.y);
            if (rim)
            {
                float edge = pow(saturate(1 - nv), rimControl.y) * rimControl.x * weight.x;
                weight = max(weight, edge);
                metal -= saturate(edge);
            }
            highlight /= max(.001, 4 * weight * nv);
            return (base * (1 - metal) * (1 - fresnel) * .318309886 + highlight) * weight;
        }
        """;

    // genericimage2 receives four legacy point slots. The original upload
    // packs the fourth RGB across three W components after multiplying by
    // radius squared. Our validated slots already contain color * intensity.
    internal const string LegacyImage = """
        float3 LegacyImageLight(float3 position, float3 normal, float3 albedo, float metal, float rough,
            float4 ambient, MeshLight lamps[16], int count)
        {
            const float3 view = float3(0,0,1);
            float3 sum = 0;
            [loop] for (int i = 0; i < min(count, 4); ++i)
            {
                float3 toLight = lamps[i].positionType.xyz - position;
                float distance2 = max(1e-8, dot(toLight, toLight));
                float3 l = toLight * rsqrt(distance2);
                float nl = saturate(dot(normal, l));
                float4 radiance = lamps[i].radianceRadius;
                sum += ShadeSurface(normal, view, Unit(view + l), albedo, metal, rough, 1, nl, nl, false, 0)
                    * radiance.rgb * (radiance.w * radiance.w / distance2);
            }
            float3 color = max(.001, ambient.rgb) * albedo + sum;
            if (!ambient.w) return color;
            float energy = length(sum);
            return saturate(color) + sum * (.5 * saturate(energy - 2) / max(.01, energy));
        }
        """;

    internal const string Interface = LightLayout + "\ncbuffer Scene : register(b0)\n" + CameraLayout + "\n" + """
        cbuffer Model : register(b1)
        {
            row_major float4x4 world;
            row_major float4x4 normalMatrix;
            float4 tint;
            float4 surface; // metallic, roughness, half-Lambert, brightness
            uint features;
            uint addressMask;
            float determinantSign;
            float cutoff;
            float4 emissive;
            float4 frontTint;
            float4 backTint;
            float4 specular;
            float4 rimScroll;
        };
        struct MeshInput
        {
            float3 position : POSITION;
            float3 normal : NORMAL;
            float4 tangent : TANGENT;
            float2 uv : TEXCOORD0;
            float4 color : COLOR;
            float2 uv1 : TEXCOORD1;
        };
        Texture2D<float4> tex0 : register(t0);
        Texture2D<float4> tex1 : register(t1);
        Texture2D<float4> tex2 : register(t2);
        Texture2D<float4> tex3 : register(t3);
        SamplerState linearClamp : register(s0);
        SamplerState linearWrap : register(s1);
        float4 SampleMap(Texture2D<float4> tex, float2 uv, uint bit)
        {
            if (!all(isfinite(uv))) return 0;
            if ((addressMask & bit) != 0) return tex.SampleLevel(linearClamp, uv, 0);
            return tex.SampleLevel(linearWrap, uv, 0);
        }

        """ + "\n" + Normalize + "\n" + """
        float3 FromSrgb(float3 c)
        {
            c = max(0, c);
            return lerp(c / 12.92, pow((c + .055) / 1.055, 2.4), step(.04045, c));
        }
        float4 EncodeMesh(float4 color)
        {
            if (!all(isfinite(color))) discard;
            clip(color.a - cutoff);
            float alpha = (features & 1) ? 1 : saturate(color.a);
            float3 rgb = FromSrgb(ambientHdr.w ? color.rgb : saturate(color.rgb));
            return float4(min(65504, rgb) * alpha, alpha);
        }
        """;

    internal const string Varyings = """
        struct MeshVaryings
        {
            float4 position : SV_Position;
            float4 varying0 : TEXCOORD0;
            float4 varying1 : TEXCOORD1;
            float4 varying2 : TEXCOORD2;
            float4 varying3 : TEXCOORD3;
            float4 varying4 : TEXCOORD4;
            float4 varying5 : TEXCOORD5;
            float4 varying6 : TEXCOORD6;
            float4 varying7 : TEXCOORD7;
        };
        """;

    private const string Parameters = Interface + "\n" + Varyings + "\n" + """
        cbuffer Uniforms : register(b2)
        {
            float4 Constants[48];
            float4 resolution0, resolution1, resolution2, resolution3;
        };
        #define time eyeTime.w
        #define screenSize float3(viewport.xy, viewport.x * viewport.w)
        """;

    private const string Samples = """
        float4 ReadModelMap(Texture2D<float4> tex, float2 uv, uint bit)
        {
            if ((addressMask & (bit << 8)) == 0) return SampleMap(tex, uv, bit);
            // The reflected view is captured in the host's linear FP16 target.
            // Scene programs sample it with the same encoding as their albedo.
            if (!all(isfinite(uv))) return 0;
            float4 pixel = tex.SampleLevel(linearClamp, float2(uv.x, 1 - uv.y), 0);
            float3 rgb = max(pixel.rgb, 0);
            pixel.rgb = lerp(rgb * 12.92, 1.055 * pow(rgb, 1.0/2.4) - .055, step(.0031308, rgb));
            return pixel;
        }
        float4 Sample0(float2 uv) { return ReadModelMap(tex0, uv, 1); }
        float4 Sample1(float2 uv) { return ReadModelMap(tex1, uv, 2); }
        float4 Sample2(float2 uv) { return ReadModelMap(tex2, uv, 4); }
        float4 Sample3(float2 uv) { return ReadModelMap(tex3, uv, 8); }
        Texture2D<float4> mip4 : register(t4);
        Texture2D<float4> mip5 : register(t8);
        float4 Sample4(float2 uv) { return SampleMap(mip4, uv, 16); }
        float4 Sample5(float2 uv) { return SampleMap(mip5, uv, 32); }
        """;

    // Only the trusted IR emitter supplies the function body in either process.
    internal static string ModelVertexSource(string body) => Parameters + "\n" + """
        MeshVaryings MeshVS(MeshInput input)
        {
            MeshVaryings result = (MeshVaryings)0;
        """ + "\n" + body + "\nreturn result;\n}\n";

    internal static string ModelPixelSource(string body) => Parameters + "\n" + Samples + "\n" + """
        float4 MeshPS(MeshVaryings input) : SV_Target
        {
        """ + "\n" + body + "\n}\n";

    internal static string VertexIdentity() => ModelVertexSource("""
        result.position = mul(mul(float4(input.position, 1), world), viewProjection);
        result.varying0.xy = input.uv;
        """);

    internal static string PixelIdentity() =>
        ModelPixelSource("return EncodeMesh(Sample0(input.varying0.xy));");

    // A translated vertex program can move an arbitrarily small source triangle
    // over the whole viewport. Bound the *resulting* coverage before rasterization.
    internal const string Guard = Interface + "\n" + Varyings + "\n" + """
        RWByteAddressBuffer covered : register(u0);

        bool Charge(uint offset, uint units, uint limit)
        {
            if (!units) return true;
            uint previous;
            covered.InterlockedAdd(offset, units, previous);
            return previous + units <= limit;
        }

        // Near-plane and screen-edge straddlers are common on sky domes and
        // grids. Charging every such triangle as an entire screen drops valid
        // geometry. A triangle clipped against five planes has at most 8 edges.
        float PlaneDistance(float4 pos, int side)
        {
            if (side == 0) return pos.z;
            if (side == 1) return pos.w + pos.x;
            if (side == 2) return pos.w - pos.x;
            if (side == 3) return pos.w + pos.y;
            return pos.w - pos.y;
        }
        float ClippedCoverage(float4 a, float4 b, float4 c)
        {
            float4 source[8], clipped[8];
            source[0] = a;
            source[1] = b;
            source[2] = c;
            int count = 3;
            [loop] for (int side = 0; side < 5; ++side)
            {
                float4 start = source[count - 1];
                float distance = PlaneDistance(start, side);
                int next = 0;
                [loop] for (int i = 0; i < count; ++i)
                {
                    float4 end = source[i];
                    float d = PlaneDistance(end, side);
                    if ((d < 0) != (distance < 0))
                    {
                        if (next >= 8) return 1;
                        clipped[next++] = lerp(start, end, distance / (distance - d));
                    }
                    if (d >= 0)
                    {
                        if (next >= 8) return 1;
                        clipped[next++] = end;
                    }
                    start = end;
                    distance = d;
                }
                if (next < 3) return 0;
                [loop] for (int j = 0; j < next; ++j) source[j] = clipped[j];
                count = next;
            }
            if (source[count - 1].w < 1e-6) return 1;
            float2 p = .5 * source[count - 1].xy / source[count - 1].w;
            float signedArea = 0;
            float2 extent = 0;
            [loop] for (int k = 0; k < count; ++k)
            {
                if (source[k].w < 1e-6) return 1;
                float2 q = .5 * source[k].xy / source[k].w;
                signedArea += p.x * q.y - q.x * p.y;
                extent += abs(q - p);
                p = q;
            }
            float cost = .5 * abs(signedArea) + dot(extent, viewport.wz) + 2 * viewport.z * viewport.w;
            return isfinite(cost) ? saturate(cost) : 1;
        }

        [maxvertexcount(3)]
        void MeshGuard(triangle MeshVaryings face[3], inout TriangleStream<MeshVaryings> output)
        {
            float4 a = face[0].position, b = face[1].position, c = face[2].position;
            if (!all(isfinite(a)) || !all(isfinite(b)) || !all(isfinite(c))) return;
            if (all(a == b) || all(b == c) || all(c == a)) return;
            if (max(max(a.z, b.z), c.z) < 0 || min(min(a.z-a.w, b.z-b.w), c.z-c.w) > 0) return;
            if (any(max(max(abs(a), abs(b)), abs(c)) > 1e15)) return;
            float4 planes = max(max(a.xyxy * float4(1,1,-1,-1) + a.w,
                                    b.xyxy * float4(1,1,-1,-1) + b.w),
                                    c.xyxy * float4(1,1,-1,-1) + c.w);
            if (any(planes < 0)) return;
            float cost = 1;
            float4 inner = min(min(a.xyxy * float4(1,1,-1,-1) + a.w,
                                   b.xyxy * float4(1,1,-1,-1) + b.w),
                                   c.xyxy * float4(1,1,-1,-1) + c.w);
            if (any(inner < 0) || min(min(a.w,b.w),c.w) < 1e-6)
            {
                cost = ClippedCoverage(a,b,c);
                if (cost == 0) return;
            }
            else
            {
                float2 p = a.xy / a.w;
                float2 u = (b.xy / b.w - p) * .5;
                float2 v = (c.xy / c.w - p) * .5;
                float edges = dot(abs(u) + abs(v), viewport.wz) + 2 * viewport.z * viewport.w;
                float area = .5 * abs(u.x * v.y - u.y * v.x) + edges;
                if (isfinite(area)) cost = saturate(area);
            }
            // At most 2^21 triangles including reflections. Each lower bound
            // admits <= 24 screens plus one rounding unit per triangle. Thus
            // even counting all rejected charges the three totals are bounded
            // by 2^31, (24+2048)*2^20 and (24+2)*2^27+2^21 respectively.
            // Only the last counter rounds up. No retry loop or 64-bit atomics.
            float units = cost * coverageScale;
            if (!Charge(0, (uint)units >> 17, maxCoverage >> 17)) return;
            if (!Charge(4, (uint)units >> 7, maxCoverage >> 7)) return;
            if (!Charge(8, max(1u, (uint)ceil(units)), maxCoverage)) return;
            output.Append(face[0]);
            output.Append(face[1]);
            output.Append(face[2]);
        }
        """;

    internal const string BillboardQuery = Interface + "\n" + """
        float4 BillboardQueryVS(float3 local : POSITION) : SV_Position
        {
            float4 clip = mul(mul(float4(local, 1), world), viewProjection);
            // Camera-relative visibility is tested just inside the far plane.
            clip.z = .999 * clip.w;
            return clip;
        }
        """;

    // Six independent views fit one point lamp, two three-cascade suns, or
    // a mixture with spot lamps. A zero entry disables a light for this frame.
    private const string ShadowLayout = """
        cbuffer ShadowViews : register(b3)
        {
            row_major float4x4 shadowVP[6];
            int4 shadowViews[4];
            // Positive = perspective -1 / projection._43, negative =
            // orthographic -depth / width. Last two lanes are unused.
            float4 shadowScale[2];
            uint atlasWidth, tileSize, layerMask;
        };
        """;

    internal const string Caster = Interface + "\n" + ShadowLayout + "\n" + """
        cbuffer Tile : register(b4) { uint face; };
        struct CasterInput
        {
            float3 position : POSITION;
            float2 uv : TEXCOORD0;
            float4 color : COLOR;
        };
        struct CasterOutput
        {
            float4 clipPosition : SV_Position;
            float2 uv : TEXCOORD0;
            float alpha : TEXCOORD1;
            float distanceToLight : TEXCOORD2;
        };
        CasterOutput CasterVS(CasterInput input)
        {
            CasterOutput o;
            o.clipPosition = mul(mul(float4(input.position, 1), world), shadowVP[face]);
            o.uv = input.uv + rimScroll.zw * eyeTime.w;
            o.alpha = (features & 1024) ? input.color.a : 1;
            o.distanceToLight = shadowScale[face >> 2][face & 3] > 0 ? o.clipPosition.w : o.clipPosition.z;
            return o;
        }
        float ShadowOpacity(CasterOutput input)
        {
            // Mask tint consumes the texture and vertex alpha for color.
            if (features & 512) return tint.a;
            float alpha = input.alpha * tint.a;
            if (features & 2) alpha *= SampleMap(tex0, input.uv, 1).a;
            return alpha;
        }
        void CasterPS(CasterOutput input)
        {
            if (cutoff > 0) clip(ShadowOpacity(input) - cutoff);
        }

        RWByteAddressBuffer layerOutput : register(u1);
        void TranslucentCasterPS(CasterOutput input)
        {
            uint opacity = (uint)round(255 * saturate(ShadowOpacity(input)));
            float d = input.distanceToLight;
            // Linear depth avoids collapsing distant layers into the last
            // few perspective z values. Offset the footprint of the filter
            // and the low eight mantissa bits used by transmittance.
            float biased = d + 1.5 * fwidth(d) + max(1e-7, d * .00004);
            if (!opacity || !isfinite(biased) || biased <= 0) return;
            uint2 pixel = (uint2)input.clipPosition.xy;
            uint address = 16 * (pixel.y * atlasWidth + pixel.x);
            uint candidate = (asuint(biased) & 0xffffff00u) | (255u - opacity);
            // Each atomic minimum keeps the nearest item seen at that
            // position. Push only the loser forward. Equal quantized
            // depths collapse to the strongest blocker, in either order.
            [unroll] for (uint i = 0; i < 4; ++i)
            {
                uint prior;
                layerOutput.InterlockedMin(address + 4 * i, candidate, prior);
                if (prior == 0xffffffffu || (prior >> 8) == (candidate >> 8)) break;
                candidate = max(candidate, prior);
            }
        }
        """;

    private const string ShadowSampling = ShadowLayout + "\n" + """
        Texture2D<float> shadowAtlas : register(t6);
        Buffer<uint4> shadowLayers : register(t7);

        float Transmission(uint2 pixel, float distanceToLight, out float nearest)
        {
            uint4 layers = shadowLayers[pixel.y * atlasWidth + pixel.x];
            float4 distances = asfloat(min(layers, 0x7f7fffffu) & 0xffffff00u);
            float4 transmission = (layers & 255u) * (1.0 / 255);
            float4 t = distances < distanceToLight ? transmission : 1;
            nearest = distances.x;
            return (t.x * t.y) * (t.z * t.w);
        }

        int CubeFace(float3 delta)
        {
            float3 d = abs(delta);
            if (d.x >= max(d.y, d.z)) return delta.x >= 0 ? 0 : 1;
            if (d.y >= d.z) return delta.y >= 0 ? 2 : 3;
            return delta.z >= 0 ? 4 : 5;
        }
        """;

    private const string Receiver = ShadowSampling + "\n" + """
        // Return visibility and a normalized blocker separation. For a
        // perspective map, (zR-zB)*wR/(-P43) = (wR-wB)/wB.
        float2 ShadowTap(uint2 pixel, float depth, float distanceToLight, float scale, bool useLayers)
        {
            float z = shadowAtlas.Load(int3(pixel, 0));
            float visibility = z < depth ? 0 : 1;
            float gap = (depth - z) * (scale > 0 ? distanceToLight * scale : -scale);
            [branch] if (useLayers)
            {
                float nearest;
                visibility *= Transmission(pixel, distanceToLight, nearest);
                float delta = distanceToLight - nearest;
                float separation = scale > 0 ? delta / max(1e-7, nearest) : -scale * delta;
                gap = max(gap, separation);
            }
            return float2(visibility, saturate(gap));
        }

        float Visibility(int slot, float3 position, float4 lamp)
        {
            int first = shadowViews[slot >> 2][slot & 3] - 1;
            if (first < 0) return 1;
            bool sun = lamp.w == 2;
            if (lamp.w == 0) first += CubeFace(position - lamp.xyz);
            [loop] for (int level = 0; level < (sun ? 3 : 1); ++level)
            {
                int i = first + level;
                float4 h = mul(float4(position, 1), shadowVP[i]);
                if (h.w <= 0 || h.z < 0 || h.z > h.w) continue;
                float3 projected = h.xyz / h.w;
                float extent = max(abs(projected.x), abs(projected.y));
                if (extent >= (sun ? .99 : 1) || (sun && projected.z >= .99)) continue;
                uint2 origin = uint2(i & 1, i >> 1) * tileSize;
                float2 uv = (.5 + projected.xy * float2(.5, -.5)) * tileSize;
                float2 center = floor(uv);
                float scale = shadowScale[i >> 2][i & 3];
                // Share the 3x3 samples between the blocker estimate and
                // two normalized kernels. Interpolate from bilinear PCF at
                // contact to a continuous two-texel box at a distance.
                float2 filtered = 0, blockers = 0;
                [unroll] for (int y = -1; y <= 1; ++y)
                [unroll] for (int x = -1; x <= 1; ++x)
                {
                    float2 coord = center + float2(x,y);
                    uint2 pixel = origin + (uint2)clamp(coord, 0, tileSize - 1);
                    float2 tap = ShadowTap(pixel, projected.z, sun ? projected.z : h.w, scale,
                        (layerMask & (1u << slot)) != 0);
                    float2 d = abs(coord + .5 - uv);
                    float2 narrow = saturate(1 - d);
                    float2 wide = .5 * saturate(1.5 - d);
                    float2 weights = float2(narrow.x * narrow.y, wide.x * wide.y);
                    filtered += weights * tap.x;
                    blockers += weights.y * (1 - tap.x) * float2(tap.y, 1);
                }
                float softness = blockers.x / max(1e-6, blockers.y);
                float shadow = lerp(filtered.x, filtered.y, softness);
                float fade = sun && level == 2 ? saturate((extent - .9) * 10) : 0;
                return lerp(shadow, 1, fade);
            }
            return 1;
        }
        """;

    private const string CookieSampling = """
        cbuffer LightCookies : register(b5)
        {
            float4 cookieAxis[16]; // spot right vector or point scale in x, w: 0 disabled, 1 clamp, -1 wrap
            uint surfaceCookieMask;
        };
        Texture2D<float4> cookies[16] : register(t9);

        float3 ReadCookie(int slot, float2 uv)
        {
            [branch] if (cookieAxis[slot].w > 0)
                return cookies[slot].SampleLevel(linearClamp, uv, 0).rgb;
            return cookies[slot].SampleLevel(linearWrap, uv, 0).rgb;
        }

        float3 ProjectorRight(float3 right, float outer)
        {
            return right * (outer * rsqrt(max(1e-12, 1 - outer * outer)));
        }
        """;

    internal const string Code = Interface + "\n" + Lighting + "\n#ifdef MESH_COOKIES\n" + CookieSampling + "\n" + """
        // A surface modulates the angular cone with an ordinary perspective
        // projection. Volumetric samples use a wider UV scale instead.
        float3 SurfaceCookie(int slot, MeshLight lamp, float3 position)
        {
            float3 delta = position - lamp.positionType.xyz;
            float3 forward = lamp.directionExponent.xyz;
            float z = dot(delta, forward);
            if (z <= 0) return 0;
            float3 right = ProjectorRight(cookieAxis[slot].xyz, lamp.cones.y);
            float2 plane = float2(dot(right, delta), dot(cross(right, forward), delta));
            if (any(abs(plane) > z)) return 0;
            return ReadCookie(slot, .5 + float2(.5, -.5) * plane / z);
        }
        #endif
        // Matches MeshFeatures in the renderer.
        static const uint Albedo = 2, Lit = 4, NormalMap = 8, NormalRG = 16, NormalBC = 32;
        static const uint Lightmap = 64, AlphaDetail = 128, Pbr = 256, MaskTint = 512;
        static const uint VertexColor = 1024, DoubleLighting = 2048, Chroma = 4096;
        static const uint MetallicMap = 8192, RoughMap = 16384, GlowMap = 32768;
        static const uint Rim = 65536, Reflection = 131072, ReflectionMap = 262144;
        static const uint Gradient = 524288, GrayGradient = 1048576, PigmentNoise = 2097152, LegacyPbr = 4194304;
        Texture2D<float4> shadingRamp : register(t4);
        Texture2D<float4> pigmentMap : register(t8);

        struct MeshOutput
        {
            float4 position : SV_Position;
            float4 uv : TEXCOORD0;
            float3 worldPosition : TEXCOORD1;
            float3 normal : TEXCOORD2;
            float3 tangent : TEXCOORD3;
            float4 color : TEXCOORD4;
            float3 ambient : TEXCOORD5;
            float3 bitangent : TEXCOORD6;
        };

        MeshOutput MeshVS(MeshInput vertex)
        {
            MeshOutput o;
            float4 position = mul(float4(vertex.position, 1), world);
            o.position = mul(position, viewProjection);
            o.worldPosition = position.xyz;
            o.uv = float4(vertex.uv + rimScroll.zw * eyeTime.w, vertex.uv1);
            float3x3 basis = (features & Pbr) ? (float3x3)normalMatrix : (float3x3)world;
            o.normal = Unit(mul(vertex.normal, basis));
            o.tangent = Unit(mul(vertex.tangent.xyz, basis));
            float3 bitangent = cross(vertex.normal, vertex.tangent.xyz) * vertex.tangent.w;
            o.bitangent = Unit(mul(bitangent, basis));
            o.color = vertex.color;
            o.ambient = lerp(skyCount.rgb, ambientHdr.rgb, o.normal.y * .5 + .5);
            return o;
        }

        float3 SurfaceNormal(MeshOutput p)
        {
            float3 n = Unit(p.normal);
            if (!(features & NormalMap)) return n;

            float4 map = SampleMap(tex1, p.uv.xy, 2);
            float2 slope = ((features & NormalRG) ? map.rg : map.ag) * 2 - 1;
            if (features & NormalBC) slope.y += .035;
            return Unit(p.tangent * slope.x + p.bitangent * slope.y +
                p.normal * sqrt(saturate(1 - dot(slope, slope))));
        }

        // GGX normal distribution, Schlick Fresnel and separable Smith masking.
        float3 PbrLight(float3 n, float3 v, float3 l, float3 base, float metal, float rough, float3 gloss, float visibility)
        {
            float3 h = Unit(v + l);
            float nl = dot(n,l);
            if (features & DoubleLighting) nl = abs(nl);
            float3 weight = saturate(nl * visibility);
            if (features & Gradient)
            {
                weight = shadingRamp.SampleLevel(linearClamp, float2(min(nl, visibility) * .5 + .5, 0), 0).rgb;
                if (features & GrayGradient) weight = weight.rrr;
            }
            else if (nl <= 0) return 0;
            return ShadeSurface(n, v, h, base, metal, rough, gloss * visibility, nl, weight, (features & Rim) != 0,
                float2(rimScroll.x * visibility, rimScroll.y));
        }

        float3 LegacyLight(float3 n, float3 v, float3 l, float3 base, float attenuation)
        {
            float metal = surface.x, rough = surface.y;
            float exponent = lerp(400, 250, metal) * (1.01 - rough);
            float strength = (1 - rough * .9) * (.5 + .5 * metal);
            float spec = pow(saturate(dot(n, Unit(l + v))), exponent) * strength;
            float nl = dot(n,l);
            float diffuse = saturate(lerp(nl, .5 * nl + .5, surface.z));
            float edge = (1 - saturate(dot(n,v))) * pow(saturate(nl * .5 + .5), .25);
            diffuse += 2 * metal * pow(edge, 6 - 2 * metal);
            return attenuation * (base * diffuse * attenuation + spec);
        }

        float4 MeshPS(MeshOutput p) : SV_Target
        {
            float4 albedo = (features & Albedo) ? SampleMap(tex0, p.uv.xy, 1) : 1;
            if (features & VertexColor) albedo.a *= p.color.a;
            float mask = albedo.a;
            float3 n = SurfaceNormal(p);
            float3 v = Unit(eyeTime.xyz - p.worldPosition);
            float viewDot = saturate(dot(n, v));
            float3 gloss = specular.rgb;
            if (features & AlphaDetail) albedo.rgb *= 2 * SampleMap(tex0, p.uv.xy * 3, 1).a;
            if (features & MaskTint)
            {
                float value = max(albedo.r, max(albedo.g, albedo.b));
                albedo.rgb = lerp(albedo.rgb, tint.rgb * value, mask);
                albedo.a = 1;
            }
            else if (!(features & Chroma)) albedo.rgb *= tint.rgb;
            if (features & Chroma)
            {
                float amount = (features & MaskTint) ? mask : 1;
                float slope = (features & MaskTint) ? pow(viewDot, frontTint.w) : viewDot;
                albedo.rgb *= lerp(1, lerp(backTint.rgb, frontTint.rgb, slope), amount);
                gloss = lerp(1, gloss, amount);
            }
            albedo.a *= tint.a;
            clip(albedo.a - cutoff);

            float4 maps = 1;
            if (features & (MetallicMap | RoughMap | GlowMap | ReflectionMap))
                maps = SampleMap(tex2, p.uv.xy, 4);
            float metal = (features & MetallicMap) ? maps.r : surface.x;
            float rough = (features & RoughMap) ? maps.g : surface.y;
            float3 ambient = (features & Lit) ? p.ambient : 1;
            if (features & VertexColor) ambient = p.color.rgb;
            float3 illumination = 0;
            if (features & Lit)
            {
                [loop] for (int index = 0; index < (int)skyCount.w; ++index)
                {
                    MeshLight source = lights[index];
                    float3 l;
                    float attenuation;
                    float3 energy = Incident(source, p.worldPosition, (features & LegacyPbr) != 0, l, attenuation);
                    if (attenuation <= 0) continue;
        #ifdef MESH_COOKIES
                    [branch] if ((surfaceCookieMask & (1u << index)) != 0)
                        energy *= SurfaceCookie(index, source, p.worldPosition);
        #endif
                    if (index == 0 && (features & Lightmap))
                    {
                        energy *= (features & NormalMap) ? SampleMap(tex2, p.uv.zw, 4).rgb :
                            SampleMap(tex1, p.uv.zw, 2).rgb;
                    }
                    if (features & Pbr)
                    {
                        energy *= (features & LegacyPbr) ? attenuation : pow(attenuation, source.directionExponent.w);
                        float visibility = 1;
        #ifdef MESH_SHADOWS
                        visibility = Visibility(index, p.worldPosition, source.positionType);
        #endif
                        illumination += PbrLight(n, v, l, albedo.rgb, metal, rough, gloss, visibility) * energy;
                    }
                    else illumination += LegacyLight(n, v, l, albedo.rgb, attenuation) * energy;
                }
            }

            if (features & GlowMap)
                illumination = max(illumination, albedo.rgb * emissive.rgb * (maps.a * emissive.w));
            if ((features & PigmentNoise) && backTint.w != 0)
            {
                uint width, height;
                pigmentMap.GetDimensions(width, height);
                float2 uv = p.position.xy / float2(width, height);
                float3 noise = pigmentMap.SampleLevel(linearWrap, uv, 0).rgb * 2 - 1;
                float phase = dot(reflect(noise, v), n) * length(eyeTime.xyz - p.worldPosition);
                float pigment = abs(sin(9 * phase));
                illumination += (pigment * pigment * pigment - .25) * backTint.w *
                    dot(illumination, float3(.299, .587, .114));
            }
            float3 rgb = ambient * albedo.rgb + illumination;
            if ((features & Pbr) && ambientHdr.w)
            {
                float intensity = length(illumination);
                rgb = saturate(rgb) + illumination * (.5 * saturate(intensity - 2) / max(.01, intensity));
            }
            if (features & Reflection)
            {
                float2 uv = p.position.xy * viewport.zw;
                float2 distortion = n.xy * float2(.01, -.01);
                float amount = .35;
                if (features & Pbr)
                {
                    float3 projected = Unit(mul(n, (float3x3)viewProjection));
                    distortion = projected.xy * float2(1.5, -1.5 * viewport.x * viewport.w) * pow(viewDot, 4);
                    float2 fade = smoothstep(-.3, 0, min(uv + distortion, 1 - uv - distortion));
                    amount = (1 - viewDot) * specular.w * fade.x * fade.y;
                    if (features & ReflectionMap) amount *= maps.b;
                }
                float3 reflected = max(0, tex3.SampleLevel(linearClamp, uv + distortion, 0).rgb);
                reflected = lerp(12.92 * reflected, 1.055 * pow(reflected, 1.0/2.4) - .055, step(.0031308, reflected));
                rgb += (features & Pbr) ? saturate(pow(max(.001, amount * reflected), 2 - metal)) : amount * reflected;
            }
            if (ambientHdr.w && (features & GlowMap) && (features & (Lit | Reflection)))
                rgb *= 1 + emissive.rgb * (maps.a * max(0, emissive.w - 1));
            if (ambientHdr.w || !(features & Pbr)) rgb *= surface.w;
            return EncodeMesh(float4(rgb, albedo.a));
        }
        """;

    internal const string CanvasCode = Code + ShaderCompiler.CanvasDepthCode + """
        float4 CanvasMeshPS(MeshOutput p, out float depth : SV_Depth) : SV_Target
        {
            depth = CanvasDepth(p.position, padding);
            return MeshPS(p);
        }
        """;

    internal const string ShadowCode = "#define MESH_SHADOWS 1\n" + Receiver + "\n" + Code;
    internal const string ShadowCanvasCode = "#define MESH_SHADOWS 1\n" + Receiver + "\n" + CanvasCode;

    internal static string Surface(bool canvas, bool shadows, bool cookies) => (canvas, shadows, cookies) switch
    {
        (false, false, false) => Code,
        (false, true, false) => ShadowCode,
        (true, false, false) => CanvasCode,
        (true, true, false) => ShadowCanvasCode,
        (false, false, true) => "#define MESH_COOKIES 1\n" + Code,
        (false, true, true) => "#define MESH_COOKIES 1\n" + ShadowCode,
        (true, false, true) => "#define MESH_COOKIES 1\n" + CanvasCode,
        (true, true, true) => "#define MESH_COOKIES 1\n" + ShadowCanvasCode
    };

    internal const string Volume = ShadowSampling + "\n" + LightLayout + "\nstruct VolumeCamera\n" + CameraLayout + "\n" + """
        cbuffer Camera : register(b1)
        {
            VolumeCamera view;
            float4 medium[16]; // density, scattering, falloff exponent, directional distance
        };
        cbuffer Frustum : register(b0)
        {
            float4 rightNear, upFar, forward, reduced;
            float4 quality; // tier, local, directional, shadow/cookie samples
            float4 fogDistance, fogHeight; // start, extent, initial density, density change
            uint blurVertical, fogMask;
        };
        Texture2D<float> depth : register(t0);
        Texture2D<float4> radiance : register(t1);
        SamplerState linearClamp : register(s0);
        SamplerState linearWrap : register(s1);
        SamplerComparisonState compareDepth : register(s2);

        """ + "\n" + CookieSampling + "\n" + """
        float4 VolumeVS(uint id : SV_VertexID) : SV_Position
        {
            return float4(float2(id & 1, id >> 1) * 2 - 1, 0, 1);
        }

        float ViewDepth(int2 pixel)
        {
            float z = depth.Load(int3(pixel, 0));
            return rcp((1 - z) / rightNear.w + z / upFar.w);
        }

        // In the plane of the light apex and the ray, coordinates are
        // (perpendicular distance, signed distance along the ray). The
        // projected cone edges bound two half-planes a*t >= b.
        bool ClipEdge(float a, float b, inout float first, inout float last)
        {
            if (abs(a) < 1e-7) return b <= 0;
            float t = b / a;
            if (a > 0) first = max(first, t);
            else last = min(last, t);
            return first < last;
        }

        float ShadowJitter(float2 uv)
        {
            float3 seed = frac(43758.5453 * uv.xyx);
            float phase = dot(seed, seed.yzx + 19.19);
            return frac((seed.x + seed.y + 2 * phase) * (seed.z + phase));
        }

        float2 TileOrigin(int face)
        {
            return float2(face & 1, face >> 1) * tileSize;
        }

        float CompareVolume(int slot, int face, float2 uv, float z, float distanceToLight)
        {
            // Bilinear depth comparisons must not bleed across atlas tiles.
            float2 texel = TileOrigin(face) + clamp(uv * tileSize, .5, tileSize - .5);
            float2 coord = texel / float2(atlasWidth, forward.w);
            float lit = shadowAtlas.SampleCmpLevelZero(compareDepth, coord, z);
            [branch] if ((layerMask & (1u << slot)) != 0)
            {
                float nearest;
                lit *= Transmission((uint2)texel, distanceToLight, nearest);
            }
            return lit;
        }

        float SunSample(int slot, int first, float3 world)
        {
            float visibility = 1, blend = 1;
            [loop] for (int level = 0; level < 3; ++level)
            {
                int face = first + level;
                float3 p = mul(float4(world, 1), shadowVP[face]).xyz;
                float edge = max(abs(p.x), abs(p.y));
                if (edge >= .99 || p.z >= .99 || p.z < 0)
                {
                    if (blend < 1) break;
                    continue;
                }
                float sample = CompareVolume(slot, face, .5 + float2(.5, -.5) * p.xy, p.z, p.z);
                visibility = lerp(visibility, sample, blend);
                if (blend < 1 || edge <= .8) break;
                blend = smoothstep(.8, .99, edge);
            }
            return visibility;
        }

        bool HasVolumeFog()
        {
            return fogMask != 0;
        }

        float FogDensity(float4 fog, float coordinate)
        {
            // A zero extent is still enabled. Avoid 0/0 at the boundary
            // and choose the start density there (saturate(NaN) == 0).
            float t = fog.y == 0 ? (coordinate > fog.x ? 1 : 0) : saturate((coordinate - fog.x) / fog.y);
            return fog.z + fog.w * t * t;
        }

        float MediumVisibility(float distance, float height)
        {
            float d = (fogMask & 1u) ? FogDensity(fogDistance, distance) : 0;
            float h = (fogMask & 2u) ? FogDensity(fogHeight, height) : 0;
            float density = saturate(max(d, h));
            return 1 - density * density;
        }

        float DirectionalLight(int slot, int first, float4 params, float3 ray, float start, float end, float jitter)
        {
            float path = min(max(0, end - start), params.w);
            float scattering = 1 - exp(-params.x * path * .03);
            if (path <= 0 || (first < 0 && !HasVolumeFog())) return scattering;
            int count = int(first < 0 ? quality.z : quality.w);
            float total = 0, unshadowed = 0;
            [loop] for (int i = 1; i <= count; ++i)
            {
                float t = start + (i + jitter) * (path / (count + 1));
                float3 world = view.eyeTime.xyz + t * ray;
                float visible = MediumVisibility(t, world.y);
                float light = 1;
                [branch] if (first >= 0) light = SunSample(slot, first, world);
                total += visible * light;
                unshadowed += visible;
            }
            float contrast = pow(saturate(total / max(unshadowed, .0001)), 1.5);
            return scattering * contrast * (unshadowed / count);
        }

        // Clip a ray against both sides of a projected texture axis.
        bool ClipCookie(float3 delta, float3 ray, float3 edge, float3 axis, inout float first, inout float last)
        {
            float3 a = axis - edge, b = axis + edge;
            if (!ClipEdge(dot(a, ray), -dot(a, delta), first, last)) return false;
            return ClipEdge(dot(b, ray), -dot(b, delta), first, last);
        }

        // A point lamp owns all six tiles. Preserve the same full-atlas UVs
        // when no caster is visible and the depth pass has nothing to submit.
        float2 PointCookieUV(float3 v, float scale)
        {
            int side = CubeFace(v);
            float sign = (side & 1) ? -1 : 1;
            float2 xy = side < 2 ? float2(sign * v.z, v.y) :
                        side < 4 ? float2(v.x, sign * v.z) : float2(-sign * v.x, v.y);
            float d = max(abs(v.x), max(abs(v.y), abs(v.z)));
            float2 uv = .5 + xy * (scale / max(1e-8, d)) * float2(.5, -.5);
            return (uv + float2(side & 1, side >> 1)) / float2(2, 3);
        }

        float3 LocalLight(int slot, int face, MeshLight lamp, float4 params, float3 ray, float start, float end, float jitter)
        {
            float radius = lamp.radianceRadius.w * .99;
            float3 delta = view.eyeTime.xyz - lamp.positionType.xyz;
            float center = -dot(delta, ray);
            float3 offset = delta + center * ray;
            float d2 = dot(offset, offset);
            float first = start - center, last = end - center;
            bool spot = lamp.positionType.w == 1;
            float3 axis = lamp.directionExponent.xyz;
            float outer = lamp.cones.y;
            float4 map = cookieAxis[slot];
            bool cookie = map.w != 0;
            float3 horizontal = 0, vertical = 0;
            if (cookie && spot)
            {
                // The projector is a square perspective frustum, not the
                // ordinary circular cone. Radius falloff still uses 3D length.
                horizontal = ProjectorRight(map.xyz, outer);
                vertical = cross(horizontal, axis);
                if (!ClipCookie(offset, ray, horizontal, axis, first, last)) return 0;
                if (!ClipCookie(offset, ray, vertical, axis, first, last)) return 0;
                float q = dot(axis, ray), p = dot(axis, offset);
                if (!ClipEdge(q, .05 - p, first, last)) return 0;
                if (!ClipEdge(-q, p - max(.06, lamp.radianceRadius.w), first, last)) return 0;
            }
            else
            {
                float span2 = radius * radius - d2;
                if (span2 <= 0) return 0;
                float span = sqrt(span2);
                first = max(first, -span);
                last = min(last, span);
            }
            if (last <= first) return 0;
            if (spot && !cookie)
            {
                float d = sqrt(d2);
                float p = dot(axis, offset) / max(d, 1e-12);
                float q = dot(axis, ray);
                float overlap = p*p + q*q - outer*outer;
                if (overlap <= 0) return 0;
                float sine = sqrt(overlap);
                if (!ClipEdge(p*outer + q*sine, d*(q*outer - p*sine), first, last)) return 0;
                if (!ClipEdge(q*sine - p*outer, -d*(q*outer + p*sine), first, last)) return 0;
            }

            float3 total = 0;
            int count = int(face >= 0 || cookie ? quality.w : quality.y);
            float stride = (last - first) / (count + 1);
            if (face < 0) jitter = 0;
            [loop] for (int i = 1; i <= count; ++i)
            {
                float t = first + (i + jitter) * stride;
                float3 local = offset + t * ray;
                float distance = sqrt(d2 + t*t);
                float falloff = params.z > 0 ? pow(saturate(1 - distance / radius), params.z) : 1;
                if (spot && !cookie)
                {
                    float angle = dot(axis, local) / max(distance, 1e-12);
                    falloff *= smoothstep(outer, max(outer + 1e-6, lamp.cones.x), angle);
                }
                float2 uv = 0;
                [branch] if (face >= 0)
                {
                    int tile = face + (spot ? 0 : CubeFace(local));
                    float4 h = mul(float4(local + lamp.positionType.xyz, 1), shadowVP[tile]);
                    float3 p = h.xyz / max(1e-8, h.w);
                    uv = .5 + p.xy * (spot ? float2(.525, -.525) : float2(.5, -.5));
                    if (h.w > 0 && p.z > 0 && p.z <= 1)
                        falloff *= CompareVolume(slot, tile, uv, p.z, h.w);
                    if (!spot) uv = (TileOrigin(tile) + uv * tileSize) / float2(atlasWidth, forward.w);
                }
                else if (cookie && spot)
                {
                    float2 plane = float2(dot(horizontal, local), dot(vertical, local));
                    uv = .5 + float2(.525, -.525) * plane / max(1e-8, dot(axis, local));
                }
                else if (cookie) uv = PointCookieUV(local, map.x);
                // Stock local lights multiply by ApplyFogAlpha(falloff), so
                // the attenuation is squared before tinting, even in clear air.
                if (HasVolumeFog())
                    falloff *= falloff * MediumVisibility(center + t, local.y + lamp.positionType.y);
                float3 tint = 1;
                [branch] if (cookie) tint = ReadCookie(slot, uv);
                total += falloff * tint;
            }
            float path = (last - first) / radius * (spot ? 1 : .5);
            return (total / count) * (1 - exp(-params.x * path));
        }

        float4 VolumePS(float4 position : SV_Position) : SV_Target
        {
            float2 uv = position.xy * reduced.zw;
            float z = ViewDepth(int2(uv * view.viewport.xy));
            float2 ndc = uv * float2(2, -2) + float2(-1, 1);
            float3 direction = forward.xyz + ndc.x * rightNear.xyz + ndc.y * upFar.xyz;
            float scale = length(direction);
            float start = rightNear.w * scale, end = z * scale;
            float3 ray = direction / scale;
            float3 sum = 0;
            float jitter = ShadowJitter(uv);
            [loop] for (int i = 0; i < int(view.skyCount.w); ++i)
            {
                float4 params = medium[i];
                if (params.x <= 0) continue;
                MeshLight lamp = view.lights[i];
                int face = forward.w > 0 ? shadowViews[i >> 2][i & 3] - 1 : -1;
                float3 factor;
                if (lamp.positionType.w == 2)
                    factor = DirectionalLight(i, face, params, ray, start, end, jitter);
                else factor = LocalLight(i, face, lamp, params, ray, start, end, jitter);
                sum += lamp.radianceRadius.rgb * (.25 * params.y * factor);
            }
            // Store linear depth logarithmically so a distant far plane fits FP16.
            return float4(min(sum, 65504), log2(z));
        }

        float DepthWeight(float target, float sampleLogDepth)
        {
            float dz = (exp2(sampleLogDepth) - target) / max(.01, .02 * target);
            return rcp(1 + dz * dz);
        }

        float4 VolumeTap(int2 pixel)
        {
            return radiance.Load(int3(clamp(pixel, 0, int2(reduced.xy) - 1), 0));
        }

        float4 VolumeBlurPS(float4 position : SV_Position) : SV_Target
        {
            int2 pixel = int2(position.xy);
            float4 center = VolumeTap(pixel);
            // Preserve center depth for the combine pass. Tiers 1 and 2
            // split the binomial kernel across two passes, tier 4 cannot.
            [branch] if (quality.x < 3)
            {
                int2 axis = blurVertical ? int2(0, 1) : int2(1, 0);
                float3 sides = VolumeTap(pixel + axis).rgb + VolumeTap(pixel - axis).rgb;
                return float4(.5 * center.rgb + .25 * sides, center.a);
            }
            float target = exp2(center.a);
            float3 sum = 4 * center.rgb;
            float weight = 4;
            [unroll] for (int y = -1; y <= 1; ++y)
            [unroll] for (int x = -1; x <= 1; ++x)
            {
                if (x == 0 && y == 0) continue;
                float4 tap = VolumeTap(pixel + int2(x, y));
                float w = DepthWeight(target, tap.a) * (x == 0 || y == 0 ? 2 : 1);
                sum += w * tap.rgb;
                weight += w;
            }
            return float4(sum / weight, center.a);
        }

        float3 UpscaleVolume(float2 position)
        {
            float2 uv = position * view.viewport.zw;
            [branch] if (quality.x == 1) return radiance.SampleLevel(linearClamp, uv, 0).rgb;
            float target = ViewDepth(int2(position));
            uv = uv * reduced.xy - .5;
            float2 phase = frac(uv);
            float3 sum = 0;
            float weight = 0;
            [unroll] for (int i = 0; i < 4; ++i)
            {
                int2 corner = int2(i & 1, i >> 1);
                float4 tap = VolumeTap(int2(floor(uv)) + corner);
                float2 bilinear = lerp(1 - phase, phase, corner);
                float w = bilinear.x * bilinear.y * DepthWeight(target, tap.a);
                weight += w;
                sum += w * tap.rgb;
            }
            return sum / max(1e-5, weight);
        }

        float4 VolumeCombinePS(float4 position : SV_Position) : SV_Target
        {
            float3 sum = UpscaleVolume(position.xy);
            float energy = max(sum.x, max(sum.y, sum.z));
            float opacity = 1 - exp(-energy);
            float3 color = sum / max(energy, 1e-4);
            float3 linearColor = lerp(color / 12.92, pow((color + .055) / 1.055, 2.4), step(.04045, color));
            return float4(linearColor * opacity, opacity);
        }
        """;
}

