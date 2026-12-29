// Neural-edit reprojection and neighborhood clipping follow the approach in
// RenoDX-DLSSNR-Nexus look_compose; see NR-CONTRACT-LICENSE.txt (MIT).
Texture2D<float4> source : register(t0);
Texture2D<float4> neural : register(t1);
Texture2D<float2> motion : register(t2);
Texture2D<float4> history : register(t3);
Texture2D<float4> previousSource : register(t4);
Texture2D<float> rejection : register(t5);
SamplerState linearClamp : register(s0);
RWTexture2D<float4> result : register(u0);
cbuffer Parameters : register(b0) { float4 shape; float4 control; }

float Luma(float3 value) { return dot(value, float3(.2126, .7152, .0722)); }

[numthreads(8,8,1)]
void Temporal(uint3 id : SV_DispatchThreadID)
{
    if (any(id.xy >= (uint2)shape.xy)) return;
    float3 input = source.Load(int3(id.xy, 0)).rgb;
    float luma = Luma(input);
    if (control.y < .5) { result[id.xy] = float4(0, 0, 0, luma); return; }
    float3 edit = neural.Load(int3(id.xy, 0)).rgb - input;
    if (control.x > .5) { result[id.xy] = float4(edit, luma); return; }

    float2 velocity = motion.Load(int3(id.xy, 0));
    float2 priorUv = (id.xy + .5 + velocity) / shape.xy;
    float3 lo = edit, hi = edit;
    float lumaLo = luma, lumaHi = luma;
    float motionSpread = 0;
    [unroll] for (int y = -1; y <= 1; y++)
    [unroll] for (int x = -1; x <= 1; x++)
    {
        int2 p = clamp(int2(id.xy) + int2(x, y), int2(0, 0), int2(shape.xy) - 1);
        float3 base = source.Load(int3(p, 0)).rgb;
        float3 around = neural.Load(int3(p, 0)).rgb - base;
        lo = min(lo, around); hi = max(hi, around);
        lumaLo = min(lumaLo, Luma(base)); lumaHi = max(lumaHi, Luma(base));
        motionSpread = max(motionSpread, length(motion.Load(int3(p, 0)) - velocity));
    }
    float4 prior = history.SampleLevel(linearClamp, priorUv, 0);
    // A range test tolerates subpixel motion on fine texture. Disocclusions,
    // cuts and off-screen history reject the old edit instead of smearing it.
    float change = max(max(lumaLo - prior.a, prior.a - lumaHi), 0);
    float confidence = 1 - smoothstep(.015, .08, change);
    // Brightness alone cannot distinguish similarly lit foreground/background.
    // Validate actual RGB correspondence, as well as the optical-flow guide.
    float3 difference = abs(previousSource.SampleLevel(linearClamp, priorUv, 0).rgb - input);
    float rgbError = max(difference.r, max(difference.g, difference.b));
    confidence *= 1 - smoothstep(.02, .10, rgbError);
    confidence *= 1 - smoothstep(.25, .85, rejection.Load(int3(id.xy, 0)));
    if (any(priorUv < .5 / shape.xy) || any(priorUv > 1 - .5 / shape.xy)) confidence = 0;
    // Keep static surfaces stable, but shorten persistence during movement and
    // discard it at mixed-motion boundaries instead of dragging the old edit.
    float moving = smoothstep(.25, 2, length(velocity));
    float boundary = smoothstep(.25, 1.5, motionSpread);
    float retention = lerp(.75, .40, moving) * (1 - boundary);
    // Only reuse more history where the source agrees and motion is static.
    retention += control.z * .16 * (1 - moving) * (1 - boundary);
    float margin = lerp(.025, .005, moving);
    float3 clipped = clamp(prior.rgb, lo - margin, hi + margin);
    result[id.xy] = float4(lerp(edit, clipped, retention * confidence), luma);
}
