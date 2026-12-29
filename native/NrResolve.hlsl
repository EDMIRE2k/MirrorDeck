Texture2D<float4> original : register(t0);
Texture2D<float4> stabilizedEdit : register(t2);
SamplerState linearClamp : register(s0);
RWTexture2D<float4> output : register(u0);
cbuffer Parameters : register(b0) {
    float4 shape;
    float4 control;
    float4 protection; // gain, amount, hue, chroma
    float4 retention;  // grays, source color, source lightness, shadows
    float4 extremes;   // highlights, local compression
}

float3 ProtectEdit(float3 base, float3 change)
{
    const float3 weights=float3(.2126,.7152,.0722);
    float luma=dot(base,weights);
    float delta=dot(change,weights);
    float3 hue=base-luma;
    float3 shift=change-delta;
    float squared=dot(hue,hue);
    float3 parallel=hue*(dot(hue,shift)/max(squared,.0001));
    float3 adjusted=parallel*(1-protection.w)+(shift-parallel)*(1-protection.z);
    float gray=1-smoothstep(.0001,.012,squared);
    adjusted *= (1-retention.y)*(1-retention.x*gray);
    float magnitude=max(max(abs(change.r),abs(change.g)),abs(change.b));
    float compression=rcp(1+extremes.y*magnitude*2);
    float tone=(1-retention.z)*(1-retention.w*(1-smoothstep(.02,.30,luma)))*
        (1-extremes.x*smoothstep(.70,.99,luma));
    return lerp(change,(adjusted+tone*delta)*compression,protection.y);
}
[numthreads(8,8,1)]
void Stabilize(uint3 id : SV_DispatchThreadID) {
    if (any(id.xy >= (uint2)shape.zw)) return;
    float2 uv = (id.xy + 0.5) / shape.zw;
    float2 rawUv = float2(uv.x, control.w > 0.5 ? 1.0 - uv.y : uv.y);
    float3 source = original.SampleLevel(linearClamp, rawUv, 0).rgb;
    if (control.x < 0.5) { output[id.xy] = float4(source, 1); return; }
    float3 edit = stabilizedEdit.SampleLevel(linearClamp, uv, 0).rgb * protection.x;
    [branch] if (protection.y > 0) edit = ProtectEdit(source,edit);
    // Preserve high-frequency source detail when NR runs below capture size.
    float3 reconstructed = saturate(source + edit);
    float originalLuma = dot(source, float3(.2126,.7152,.0722));
    float newLuma = dot(reconstructed, float3(.2126,.7152,.0722));
    float3 toneOnly = source * clamp(newLuma / max(originalLuma, .001), 0, 4);
    float3 result = lerp(toneOnly, reconstructed, saturate(control.z));
    output[id.xy] = float4(saturate(lerp(source, result, saturate(control.y))), 1);
}
