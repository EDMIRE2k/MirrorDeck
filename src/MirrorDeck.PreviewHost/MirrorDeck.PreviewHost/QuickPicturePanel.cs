using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using MirrorDeck.Core.Models;

namespace MirrorDeck.PreviewHost;

// Transient preview chrome. Only created on demand; the video backbuffer never
// contains these controls. Each row works with mouse or with keyboard focus.
internal sealed class QuickPicturePanel : Control
{
    private readonly record struct Item(Rectangle Bounds, string Label, PreviewCommand Command,
        int Value = 0, bool Active = false, int Min = 0, int Max = 0, int Step = 1)
    {
        public bool IsSlider => Max > Min;
        public string Readout => Command switch
        {
            PreviewCommand.PaperWhite => $"{Value} nits",
            PreviewCommand.Intensity => $"{Value/100d:0.00}",
            _ => $"{Value}%"
        };
    }

    private readonly List<Item> _items = [];
    private readonly ToolTip _tip = new() { InitialDelay=280, ReshowDelay=150 };
    private Font? _icons, _label, _title;
    private int _over = -1, _hot = -1, _pressed = -1;
    private int _margin, _row, _scale;
    private string _source = "", _heading = "";
    private Color _accent;
    private ScalingFilter _filter;
    private bool _closing;
    private const TextFormatFlags Center = TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter |
        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
    private const TextFormatFlags LeftText = Center & ~TextFormatFlags.HorizontalCenter;
    private bool Dragging => _pressed >= 0 && _items[_pressed].IsSlider;

    internal event Action<PreviewCommand,long>? Command;
    internal event Action<PreviewCommand,long,bool>? Adjust;
    internal bool StagesVisible { get; private set; }

