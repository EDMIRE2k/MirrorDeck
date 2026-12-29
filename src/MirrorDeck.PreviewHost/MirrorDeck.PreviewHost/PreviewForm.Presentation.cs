using System;
using System.Buffers;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MirrorDeck.Core.Models;

namespace MirrorDeck.PreviewHost;

internal sealed partial class PreviewForm
{
    private readonly CaptureFrameQueue _frames = new();
    private readonly CaptureClock _captureClock = new();
    private readonly FramePacingMetrics _metrics = new();
    private readonly AutoResetEvent _frameReady = new(false);
    private readonly CancellationTokenSource _renderStop = new();
    private readonly TaskCompletionSource _renderStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Thread? _renderThread;
    private nint _previewWindowHandle;
    private sealed record RenderSurface(Size Size, bool Visible, nint Handle);
    private RenderSurface _surface = new(new Size(1280, 720), true, 0);
    private int _frameWidth, _frameHeight, _frameStride;
    private CapturePixelFormat _framePixelFormat;
    private bool _frameBottomUp, _capturingDesktopFrame, _fullscreen, _highResolutionTimerEnabled;
    private volatile bool _stopping;
    private volatile bool _frozen;
    private volatile bool _gpuTiming;
    private bool _closeAllowed, _closePending;
    private volatile string _rendererMode = "waiting";
    private DlssLoader? _dlssLoader;
    private long _lastTelemetryTicks = Stopwatch.GetTimestamp();
    private Thread? _desktopWorker;
    private readonly TaskCompletionSource _desktopStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _desktopCaptureFailed;
    private double _sourceFps = 60;
    private volatile int _monitorHz = 60;
    private string? _monitorDevice;
    private int _monitorRevision;
    private volatile bool _recoveringPace;
    private readonly MotionClock _motionClock = new();
    private int _settingsRevision;
    private Bitmap? _pendingBitmap;
    private int _bitmapPosted;

    private void OnFrameAvailable(nint buffer, int length, double timestamp)
    {
        long required = (long)_frameStride * _frameHeight;
        if (_framePixelFormat == CapturePixelFormat.P010Hdr10) required = required * 3 / 2;
        if (_stopping || _frameWidth <= 0 || _frameHeight <= 0 || length < required) return;
        byte[] pixels = RentFrameBuffer(length);
        try { Marshal.Copy(buffer, pixels, 0, length); }
        catch { ReturnRenderFrame(pixels); throw; }
        QueueFrame(pixels, length, _frameWidth, _frameHeight, _frameStride, _frameBottomUp, timestamp);
    }

    private GpuCaptureBridge? _activeBridge;
    private bool _transferEnabled;

    private void UpdateTransfer(PreviewRenderSettings settings)
    {
        bool enable = (_graphicsCapture!=null || _playerSource is { IsImage: false }) && settings.LowLatencyMode &&
            settings.CaptureOverlay.DirectTransfer && settings.MotionMultiplier<=1 &&
            _gpuRenderer is D3D12PreviewRenderer && !ReShadeBootstrapper.LocalProxyLoaded;
        if (_transferEnabled==enable) return;
        _transferEnabled = enable;
        var route = enable ? _activeBridge ??= ((D3D12PreviewRenderer)_gpuRenderer!).Transfer(QueueTexture) : null;
        if (_graphicsCapture is { } capture) capture.Transfer = route;
        if (_playerSource is { } player) player.Transfer = route;
    }

    private void DisconnectTransfer(ref CapturedFrame? last)
    {
        if (_activeBridge==null) return;
        _transferEnabled = false;
        if (_graphicsCapture is { } capture) capture.Transfer = null;
        if (_playerSource is { } player) player.Transfer = null;
        lock (_frameLock)
        {
            _activeBridge = null;
            _frames.Dispose();
            if (last?.Gpu!=null) { last.Dispose(); last=null; }
        }
    }

    private void QueueTexture(GpuCaptureBridge.Slot slot,double timestamp)
        => QueueFrame(Array.Empty<byte>(),checked(slot.Stride*slot.Height),slot.Width,slot.Height,slot.Stride,false,timestamp,slot);

