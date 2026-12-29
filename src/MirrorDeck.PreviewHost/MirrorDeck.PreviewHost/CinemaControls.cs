using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;
using MirrorDeck.Core.Models;

namespace MirrorDeck.PreviewHost;

// A small native child window, independent of the video swap chain. It paints only
// on pointer interaction or status changes while visible, never on every frame.
internal sealed class CinemaControls : Control
{
    private readonly ToolTip _tip = new() { InitialDelay = 300, ReshowDelay = 125 };
    private readonly List<(PreviewCommand Action, string Text, string Tip)> _commands = [];
    private readonly Timer _motion = new() { Interval=15 };
    private readonly Font _icons = new("Segoe MDL2 Assets",16,FontStyle.Regular,GraphicsUnit.Pixel);
    private readonly Font _label = new("Segoe UI",12,FontStyle.Regular,GraphicsUnit.Pixel);
    private int _hover = -1, _unit, _padding, _lift, _durationMs;
    private long _shown, _lastInput;
    private double _duration, _position;
    private bool _seeking;
    private int _drag;
    private bool _media, _pinned;
    private Color _accent = Color.FromArgb(255,154,75);
    private const int Space = 8;
    public event Action<PreviewCommand>? Command;
    public event Action<double>? Seek;
    public bool Locked { get; private set; }

