using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MirrorDeck.Core.Models;

namespace MirrorDeck.PreviewHost;

internal sealed partial class PreviewForm
{
    private volatile PreviewRecorder? _recorder;
    private volatile CameraPublisher? _camera;
    private volatile int _outputWidth, _outputHeight;
    private volatile string? _recordAdapter;
    private string? _recordError;
    private string? _cameraError, _windowIdentity;
    private IOutputSink? _still;

    internal void RequestStill(IOutputSink sink)
    {
        Interlocked.Exchange(ref _still, sink);
        RedrawOutput();
    }

    private void RedrawOutput()
    {
        Interlocked.Increment(ref _settingsRevision);
        _frameReady.Set();
    }

    private void RecordCommand(PreviewCommand command, int audio, int ticket)
    {
        if (command is PreviewCommand.StartCamera or PreviewCommand.Record or PreviewCommand.ArmReplay)
            SetStageBypass(0);
        try
        {
            switch (command)
            {
                case PreviewCommand.StartCamera:
                    if (_recordAdapter == null || _camera is { Live:true }) return;
                    _cameraError = null;
                    _camera?.Dispose();
                    _camera = new CameraPublisher();
                    RedrawOutput();
                    break;
                case PreviewCommand.StopCamera:
                    var old = _camera;
                    _camera = null;
                    old?.Dispose();
                    break;
                case PreviewCommand.Record:
                case PreviewCommand.ArmReplay:
                    if (_recorder is { Completion.IsCompleted: false }) return;
                    _previewStatus = _previewStatus with { RecordingRequest = ticket };
                    if (_recordAdapter == null || !MovieTools.Available)
                        throw new InvalidOperationException("Recording requires the DirectX 12 preview and the local media tools.");
                    LoadRenderSettings();
                    _recordError = null;
                    Func<int>? app = audio != 2 ? null : _playerSource != null ? () => Environment.ProcessId :
                        () => ApplicationSound.VerifyWindow(_options.DeviceId, _windowIdentity);
                    _recorder = new PreviewRecorder(GetRenderSettingsSnapshot().Recording, _recordAdapter,
                        command == PreviewCommand.ArmReplay, audio == 1 && _playerSource == null ? _statusChannel?.Name : null, RedrawOutput, app);
                    break;
                case PreviewCommand.StopRecording: _recorder?.Stop(); break;
                case PreviewCommand.PauseRecording: _recorder?.Pause(); break;
                case PreviewCommand.SaveReplay: _recorder?.SaveReplay(); break;
                default: return;
            }
        }
        catch (Exception ex) when (command is PreviewCommand.StartCamera or PreviewCommand.StopCamera) { _cameraError = ex.Message; }
        catch (Exception ex) { _recordError = ex.Message; }
        PublishStatus();
    }

    private void SaveCpuStill(Bitmap image, IOutputSink sink)
    {
        try
        {
            var bits = image.LockBits(new Rectangle(Point.Empty,image.Size),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
            try { OutputFrame.SubmitBgra(sink,bits.Scan0,bits.Stride,image.Width,image.Height); }
            finally { image.UnlockBits(bits); }
        }
        catch (Exception ex) { _logger.Error("Screenshot failed.",ex); }
    }

    private sealed class StillCapture(PreviewForm owner) : IOutputSink
    {
        public bool WantsFrame(long ticks) => true;
        public void Fail(string message)
        {
            owner._logger.Error("Screenshot: " + message);
            owner.PostUi(() => owner.Notify("Screenshot failed"));
        }
        public void Submit(OutputFrame frame) => Task.Run(() => Save(frame));

        private unsafe void Save(OutputFrame frame)
        {
            using (frame)
            try
            {
                string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "MirrorDeck");
                Directory.CreateDirectory(folder);
                fixed (byte* data = frame.Data)
                {
                    using var bitmap = new Bitmap(frame.Width,frame.Height,frame.Width * 4,PixelFormat.Format32bppRgb,(nint)data);
                    bitmap.Save(MovieTools.Name(folder,"Screenshot",".png"), ImageFormat.Png);
                }
                owner._logger.Info("Saved preview screenshot to " + folder);
                owner.PostUi(() => owner.Notify("Screenshot saved"));
            }
            catch (Exception ex) { Fail(ex.Message); }
        }
    }
}
