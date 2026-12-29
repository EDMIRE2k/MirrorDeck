Texture2D<float4> sourceTex : register(t0);
Texture2D<float4> workingTex : register(t1);
Texture2D<float4> resultTex : register(t2);
SamplerState pointSampler : register(s0);
SamplerState linearSampler : register(s1);
cbuffer Params : register(b0)
{
    float4 sourceTarget;
    float4 viewport;
    float4 colorA;
    float4 colorB;
    float4 processA;
    float4 processB;
    float4 hdr; // input: P010=1 / scRGB=2, output HDR, paper white nits, P010 encoding
    float4 compare;
    float4 region;
    float4 framing;
    float4 balance;
    float4 curve;
    float4 channels;
    float4 grade;
};
struct VSOut { float4 position : SV_Position; float2 uv : TEXCOORD0; };
VSOut VSMain(uint vertexId : SV_VertexID)
{
    float2 positions[3] = { float2(-1,-1), float2(-1,3), float2(3,-1) };
    VSOut o;
    o.position = float4(positions[vertexId],0,1);
    o.uv = float2((positions[vertexId].x+1)*.5,1-(positions[vertexId].y+1)*.5);
    return o;
}
float3 PqToNits(float3 value)
{
    float3 p = pow(saturate(value), 1.0 / 78.84375);
    return 10000 * pow(max(p - .8359375, 0) / max(18.8515625 - 18.6875*p, 1e-6), 1.0 / .1593017578125);
}
// ITU-R BT.2100, HLG reference display (1000 cd/m2, ideal black).
float3 HlgToNits(float3 signal)
{
    signal = saturate(signal);
    float3 dark = signal * signal / 3;
    float3 light = (exp((signal - .55991073) / .17883277) + .28466892) / 12;
    float3 scene = lerp(dark,light,step(.5,signal));
    return scene * (1000 * pow(dot(scene,float3(.2627,.6780,.0593)),.2));
}
float3 ReadLinear(int2 p)
{
    p = clamp(p, int2(0,0), int2(sourceTarget.xy)-1);
    // P010 stores 10-bit Y and interleaved UV in the high bits of 16-bit words.
    bool full = hdr.w >= 4;
    float encoding = hdr.w - (full ? 4 : 0);
    int2 chroma = int2(p.x & ~1, (int)sourceTarget.y + (p.y >> 1));
    float yCode = sourceTex.Load(int3(p,0)).r * (65535.0 / 64.0);
    float y = full ? yCode / 1023 : (yCode - 64) / 876;
    float cb = (sourceTex.Load(int3(chroma,0)).r * (65535.0 / 64.0) - 512) / (full ? 1023 : 896);
    float cr = (sourceTex.Load(int3(chroma + int2(1,0),0)).r * (65535.0 / 64.0) - 512) / (full ? 1023 : 896);
    [branch] if (encoding == 2)
    {
        float3 rgb709 = saturate(float3(y+1.5748*cr, y-.187324*cb-.468124*cr, y+1.8556*cb));
        // Ideal-black BT.1886. Map reference SDR white to the chosen paper white on HDR.
        return pow(rgb709,2.4) * (hdr.y > .5 ? hdr.z/80 : 1);
    }
    float3 rgb = float3(y+1.4746*cr, y-.164553*cb-.571353*cr, y+1.8814*cb);
    float3 rgb2020;
    [branch] if (encoding == 1) rgb2020 = HlgToNits(rgb);
    else rgb2020 = PqToNits(rgb);
    // Absolute BT.2020 nits to linear BT.709/scRGB, where 1.0 is 80 cd/m2.
    return mul(float3x3(1.660491,-.587641,-.072850, -.124550,1.132900,-.008349, -.018151,-.100579,1.118730), rgb2020) / 80;
}
float3 SampleLinear(float2 uv)
{
    float3 rgb = 0;
    [branch] if (hdr.x > 1.5) rgb = sourceTex.SampleLevel(linearSampler,uv,0).rgb;
    else
    {
        float2 p = uv * sourceTarget.xy - .5;
        int2 base = (int2)floor(p);
        float2 t = frac(p);
        // Interpolate in linear light, after decoding.
        rgb = lerp(lerp(ReadLinear(base), ReadLinear(base+int2(1,0)),t.x),
                    lerp(ReadLinear(base+int2(0,1)),ReadLinear(base+int2(1,1)),t.x),t.y);
    }
    return rgb;
}
float2 Framed(float2 uv)
{
    uv = (uv-.5) / framing.y + .5 + framing.zw * .5 * (1 - 1/framing.y);
    if (framing.x < 0) uv.x = 1-uv.x;
    return uv;
}
bool SdrCard()
{
    return hdr.x == 1 && (hdr.w == 2 || hdr.w == 6);
}
float3 Shoulder(float3 c)
{
    c = max(c,0);
    float peak = max(c.r,max(c.g,c.b));
    float mapped = peak <= .75 ? peak : .75 + .25 * (1-exp(-(peak-.75)/.25));
    return peak > 1e-6 ? c * mapped / peak : 0;
}
float4 OutputColor(float3 rgb)
{
    if (hdr.y < .5 && !SdrCard())
    {
        rgb = Shoulder(rgb * 80 / hdr.z);
    }
    return float4(rgb,1);
}
float4 PSMain(VSOut input) : SV_Target
{
    float2 uv = (input.position.xy - viewport.xy) / viewport.zw;
    if (any(uv < 0) || any(uv > 1)) return float4(0,0,0,1);
    return OutputColor(SampleLinear(Framed(uv)));
}
float ReferenceWhite()
{
    return SdrCard() && hdr.y < .5 ? 1 : hdr.z/80;
}
// Generate a full-range guide at source resolution. No CPU readback.
float4 WorkingCopy(VSOut input) : SV_Target
{
    int2 p = (int2)input.position.xy;
    float3 rgb = hdr.x>1.5 ? sourceTex.Load(int3(p,0)).rgb : ReadLinear(p);
    return float4(pow(Shoulder(rgb/ReferenceWhite()),1/2.2),1);
}
float4 Reconstruct(VSOut input) : SV_Target
{
    float2 screen = (input.position.xy - viewport.xy) / viewport.zw;
    if (any(screen < 0) || any(screen > 1)) return float4(0,0,0,1);
    float2 uv = Framed(screen);
    float3 rgb = SampleLinear(uv);
    if (compare.x > 1.5) return OutputColor(rgb);
    bool split = compare.x > .5;
    if (split && abs(screen.x-compare.y) * viewport.z < 1)
        return float4(float3(1,.32,.06)*(hdr.y>.5 ? hdr.z/80 : 1),1);
    if (split && screen.x < compare.y) return OutputColor(rgb);

    // Preserve HDR peaks, wide-gamut signed scRGB and fine gradients. Do not
    // inverse-tone-map the 8-bit result. Only add its linear-light difference
    // from the matching unedited guide, fading to zero above diffuse white.
    float white = ReferenceWhite();
    float peak = max(rgb.r,max(rgb.g,rgb.b))/white;
    float mix = compare.z * (1 - smoothstep(1,3,peak));
    if (grade.w>.5)
    {
        float2 d = min(uv-region.xy,region.zw-uv);
        float dist = min(d.x,d.y);
        mix *= 1 - (balance.w>0 ? smoothstep(-balance.w,0,dist) : step(0,dist));
    }
    float3 original = workingTex.SampleLevel(linearSampler,uv,0).rgb;
    float3 processed = resultTex.SampleLevel(linearSampler,uv,0).rgb;
    float3 delta = pow(processed,2.2)-pow(original,2.2);
    return OutputColor(rgb + max(delta * (white*mix),-max(rgb,0)));
}

// Only bound for frames requested by a recorder, a still or a virtual camera.
// Target zero is the same FP16 display pixel as the single-target shader.
struct WithSdrCopy
{
    float4 display : SV_Target0;
    float4 copy : SV_Target1;
};
WithSdrCopy DuplicateOutput(float4 displayed)
{
    float3 rgb = displayed.rgb;
    if (hdr.y > .5)
    {
        rgb *= 80 / hdr.z;
        if (!SdrCard()) rgb = Shoulder(rgb);
    }
    rgb = saturate(rgb);
    float3 srgb = lerp(12.92*rgb,1.055*pow(rgb,1/2.4)-.055,step(.0031308,rgb));
    WithSdrCopy result;
    result.display = displayed;
    result.copy = float4(srgb,1);
    return result;
}
WithSdrCopy CaptureRaw(VSOut input) { return DuplicateOutput(PSMain(input)); }
WithSdrCopy CaptureEffects(VSOut input) { return DuplicateOutput(Reconstruct(input)); }