    private void QueueFrame(byte[] pixels, int length, int width, int height, int stride, bool bottomUp, double timestamp = double.NaN,
        GpuCaptureBridge.Slot? gpu = null)
    {
        long now = Stopwatch.GetTimestamp();
        var settings = GetRenderSettingsSnapshot();
        lock (_frameLock)
        {
            if (_stopping || length < (long)stride * height || gpu!=null && gpu.Owner!=_activeBridge)
            {
                if (gpu!=null) gpu.Release();
                else ReturnRenderFrame(pixels);
                return;
            }
            long source = _captureClock.Map(timestamp, now);
            if (settings.MotionMultiplier > 1) _motionClock.Observe(source,_sourceFps);
            _frames.Enqueue(new CapturedFrame(pixels, width, height, stride, bottomUp, now, source, _framePixelFormat,gpu),
                settings.LowLatencyMode ? 1 : Math.Clamp(settings.FrameBufferCount, 1, 8));
        }
        _metrics.Capture(now);
        _frameReady.Set();
    }

    private void StartRenderWorker()
    {
        if (_renderThread != null) return;
        _previewWindowHandle = _previewPanel.Handle;
        PublishRenderSurface();
        _renderThread = new Thread(RenderLoop) { IsBackground = true, Name = "MirrorDeck presentation" };
        _renderThread.Start();
        _renderTimer.Start();
    }

    private void PublishRenderSurface()
    {
        RefreshMonitor();
        Volatile.Write(ref _surface, new RenderSurface(_previewPanel.ClientSize, WindowState != FormWindowState.Minimized,
            _previewPanel.IsHandleCreated ? _previewPanel.Handle : 0));
        _frameReady.Set();
    }

    private void RefreshMonitor()
    {
        if (!IsHandleCreated || _stopping) return;
        var screen = Screen.FromHandle(Handle);
        int rate = MotionClock.Refresh(screen);
        if (_monitorDevice == screen.DeviceName && _monitorHz == rate) return;
        _monitorHz = rate;
        _monitorDevice = screen.DeviceName;
        Interlocked.Increment(ref _monitorRevision);
    }

    private void PostUi(Action action)
    {
        if (_stopping || IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(() => { if (!_stopping && !IsDisposed) action(); }); }
        catch (InvalidOperationException) { }
    }

