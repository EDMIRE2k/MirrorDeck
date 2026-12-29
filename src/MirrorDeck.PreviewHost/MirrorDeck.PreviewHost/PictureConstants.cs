using System;
using System.Numerics;
using MirrorDeck.Core.Models;

namespace MirrorDeck.PreviewHost;

internal struct PictureConstants
{
    // Each field is one HLSL register. First seven registers are shared with HDR.
    public Vector4 Compare, Region, Framing, Balance, Curve, Channels, Grade;
    public Vector4 ShadowMid, Highlight;

    public static PictureConstants Create(PreviewRenderSettings settings, bool originalBottomUp, int lutSize)
    {
        var p = settings.Picture;
        var c = settings.Color;
        static float Unit(double n) => (float)Math.Clamp(n, 0, 1);
        static float Signed(double n) => (float)Math.Clamp(n, -1, 1);
        bool bypass = c.Bypass || settings.DisableProcessing;
        var low = c.ShadowBias.Clamped();
        var mid = c.MidtoneBias.Clamped();
        var high = c.HighlightBias.Clamped();
        float x = Unit(p.Left), y = Unit(p.Top);
        var region = p.Protection switch
        {
            ProtectionRegion.Subtitles => new Vector4(.12f,.78f,.88f,1),
            ProtectionRegion.Top => new Vector4(0,0,1,.18f),
            ProtectionRegion.Bottom => new Vector4(0,.82f,1,1),
            ProtectionRegion.Custom => new Vector4(x,y,Unit(x+p.Width),Unit(y+p.Height)),
            _ => Vector4.Zero
        };
        return new PictureConstants
        {
            Compare = new Vector4((int)p.View, Unit(p.Divider), Unit(p.Mix), originalBottomUp ? 1 : 0),
            Region = region,
            Framing = new Vector4(p.Mirror ? -1 : 1, (float)Math.Clamp(p.Zoom, 1, 4), Signed(p.PanX), Signed(p.PanY)),
            Balance = new Vector4(Signed(c.Temperature), Signed(c.Tint), Signed(c.Vibrance), Unit(p.Feather)),
            Curve = new Vector4(Signed(c.Blacks), Signed(c.Shadows), Signed(c.Highlights), Signed(c.Whites)),
            Channels = new Vector4((float)Math.Clamp(c.Red, 0, 2), (float)Math.Clamp(c.Green, 0, 2), (float)Math.Clamp(c.Blue, 0, 2), Signed(c.Midtones)),
            ShadowMid = new Vector4((float)low.X,(float)low.Y,(float)mid.X,(float)mid.Y),
            Highlight = new Vector4((float)high.X,(float)high.Y,low != default || mid != default || high != default ? 1 : 0,0),
            Grade = new Vector4(bypass ? 0 : 1, lutSize, Unit(c.LutMix), p.Protection != ProtectionRegion.Off ? 1 : 0)
        };
    }
}
