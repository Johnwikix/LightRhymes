namespace WinExSpectrumTest.Effects.Sonic.Community;

// The complete prelude, author source and stage wrapper participate in the shader cache key.
internal static class SonicShaderApi
{
    internal const string Header = """
        cbuffer SonicFrame : register(b0) {
            float4 clockData; // seconds, delta, frame number, reset
            float4 viewport;  // input width/height, overlay width/height
            float4 lens;      // near, far, vertical FOV in radians, temporal
            float4 jitter;    // jitter in input pixels, pulse and meteor strength on trigger
            float4 controls[4];
            float4 uniforms[16];
            float4 builtinView[4]; // position, right, up, forward
            float4 sceneUniforms[16];
        };
        cbuffer SonicAudio : register(b1) { float4 audioBands[128]; float4 features[16]; };
        float band(uint i) { return i < 512 ? audioBands[i >> 2][i & 3] : 0; }
        float feature(uint i) { return i < 64 ? features[i >> 2][i & 3] : 0; }
        float param(uint i) { return i < 16 ? controls[i >> 2][i & 3] : 0; }
        Texture2D<float4> sceneColor : register(t0);
        Texture2D<float> sceneDepth : register(t1);
        Texture2D<float4> input0 : register(t2);
        Texture2D<float4> input1 : register(t3);
        Texture2D<float4> input2 : register(t4);
        Texture2D<float4> input3 : register(t5);
        Texture2D<float4> input4 : register(t6);
        Texture2D<float4> input5 : register(t7);
        Texture2D<float4> input6 : register(t8);
        Texture2D<float4> input7 : register(t9);
        SamplerState linearClamp : register(s0);
        SamplerState linearWrap : register(s1);
        SamplerState pointClamp : register(s2);
        struct SonicVertex {
            float4 clip;
            float4 previous;
            float4 a;
            float4 b;
            float4 c;
        };
        struct SonicVaryings {
            float4 position : SV_Position;
            float4 currentClip : TEXCOORD0;
            float4 previousClip : TEXCOORD1;
            float4 a : TEXCOORD2;
            float4 b : TEXCOORD3;
            float4 c : TEXCOORD4;
        };
        float4 SonicColor(float4 value) {
            return all(isfinite(value)) ? float4(clamp(value.rgb, 0, 64), saturate(value.a)) : 0;
        }
        """;

    internal const string Compute = """
        RWTexture2D<float4> sonicOutput : register(u0);
        [numthreads(8,8,1)]
        void SonicCS(uint3 id : SV_DispatchThreadID) {
            uint w,h;
            sonicOutput.GetDimensions(w,h);
            if (id.x >= w || id.y >= h) return;
            float4 value = update(id.xy, uint2(w,h));
            sonicOutput[id.xy] = all(isfinite(value)) ? clamp(value, -1e12, 1e12) : 0;
        }
        """;

    internal const string Fullscreen = """
        void SonicVS(uint id : SV_VertexID, out float4 pos : SV_Position, out float2 uv : TEXCOORD0) {
            uv = float2((id << 1) & 2, id & 2);
            pos = float4(uv * float2(2,-2) + float2(-1,1), 0, 1);
        }
        float4 SonicPS(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target {
            return SonicColor(image(uv));
        }
        """;

    internal const string Mesh = """
        SonicVaryings SonicVS(uint id : SV_VertexID, uint instance : SV_InstanceID) {
            SonicVertex v = vertex(id, instance);
            SonicVaryings o;
            o.currentClip = o.position = v.clip;
            o.previousClip = clockData.w > .5 ? v.clip : v.previous;
            o.a = v.a;
            o.b = v.b;
            o.c = v.c;
            if (lens.w > .5 && SONIC_OVERLAY == 0)
                o.position.xy += float2(jitter.x,-jitter.y) * 2 / viewport.xy * v.clip.w;
            return o;
        }
        """;

    internal const string Pixel = """
        float4 SonicPS(SonicVaryings v) : SV_Target { return SonicColor(pixel(v)); }
        """;

    internal const string TemporalPixel = """
        struct SonicTargets { float4 color : SV_Target0; float2 motion : SV_Target1; float reactive : SV_Target2; };
        SonicTargets SonicPS(SonicVaryings v) {
            SonicTargets o;
            o.color = SonicColor(pixel(v));
            float2 prev = v.previousClip.xy / max(v.previousClip.w, 1e-5);
            float2 curr = v.currentClip.xy / max(v.currentClip.w, 1e-5);
            float2 speed = (prev - curr) * float2(.5,-.5) * viewport.xy;
            bool bad = v.previousClip.w <= 0 || !all(isfinite(speed));
            o.motion = bad ? 0 : clamp(speed, -32768, 32768);
            o.reactive = bad ? 1 : saturate(1 - o.color.a);
            o.color.a = 1;
            return o;
        }
        """;
}