    private void RenderLoop()
    {
        var token = _renderStop.Token;
        CapturedFrame? last = null;
        int renderedRevision = -1, previousCap = -1;
        Size renderedSize = Size.Empty;
        bool gpuFailed = false, slotReady = false;
        bool startPlayer = _playerSource is { IsImage:false };
        long nextSubmit = 0, waitStarted = 0;
        long waited = 0, dropped = 0;
        var pressure = new PresentationPressure();
        nint rendererHandle = 0;
        Size observedSize = Size.Empty, committedSize = Size.Empty;
        long sizeChangedAt = 0;
        using var deadlines = new FrameDeadlineWait();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var surface = Volatile.Read(ref _surface);
                int revision = Volatile.Read(ref _settingsRevision);
                var settings = GetPictureForDisplay();
                if (!surface.Visible || surface.Handle == 0 || surface.Size.Width <= 0 || surface.Size.Height <= 0)
                {
                    nextSubmit = 0;
                    waitStarted = 0;
                    deadlines.Wait(Stopwatch.Frequency / 10, token, _frameReady);
                    continue;
                }
                if (surface.Size != observedSize)
                {
                    observedSize = surface.Size;
                    sizeChangedAt = Stopwatch.GetTimestamp();
                }
                if (committedSize.IsEmpty || Stopwatch.GetTimestamp() - sizeChangedAt >= Stopwatch.Frequency / 8)
                    committedSize = observedSize;
                if (rendererHandle != surface.Handle)
                {
                    DisconnectTransfer(ref last);
                    _gpuRenderer?.Dispose();
                    _gpuRenderer = null;
                    rendererHandle = surface.Handle;
                    _previewWindowHandle = surface.Handle;
                    slotReady = false;
                    gpuFailed = false;
                    renderedRevision = -1;
                }
                int cap = Math.Clamp(settings.FpsCap, 0, 240);
                if (cap != previousCap) { nextSubmit = 0; previousCap = cap; }
                long delay = settings.LowLatencyMode ? 0 :
                    (long)((Math.Clamp(settings.FrameBufferCount, 1, 8) - 1) * Stopwatch.Frequency / Math.Max(1, _sourceFps));
                long due;
                bool hold = _frozen && last != null;
                lock (_frameLock) due = hold ? long.MaxValue : _frames.NextDue(delay);
                bool redraw = last != null && (revision != renderedRevision || committedSize != renderedSize);
                if (redraw || startPlayer) due = Math.Min(due, Stopwatch.GetTimestamp());
                if (due == long.MaxValue)
                {
                    if (_gpuRenderer is D3D12PreviewRenderer previous) previous.PollOutput();
                    deadlines.Wait(Stopwatch.Frequency / 10, token, _frameReady);
                    continue;
                }
                long remaining = Math.Max(due, nextSubmit) - Stopwatch.GetTimestamp();
                if (remaining > 0)
                {
                    deadlines.Wait(remaining, token, _frameReady);
                    continue;
                }
                if (!gpuFailed && _gpuRenderer == null)
                {
                    try
                    {
                        _gpuRenderer = CreateGpuRenderer(committedSize);
                        PostUi(() => _previewPanel.SetGpuActive());
                    }
                    catch (Exception ex)
                    {
                        gpuFailed = true;
                        _logger.Error("GPU initialization failed; using CPU fallback.", ex);
                    }
                }
                UpdateTransfer(settings);
                if (startPlayer)
                {
                    // The decoder can prepare the source while D3D is loading.
                    // Don't advance its media clock until a renderer is ready.
                    startPlayer=false;
                    PostUi(() => _playerSource?.DisplayReady());
                    continue;
                }
                if (_gpuRenderer != null && !slotReady)
                {
                    if (waitStarted == 0) waitStarted = Stopwatch.GetTimestamp();
                    if (!_gpuRenderer.WaitForPresentation(token))
                    {
                        if (Stopwatch.GetTimestamp() - waitStarted > Stopwatch.Frequency * 3)
                            throw new TimeoutException("DXGI presentation has not become ready for three seconds.");
                        continue;
                    }
                    waited = Stopwatch.GetTimestamp() - waitStarted;
                    _metrics.PresentWait(waited);
                    slotReady = true;
                    waitStarted = 0;
                }
                CapturedFrame? next = null;
                if (!hold)
                    lock (_frameLock)
                    {
                        _frames.TryTake(Stopwatch.GetTimestamp(), delay, settings.LowLatencyMode || settings.DropLateFrames, out next, out _);
                        dropped = _frames.Dropped;
                    }
                if (next == null && !redraw) continue;
                bool repeated = next == null;
                if (next != null) { last?.Dispose(); last = next; }
                if (last == null) continue;
                long started = Stopwatch.GetTimestamp();
                long firstSubmit = started;
                try
                {
                    if (_gpuRenderer != null)
                    {
                        var renderer = _gpuRenderer as D3D12PreviewRenderer;
                        if (renderer != null)
                        {
                            bool eligible = !hold && settings.VSyncEnabled && cap == 0 && !renderer.LoadingModel &&
                                settings.MotionMultiplier <= 1 && _sourceFps <= _monitorHz + 1;
                            _recoveringPace = renderer.RecoveringPace = pressure.Observe(
                                Volatile.Read(ref _monitorRevision), committedSize, eligible, dropped, waited, _sourceFps);
                            var recording = _recorder is { Completion.IsCompleted: false } capture ? capture : null;
                            IOutputSink? sink = recording;
                            if (_camera is { Live:true } camera)
                            {
                                camera.Recorder = recording;
                                sink = camera;
                            }
                            renderer.Output = sink;
                            if (Interlocked.Exchange(ref _still, null) is { } request)
                                renderer.Snapshot = request;
                        }
                        else if (_gpuRenderer is D3D11PreviewRenderer dx && Interlocked.Exchange(ref _still,null) is { } still)
                            dx.Snapshot = still;
                        int factor = 0;
                        if (_gpuTiming && renderer != null && renderer.SampleQueue() is > 0 and < 1000 and var ms)
                            _metrics.Gpu(ms);
                        if (renderer != null && settings.MotionMultiplier > 1 && last.Gpu==null)
                        {
                            int limit = _motionClock.Limit(settings.MotionMultiplier,_monitorHz,cap);
                            factor = renderer.PrepareMotion(last,committedSize,settings,limit,redraw || repeated);
                        }
                        else if (renderer != null && renderer.MotionStatus.Length != 0) renderer.StopMotion();
                        if (factor == 0) _gpuRenderer.RenderCaptured(last,committedSize,settings);
                        else
                        {
                            PresentPair(renderer!,last,settings,factor,firstSubmit,ref started,deadlines,token);
                        }
                        _recordAdapter = renderer?.AdapterName;
                        _outputWidth = renderer?.Width ?? committedSize.Width;
                        _outputHeight = renderer?.Height ?? committedSize.Height;
                        _presentedWidth = last.Width;
                        _presentedHeight = last.Height;
                        PublishPictureArea(_gpuRenderer.Viewport, last.PixelFormat == CapturePixelFormat.Bgra8,renderer?.ApplyingHdrEffects==true);
                        _metrics.Display(_gpuRenderer.TryGetDisplayStatistics(out var display) ? display : null);
                        _rendererMode = _gpuRenderer.BackendName + (settings.DisableProcessing ? " fast" : " shaders") +
                            (last.Gpu!=null ? " / GPU transfer" : "");
                        slotReady = false;
                    }
                    else
                    {
                        if (last.PixelFormat != CapturePixelFormat.Bgra8)
                            throw new NotSupportedException("HDR capture needs DirectX 12. Disable HDR capture to use the compatibility renderer.");
                        var image = ProcessedFrameRenderer.Render(last.Pixels, last.Width, last.Height, last.Stride, last.BottomUp, committedSize, settings);
                        if (Interlocked.Exchange(ref _still,null) is { } snapshot) SaveCpuStill(image,snapshot);
                        PublishCpuFrame(image);
                        _rendererMode = settings.Scaling.Filter >= ScalingFilter.SharpBilinear
                            ? "CPU fallback (bilinear; GPU upscaler unavailable)" : "CPU fallback";
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    _logger.Error("Rendering failed.", ex);
                    _recordAdapter = null;
                    _recorder?.Fail("Recording ended after a rendering error.");
                    if (_gpuRenderer == null) throw;
                    DisconnectTransfer(ref last);
                    _gpuRenderer.Dispose();
                    _gpuRenderer = null;
                    _recoveringPace = false;
                    _pictureArea = null;
                    gpuFailed = true;
                    slotReady = false;
                    renderedRevision = -1;
                    continue;
                }
                renderedRevision = revision;
                renderedSize = committedSize;
                _metrics.Submit(started, Stopwatch.GetTimestamp(), last.SourceTicks, repeated);
                if (cap > 0)
                {
                    long period = Math.Max(1, Stopwatch.Frequency / cap);
                    nextSubmit = nextSubmit == 0 ? firstSubmit + period : nextSubmit + period;
                    if (nextSubmit < firstSubmit) nextSubmit = firstSubmit + period;
                }
                else nextSubmit = 0;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.Error("Presentation worker stopped.", ex);
            PostUi(() => ShowStatus("Preview stopped: " + ex.Message));
        }
        finally
        {
            DisconnectTransfer(ref last);
            last?.Dispose();
            try { _gpuRenderer?.Dispose(); }
            catch (Exception ex) { _logger.Error("Renderer cleanup failed.", ex); }
            _dlssLoader?.Drain();
            _gpuRenderer = null;
            _renderStopped.TrySetResult();
        }
    }

