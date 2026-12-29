// A strip of 2D slices lets both DX11 and DX12 use the same sampler and shader.
float3 GradeLut(float3 rgb)
{
    float n = grade.y;
    float3 p = saturate(rgb) * (n - 1.0);
    float slice = floor(p.b);
    float2 uv = (float2(p.r + slice * n, p.g) + .5) / float2(n*n, n);
    float3 a = lutTex.SampleLevel(linearSampler, uv, 0).rgb;
    float3 b = lutTex.SampleLevel(linearSampler, uv + float2(1/n,0), 0).rgb;
    return lerp(rgb, lerp(a,b,frac(p.b)), grade.z);
}

float3 FinishColor(float3 c)
{
    float3 gain = channels.rgb + float3(balance.x*.20 + balance.y*.08, -balance.y*.14, -balance.x*.20 + balance.y*.08);
    c *= gain;
    float y = dot(c, float3(.2126,.7152,.0722));
    float vivid = 1 - saturate(max(c.r,max(c.g,c.b))-min(c.r,min(c.g,c.b)));
    c = y + (c-y) * (1 + balance.z*vivid);
    // The five independent curve weights sum to one. A neutral curve is exact.
    float m = saturate(y);
    float a = 1-m, a2 = a*a, b2 = m*m;
    c += .30 * (dot(curve, float4(a2*a2,4*m*a2*a,4*a*m*b2,b2*b2)) + channels.w*6*a2*b2);
    [branch] if (highlight.z > 0)
    {
        // The three wheels tilt chroma within smooth, overlapping tonal
        // ranges. Removing luma keeps gray brightness stable as hue changes.
        float low = 1 - smoothstep(.05,.50,m);
        float high = smoothstep(.50,.95,m);
        float2 v = low*shadowMid.xy + (1-low-high)*shadowMid.zw + high*highlight.xy;
        float3 shift = float3(v.x,-.5*v.x+.8660254*v.y,-.5*v.x-.8660254*v.y);
        c += .20 * (shift-dot(shift,float3(.2126,.7152,.0722))) * saturate(8*m*(1-m));
    }
    [branch] if (grade.y > 1 && grade.z > 0) c = GradeLut(c);
    return c;
}

float3 ReadOriginal(float2 uv)
{
    if (compare.w > .5) uv.y = 1-uv.y;
    return originalTex.SampleLevel(linearSampler,uv,0).rgb;
}

float3 Composite(float3 color, float2 imageUv, float2 screenUv)
{
    bool split = compare.x > .5 && compare.x < 1.5;
    float mix = compare.z;
    [branch] if (grade.w > .5)
    {
        float2 d = min(imageUv-region.xy, region.zw-imageUv);
        float dist = min(d.x,d.y);
        mix *= 1 - (balance.w > 0 ? smoothstep(-balance.w,0,dist) : step(0,dist));
    }
    if (split && screenUv.x < compare.y) mix = 0;
    [branch] if (mix < 1) color = lerp(ReadOriginal(imageUv), color, mix);
    if (split && abs(screenUv.x-compare.y) * viewport.z < 1) color = float3(1,.6,.28);
    return color;
}
