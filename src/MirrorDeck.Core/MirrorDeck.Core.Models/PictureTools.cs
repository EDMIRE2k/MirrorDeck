using System;

namespace MirrorDeck.Core.Models;

public enum ComparisonView { Enhanced, Split, Original }
public enum ProtectionRegion { Off, Subtitles, Top, Bottom, Custom }

public sealed class PictureTools
{
    public ComparisonView View { get; set; }
    public double Divider { get; set; } = .5;
    public double Mix { get; set; } = 1;
    public ProtectionRegion Protection { get; set; }
    public bool ProtectNeuralLayersOnly { get; set; }
    public double Left { get; set; } = .1;
    public double Top { get; set; } = .75;
    public double Width { get; set; } = .8;
    public double Height { get; set; } = .25;
    public double Feather { get; set; } = .015;
    public bool Mirror { get; set; }
    public double Zoom { get; set; } = 1;
    public double PanX { get; set; }
    public double PanY { get; set; }
    public bool NeedsOriginal => View != ComparisonView.Enhanced || Protection != ProtectionRegion.Off || Mix < 1;
    public PictureTools Copy() => (PictureTools)MemberwiseClone();

    // Pointer coordinates are relative to the visible content, excluding bars.
    // Invert the preview's crop and mirror before saving the mask in source space.
    public long PackRegion(double u0, double v0, double u1, double v1)
    {
        double zoom = Math.Clamp(Zoom,1,4);
        double Source(double v,double pan) =>
            (Math.Clamp(v,0,1)-.5)/zoom + .5 + Math.Clamp(pan,-1,1)*.5*(1-1/zoom);
        double x0 = Source(u0,PanX), x1 = Source(u1,PanX);
        double y0 = Source(v0,PanY), y1 = Source(v1,PanY);
        if (Mirror) (x0,x1) = (1-x0,1-x1);
        static long Word(double v) => (long)Math.Round(Math.Clamp(v,0,1)*10000);
        return Word(Math.Min(x0,x1)) | (Word(Math.Min(y0,y1)) << 16)
            | (Word(Math.Max(x0,x1)) << 32) | (Word(Math.Max(y0,y1)) << 48);
    }

    public bool ApplyRegion(long packed)
    {
        long left = packed & 65535, top = packed >> 16 & 65535;
        long right = packed >> 32 & 65535, bottom = packed >> 48 & 65535;
        if (right>10000 || bottom>10000 || right<=left || bottom<=top) return false;
        Protection = ProtectionRegion.Custom;
        Left = left/10000d; Top = top/10000d;
        Width = (right-left)/10000d; Height = (bottom-top)/10000d;
        return true;
    }

    // Cursor positions are normalized in the picture viewport, not the
    // outer window. Preserve the image point under the mouse when zooming.
    public void ZoomAt(double amount, double u, double v)
    {
        double before = Math.Clamp(Zoom,1,4);
        Zoom = Math.Clamp(Math.Round(amount * 20) / 20,1,4);
        if (Zoom == 1) { PanX=PanY=0; return; }
        double ratio = (1-1/before) / (1-1/Zoom);
        PanX = Math.Clamp(PanX*ratio + (2*u-1)*(1-ratio),-1,1);
        PanY = Math.Clamp(PanY*ratio + (2*v-1)*(1-ratio),-1,1);
    }

    public void PanFrom(double x, double y, double du, double dv)
    {
        if (Zoom <= 1) return;
        PanX = Math.Clamp(x-2*du/(Zoom-1),-1,1);
        PanY = Math.Clamp(y-2*dv/(Zoom-1),-1,1);
    }

    // Four fixed-point values fit in one mailbox slot. Preserve subpixel
    // divider movement at 8K; do not snap a drag to the displayed percentage.
    public long PackFraming() => (long)Math.Round(Math.Clamp(Divider,.02,.98)*10000) |
        (long)Math.Round(Math.Clamp(Zoom,1,4)*20) << 16 |
        (long)Math.Round((Math.Clamp(PanX,-1,1)+1)*10000) << 32 |
        (long)Math.Round((Math.Clamp(PanY,-1,1)+1)*10000) << 48;

    public void ApplyFraming(long value)
    {
        Divider = Math.Clamp(value & 65535,200,9800)/10000d;
        Zoom = Math.Clamp((value >> 16) & 65535,20,80)/20d;
        PanX = (Math.Clamp((value >> 32) & 65535,0,20000)-10000)/10000d;
        PanY = (Math.Clamp((value >> 48) & 65535,0,20000)-10000)/10000d;
    }
}