    private void PresentPair(D3D12PreviewRenderer renderer, CapturedFrame frame, PreviewRenderSettings settings,
        int factor, long first, ref long started, FrameDeadlineWait deadlines, CancellationToken token)
    {
        long interval = _motionClock.Period / factor;
        bool ready = true;
        for (int index = 1; index <= factor; ++index)
        {
            token.ThrowIfCancellationRequested();
            long deadline = first + (index-1) * interval;
            if (!ready)
            {
                long now = Stopwatch.GetTimestamp();
                while (deadline > now && !_frozen)
                {
                    deadlines.Wait(deadline-now,token,_frameReady);
                    now = Stopwatch.GetTimestamp();
                }
                int retries = 0;
                long waiting = Stopwatch.GetTimestamp();
                while (!renderer.WaitForPresentation(token))
                    if (++retries >= 30) throw new TimeoutException("Motion presentation did not become ready.");
                _metrics.PresentWait(Stopwatch.GetTimestamp() - waiting);
                ready = true;
            }
            long submitted = Stopwatch.GetTimestamp();
            // If the GPU is late, keep the acquired slot for the next real frame.
            if (index < factor && (submitted-deadline > interval*3/4 || _frozen)) continue;
            if (index > 1) started = submitted;
            renderer.DrawMotion((float)index/factor,settings.VSyncEnabled);
            ready = false;
            if (index < factor)
            {
                _metrics.Submit(started,Stopwatch.GetTimestamp(),frame.SourceTicks,false);
                _metrics.Display(renderer.TryGetDisplayStatistics(out var display) ? display : null);
            }
        }
    }

