// Copyright (c) 2026 chthollyphile; AGPL-3.0. Folia dual-filter bloom, D3D12 adaptation.
Texture2D<float4> Source:register(t0);
Texture2D<float4> Add:register(t1);
Texture2D<float4> Backdrop:register(t2);
SamplerState LinearClamp:register(s0);
cbuffer Filter:register(b0) { float4 Pixel; float4 Options; };
struct Vertex {float4 position:SV_Position;float2 uv:TEXCOORD0;};
Vertex VS(uint id:SV_VertexID) { Vertex v;v.uv=float2((id<<1)&2,id&2);v.position=float4(v.uv*float2(2,-2)+float2(-1,1),0,1);return v;}
float4 Tap(float2 uv) {return Source.SampleLevel(LinearClamp,clamp(uv,Pixel.xy*.5,1-Pixel.xy*.5),0);}
// Machi works in scene-linear radiance. Extract a smooth, hue-preserving
// fraction of the incident light and scatter it just once in CombineLinear.
float3 LensEnergy(float3 rgb)
{
    rgb = max(rgb, 0);
    float luma = dot(rgb, float3(.2126, .7152, .0722));
    float value = lerp(luma, max(rgb.r, max(rgb.g, rgb.b)), .35);
    float knee = max(Pixel.w, .0001);
    float x = clamp(value - Pixel.z + knee, 0, 2 * knee);
    float excess = max(x * x / (4 * knee), value - Pixel.z);
    return rgb * saturate(excess / max(value, .0001));
}

float3 LensTap(float2 uv)
{
    // Mirror the footprint at the film gate. Extending a bright border
    // texel into a whole half-plane produces a visible band on wide levels.
    float3 color = Source.SampleLevel(LinearClamp, 1 - abs(1 - abs(uv)), 0).rgb;
    return Options.x > .5 ? LensEnergy(color) : color;
}

float4 LensDown(float2 uv)
{
    float2 h = Pixel.xy, v = float2(h.x, -h.y);
    // Thirteen taps integrate four overlapping squares. Each downsample
    // has unit gain, including the first level with the soft prefilter.
    float3 core = LensTap(uv) * 4;
    float3 inner = LensTap(uv+h) + LensTap(uv-h) + LensTap(uv+v) + LensTap(uv-v);
    float3 axis = LensTap(uv+2*h.xx*float2(1,0)) + LensTap(uv-2*h.xx*float2(1,0))
                + LensTap(uv+2*h.yy*float2(0,1)) + LensTap(uv-2*h.yy*float2(0,1));
    float3 outer = LensTap(uv+2*h) + LensTap(uv-2*h) + LensTap(uv+2*v) + LensTap(uv-2*v);
    return float4((core + 4*inner + 2*axis + outer) / 32, 0);
}

float4 LensUp(float2 uv)
{
    float2 h = .82 * Pixel.xy, x = float2(h.x, 0), y = float2(0, h.y);
    float3 core = LensTap(uv) * 4;
    float3 axis = LensTap(uv+x) + LensTap(uv-x) + LensTap(uv+y) + LensTap(uv-y);
    float3 corners = LensTap(uv+x+y) + LensTap(uv+x-y) + LensTap(uv-x+y) + LensTap(uv-x-y);
    float3 coarse = (core + 2*axis + corners) / 16;
    float3 fine = Add.SampleLevel(LinearClamp, uv, 0).rgb;
    // A slightly longer red tail gives a warm fringe on hot filaments.
    // Weighting the two levels as a partition preserves each channel.
    float3 scatter = Options.y + float3(.042, 0, -.014) * (1 - Options.y);
    return float4(lerp(fine, coarse, scatter), 0);
}

