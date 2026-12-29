using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using MirrorDeck.Core.Models;

namespace MirrorDeck.PreviewHost;

// This is a window control, not a render pass. It must never be in the
// encoder, camera or screenshot texture. The status timer drives it.
internal sealed class OutputIndicator : Control
{
    private readonly ToolTip _tip = new() { InitialDelay = 200, ReshowDelay = 100 };
    private readonly List<(PreviewCommand Action, string Glyph, string Name)> _actions = [];
    private Font? _label, _icons;
    private int _side, _over = -1;
    private string _text = "";
    private Color _color;
    private bool _locked;
    private PreviewCommand? _pressed;
    public event Action<PreviewCommand>? Command;

    public OutputIndicator()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        BackColor = Color.FromArgb(30,31,35);
        TabStop = false;
        Visible = false;
    }

    public void Sync(PreviewStatus status, bool showTimer, bool locked, Rectangle avoid)
    {
        var recorder = status.Recording;
        var state = showTimer ? recorder.State : RecorderState.Idle;
        bool live = status.SharingCamera;
        if (Parent == null || (!live && state == RecorderState.Idle) ||
            Parent.ClientSize.Width < 96 || Parent.ClientSize.Height < 52)
        {
            Visible = false;
            return;
        }
        bool changed = _locked != locked;
        _locked = locked;
        int side = Math.Clamp((int)Math.Round(32d * DeviceDpi / 96), 30, 56);
        side = Math.Min(side, Parent.ClientSize.Width/5);
        if (_side != side)
        {
            _side = side;
            _label?.Dispose(); _icons?.Dispose();
            _label = new Font("Segoe UI Semibold", side*.4f, FontStyle.Bold, GraphicsUnit.Pixel);
            _icons = new Font("Segoe MDL2 Assets", side*.45f, FontStyle.Regular, GraphicsUnit.Pixel);
        }
        _actions.Clear();
        string title = state switch
        {
            RecorderState.Starting => "Starting",
            RecorderState.Buffering => recorder.SavingReplay ? "Saving" : "Replay",
            RecorderState.Paused => "Paused",
            RecorderState.Recording => "REC",
            RecorderState.Saving => "Saving",
            _ => ""
        };
        if (!_locked)
        {
            if (state is RecorderState.Paused or RecorderState.Recording)
                _actions.Add(state == RecorderState.Paused ?
                    (PreviewCommand.PauseRecording,"\uE768","Resume recording") :
                    (PreviewCommand.PauseRecording,"\uE769","Pause recording"));
            if (state == RecorderState.Buffering && !recorder.SavingReplay)
                _actions.Add((PreviewCommand.SaveReplay,"\uE74E","Save replay"));
            if (state is RecorderState.Paused or RecorderState.Recording or RecorderState.Buffering)
                _actions.Add((PreviewCommand.StopRecording,"\uE71A",state == RecorderState.Buffering ? "Stop replay buffer" : "Stop recording"));
            if (live) _actions.Add((PreviewCommand.StopCamera,"\uE714","Stop sharing camera"));
        }
        var duration = TimeSpan.FromSeconds(Math.Clamp(recorder.Seconds,0,359999));
        string stamp = duration.ToString(duration.TotalHours >= 1 ? @"hh\:mm\:ss" : @"mm\:ss");
        string label = live ? title == "" ? "Camera live" : "Cam + " + title : title;
        if (state != RecorderState.Idle) label += "   " + stamp;
        var color = state == RecorderState.Paused ? Color.FromArgb(255,199,92) :
            state == RecorderState.Buffering ? Color.FromArgb(116,200,255) : Color.FromArgb(255,92,96);
        int available = Parent.ClientSize.Width - 16;
        int width = _side + TextRenderer.MeasureText(label,_label).Width + _actions.Count*_side;
        if (width > available)
        {
            label = live && title != "" ? "Cam + " + title : live ? "Camera" : title;
            width = _side + TextRenderer.MeasureText(label,_label).Width + _actions.Count*_side;
            if (width>available) _actions.Clear();
        }
        var bounds = new Rectangle((Parent.ClientSize.Width - Math.Min(width,available))/2, 10, Math.Min(width,available),_side+6);
        if (bounds.IntersectsWith(avoid)) bounds.Y = avoid.Bottom + 5;
        if (Bounds != bounds) Bounds = bounds;
        if (_text != label || _color != color || !Visible || changed)
        {
            _text = label;
            _color = color;
            AccessibleName = label;
            Invalidate();
        }
        if (!Visible) { Visible = true; BringToFront(); }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (Width<24 || Height<24) return;
        using var path = new GraphicsPath();
        path.AddArc(0,0,20,20,180,90);
        path.AddArc(Width-20,0,20,20,270,90);
        path.AddArc(Width-20,Height-20,20,20,0,90);
        path.AddArc(0,Height-20,20,20,90,90);
        path.CloseFigure();
        var old = Region;
        Region = new Region(path);
        old?.Dispose();
    }

    private int ActionsStart => Width - _actions.Count*_side - 4;
    private int Hit(int x) => x >= ActionsStart && x < Width - 4 && _side>0 ? (x-ActionsStart)/_side : -1;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        const TextFormatFlags text = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        using var accent = new SolidBrush(_color);
        g.FillEllipse(accent, _side*.32f, Height/2f-_side*.13f, _side*.26f, _side*.26f);
        TextRenderer.DrawText(g,_text,_label,new Rectangle(_side*3/4,0,Math.Max(1,ActionsStart-_side*3/4),Height),
            Color.White,text|TextFormatFlags.EndEllipsis);
        for (int i=0; i<_actions.Count; i++)
        {
            var rect = new Rectangle(ActionsStart+i*_side,3,_side,_side);
            if (_over==i) g.FillEllipse(Brushes.DimGray,Rectangle.Inflate(rect,-1,-1));
            TextRenderer.DrawText(g,_actions[i].Glyph,_icons,rect,Color.White,text|TextFormatFlags.HorizontalCenter|TextFormatFlags.NoPadding);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int index = Hit(e.X);
        if (_over == index) return;
        _over = index;
        _tip.SetToolTip(this,index>=0 ? _actions[index].Name : "");
        Cursor = index>=0 ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _over = -1;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        int index = Hit(e.X);
        _pressed = e.Button == MouseButtons.Left && index>=0 ? _actions[index].Action : null;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        int index = Hit(e.X);
        var pressed = _pressed;
        _pressed = null;
        if (!_locked && e.Button==MouseButtons.Left && ClientRectangle.Contains(e.Location) && index>=0 && pressed==_actions[index].Action)
            Command?.Invoke(_actions[index].Action);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _label?.Dispose(); _icons?.Dispose(); _tip.Dispose(); }
        base.Dispose(disposing);
    }
}
