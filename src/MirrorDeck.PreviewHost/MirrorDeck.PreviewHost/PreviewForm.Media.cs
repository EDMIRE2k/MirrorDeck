using System;
using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
using MirrorDeck.Core.Models;

namespace MirrorDeck.PreviewHost;

internal sealed partial class PreviewForm
{
    private MediaFrameSource? _playerSource;
    private PreviewStatusChannel? _statusChannel;
    private volatile int _presentedWidth, _presentedHeight;
    private PreviewStatus _previewStatus = new();
    private readonly Label _subtitleLabel = new()
    {
        BackColor = Color.FromArgb(24,24,24), ForeColor = Color.White,
        AutoSize = true, TextAlign = ContentAlignment.MiddleCenter, UseMnemonic = false,
        Padding = new Padding(8,4,8,4), Visible = false
    };
    private readonly Timer _statusTimer = new() { Interval = 250 };

    private void StartReporting()
    {
        _windowIdentity = Environment.GetEnvironmentVariable("MIRRORDECK_WINDOW");
        Environment.SetEnvironmentVariable("MIRRORDECK_WINDOW", null);
        string? channel = Environment.GetEnvironmentVariable("MIRRORDECK_STATUS");
        Environment.SetEnvironmentVariable("MIRRORDECK_STATUS", null);
        if (channel?.StartsWith("Local\\MirrorDeck.Status.", StringComparison.Ordinal) == true)
        {
            try
            {
                _statusChannel = new PreviewStatusChannel(channel) { LocalWindow = Handle };
                HandleCreated += (_,_) => { if (!_stopping) _statusChannel.LocalWindow = Handle; };
            }
            catch (Exception ex) { _logger.Error("Preview telemetry unavailable.", ex); }
        }
        _statusTimer.Tick += (_,_) => PublishStatus();
        if (_statusChannel != null || _options.DeviceId == MediaSettings.DeviceId) _statusTimer.Start();
    }

    private void PublishStatus()
    {
        if (_stopping) return;
        try
        {
            if (_statusChannel?.HasRenderSettings == true) LoadRenderSettings();
            var renderer = _rendererMode;
            _previewStatus = _previewStatus with
            {
                Renderer = renderer, Width = _presentedWidth, Height = _presentedHeight, Frozen = _frozen,
                HdrInput = _framePixelFormat != CapturePixelFormat.Bgra8,
                HdrEffects = _pictureArea?.HdrEffects==true,
                LoadingModel = renderer.Contains("Loading DLSS", StringComparison.Ordinal),
                Fallback = renderer.Contains("fallback",StringComparison.OrdinalIgnoreCase) ||
                    renderer.Contains("bypass",StringComparison.OrdinalIgnoreCase) ||
                    renderer.Contains("effects unavailable",StringComparison.OrdinalIgnoreCase),
                Recording = _recordError == null ? _recorder?.Status ?? new() : new(Detail: _recordError),
                CanRecord = _recordAdapter != null && MovieTools.Available,
                SharingCamera = _camera?.Live==true, CameraError = _cameraError ?? _camera?.Error,
                SurfaceWidth = _outputWidth, SurfaceHeight = _outputHeight
            };
            if (_playerSource != null)
            {
                var settings = GetRenderSettingsSnapshot().Media;
                _previewStatus = _playerSource.Report(_previewStatus, settings, out string caption);
                if (!string.IsNullOrWhiteSpace(caption))
                {
                    float size = (float)Math.Clamp(ClientSize.Height / 32d * settings.SubtitleScale, 12, 72);
                    if (Math.Abs(_subtitleLabel.Font.Size - size) > .5)
                    {
                        var old = _subtitleLabel.Font;
                        _subtitleLabel.Font = new Font("Segoe UI", size, FontStyle.Bold, GraphicsUnit.Pixel);
                        if (_subtitleLabel.Tag != null) old.Dispose();
                        _subtitleLabel.Tag = true;
                    }
                    _subtitleLabel.MaximumSize = new Size(Math.Max(1, (int)(ClientSize.Width*.85)),0);
                    _subtitleLabel.Text = caption;
                    int bottom = _cinema.Visible ? _cinema.Top-8 : ClientSize.Height-ClientSize.Height/12;
                    _subtitleLabel.Location = new Point((ClientSize.Width - _subtitleLabel.Width)/2, Math.Max(0,bottom - _subtitleLabel.Height));
                    _subtitleLabel.Visible = true;
                    _subtitleLabel.BringToFront();
                }
                else _subtitleLabel.Visible = false;
            }
            if (_cinema.Visible) _cinema.Sync(GetRenderSettingsSnapshot(),_previewStatus,_playerSource!=null,_playerSource?.IsImage==true,_fullscreen);
            if (_outputIndicator.Visible || _previewStatus.SharingCamera || _previewStatus.Recording.State != RecorderState.Idle)
                _outputIndicator.Sync(_previewStatus,GetRenderSettingsSnapshot().Window.ShowRecorder,_cinema.Locked,
                    _fpsOverlayLabel.Visible ? _fpsOverlayLabel.Bounds : Rectangle.Empty);
            if (_pickingRegion && _pictureArea?.CanCompare!=true) EndRegion();
            if (_quick?.Visible == true) RefreshQuickPicture();
            if (_notice.Visible) _notice.Place(TimerRect,FpsRect,PictureRect);
            _statusChannel?.Publish(_previewStatus);
        }
        catch (Exception ex)
        {
            if (_previewStatus.Error == null) _logger.Error("Media status update failed.", ex);
            _previewStatus = _previewStatus with { Error = ex.Message };
        }
    }

