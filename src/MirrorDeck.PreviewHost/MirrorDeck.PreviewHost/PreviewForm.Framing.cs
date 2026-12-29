using System;
using System.Drawing;
using System.Windows.Forms;
using MirrorDeck.Core.Models;
using MirrorDeck.Rendering.Layout;

namespace MirrorDeck.PreviewHost;

internal sealed partial class PreviewForm
{
    private sealed record PictureArea(DisplayRect Bounds,bool Sdr,bool HdrEffects)
    {
        public bool CanCompare => Sdr || HdrEffects;
    }
    private volatile PictureArea? _pictureArea;
    private readonly Timer _frameGestureTimer = new() { Interval=150 };
    private bool _ignoreClick, _framingPending, _dividerDrag, _panDrag;
    private long _pendingFraming;
    private double _beginU, _beginV, _beginPanX, _beginPanY;

    private void PublishPictureArea(DisplayRect rect, bool sdr,bool hdrEffects)
    {
        if (_pictureArea is not { } last || last.Bounds != rect || last.Sdr != sdr || last.HdrEffects!=hdrEffects)
            _pictureArea = new(rect,sdr,hdrEffects);
    }

    private (double U,double V,bool Divider) MapPoint(Point p)
    {
        var area = _pictureArea;
        if (area == null || area.Bounds.Width <= 0 || area.Bounds.Height <= 0) return (-1,-1,false);
        double width = Math.Max(1,_previewPanel.ClientSize.Width);
        double height = Math.Max(1,_previewPanel.ClientSize.Height);
        var rect = area.Bounds;
        double u = (p.X/width - rect.X)/rect.Width;
        double v = (p.Y/height - rect.Y)/rect.Height;
        var picture = GetRenderSettingsSnapshot().Picture;
        bool hit = area.CanCompare && picture.View == ComparisonView.Split && v >= 0 && v <= 1 &&
            Math.Abs(u - picture.Divider)*rect.Width*width <= 9*DeviceDpi/96.0;
        return (u,v,hit);
    }

    private void SetupFraming()
    {
        _frameGestureTimer.Tick += (_,_) => CommitFraming();
        _previewPanel.MouseDown += (_,e) =>
        {
            _ignoreClick = false;
            if (_pickingRegion)
            {
                _ignoreClick = true;
                var p = MapPoint(e.Location);
                RegionDown(e,p.U,p.V);
                return;
            }
            if (_quick?.Visible == true)
            {
                _ignoreClick = true;
                _quick.Dismiss();
                return;
            }
            if (_stopping || _cinema.Locked || e.Button != MouseButtons.Left || _pictureArea == null) return;
            var picture = GetRenderSettingsSnapshot().Picture;
            var (u,v,hit) = MapPoint(e.Location);
            _dividerDrag = hit;
            _panDrag = !hit && picture.Zoom>1 && u >= 0 && u <= 1 && v >= 0 && v <= 1;
            if (!_panDrag && !_dividerDrag) return;
            _frameGestureTimer.Stop();
            _ignoreClick = hit;
            _beginU = u; _beginV = v;
            _beginPanX = picture.PanX; _beginPanY = picture.PanY;
            _previewPanel.Capture = true;
        };
        _previewPanel.MouseMove += (_,e) =>
        {
            if (_stopping || _cinema.Locked || _pictureArea == null) return;
            var (u,v,hit) = MapPoint(e.Location);
            if (_pickingRegion) { RegionMove(u,v); return; }
            _previewPanel.Cursor = hit || _dividerDrag ? Cursors.SizeWE : _panDrag ? Cursors.SizeAll : Cursors.Default;
            if (!_dividerDrag && !_panDrag) return;
            if (!_ignoreClick && Math.Max(Math.Abs(u-_beginU)*ClientSize.Width,Math.Abs(v-_beginV)*ClientSize.Height) < 4) return;
            _ignoreClick = true;
            _singleClick.Stop();
            var picture = GetRenderSettingsSnapshot().Picture.Copy();
            if (_dividerDrag) picture.Divider = Math.Clamp(u,.02,.98);
            else picture.PanFrom(_beginPanX,_beginPanY,u-_beginU,v-_beginV);
            MovePicture(picture);
        };
        _previewPanel.MouseUp += (_,e) =>
        {
            if (_pickingRegion) FinishRegion(e.Location);
            else if (_panDrag || _dividerDrag) CommitFraming();
        };
        _previewPanel.MouseCaptureChanged += (_,_) =>
        {
            if (!_previewPanel.Capture && (_panDrag || _dividerDrag)) CommitFraming();
            if (!_previewPanel.Capture && _draggingRegion)
                PostUi(() => { if (_draggingRegion && !_previewPanel.Capture) EndRegion(); });
        };
        Deactivate += (_,_) => { CommitFraming(); EndRegion(); };
        _previewPanel.Resize += (_,_) => EndRegion();
    }

    private void ZoomPicture(MouseEventArgs e)
    {
        if (_panDrag || _dividerDrag || e.Delta == 0) return;
        var (u,v,_) = MapPoint(e.Location);
        if (u < 0 || v < 0 || u > 1 || v > 1) return;
        var p = GetRenderSettingsSnapshot().Picture.Copy();
        p.ZoomAt(p.Zoom+Math.Sign(e.Delta)*.1,u,v);
        MovePicture(p);
        _frameGestureTimer.Stop();
        _frameGestureTimer.Start();
    }

    private void MovePicture(PictureTools picture)
    {
        long value = picture.PackFraming();
        lock (_settingsLock)
        {
            if (value == _renderSettings.Picture.PackFraming()) return;
            _renderSettings = _renderSettings.WithFraming(value);
        }
        _framingPending = true;
        _pendingFraming = value;
        RedrawOutput();
    }

    private void CommitFraming()
    {
        if (_stopping) return;
        _frameGestureTimer.Stop();
        if (_panDrag || _dividerDrag)
        {
            _panDrag = _dividerDrag = false;
            _previewPanel.Capture = false;
            _previewPanel.Cursor = Cursors.Default;
        }
        if (!_framingPending) return;
        _framingPending = false;
        SendParent(PreviewCommand.Framing,_pendingFraming);
    }
}