    public QuickPicturePanel()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        Visible = TabStop = false;
        BackColor = Color.FromArgb(32,34,39);
        AccessibleRole = AccessibleRole.Pane;
        AccessibleName = "Quick picture";
    }

    internal bool ShowPicture(PreviewRenderSettings settings, bool hdr, Rectangle reserved,
        PictureStages bypassed = 0, bool allowStages = true)
    {
        if (Parent == null) return false;
        var area = Parent.ClientRectangle;
        int top = reserved.IsEmpty ? 14 : reserved.Bottom + 8;
        int free = area.Height - top - 10;
        if (free < 215 || area.Width < 270) { Dismiss(); return false; }
        int size = Math.Min(Math.Clamp((int)Math.Round(DeviceDpi * 34d / 96), 32, 64),
            Math.Min((area.Width - 22) / 9, free * 10 / 86));
        if (size < 25) { Dismiss(); return false; }
        if (Visible && _pressed >= 0)
        {
            if (_scale == size) return true;
            EndPress();
        }
        if (_scale != size)
        {
            _scale = size;
            _label?.Dispose(); _title?.Dispose(); _icons?.Dispose();
            _label = new Font("Segoe UI", Math.Max(11, size*.39f), GraphicsUnit.Pixel);
            _title = new Font("Segoe UI Semibold", Math.Max(13, size*.46f), GraphicsUnit.Pixel);
            _icons = new Font("Segoe MDL2 Assets", size*.43f, GraphicsUnit.Pixel);
        }
        _margin = Math.Max(10, size*2/5);
        _row = size;
        _accent = Color.FromArgb(255, settings.Accent >> 16 & 255, settings.Accent >> 8 & 255, settings.Accent & 255);
        _filter = settings.Scaling.Filter;
        bool chain = settings.Chain.Enabled && settings.Chain.Layers.Count > 0;
        bool effects = !settings.DisableProcessing;
        _source = hdr ? "HDR" : !effects ? "Effects off" : chain ? "Effect chain" : _filter switch
        {
            ScalingFilter.Dlss5 => "DLSS 5",
            ScalingFilter.Dlss45 => "DLSS 4.5",
            ScalingFilter.Fsr41 => "FSR 4.1",
            ScalingFilter.XeSS => "XeSS",
            ScalingFilter.FsrEasu => "FSR spatial",
            ScalingFilter.AnimeLineArt => "Line art",
            ScalingFilter.NearestNeighbor => "Nearest",
            ScalingFilter.SharpBilinear => "Sharp bilinear",
            _ => _filter.ToString()
        };
        _heading = settings.LookName ?? "Current settings";
        int width = Math.Min(area.Width-22, size*10);
        int left = _margin, right = width - left;
        int y = _margin - 3;
        _items.Clear();
        _items.Add(new(new(right-2*size, y, size, size), "Full settings", PreviewCommand.OpenSettings));
        _items.Add(new(new(right-size, y, size, size), "Close", PreviewCommand.QuickPicture));
        y += size+6;
        if (settings.HasLooks && !hdr)
        {
            _items.Add(new(new(left,y,size,size), "Previous look", PreviewCommand.PrevProfile));
            _items.Add(new(new(right-size,y,size,size), "Next look", PreviewCommand.NextProfile));
            y += size+7;
        }
        else _heading = "";
        int content = right-left;
        StagesVisible = false;
        if (!hdr)
        {
            string[] modes = ["Enhanced","Split","Original"];
            for (int i=0; i<modes.Length; ++i)
                _items.Add(new(new(left+i*content/3,y,content/3-2,size),modes[i],PreviewCommand.CompareMode,i,(int)settings.Picture.View==i));
            y += size+7;
            _items.Add(new(new(left,y,content/2-3,size),effects?"Effects on":"Effects off",PreviewCommand.ToggleEffects,0,effects));
            _items.Add(new(new(left+content/2+3,y,content/2-3,size),"Frame rate",PreviewCommand.Overlay,0,settings.CaptureOverlay.ShowFramerate));
            y += size+3;
            var stages = allowStages ? settings.AvailableStages() : 0;
            int count = System.Numerics.BitOperations.PopCount((uint)stages);
            int sliders = chain ? 1 : 2;
            if (count > 0 && y+size+4+sliders*(size*3/2)+_margin <= free)
            {
                StagesVisible = true;
                int n = 0;
                void Stage(PictureStages stage, string label)
                {
                    if ((stages & stage) == 0) return;
                    _items.Add(new(new(left+n*content/count,y,content/count-2,size),
                        label,PreviewCommand.CompareStage,(int)stage,(bypassed&stage)==0));
                    n++;
                }
                Stage(PictureStages.Neural,"NR");
                Stage(PictureStages.Scale,"Scale");
                Stage(PictureStages.Cleanup,"Clean");
                Stage(PictureStages.Color,"Color");
                y += size+4;
                if (bypassed != 0) _source = "Stage comparison";
            }
        }
        void Slider(string name, PreviewCommand command, double value,int max=100, int min=0, int step=1)
        {
            int v = Math.Clamp((int)Math.Round(value),min,max);
            _items.Add(new(new(left,y,content,size*3/2),name,command,v,false,min,max,step));
            y += size*3/2;
        }
        if (hdr)
            Slider("Paper white",PreviewCommand.PaperWhite,settings.Output.HdrPaperWhiteNits,400,80);
        else if (settings.Picture.View != ComparisonView.Original)
        {
            Slider("Effect mix", PreviewCommand.Mix,settings.Picture.Mix*100);
            if (effects && !chain)
            {
                if (_filter == ScalingFilter.Dlss5)
                    Slider("NR intensity",PreviewCommand.Intensity,settings.Scaling.Neural.Intensity*100,200,0,5);
                else
                    Slider("Sharpness",PreviewCommand.Sharpness,QuickPictureEdit.Sharpness(settings.Scaling)*100);
            }
        }
        if (_hot>=_items.Count) _hot=-1;
        if (_over>=_items.Count) _over=-1;
        int height = y+_margin;
        if (height > free) { Dismiss(); return false; }
        Bounds = new Rectangle(area.Right-width-11, Math.Clamp((area.Height-height)/2,top,area.Bottom-height-10),width,height);
        Visible = true;
        BringToFront();
        Invalidate();
        return true;
    }

    private static GraphicsPath Rounded(Rectangle r, int radius)
    {
        int d = Math.Min(radius*2,Math.Min(r.Width,r.Height));
        var p = new GraphicsPath();
        p.AddArc(r.X,r.Y,d,d,180,90);
        p.AddArc(r.Right-d,r.Y,d,d,270,90);
        p.AddArc(r.Right-d,r.Bottom-d,d,d,0,90);
        p.AddArc(r.X,r.Bottom-d,d,d,90,90);
        p.CloseFigure();
        return p;
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Width<30 || Height<30) return;
        using var path = Rounded(ClientRectangle,14);
        var old=Region;
        Region=new Region(path);
        old?.Dispose();
    }

    private static Rectangle Track(Rectangle r) => new(r.X+6,r.Bottom-r.Height/4,r.Width-12,4);

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (_items.Count == 0) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var rim = new Pen(Color.FromArgb(76,78,83));
        using var soft = new SolidBrush(Color.FromArgb(52,55,60));
        using var hover = new SolidBrush(Color.FromArgb(74,77,82));
        using var select = new SolidBrush(Color.FromArgb(42,_accent));
        using var focus = new Pen(_accent,1.5f);
        using var accent = new SolidBrush(_accent);
        using var edge = Rounded(new(1,1,Width-3,Height-3),14);
        g.DrawPath(rim,edge);
        var header = new Rectangle(_margin,_margin-3,Width-2*_margin-2*_row,_row);
        TextRenderer.DrawText(g,_source,_title,header,Color.White,LeftText);
        for (int i=0; i<_items.Count; ++i)
        {
            var item = _items[i];
            var r = item.Bounds;
            if (item.IsSlider)
            {
                var caption = new Rectangle(r.X,r.Y+1,r.Width,_row*4/5);
                TextRenderer.DrawText(g,item.Label,_label,caption,i==_hot?_accent:Color.White,LeftText);
                TextRenderer.DrawText(g,item.Readout,_label,caption,_accent,LeftText|TextFormatFlags.Right);
                var track = Track(r);
                int x = track.Left+(item.Value-item.Min)*track.Width/(item.Max-item.Min);
                g.FillRectangle(hover,track);
                g.FillRectangle(accent,track.X,track.Y,x-track.X,track.Height);
                int radius = _over==i || _hot==i ? 7 : 6;
                g.FillEllipse(Brushes.White,x-radius,track.Y+2-radius,2*radius,2*radius);
                g.FillEllipse(accent,x-4,track.Y-2,8,8);
                continue;
            }
            using var capsule = Rounded(Rectangle.Inflate(r,-1,-1),8);
            bool highlighted = i == _over || i == _pressed;
            if (highlighted || item.Active || i>1)
                g.FillPath(highlighted ? hover : item.Active ? select : soft,capsule);
            if (i==_hot) g.DrawPath(focus,capsule);
            string? glyph = item.Command switch
            {
                PreviewCommand.QuickPicture => "\uE8BB",
                PreviewCommand.OpenSettings => "\uE713",
                PreviewCommand.PrevProfile => "\uE76B",
                PreviewCommand.NextProfile => "\uE76C",
                _ => null
            };
            if (item.Command == PreviewCommand.PrevProfile)
            {
                var name = new Rectangle(r.Right+4,r.Y,Width-2*(r.Right+4),r.Height);
                TextRenderer.DrawText(g,_heading,_label,name,Color.Gainsboro,Center);
            }
            TextRenderer.DrawText(g,glyph??item.Label,glyph==null?_label:_icons,r,
                item.Active?_accent:Color.White,Center);
        }
    }

    private int Hit(Point p) => _items.FindIndex(item=>item.Bounds.Contains(p));

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Dragging) { MoveSlider(e.X); return; }
        int i = Hit(e.Location);
        if (i==_over) return;
        _over = i;
        Cursor = i < 0 ? Cursors.Default : Cursors.Hand;
        _tip.SetToolTip(this, i<0 ? null : _items[i].Command == PreviewCommand.CompareStage ?
            _items[i].Label + " (temporary until panel closes)" : _items[i].Label);
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _over=-1;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _pressed = Hit(e.Location);
        if (_pressed < 0) return;
        Capture = true;
        _hot = -1;
        _tip.Hide(this);
        if (Dragging) MoveSlider(e.X);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || _pressed<0) return;
        int i = _pressed;
        bool activate = !Dragging && Hit(e.Location)==i;
        if (Dragging) MoveSlider(e.X);
        EndPress();
        if (activate) InvokeItem(i);
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && _pressed>=0) EndPress();
    }

    private void EndPress()
    {
        int index = _pressed;
        bool drag = Dragging;
        _pressed = -1;
        Capture = false;
        if (drag) SetSlider(index,_items[index].Value,true);
        Invalidate();
    }

    private void InvokeItem(int i)
    {
        var item = _items[i];
        Command?.Invoke(item.Command,item.Value);
    }

    private void MoveSlider(int x)
    {
        var item = _items[_pressed];
        var track = Track(item.Bounds);
        double fraction = Math.Clamp((x-track.X)/(double)track.Width,0,1);
        int value = item.Min+item.Step*(int)Math.Round(fraction*(item.Max-item.Min)/item.Step);
        SetSlider(_pressed, value, false);
    }

    private void SetSlider(int i, int value, bool commit)
    {
        var item = _items[i];
        value = Math.Clamp(value,item.Min,item.Max);
        if (!commit && item.Value==value) return;
        _items[i] = item with { Value = value };
        double n = item.Command == PreviewCommand.PaperWhite ? value : value/100d;
        Adjust?.Invoke(item.Command,QuickPictureEdit.Pack(_filter,n),commit);
        Invalidate();
    }

    public bool HandleKey(Keys key)
    {
        if (!Visible) return false;
        if (key == Keys.Escape) { Dismiss(); return true; }
        if (_pressed>=0) return false;
        if (key is Keys.Down or Keys.Up or Keys.Tab or (Keys.Shift | Keys.Tab))
        {
            bool forward = key is Keys.Down or Keys.Tab;
            _hot = (_hot<0 ? forward?0:_items.Count-1 : (_hot+_items.Count+(forward?1:-1))%_items.Count);
            Invalidate();
            return true;
        }
        if (_hot<0) return false;
        var item = _items[_hot];
        if (item.IsSlider && key is Keys.Left or Keys.Right)
            SetSlider(_hot,item.Value+(key==Keys.Right?1:-1)*item.Step,true);
        else if (!item.IsSlider && key is Keys.Enter or Keys.Space) InvokeItem(_hot);
        else return false;
        return true;
    }

    internal void Dismiss()
    {
        if (_closing) return;
        _closing=true;
        if (_pressed >= 0) EndPress();
        _tip.Hide(this);
        _over=_hot=-1;
        Visible=false;
        _closing=false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tip.Dispose();
            _icons?.Dispose();
            _title?.Dispose();
            _label?.Dispose();
        }
        base.Dispose(disposing);
    }
}