    private void PublishCpuFrame(Bitmap bitmap)
    {
        Interlocked.Exchange(ref _pendingBitmap, bitmap)?.Dispose();
        if (Interlocked.Exchange(ref _bitmapPosted, 1) != 0) return;
        PostUi(() =>
        {
            var frame = Interlocked.Exchange(ref _pendingBitmap, null);
            Interlocked.Exchange(ref _bitmapPosted, 0);
            if (frame != null) _previewPanel.SetFrame(frame);
        });
    }

    private IPreviewRenderer CreateGpuRenderer(Size outputSize)
    {
        try
        {
            _dlssLoader ??= new DlssLoader(() => { if (!_stopping) RedrawOutput(); });
            return new D3D12PreviewRenderer(_previewWindowHandle, outputSize, _logger.Info,
                loader: _dlssLoader, adapterId: GetRenderSettingsSnapshot().GraphicsAdapter);
        }
        catch (Exception ex)
        {
            _logger.Error("D3D12 initialization failed; trying D3D11.", ex);
            return new D3D11PreviewRenderer(_previewWindowHandle, outputSize, _logger.Info,
                () => { if (!_stopping) RedrawOutput(); });
        }
    }

    private void StartCompatibilityCaptureWorker()
    {
        _desktopWorker = new Thread(() =>
        {
            using var deadlines = new FrameDeadlineWait();
            using var changed = new AutoResetEvent(false);
            long due = Stopwatch.GetTimestamp();
            try
            {
                while (!_renderStop.IsCancellationRequested && !_desktopCaptureFailed)
                {
                    long remaining = due - Stopwatch.GetTimestamp();
                    if (remaining > 0) { deadlines.Wait(remaining, _renderStop.Token, changed); continue; }
                    CaptureDesktopFrame();
                    long period = Stopwatch.Frequency / (long)Volatile.Read(ref _sourceFps);
                    due += period;
                    long now = Stopwatch.GetTimestamp();
                    if (due < now - period) due = now + period;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.Error("Compatibility capture stopped.", ex); }
            finally { _desktopStopped.TrySetResult(); }
        }) { IsBackground = true, Name = "MirrorDeck compatibility capture" };
        _desktopWorker.Start();
    }

    private static byte[] RentFrameBuffer(int length) => ArrayPool<byte>.Shared.Rent(length);
    private static void ReturnRenderFrame(byte[]? frame) { if (frame != null) ArrayPool<byte>.Shared.Return(frame); }

    private void LogTelemetryIfNeeded()
    {
        long now = Stopwatch.GetTimestamp();
        double seconds = (now - _lastTelemetryTicks) / (double)Stopwatch.Frequency;
        if (seconds < 1.95) return;
        RefreshMonitor();
        _lastTelemetryTicks = now;
        var metrics = _metrics.Snapshot(seconds);
        long dropped;
        int queued;
        lock (_frameLock) { dropped = _frames.Dropped; queued = _frames.Count; }
        var surface = Volatile.Read(ref _surface);
        _logger.Info($"Pacing: renderer={_rendererMode}, {metrics.Text}, queue={queued}, droppedTotal={dropped}, sourceFps={_sourceFps:0.000}, panel={surface.Size.Width}x{surface.Size.Height} @ {_monitorHz} Hz, active={ContainsFocus}. Submit metrics are CPU-side, not measured display scanout.");
        UpdateFpsOverlay(GetRenderSettingsSnapshot(), metrics.Fps);
        _previewStatus = _previewStatus with
        {
            TelemetryTick = now, SampleSeconds = seconds, InputFps = metrics.CaptureRate, OutputFps = metrics.Fps,
            AgeMs = metrics.Age, SubmitMs = metrics.Submit, QueueMs = _gpuTiming ? metrics.Queue : 0,
            DisplayHz = _monitorHz, PresentWaitMs = metrics.Wait, RecoveringPace = _recoveringPace,
            IntervalP95 = metrics.IntervalP95, Dropped = dropped
        };
    }
}
