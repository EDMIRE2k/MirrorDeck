// One block search per pair of processed frames. All intermediate views reuse it.
Texture2D<float4> Before : register(t0);
Texture2D<float4> After  : register(t1);
Texture2D<float4> Flow   : register(t2);
SamplerState LinearClamp : register(s1);
cbuffer Interpolation : register(b0)
{
    float2 Pixel;
    float Time;
    float SearchScale;
};

float4 VSMain(uint id : SV_VertexID) : SV_POSITION
{
    return float4((id & 1) * 4.0 - 1.0, 1.0 - (id >> 1) * 4.0, 0, 1);
}

float Difference(float3 a, float3 b)
{
    return dot(abs(a-b), float3(.25,.60,.15));
}

float Error(float2 uv, float2 delta)
{
    return Difference(Before.SampleLevel(LinearClamp, uv-delta, 0).rgb,
                      After.SampleLevel(LinearClamp, uv+delta, 0).rgb);
}

float Patch(float2 uv, float2 motion)
{
    float2 d = motion * (.5 * SearchScale) * Pixel;
    float2 h = float2(3.25,0)*Pixel;
    float2 v = float2(0,3.25)*Pixel;
    return (Error(uv,d) * 2.0 + Error(uv+h,d) + Error(uv-h,d) + Error(uv+v,d) + Error(uv-v,d)) / 6.0;
}

// Symmetric search avoids forward-warp holes. A small penalty keeps flat or
// repeating details stationary when two candidate displacements tie.
float4 Estimate(float4 pos : SV_POSITION) : SV_TARGET
{
    float2 uv = pos.xy * 8.0 * Pixel;
    float initial = Patch(uv,0);
    if (initial < .004) return float4(.5,.5,0,0);
    float2 best = 0;
    float score = initial;
    [loop] for (float stepPx = 16.0; stepPx >= 1.0; stepPx *= .5)
    {
        float2 base = best;
        // Also consider the four axes about zero. Fast repetitive patterns can
        // otherwise pull every refinement into a distant local minimum.
        if (any(base != 0))
        {
            [unroll] for (int axis = 0; axis < 4; axis++)
            {
                float2 unit = axis < 2 ? float2(1,0) : float2(0,1);
                float2 alternate = unit * (axis % 2 == 0 ? stepPx : -stepPx);
                float cost = Patch(uv, alternate) + stepPx*.0007;
                if (cost < score) { score = cost; best = alternate; }
            }
        }
        [unroll] for (int y=-1; y<=1; ++y)
        [unroll] for (int x=-1; x<=1; ++x)
        {
            if (x==0 && y==0) continue;
            float2 candidate = base + float2(x,y)*stepPx;
            float cost = Patch(uv, candidate) + dot(abs(candidate), float2(.0007,.0007));
            if (cost < score) { score = cost; best = candidate; }
        }
        if (score < .0001) break;
    }
    float reliability = (1.0-smoothstep(.04,.19,score)) * saturate((initial-score)*30.0);
    return float4((best*4.0+128.0)/255.0, reliability, saturate(initial*12));
}

float4 Interpolate(float4 pos : SV_POSITION) : SV_TARGET
{
    int3 coord = int3(pos.xy,0);
    float4 b = After.Load(coord);
    [branch] if (Time >= 1.0) return b;
    float4 a = Before.Load(coord);
    [branch] if (Difference(a.rgb,b.rgb) < .004) return a;
    uint w,h;
    Flow.GetDimensions(w,h);
    float4 field = Flow.SampleLevel(LinearClamp,pos.xy/(8.0*float2(w,h)),0);
    float2 motion = ((field.xy*255.0-128.0)*.25) * SearchScale * Pixel;
    float2 uv = pos.xy * Pixel;
    float3 l = Before.SampleLevel(LinearClamp,uv-Time*motion,0).rgb;
    float3 r = After.SampleLevel(LinearClamp,uv+(1.0-Time)*motion,0).rgb;
    float confidence = smoothstep(.12,.75,field.z)*(1-smoothstep(.06,.24,Difference(l,r)));
    // Occluded areas use the nearest real sample, never an unbounded history.
    float3 fallback = Time < .5 ? a.rgb : b.rgb;
    return float4(lerp(fallback,lerp(l,r,Time),confidence),1);
}
