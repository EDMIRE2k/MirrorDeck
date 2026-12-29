Texture2D<float4> rawImage : register(t0);
Texture2D<float4> previousImage : register(t1);
RWTexture2D<float4> colorOut : register(u0);
RWTexture2D<float2> motionOut : register(u1);
RWTexture2D<float> depthOut : register(u2);
RWTexture2D<float> reactiveOut : register(u3);
cbuffer Params : register(b0) { uint width, height, bottomUp, reset; }
float3 Current(int2 p)
{
    p = clamp(p, int2(0,0), int2(width,height)-1);
    if (bottomUp != 0) p.y = height-1-p.y;
    return rawImage.Load(int3(p,0)).rgb;
}
float3 Previous(int2 p)
{
    return previousImage.Load(int3(clamp(p,int2(0,0),int2(width,height)-1),0)).rgb;
}
float Error(int2 p, int2 offset)
{
    float error = 0;
    [unroll] for (int y=-1;y<=1;y++)
    [unroll] for (int x=-1;x<=1;x++)
        error += dot(abs(Current(p+int2(x,y)*3)-Previous(p+int2(x,y)*3+offset)),float3(.25,.5,.25));
    return error/9;
}
// One thread estimates a tile, then writes its 8x8 footprint. Bounded search
// and a strong stationary prior limit work and UI shimmer. This is estimated
// image motion, not engine motion/depth, and cannot recover occluded geometry.
[numthreads(8,8,1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    int2 origin = id.xy*8;
    if (any(uint2(origin) >= uint2(width,height))) return;
    int2 center = origin+4, best = 0;
    float initial = reset != 0 ? 1 : Error(center,0);
    float score = initial;
    if (reset == 0 && initial > .005)
    {
        [loop] for (int y=-16;y<=16;y+=4)
        [loop] for (int x=-16;x<=16;x+=4)
        {
            float e = Error(center,int2(x,y)) + .0001*(abs(x)+abs(y));
            if (e < score) { score=e; best=int2(x,y); }
        }
        int2 coarse=best;
        [loop] for (int dy=-2;dy<=2;dy++)
        [loop] for (int dx=-2;dx<=2;dx++)
        {
            int2 candidate=coarse+int2(dx,dy);
            float e=Error(center,candidate)+.0001*(abs(candidate.x)+abs(candidate.y));
            if (e < score) { score=e; best=candidate; }
        }
    }
    [loop] for (int y=0;y<8;y++)
    [loop] for (int x=0;x<8;x++)
    {
        int2 p=origin+int2(x,y);
        if (any(uint2(p)>=uint2(width,height))) continue;
        float3 c=Current(p);
        float stationary=reset!=0 ? 1 : max(abs(c.r-Previous(p).r),max(abs(c.g-Previous(p).g),abs(c.b-Previous(p).b)));
        float2 motion=reset!=0 || stationary<.004 ? 0 : best;
        float error=reset!=0 ? 1 : length(c-Previous(p+(int2)motion));
        colorOut[p]=float4(c,1);
        motionOut[p]=motion;
        depthOut[p]=.5;
        reactiveOut[p]=reset!=0 ? 1 : saturate((error-.03)*5);
    }
}
