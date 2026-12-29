using System;
using System.Drawing;
using System.Windows.Forms;
using MirrorDeck.Core.Models;

namespace MirrorDeck.PreviewHost;

internal sealed partial class PreviewForm
{
    private readonly CinemaControls _cinema = new();
    private readonly OutputIndicator _outputIndicator = new();
    private readonly PreviewNotice _notice = new();
    private Rectangle TimerRect => _outputIndicator.Visible ? _outputIndicator.Bounds : Rectangle.Empty;
    private Rectangle FpsRect => _fpsOverlayLabel.Visible ? _fpsOverlayLabel.Bounds : Rectangle.Empty;
    private Rectangle PictureRect => _quick?.Visible==true ? _quick.Bounds : Rectangle.Empty;

    private void Notify(string text)
    {
        if (!_stopping && !_pickingRegion && GetRenderSettingsSnapshot().Window.ShowNotices)
            _notice.Announce(text,TimerRect,FpsRect,PictureRect);
    }
    private readonly Timer _singleClick = new() { Interval = SystemInformation.DoubleClickTime };

    private void SetupCinema()
    {
        Controls.Add(_cinema);
        Controls.Add(_outputIndicator);
        Controls.Add(_notice);
        ClientSizeChanged += (_,_) => { if (_notice.Visible) _notice.Place(TimerRect,FpsRect,PictureRect); };
        _outputIndicator.Command += action =>
        {
            if (_stopping || _cinema.Locked) return;
            RecordCommand(action,0,0);
            _previewPanel.Focus();
        };
        SetupFraming();
        _singleClick.Tick += (_,_) =>
        {
            _singleClick.Stop();
            if (!_stopping && !_cinema.Locked && _playerSource is { IsImage: false }) _playerSource.Toggle("single click");
        };
        _previewPanel.MouseClick += (_,e) =>
        {
            if (!_ignoreClick && e.Button == MouseButtons.Left && _playerSource is { IsImage:false } &&
                GetRenderSettingsSnapshot().Window.ClickToPause && !_cinema.Locked) _singleClick.Start();
        };
        _previewPanel.MouseMove += (_,e) =>
        {
            if (!_stopping && !_pickingRegion && !_framingPending && _quick?.Visible!=true && e.Y>ClientSize.Height - Math.Clamp(ClientSize.Height/8,52,120))
                _cinema.Reveal(GetRenderSettingsSnapshot(),_previewStatus,_playerSource!=null,_playerSource?.IsImage==true,_fullscreen);
        };
        _previewPanel.MouseWheel += (_,e) =>
        {
            if (_stopping || _cinema.Locked || _pickingRegion) return;
            if (ModifierKeys == Keys.Control) ZoomPicture(e);
            else if (_cinema.Visible) SendParent(e.Delta > 0 ? PreviewCommand.VolumeUp : PreviewCommand.VolumeDown);
        };
        _cinema.Seek += seconds => _playerSource?.Seek(seconds);
        _cinema.Command += command =>
        {
            if (_stopping) return;
            switch (command)
            {
                case PreviewCommand.QuickPicture: ToggleQuickPicture(); break;
                case PreviewCommand.Freeze: ToggleFreeze(); break;
                case PreviewCommand.Fullscreen: ToggleFullscreen(); break;
                case PreviewCommand.Screenshot: SaveVisiblePreview(); break;
                default: SendParent(command); break;
            }
            _previewPanel.Focus();
        };
        // Home opens a pinned panel. Focus can move to settings or the taskbar
        // during a fullscreen transition; only an explicit dismissal closes it.
        Deactivate += (_,_) => _cinema.Conceal();
    }
}
