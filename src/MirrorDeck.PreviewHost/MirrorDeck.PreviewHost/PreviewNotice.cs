using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace MirrorDeck.PreviewHost;

// A short-lived child above the presentation surface, never a video layer.
internal sealed class PreviewNotice : Control
{
    private readonly Timer _timeout=new() { Interval=1600 };
    private Font? _label;

    public PreviewNotice()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint | ControlStyles.ResizeRedraw,true);
        SetStyle(ControlStyles.Selectable,false);
        TabStop=false;
        Visible=false;
        AccessibleRole=AccessibleRole.StatusBar;
        BackColor=Color.FromArgb(30,31,35);
        ForeColor=Color.White;
        _timeout.Tick += (_,_) => Clear();
    }

    public void Clear()
    {
        _timeout.Stop();
        Visible=false;
    }

    public void Announce(string text,Rectangle timer,Rectangle fps,Rectangle panel)
    {
        Clear();
        if (Parent==null || string.IsNullOrWhiteSpace(text)) return;
        text=text.Replace('\r',' ').Replace('\n',' ').Replace('\t',' ').Trim();
        AccessibleName=Text=text;
        int size=Math.Clamp((int)Math.Round(14*DeviceDpi/96d),13,28);
        if (_label==null || _label.Size!=size)
        {
            _label?.Dispose();
            _label=new Font("Segoe UI Semibold",size,FontStyle.Regular,GraphicsUnit.Pixel);
        }
        if (!Place(timer,fps,panel)) return;
        BringToFront();
        Visible=true;
        Invalidate();
        _timeout.Start();
    }

    public bool Place(Rectangle timer,Rectangle fps,Rectangle panel)
    {
        if (Parent==null || _label==null) return false;
        var available=Parent.ClientSize;
        int height=(int)_label.Size+21;
        int width=Math.Min(available.Width-32,TextRenderer.MeasureText(Text,_label).Width+30);
        if (width<96 || available.Height<height+24) { Clear(); return false; }
        var rect=new Rectangle((available.Width-width)/2,12,width,height);
        if (fps.IntersectsWith(rect)) rect.Y=fps.Bottom+6;
        if (timer.IntersectsWith(rect)) rect.Y=timer.Bottom+6;
        if (rect.Right>panel.Left && panel.Top<rect.Bottom && panel.Width>0)
        {
            rect.X=Math.Min(rect.X,panel.Left-rect.Width-8);
            if (rect.X<8 || rect.IntersectsWith(fps) || rect.IntersectsWith(timer))
            {
                Clear();
                return false;
            }
        }
        if (rect.Bottom>available.Height-8) { Clear(); return false; }
        if (Bounds!=rect) Bounds=rect;
        return true;
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (Height<22 || Width<32) return;
        using var path=new GraphicsPath();
        path.AddArc(0,0,18,18,180,90);
        path.AddArc(Width-18,0,18,18,270,90);
        path.AddArc(Width-18,Height-18,18,18,0,90);
        path.AddArc(0,Height-18,18,18,90,90);
        path.CloseFigure();
        var previous=Region;
        Region=new Region(path);
        previous?.Dispose();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
        using var stripe=new Pen(Color.FromArgb(255,157,74),3) { StartCap=LineCap.Round,EndCap=LineCap.Round };
        e.Graphics.DrawLine(stripe,11,Height/2-6,11,Height/2+6);
        TextRenderer.DrawText(e.Graphics,Text,_label,new Rectangle(19,0,Width-29,Height),ForeColor,
            TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix|TextFormatFlags.EndEllipsis);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg==0x0084) { m.Result=(nint)(-1); return; } // HTTRANSPARENT
        base.WndProc(ref m);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _timeout.Dispose(); _label?.Dispose(); }
        base.Dispose(disposing);
    }
}