    private void StartMedia()
    {
        string? json = Environment.GetEnvironmentVariable("MIRRORDECK_MEDIA");
        Environment.SetEnvironmentVariable("MIRRORDECK_MEDIA", null);
        var request = json == null ? null : JsonSerializer.Deserialize<MediaRequest>(json);
        if (request == null) throw new InvalidOperationException("No media source was selected.");
        Text = MediaSettings.DisplayName(request.Path) + " | MirrorDeck";
        Controls.Add(_subtitleLabel);
        _playerSource = new MediaFrameSource(request, QueueGraphicsCaptureFrame, msg => PostUi(() =>
        {
            _previewStatus = _previewStatus with { Error = msg };
            ShowStatus(msg);
        }), () => PostUi(() =>
        {
            if (GetRenderSettingsSnapshot().Media.AutoAdvance) SendParent(PreviewCommand.Next);
        }), Environment.GetEnvironmentVariable("MIRRORDECK_TRACE_PLAYBACK") == "1" ? msg => _logger.Info(msg) : null);
        _framePixelFormat = CapturePixelFormat.Bgra8;
        StartRenderWorker();
        _playerSource.Start(GetRenderSettingsSnapshot().Media,waitForDisplay:true);
    }

    private async void MediaCommand(PreviewCommand command, int value)
    {
        try
        {
            switch (command)
            {
                case PreviewCommand.LoadCaption:
                    if (_playerSource != null && _statusChannel?.TakeCaption() is string file)
                    {
                        await _playerSource.AttachCaptionAsync(file);
                        _previewStatus = _previewStatus with { Error = null };
                    }
                    break;
                case PreviewCommand.PlayPause: _playerSource?.Toggle(); break;
                case PreviewCommand.SeekMilliseconds: _playerSource?.Seek(value/1000d); break;
                case PreviewCommand.AudioTrack: _playerSource?.SelectAudio(value); break;
                case PreviewCommand.SubtitleTrack: _playerSource?.SelectSubtitle(value); break;
            }
        }
        catch (Exception ex) { _previewStatus = _previewStatus with { Error = ex.Message }; }
    }
}