    public CinemaControls()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
            ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw,true);
        SetStyle(ControlStyles.Selectable,false);
        TabStop=false;
        Cursor=Cursors.Hand;
        BackColor=Color.FromArgb(31,32,36);
        Visible=false;
        _motion.Tick += (_,_) =>
        {
            var easing = Math.Clamp((Environment.TickCount64-_shown)/(double)_durationMs,0,1);
            _lift = (int)Math.Round(9*Math.Pow(1-easing,3));
            Place();
            if (easing >= 1) _motion.Stop();
        };
    }

    public void SetLock(bool locked)
    {
        Locked = locked;
        if (locked) Conceal();
    }

    public void Reveal(PreviewRenderSettings settings,PreviewStatus status,bool media,bool image,bool fullscreen)
    {
        if (!settings.Window.ShowControls || Locked || Parent == null || Parent.ClientSize.Width < 158) return;
        _lastInput = Environment.TickCount64;
        if (Visible) return;
        Sync(settings,status,media,image,fullscreen);
        _shown = Environment.TickCount64;
        bool animate = settings.Motion != DeckMotion.Off && SystemInformation.IsMenuAnimationEnabled && !SystemInformation.HighContrast;
        _durationMs = settings.Motion switch { DeckMotion.Quick => 92, DeckMotion.Relaxed => 220, _ => 140 };
        _lift = animate ? 9 : 0;
        Place();
        Visible=true;
        BringToFront();
        if (animate) _motion.Start();
    }

    public void Conceal()
    {
        if (!Visible) return;
        _motion.Stop();
        Visible=false;
        _seeking = Capture = false;
        _hover=-1;
        _tip.Hide(this);
    }

    public void Sync(PreviewRenderSettings settings,PreviewStatus status,bool media,bool image,bool fullscreen)
    {
        if (!settings.Window.ShowControls || Locked || Parent == null) { Conceal(); return; }
        if (Visible && !_seeking && _hover < 0 && Environment.TickCount64-_lastInput > 1900) { Conceal(); return; }
        int max = Parent.ClientSize.Width-24;
        if (max<132) { Conceal(); return; }
        _unit = ButtonSize(max, DeviceDpi);
        int available = Math.Max(3,(max-2*Space)/_unit);
        _commands.Clear();
        _pinned = settings.Window.AlwaysOnTop;
        _accent = Color.FromArgb(255, (settings.Accent >> 16) & 255, (settings.Accent >> 8) & 255, settings.Accent & 255);
        _media = media && !image;
        _position=status.Position;
        _duration=_media ? status.Duration : 0;
        bool muted = media ? settings.Media.Muted : settings.MonitorMuted;
        double volume = media ? settings.Media.Volume : settings.MonitorVolume;
        bool idle = status.Paused || status.Ended || status.Frozen;
        if (_media && available>=8) _commands.Add((PreviewCommand.Previous,"\uE892","Previous video"));
        if (!image) _commands.Add((PreviewCommand.Freeze,idle?"\uE768":"\uE769",idle?"Resume":media?"Pause":"Freeze"));
        if (_media && available>=8) _commands.Add((PreviewCommand.Next,"\uE893","Next video"));
        if (_media && available>=9) _commands.Add((PreviewCommand.CycleSpeed,$"{settings.Media.Speed:0.##}x","Playback speed"));
        if (!image && (media || settings.MonitorAvailable))
            _commands.Add((PreviewCommand.Mute,muted?"\uE74F":"\uE767",muted?"Unmute":$"Volume {volume:0%}"));
        if (available>=4) _commands.Add((PreviewCommand.Compare,"\uE7B3","Compare original and enhanced"));
        if (available>=5) _commands.Add((PreviewCommand.Screenshot,"\uE722","Screenshot"));
        if (available>=6) _commands.Add((PreviewCommand.OpenSettings,"\uE713","MirrorDeck settings"));
        if (available>=10 || !_media && available>=7)
            _commands.Add((PreviewCommand.Topmost,"\uE718","Always on top"));
        if (available>=_commands.Count+2)
            _commands.Add((PreviewCommand.QuickPicture,"\uE9E9","Quick picture"));
        _commands.Add((PreviewCommand.Fullscreen,fullscreen?"\uE73F":"\uE740",fullscreen?"Leave fullscreen":"Fullscreen"));
        int row = _commands.Count*_unit;
        int width = Math.Min(max, Math.Max(row+Space*2, _duration>0 ? Math.Min(445,max) : row+Space*2));
        _padding=(width-row)/2;
        Size = new Size(width,_unit + 12 + (_duration>0?21:0));
        Place();
        Invalidate();
    }

    internal static int ButtonSize(int max, int dpi) =>
        Math.Min((max-2*Space)/3,Math.Clamp((int)Math.Round(38*dpi/96d),34,58));

    private void Place()
    {
        if (Parent!=null) Location=new Point((Parent.ClientSize.Width-Width)/2, Math.Max(0,Parent.ClientSize.Height-Height-16+_lift));
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Width<24 || Height<24) return;
        using var edge = new GraphicsPath();
        edge.AddArc(0,0,24,24,180,90); edge.AddArc(Width-24,0,24,24,270,90);
        edge.AddArc(Width-24,Height-24,24,24,0,90); edge.AddArc(0,Height-24,24,24,90,90);
        edge.CloseFigure();
        var old=Region;
        Region=new Region(edge);
        old?.Dispose();
    }

    private int BarTop => _duration>0 ? 27 : 6;
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g=e.Graphics;
        g.SmoothingMode=SmoothingMode.AntiAlias;
        using var active=new SolidBrush(_accent);
        using var hover=new SolidBrush(Color.FromArgb(64,65,71));
        const TextFormatFlags centered=TextFormatFlags.VerticalCenter|TextFormatFlags.HorizontalCenter|TextFormatFlags.NoPadding;
        for(int i=0;i<_commands.Count;i++)
        {
            var b = new Rectangle(_padding+i*_unit,BarTop,_unit,_unit);
            if (i==_hover) g.FillEllipse(hover,Rectangle.Inflate(b,-2,-2));
            var item=_commands[i];
            TextRenderer.DrawText(g,item.Text,item.Action==PreviewCommand.CycleSpeed?_label:_icons,b,
                i==_hover || _pinned && item.Action==PreviewCommand.Topmost ? active.Color : Color.White,centered);
        }
        if (_duration<=0) return;
        double value=_seeking?Fraction(_drag):Math.Clamp(_position/_duration,0,1);
        int length=Width-36;
        int end=18+(int)Math.Round(value*length);
        g.FillRectangle(hover,18,15,length,3);
        g.FillRectangle(active,18,15,end-18,3);
        g.FillEllipse(active,end-4,12,8,8);
    }

    private double Fraction(int x) => Math.Clamp((x-18d)/(Width-36),0,1);
    private int Hit(Point point) => point.Y>=BarTop && point.Y<BarTop+_unit && point.X>=_padding &&
        point.X<_padding+_commands.Count*_unit && _unit>0 ? (point.X-_padding)/_unit : -1;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _lastInput=Environment.TickCount64;
        if (_seeking) { _drag=e.X; Invalidate(); return; }
        int index=Hit(e.Location);
        if (index==_hover) return;
        _hover=index;
        _tip.SetToolTip(this,index>=0 && index<_commands.Count ? _commands[index].Tip : "");
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button!=MouseButtons.Left) return;
        _lastInput=Environment.TickCount64;
        if (_duration>0 && e.Y<BarTop)
        {
            _seeking=Capture=true; _drag=e.X; Invalidate();
        }
        else
        {
            int i=Hit(e.Location);
            if (i>=0 && i<_commands.Count) Command?.Invoke(_commands[i].Action);
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!_seeking) return;
        _seeking=Capture=false;
        _position=Fraction(e.X)*_duration;
        Seek?.Invoke(_position);
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _lastInput=Environment.TickCount64;
        _hover=-1; Invalidate();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture) _seeking=false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _motion.Dispose(); _icons.Dispose(); _label.Dispose(); _tip.Dispose(); }
        base.Dispose(disposing);
    }
}