float4 Down(Vertex v):SV_Target {
 [branch] if (Options.w>.5) return LensDown(v.uv);
 float2 uv=v.uv,hp=Pixel.xy;
 float4 c=(Tap(uv)*4+Tap(uv-hp)+Tap(uv+hp)+Tap(uv+float2(hp.x,-hp.y))+Tap(uv-float2(hp.x,-hp.y)))/8;
 if(Options.x>.5){float br=max(c.r,max(c.g,c.b)),knee=max(Pixel.w,.0001);float soft=clamp(br-Pixel.z+knee,0,2*knee);soft=soft*soft/(4*knee);float contrib=max(soft,br-Pixel.z)/max(br,.0001);c*=saturate(contrib);}
 return c;
}
float4 Up(Vertex v):SV_Target {
 [branch] if (Options.w>.5) return LensUp(v.uv);
 float2 uv=v.uv,hp=Pixel.xy;
 float4 sum=Tap(uv+float2(-hp.x*2,0))+Tap(uv+float2(-hp.x,hp.y))*2+Tap(uv+float2(0,hp.y*2))+Tap(uv+hp)*2;
 sum+=Tap(uv+float2(hp.x*2,0))+Tap(uv+float2(hp.x,-hp.y))*2+Tap(uv+float2(0,-hp.y*2))+Tap(uv-hp)*2;
 return sum/12+Add.SampleLevel(LinearClamp,uv,0)*Options.y;
}
float4 Combine(Vertex v):SV_Target {
 float4 base=Source.SampleLevel(LinearClamp,v.uv,0),glow=Add.SampleLevel(LinearClamp,v.uv,0)*Options.z;
 if(Options.x>.5) glow.rgb*=float3(1,.95,.98);
 float3 highlights=0;
 if(Options.y>.5) {
  // Alpha still describes coverage. Only the authored light above that coverage
  // bypasses the diffuse film shoulder. Its blur adds a small scattering term.
  float3 core=base.rgb*min(1,base.a/max(.0001,max(base.r,max(base.g,base.b))));
  float3 halo=glow.rgb*min(1,glow.a/max(.0001,max(glow.r,max(glow.g,glow.b))));
  highlights=base.rgb-core+(glow.rgb-halo)*.12;
  base.rgb=core;
  glow.rgb=halo;
 }
 float3 rgb=base.rgb+glow.rgb*(1-base.a*.5);
 float peak=max(rgb.r,max(rgb.g,rgb.b));if(peak>1)rgb=lerp(rgb/peak,1,.2*(1-1/peak));
 float a=base.a+max(glow.r,max(glow.g,glow.b))*(1-base.a);a=min(max(a,max(rgb.r,max(rgb.g,rgb.b))),1);
 return float4(rgb+Backdrop.SampleLevel(LinearClamp,v.uv,0).rgb*Options.w*(1-a)+highlights,1);
}

// The normalised point spread function redistributes light from the core.
// Keep the HDR peak mask independent of the filter and preserve board ink.
float4 CombineLinear(Vertex v) : SV_Target
{
    float4 base = Source.SampleLevel(LinearClamp, v.uv, 0);
    float3 bloom = Add.SampleLevel(LinearClamp, v.uv, 0).rgb;
    float3 core = LensEnergy(base.rgb);
    float3 rgb = base.rgb + Options.z * (bloom - core);
    [branch] if (Options.w > 0)
    {
        float3 flare = bloom;
        float mass = 1;
        float stride = Pixel.x / (640 * Pixel.y);
        [unroll] for (int i = 1; i <= 16; i++)
        {
            float2 offset = float2(stride * i, 0);
            float weight = exp2(-.040 * i * i);
            float2 left = 1 - abs(1 - abs(v.uv - offset));
            float2 right = 1 - abs(1 - abs(v.uv + offset));
            flare += weight * (Add.SampleLevel(LinearClamp, left, 0).rgb + Add.SampleLevel(LinearClamp, right, 0).rgb);
            mass += 2 * weight;
        }
        rgb += Options.w * float3(.82, .91, 1) * (flare / mass - core);
    }
    return float4(max(0, rgb), base.a);
}
