using System;
using System.Drawing;
using System.Windows.Forms;
using MirrorDeck.Core.Models;

namespace MirrorDeck.PreviewHost;

internal sealed partial class PreviewForm
{
    private bool _pickingRegion, _draggingRegion;
    private Label? _regionTip;
    private Panel[]? _regionEdges;

    private void BeginRegion()
    {
        if (_pickingRegion || _stopping || _pictureArea is not { CanCompare:true } || _statusChannel == null) return;
        if (_cinema.Locked) { SendParent(PreviewCommand.PickRegion); return; }
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        _previewPanel.Focus();
        _quick?.Dismiss();
        _cinema.Conceal();
        _singleClick.Stop();
        CommitFraming();
        _pickingRegion = _ignoreClick = true;
        _previewPanel.Cursor = Cursors.Cross;
        if (_regionTip == null)
        {
            _regionTip = new Label
            {
                BackColor = Color.FromArgb(32,34,38), ForeColor = Color.White, AutoSize = true,
                Padding = new Padding(9,6,9,6), Text = "Select area   /   Cancel", Cursor = Cursors.Hand,
                AccessibleName = "Cancel region selection"
            };
            _regionTip.Click += (_,_) => EndRegion();
            Controls.Add(_regionTip);
            _regionEdges = [new(),new(),new(),new()];
            foreach (var edge in _regionEdges)
            {
                edge.Enabled = false;
                edge.Visible = false;
                Controls.Add(edge);
            }
        }
        int rgb = GetRenderSettingsSnapshot().Accent;
        foreach (var edge in _regionEdges!) edge.BackColor = Color.FromArgb(255,Color.FromArgb(rgb));
        _regionTip.Visible = true;
        _regionTip.Location = new(Math.Max(0,(ClientSize.Width-_regionTip.Width)/2),8);
        _regionTip.BringToFront();
    }

    private void RegionDown(MouseEventArgs e, double u,double v)
    {
        if (e.Button != MouseButtons.Left) { EndRegion(); return; }
        if (u<0 || v<0 || u>1 || v>1) return;
        _regionTip!.Visible = false;
        _beginU = u;
        _beginV = v;
        _draggingRegion = true;
        _previewPanel.Capture = true;
    }

    private void RegionMove(double u,double v)
    {
        if (!_draggingRegion || _pictureArea is not { } area) return;
        var r = area.Bounds;
        int X(double n) => (int)Math.Round(_previewPanel.Width*(r.X+Math.Clamp(n,0,1)*r.Width));
        int Y(double n) => (int)Math.Round(_previewPanel.Height*(r.Y+Math.Clamp(n,0,1)*r.Height));
        int x=X(Math.Min(u,_beginU)),y=Y(Math.Min(v,_beginV));
        int w=X(Math.Max(u,_beginU))-x,h=Y(Math.Max(v,_beginV))-y;
        int line=Math.Max(2,DeviceDpi/48);
        // Four thin sibling windows, never a screen copy or another GPU pass.
        void Edge(int index,int left,int top,int width,int height)
        {
            var edge=_regionEdges![index];
            edge.SetBounds(left,top,width,height);
            if (!edge.Visible) { edge.Visible=true; edge.BringToFront(); }
        }
        Edge(0,x,y,w,line); Edge(1,x,y+h-line,w,line);
        Edge(2,x,y,line,h); Edge(3,x+w-line,y,line,h);
    }

    private void FinishRegion(Point point)
    {
        if (!_draggingRegion || _pictureArea is not { CanCompare:true } area) { EndRegion(); return; }
        var (u,v,_) = MapPoint(point);
        double width = Math.Abs(Math.Clamp(u,0,1)-_beginU)*_previewPanel.Width*area.Bounds.Width;
        double height = Math.Abs(Math.Clamp(v,0,1)-_beginV)*_previewPanel.Height*area.Bounds.Height;
        if (width >= 4 && height >= 4)
        {
            long region = GetRenderSettingsSnapshot().Picture.PackRegion(_beginU,_beginV,u,v);
            SendParent(PreviewCommand.Region,region);
        }
        EndRegion();
    }

    private void EndRegion()
    {
        if (!_pickingRegion) return;
        _pickingRegion = _draggingRegion = false;
        _previewPanel.Capture = false;
        _previewPanel.Cursor = Cursors.Default;
        _regionTip!.Visible = false;
        foreach (var edge in _regionEdges!) edge.Visible = false;
    }
}
