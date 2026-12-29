using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using MirrorDeck.Capture.DirectShow;
using MirrorDeck.Core.Models;
using MirrorDeck.PreviewHost;

internal static class Program
{
    private static int _passed;
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args is ["--isolated", .. var options])
            {
                if (options.Contains("--usb")) throw new ArgumentException("Isolated tests use synthetic sources only.");
                return FixtureDesktop.Run(options);
            }
            if (args is ["--fixture-ui",var trace,.. var suite])
            {
                FixtureDesktop.Log(trace);
                args=suite;
            }
            if (args.Contains("--debug-gpu"))
            {
                using var debug = Vortice.Direct3D12.D3D12.D3D12GetDebugInterface<Vortice.Direct3D12.Debug.ID3D12Debug>();
                debug.EnableDebugLayer();
            }
            QueueTests();
            CadenceTests();
            ClockTests();
            WaitTests();
            DlssSizingTests();
            if (args.Contains("--toolbar")) ToolbarTests.Run(Check);
            if (args.Contains("--picture")) PictureTests.Run(Check);
            if (args.Contains("--transfer")) TransferTests.Run(args,Check);
            if (args.Contains("--motion")) MotionTests.Run(Check);
            if (args.Contains("--xess")) XeTests.Run(Check);
            if (args.Contains("--chain")) ChainTests.Run(args, Check);
            if (args.Contains("--record")) RecorderTests.Run(args, Check);
            if (args.Contains("--camera-test")) CameraTests.Run(args[Array.IndexOf(args,"--camera-test")+1],Check);
            if (args.Contains("--export")) ExportTests.Run(args, Check);
            if (args.Contains("--media")) MediaTests.Run(args[Array.IndexOf(args,"--media")+1],Check);
            if (args.Contains("--hdr")) HdrTests.Run(args);
            if (args.Contains("--dlss-stability")) DlssStabilityTests.Run(args);
            if (args.Contains("--dlss-text")) DlssTextTests.Run(args);
            if (args.Contains("--native-nr")) NeuralTests.Run(args);
            if (args.Contains("--nr-motion")) NeuralMotionTests.Run(args);
            if (args.Contains("--native-scaling") || args.Contains("--native-fallback")) NativeDlssTests.Run(args);
            if (args.Contains("--scaling")) ScalingTests.Run(args);
            if (args.Contains("--gpu") || args.Contains("--wgc") || args.Contains("--usb")) Smoke(args);
            Console.WriteLine($"PASS: {_passed} pacing checks");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL: " + name);
        _passed++; Console.WriteLine("PASS: " + name);
    }
    private static CapturedFrame Frame(long tick, int width = 2) => new(ArrayPool<byte>.Shared.Rent(width * 8), width, 2, width * 4, false, tick, tick);

    private static void CadenceTests()
    {
        long period = Stopwatch.Frequency / 60, now = Stopwatch.Frequency;
        var cadence = new CaptureCadence();
        int copies = 0;
        for (int i=0;i<2400;i++)
        {
            long tick = now + i*period/4;
            if (cadence.Delay(60,tick)!=0) continue;
            cadence.Submitted(tick); copies++;
        }
        Check(copies is 600 or 601,"240 Hz changes are limited before copying to the CPU");
        long last = now + 2400*period/4;
        long remaining = cadence.Delay(60,last-1);
        Check(remaining > 0 && remaining <= period && cadence.Delay(60,last-1+remaining)==0,
            "pending changes retain a deadline even when a source goes idle");
        int held = 0;
        now += Stopwatch.Frequency*12;
        for (int i=0;i<600;i++)
        {
            long tick = now + i*period + (i%2==0 ? 0 : period/3);
            if (cadence.Delay(60,tick)!=0) held++;
            cadence.Submitted(tick);
        }
        Check(held==0,"normal capture jitter and resume do not add a frame of latency");
        Check(cadence.Delay(30,now)==0 && cadence.Delay(0,now)==0,
            "live 30 or native cadence changes clear deadlines");
        var settings = new MirrorDeckSettings();
        Check(settings.CaptureOverlay.DesktopFps==60,"older settings default to 60 fps for desktop sources");
        settings.CaptureOverlay.DesktopFps=120;
        Check(PreviewRenderSettings.From(settings).CaptureOverlay.DirectTransfer,"low-latency GPU transfer is enabled by default");
        settings.CaptureOverlay.DirectTransfer=false;
        Check(!PreviewRenderSettings.From(settings).CaptureOverlay.DirectTransfer,"the compatibility override reaches the preview");
        Check(PreviewRenderSettings.From(settings).CaptureOverlay.DesktopFps==120,"live render settings carry the capture limit");
    }

    private static void QueueTests()
    {
        using var queue = new CaptureFrameQueue();
        queue.Enqueue(Frame(10), 2);
        queue.Enqueue(Frame(20, 3), 2);
        Check(queue.Count == 2, "buffer count creates a real two-frame queue");
        Check(!queue.TryTake(15, 10, false, out _, out var wait) && wait == 5, "buffered frame waits for its source deadline");
        Check(queue.TryTake(20, 10, false, out var first, out _) && first!.SourceTicks == 10, "buffered frames retain FIFO ordering");
        first!.Dispose();
        Check(queue.TryTake(40, 0, false, out var resized, out _) && resized!.Width == 3 && resized.Stride == 12,
            "resize metadata stays attached to its own pixels");
        resized!.Dispose();
        queue.Enqueue(Frame(30), 2); queue.Enqueue(Frame(40), 2); queue.Enqueue(Frame(50), 2);
        Check(queue.Count == 2 && queue.Dropped == 1, "overflow is bounded and drops the oldest capture");
        Check(queue.TryTake(60, 0, true, out var latest, out _) && latest!.SourceTicks == 50 && queue.Dropped == 2,
            "low-latency mode selects the freshest capture");
        latest!.Dispose();
        queue.Enqueue(Frame(1), 2); queue.Enqueue(Frame(Stopwatch.Frequency), 2);
        Check(queue.TryTake(Stopwatch.Frequency + 1, 0, false, out var recovered, out _) && recovered!.SourceTicks == Stopwatch.Frequency,
            "stale backlog is discarded after a pause");
        recovered!.Dispose();
        Check(!queue.TryTake(0, 0, true, out _, out _), "empty queue does not invent frames");
    }

    private static void ClockTests()
    {
        var clock = new CaptureClock();
        long start = Stopwatch.Frequency * 10;
        double period = 1001.0 / 60000;
        long first = clock.Map(0, start);
        long second = clock.Map(period, start + (long)(period * Stopwatch.Frequency) + Stopwatch.Frequency / 500);
        Check(Math.Abs((second - first) / (double)Stopwatch.Frequency - period) < .000001,
            "59.94 Hz timestamps retain fractional cadence despite arrival jitter");
        long reset = clock.Map(0, start + Stopwatch.Frequency / 2);
        Check(reset == start + Stopwatch.Frequency / 2, "source timestamp reset reanchors the clock");
        Check(clock.Map(double.NaN, 123) == 123, "missing source timestamp falls back to monotonic arrival time");
        Check(clock.Map(300, start + Stopwatch.Frequency * 3) == start + Stopwatch.Frequency * 3,
            "large timestamp discontinuities do not stall playback");
        var metrics = new FramePacingMetrics();
        foreach (int ms in new[] { 0, 30, 40 })
        {
            long time = start + Stopwatch.Frequency * ms / 1000;
            metrics.Submit(time, time, time, false);
        }
        Check(metrics.Snapshot(1).IntervalP95 == 30 && metrics.Snapshot(1).IntervalP95 == 0,
            "small pacing samples include the slowest interval in p95, then reset");
        metrics.PresentWait(Stopwatch.Frequency/1000);
        metrics.PresentWait(Stopwatch.Frequency/200);
        Check(metrics.Snapshot(1).Wait == 3 && metrics.Snapshot(1).Wait == 0, "presentation wait is separate from CPU and GPU work");
    }

    private static void WaitTests()
    {
        var pressure = new PresentationPressure();
        long delay = Stopwatch.Frequency/80;
        var size = new Size(960,540);
        Check(!pressure.Observe(0,size,true,50,delay,60) && !pressure.Observe(0,size,true,51,delay,60),
            "a display change or a single slow presentation keeps single-frame latency");
        Check(pressure.Observe(0,size,true,52,delay,60) && pressure.Observe(0,size,true,52,0,60),
            "repeated missed deadlines caused by waits enable stable recovery");
        Check(!pressure.Observe(1,size,true,53,delay,60), "monitor switch restores single-frame latency");
        pressure.Observe(1,size,true,54,delay,60);
        Check(!pressure.Observe(1,new Size(1920,1080),true,55,delay,60), "resizing resets recent pressure");
        for (int i=0; i<50; ++i)
            if (pressure.Observe(1,size,i<25,56+i,i<25?0:delay,60)) throw new Exception("Unexpected latency increase");
        Check(!pressure.Observe(1,size,false,110,delay,60), "ordinary drops, caps and unsynchronized surfaces don't raise the present limit");
        using var wait = new FrameDeadlineWait();
        using var change = new AutoResetEvent(true);
        using var stop = new CancellationTokenSource();
        var timer = Stopwatch.StartNew();
        wait.Wait(Stopwatch.Frequency, stop.Token, change);
        Check(timer.ElapsedMilliseconds < 100, "new frame or resize interrupts a pending deadline");
        using var other = new AutoResetEvent(true);
        using var otherStop = new CancellationTokenSource();
        wait.Wait(Stopwatch.Frequency,otherStop.Token,other);
        Check(!other.WaitOne(0),"cached wait uses the current signal and cancellation token");
        stop.Cancel();
        bool canceled = false;
        try { wait.Wait(Stopwatch.Frequency, stop.Token, change); }
        catch (OperationCanceledException) { canceled = true; }
        Check(canceled, "shutdown cancels a deadline wait immediately");
    }

    private static void DlssSizingTests()
    {
        Check(DlssOutputSizing.Resolve(DlssOutputResolution.P1440, 1920, 1080, 640, 360, 3840, 2160) == (2560, 1440), "1080p capture can target 1440p independently of window size");
        Check(DlssOutputSizing.Resolve(DlssOutputResolution.P4K, 1920, 1080, 640, 360, 2560, 1440) == (3840, 2160), "1080p capture can target 4K independently of monitor size");
        Check(DlssOutputSizing.Resolve(DlssOutputResolution.PreviewWindow, 1920, 1080, 2304, 1296, 3840, 2160) == (2304, 1296), "window mode follows the preview viewport");
        Check(DlssOutputSizing.Resolve(DlssOutputResolution.CurrentMonitor, 1920, 1080, 640, 360, 3840, 2160) == (3840, 2160), "monitor mode follows the current monitor");
        Check(DlssOutputSizing.Resolve(DlssOutputResolution.P1440, 640, 480, 640, 360, 3840, 2160) == (1920, 1440), "fixed DLSS target preserves 4:3 input aspect");
        var settings = new MirrorDeckSettings { Scaling = new() { Filter = ScalingFilter.Dlss45, DlssOutputResolution = DlssOutputResolution.P4K } };
        var saved = JsonSerializer.Deserialize<MirrorDeckSettings>(JsonSerializer.Serialize(settings))!;
        Check(PreviewRenderSettings.From(saved).Scaling.DlssOutputResolution == DlssOutputResolution.P4K, "DLSS target survives settings/config JSON and preview IPC");
        Check(!JsonSerializer.Serialize(JsonSerializer.Deserialize<MirrorDeckSettings>("{\"FsrFrameGenerationEnabled\":true}")!).Contains("FsrFrameGeneration"), "old frame-generation setting is ignored on save");
        settings.Scaling.DlssSharpness = .63;
        saved = JsonSerializer.Deserialize<MirrorDeckSettings>(JsonSerializer.Serialize(settings))!;
        Check(PreviewRenderSettings.From(saved).Scaling.DlssSharpness == .63, "DLSS sharpness survives saved configurations and preview IPC");
        Check(JsonSerializer.Deserialize<ScalingSettings>("{\"Filter\":7}")!.DlssSharpness == 0, "older configurations default to no additional DLSS sharpening");
        var legacy = JsonSerializer.Deserialize<ScalingSettings>("{\"Filter\":7}")!;
        Check(legacy.DlssModel == DlssModel.M && legacy.DlssMotionQuality == DlssMotionQuality.Medium && legacy.DlssDetailProtection == 1,
            "older configurations retain M, medium motion and full detail protection");
        settings.Scaling.DlssModel = DlssModel.L;
        settings.Scaling.DlssMotionQuality = DlssMotionQuality.High;
        settings.Scaling.DlssDetailProtection = .37;
        saved = JsonSerializer.Deserialize<MirrorDeckSettings>(JsonSerializer.Serialize(settings))!;
        var preview = PreviewRenderSettings.From(saved).Scaling;
        Check(preview.DlssModel == DlssModel.L && preview.DlssMotionQuality == DlssMotionQuality.High && preview.DlssDetailProtection == .37,
            "model, motion quality and protection survive config JSON and preview IPC");
    }

    private static object? Get(object obj, string field) => obj.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(obj);
    private static void Call(object obj, string method, params object?[] args) => obj.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(obj, args);

    private sealed class FrameProbe : IOutputSink
    {
        public readonly TaskCompletionSource<int> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool WantsFrame(long ticks) => true;
        public void Fail(string message) => Ready.TrySetException(new InvalidOperationException(message));
        public void Submit(OutputFrame frame)
        {
            int lit = 0;
            using (frame)
            {
                for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++)
                {
                    int index = ((y+frame.Height/2-32)*frame.Width+x+frame.Width/2-32)*4;
                    if (frame.Data[index]>20 || frame.Data[index+1]>20 || frame.Data[index+2]>20) lit++;
                }
            }
            Ready.TrySetResult(lit);
        }
    }

    private static void Smoke(string[] args)
    {
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "MirrorDeck.portable"), "");
        if (args.Contains("--reshade"))
        {
            ReShadeBootstrapper.Initialize(Console.WriteLine);
            Check(ReShadeBootstrapper.LocalProxyLoaded, "ReShade runtime loads before the graphics device");
        }
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var logger = PreviewHostLogger.Create();
        bool wgc = args.Contains("--wgc");
        bool usb = args.Contains("--usb");
        int wgcRate = args.Contains("--produce") ? Math.Clamp(int.Parse(args[Array.IndexOf(args, "--produce")+1]),15,240) : 60;
        using var source = new SampleWindow { Text = "MirrorDeck pacing test source", ClientSize = new Size(640, 360), ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.None };
        if (wgc && (args.Contains("--source-primary") || args.Contains("--source-secondary")))
        {
            var screen = args.Contains("--source-secondary") ? Screen.AllScreens.FirstOrDefault(x=>!x.Primary) : null;
            var desktop = (screen ?? Screen.PrimaryScreen!).WorkingArea;
            source.StartPosition=FormStartPosition.Manual;
            source.Location=new Point(desktop.Right-690,desktop.Top+48);
        }
        if (wgc) source.Show();
        nint sourceHandle = wgc ? source.Handle : 0;
        string? device = wgc ? $"mirrordeck:window:{source.Handle.ToInt64():X}" : null;
        int? formatIndex = null;
        if (usb)
        {
            string settingsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MirrorDeck", "MirrorDeck.settings.json");
            using var settings = JsonDocument.Parse(File.ReadAllText(settingsFile));
            string? selected = settings.RootElement.GetProperty("SelectedVideoDeviceId").GetString();
            var enumerator = new DirectShowVideoDeviceEnumerator();
            var savedDevice = enumerator.GetVideoDevicesAsync().GetAwaiter().GetResult().FirstOrDefault(item => item.Id == selected);
            if (savedDevice == null) { Console.WriteLine("SKIP: saved USB capture device is not connected."); return; }
            var formats = enumerator.GetFormatsAsync(savedDevice).GetAwaiter().GetResult();
            var format = formats.FirstOrDefault(item => item.Width == 1920 && item.Height == 1080 && Math.Abs(item.FramesPerSecond - 60) < .1);
            if (format == null) { Console.WriteLine("SKIP: saved device does not expose a 1080p60 mode."); return; }
            device = savedDevice.Id;
            formatIndex = format.Index;
            Console.WriteLine("Hardware smoke: " + savedDevice.Name + " / " + format.DisplayName);
        }
        bool nativeDlss = args.Contains("--native-dlss");
        bool nativeNr = args.Contains("--nr-smoke");
        bool windowed = args.Contains("--windowed");
        bool moveMonitor = windowed && args.Contains("--move-monitor") && Screen.AllScreens.Length>1;
        int firstMonitorHz = 0, firstMonitorRevision = 0;
        bool closeLoading = args.Contains("--close-loading");
        bool switchLoading = args.Contains("--switch-loading");
        int coldState = 0;
        int syntheticWidth = args.Contains("--1080p") ? 1920 : 640;
        int syntheticHeight = args.Contains("--1080p") ? 1080 : 360;
        bool upscalers = args.Contains("--upscalers") || nativeDlss || nativeNr;
        ScalingFilter nativeFilter = nativeNr ? ScalingFilter.Dlss5 : ScalingFilter.Dlss45;
        bool smoothing = args.Contains("--smooth-live");
        int steadySeconds = args.Contains("--steady") ? Math.Clamp(int.Parse(args[Array.IndexOf(args,"--steady")+1]),10,180) : 0;
        var samples = new List<PreviewStatus>();
        int sourceFrames=0, startFrames=0;
        long previousTick = 0, previousSkipped = 0, previousBusy = 0;
        int previousProduced = 0;
        bool testClosure=wgc && args.Contains("--close-source");
        long closedAt=0;
        FrameProbe? probe = null;
        int probeDeadline = 0;
        long readyAt = 0, initialDrops = -1;
        bool sawLoading = false;
        int inputRate = args.Contains("--30-in") ? 30 : 60;
        bool hdrSmoke = args.Contains("--hdr-smoke") && wgc;
        bool hdrEffects = hdrSmoke && args.Contains("--hdr-effects");
        string? livePath = upscalers || smoothing || hdrSmoke || steadySeconds > 0 ? Path.Combine(AppContext.BaseDirectory, "scaler-smoke-settings.json") : null;
        var liveSettings = new PreviewRenderSettings { VSyncEnabled = true, LowLatencyMode = true, Scaling = new() { Sharpness = 0 } };
        using var ipc = args.Contains("--live-channel") ? new PreviewStatusChannel() : null;
        using var blocked = ipc == null ? null : new FileStream(Path.Combine(AppContext.BaseDirectory,"no-disk-"+Guid.NewGuid()+".json"),
            FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,1,FileOptions.DeleteOnClose);
        if (ipc != null)
        {
            Environment.SetEnvironmentVariable("MIRRORDECK_STATUS",ipc.Name);
            livePath = blocked!.Name;
        }
        liveSettings.Output.HdrCaptureEnabled = hdrSmoke;
        if (wgc && args.Contains("--capture-limit"))
            liveSettings.CaptureOverlay.DesktopFps = int.Parse(args[Array.IndexOf(args, "--capture-limit")+1]);
        if (smoothing)
        {
            liveSettings.MotionMultiplier = 2;
            liveSettings.SkipStaticFrames = false;
        }
        if (nativeNr && args.Contains("--nr-native-size"))
        {
            liveSettings.Scaling.Neural.WorkHeight = 2160;
            liveSettings.Scaling.Neural.Style = NeuralStyle.Cinematic;
            liveSettings.Scaling.Neural.SkinStructure = 1;
        }
        void ChangeFilter(ScalingFilter filter)
        {
            liveSettings.Scaling.Filter = filter;
            if (ipc!=null)
            {
                ipc.PublishRenderSettings(JsonSerializer.SerializeToUtf8Bytes(liveSettings,new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                return;
            }
            File.WriteAllText(livePath! + ".tmp", JsonSerializer.Serialize(liveSettings, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            File.Move(livePath + ".tmp", livePath!, true);
        }
        if (upscalers) ChangeFilter(nativeDlss || nativeNr ? nativeFilter : ScalingFilter.Bilinear);
        else if (hdrSmoke || smoothing || ipc != null || steadySeconds > 0) ChangeFilter(ScalingFilter.Bilinear);
        using var preview = new PreviewForm(new PreviewHostOptions(device, formatIndex, 640, 360, false, livePath, null, true, 60), logger);
        preview.Text = "MirrorDeck pacing smoke test";
        if (args.Contains("--primary") || args.Contains("--secondary"))
        {
            var area = args.Contains("--secondary") ? Screen.AllScreens.First(s=>!s.Primary).WorkingArea : Screen.PrimaryScreen!.WorkingArea;
            preview.StartPosition = FormStartPosition.Manual;
            preview.Location = new Point(area.Left+40,area.Top+40);
        }
        using var cancel = new CancellationTokenSource();
        Task? producer = null;
        Exception? error = null;
        string renderer = "";
        var stopwatch = Stopwatch.StartNew();
        int stage = 0;
        using var tick = new System.Windows.Forms.Timer { Interval = 16 };
        preview.Shown += (_, _) =>
        {
            if (args.Contains("--gpu-timing"))
                typeof(PreviewForm).GetField("_gpuTiming",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(preview,true);
            if (!wgc && !usb)
            {
                ((Panel)Get(preview, "_previewPanel")!).Controls.Clear();
                Call(preview, "HideReShadeTip");
                Call(preview, "StartRenderWorker");
                producer = Task.Run(() =>
                {
                    using var wait = new FrameDeadlineWait();
                    using var changed = new AutoResetEvent(false);
                    // Keep the identical moving gradient without recomputing two
                    // million pixels per callback at 1080p. Test-source work must
                    // not become the pacing bottleneck we are trying to measure.
                    byte[] row = new byte[(syntheticWidth + 256) * 4];
                    for (int x = 0; x < syntheticWidth + 256; x++)
                    {
                        row[x * 4] = (byte)x; row[x * 4 + 1] = 100;
                        row[x * 4 + 2] = 200; row[x * 4 + 3] = 255;
                    }
                    long origin = Stopwatch.GetTimestamp();
                    for (int frame = 0; !cancel.IsCancellationRequested; frame++)
                    {
                        long due = origin + (long)(frame * Stopwatch.Frequency / (double)inputRate);
                        while (Stopwatch.GetTimestamp() < due && !cancel.IsCancellationRequested)
                            wait.Wait(due - Stopwatch.GetTimestamp(), cancel.Token, changed);
                        byte[] pixels = ArrayPool<byte>.Shared.Rent(syntheticWidth * syntheticHeight * 4);
                        for (int y = 0; y < syntheticHeight; y++)
                            Buffer.BlockCopy(row, (frame % 256) * 4, pixels, y * syntheticWidth * 4, syntheticWidth * 4);
                        Call(preview, "QueueFrame", pixels, syntheticWidth * syntheticHeight * 4, syntheticWidth, syntheticHeight, syntheticWidth * 4, false, frame / (double)inputRate, null);
                    }
                }, cancel.Token);
            }
            else if (wgc)
            {
                producer = Task.Run(() =>
                {
                    using var renderer = new D3D12PreviewRenderer(sourceHandle, new Size(640, 360), Console.WriteLine) { RecoveringPace = true };
                    using var wait = new FrameDeadlineWait();
                    using var changed = new AutoResetEvent(false);
                    byte[] pixels = new byte[640 * 360 * 4];
                    var settings = new PreviewRenderSettings { DisableProcessing = true, VSyncEnabled = true };
                    long origin = Stopwatch.GetTimestamp();
                    for (int frame = 0; !cancel.IsCancellationRequested; frame++)
                    {
                        long due = origin + (long)(frame * Stopwatch.Frequency / (double)wgcRate);
                        long late = Stopwatch.GetTimestamp() - due;
                        if (late > Stopwatch.Frequency * 2 / wgcRate)
                        {
                            origin += late;
                            due += late;
                        }
                        while (Stopwatch.GetTimestamp() < due)
                            wait.Wait(due - Stopwatch.GetTimestamp(), cancel.Token, changed);
                        while (!renderer.WaitForPresentation(cancel.Token)) cancel.Token.ThrowIfCancellationRequested();
                        for (int i = 0; i < pixels.Length; i += 4)
                        {
                            pixels[i] = (byte)((i / 4) % 640 + frame * 2);
                            pixels[i + 1] = 100; pixels[i + 2] = 200; pixels[i + 3] = 255;
                        }
                        renderer.Render(pixels, 640, 360, 2560, false, new Size(640, 360), settings);
                        Interlocked.Increment(ref sourceFrames);
                    }
                }, cancel.Token);
            }
            stopwatch.Restart(); tick.Start();
        };
        tick.Tick += (_, _) =>
        {
            try
            {
                if (producer is { IsFaulted: true }) producer.GetAwaiter().GetResult();
                int second = (int)stopwatch.Elapsed.TotalSeconds;
                if ((nativeNr || nativeDlss) && Get(preview, "_gpuRenderer") is D3D12PreviewRenderer { LoadingModel: true })
                    sawLoading |= ((string)Get(preview,"_rendererMode")!).Contains("Loading DLSS");
                if (closeLoading || switchLoading)
                {
                    if (second > 30) throw new TimeoutException($"Loading transition {coldState}: " + renderer);
                    renderer = (string)Get(preview,"_rendererMode")!;
                    if (sawLoading && coldState==0)
                    {
                        Check(renderer.Contains("D3D12 / Loading DLSS"),"first frames do not block on model initialization");
                        if (closeLoading) { tick.Stop(); cancel.Cancel(); preview.Close(); return; }
                        ChangeFilter(ScalingFilter.Bilinear);
                        coldState++;
                    }
                    else if (coldState==1 && renderer=="D3D12 shaders")
                    {
                        Check(true,"spatial filter takes over during initialization");
                        Call(preview,"ToggleFreeze");
                        liveSettings.Scaling.Neural.WorkHeight=360;
                        ChangeFilter(ScalingFilter.Dlss5);
                        coldState++;
                    }
                    else if (coldState==2 && renderer.Contains("native DLSS 5 NR") && renderer.Contains("work=640x360"))
                    {
                        Check((bool)Get(preview, "_frozen")!,"last requested model is applied to a frozen picture");
                        preview.ClientSize=new Size(1280,720);
                        liveSettings.Scaling.DlssOutputResolution=DlssOutputResolution.P1440;
                        ChangeFilter(ScalingFilter.Dlss45);
                        coldState++;
                    }
                    else if (coldState==3 && renderer.Contains("native DLSS 4") && renderer.Contains("2560x1440"))
                    {
                        Check(true,"frozen picture switches to super resolution without a new source frame");
                        tick.Stop(); cancel.Cancel(); preview.Close();
                    }
                    return;
                }
                if (closedAt!=0)
                {
                    if (Stopwatch.GetElapsedTime(closedAt).TotalSeconds>4) throw new TimeoutException("Preview did not close on loss of its window.");
                    return;
                }
                if (second < stage + 2) return;
                renderer = (string)Get(preview, "_rendererMode")!;
                if (stage == 0) { preview.ClientSize = new Size(960, 540); if (upscalers) ChangeFilter(nativeDlss || nativeNr ? nativeFilter : ScalingFilter.FsrEasu); stage = 2; }
                else if (stage == 2)
                {
                    if (wgc && args.Contains("--require-direct"))
                        Check(renderer.Contains("GPU transfer"),"Windows capture uses the direct GPU path: "+renderer);
                    if (moveMonitor)
                    {
                        firstMonitorHz=(int)Get(preview,"_monitorHz")!;
                        firstMonitorRevision=(int)Get(preview,"_monitorRevision")!;
                        var next = Screen.AllScreens.First(s=>s.DeviceName!=Screen.FromControl(preview).DeviceName);
                        preview.Location=new Point(next.WorkingArea.Left+48,next.WorkingArea.Top+48);
                    }
                    if (hdrEffects)
                    {
                        Check(renderer.Contains("HDR") && !renderer.Contains("HDR effects"),"WGC starts with unmodified HDR");
                        liveSettings.Output.HdrEffects=true;
                        liveSettings.Color.Temperature=.3;
                        ChangeFilter(liveSettings.Scaling.Filter);
                    }
                    if (!windowed) Call(preview, "ToggleFullscreen");
                    if (nativeDlss)
                    {
                        liveSettings.Scaling.DlssSharpness = .63;
                        liveSettings.Scaling.DlssModel = DlssModel.Auto;
                        liveSettings.Scaling.DlssMotionQuality = args.Contains("--high-motion") ? DlssMotionQuality.High : DlssMotionQuality.Medium;
                        liveSettings.Scaling.DlssDetailProtection = .73;
                        liveSettings.Output.ProcessingMaxHeight = 720;
                    }
                    if (nativeNr) { liveSettings.Scaling.Neural.Intensity = .6; liveSettings.Scaling.Neural.Style = NeuralStyle.Cinematic; }
                    if (upscalers) ChangeFilter(nativeDlss || nativeNr ? nativeFilter : ScalingFilter.AnimeLineArt);
                    stage = 4;
                }
                else if (stage == 4)
                {
                    if (steadySeconds > 0 && samples.Count * 2 < steadySeconds)
                    {
                        if (second > steadySeconds + 60) throw new TimeoutException("Not enough unique steady samples; renderer: " + renderer);
                        var sample = (PreviewStatus)Get(preview,"_previewStatus")!;
                        if (readyAt == 0)
                        {
                            if (second < 8 || (nativeNr && !renderer.Contains("native DLSS 5 NR")) ||
                                (nativeDlss && !renderer.Contains("native DLSS 4"))) return;
                            var screen=Screen.FromControl(preview);
                            Console.WriteLine($"Measuring {preview.ClientSize.Width}x{preview.ClientSize.Height}, fullscreen={Get(preview,"_fullscreen")}, display={screen.Bounds.Width}x{screen.Bounds.Height} @ {Get(preview,"_monitorHz")} Hz, active={preview.ContainsFocus}.");
                            readyAt = Stopwatch.GetTimestamp();
                            startFrames=Volatile.Read(ref sourceFrames);
                        }
                        if (wgc && previousTick != sample.TelemetryTick && sample.TelemetryTick != 0)
                        {
                            var capture = (WindowsGraphicsCaptureMirror)Get(preview, "_graphicsCapture")!;
                            long skipped = (long)Get(capture, "_coalesced")!;
                            long busy = (long)Get(capture, "_busyDrops")!;
                            int produced = Volatile.Read(ref sourceFrames);
                            if (previousTick > 0 && sample.SampleSeconds > 0)
                                Console.WriteLine($"WGC sample: produced={(produced-previousProduced)/sample.SampleSeconds:0.00} fps, limited={skipped-previousSkipped}, busy={busy-previousBusy}");
                            previousProduced = produced;
                            previousTick = sample.TelemetryTick;
                            previousSkipped = skipped;
                            previousBusy = busy;
                        }
                        if (sample.TelemetryTick - sample.SampleSeconds * Stopwatch.Frequency < readyAt)
                            initialDrops = sample.Dropped;
                        else if (samples.Count == 0 || samples[^1].TelemetryTick < sample.TelemetryTick)
                        {
                            samples.Add(sample);
                            Console.WriteLine($"steady {second}s input={sample.InputFps:0.00}, output={sample.OutputFps:0.00}, age={sample.AgeMs:0.00}ms, submit={sample.SubmitMs:0.00}ms, wait={sample.PresentWaitMs:0.00}ms, dropped={sample.Dropped}, recovery={sample.RecoveringPace}, active={preview.ContainsFocus}");
                        }
                        return;
                    }
                    if ((upscalers || smoothing) && second < 16) return;
                    if (!usb && !hdrSmoke)
                    {
                        if (probe==null)
                        {
                            probeDeadline = second + 5;
                            preview.RequestStill(probe = new FrameProbe());
                        }
                        if (second > probeDeadline) throw new TimeoutException("No rendered pixels returned.");
                        if (!probe.Ready.Task.IsCompleted) return;
                        Check(probe.Ready.Task.GetAwaiter().GetResult()>3000, "rendered texture contains nonblack pixels");
                    }
                    if (samples.Count>1)
                    {
                        var elapsed = samples.Sum(s=>s.SampleSeconds);
                        var mean = samples.Sum(s=>s.OutputFps*s.SampleSeconds) / elapsed;
                        var incoming = samples.Sum(s=>s.InputFps*s.SampleSeconds) / elapsed;
                        if (args.Contains("--gpu-timing"))
                            Check(samples.All(s=>s.QueueMs>0 && s.QueueMs<1000),
                                $"GPU queue timing delivered without blocking: {samples.Average(s=>s.QueueMs):0.000} ms average");
                        else Check(samples.All(s=>s.QueueMs==0),"GPU query work remains off by default");
                        Console.WriteLine($"Steady average: {incoming:0.00} in, {mean:0.00} submitted; {samples.Min(s=>s.OutputFps):0.00} minimum sample, {samples[^1].Dropped-initialDrops} new drops in {elapsed:0.00}s.");
                        if (wgc)
                        {
                            double produced=(Volatile.Read(ref sourceFrames)-startFrames)/Stopwatch.GetElapsedTime(readyAt).TotalSeconds;
                            Console.WriteLine($"WGC source: {produced:0.00} fps on {MotionClock.Refresh(Screen.FromControl(source))} Hz.");
                        }
                        if (!wgc && !usb && !smoothing)
                            Check(mean>=inputRate*.98 && incoming>=inputRate*.98,"synthetic steady-state submission stays within 2% of requested cadence");
                    }
                    if (hdrSmoke) Check(renderer.Contains("HDR"), "WGC FP16 frames reach the HDR renderer across fullscreen transitions");
                    if (hdrEffects)
                    {
                        Check(renderer.Contains("HDR effects") && !renderer.Contains("unavailable"),
                            "WGC applies GPU picture effects to FP16 input without restarting capture");
                        liveSettings.Output.HdrEffects=false;
                        ChangeFilter(liveSettings.Scaling.Filter);
                    }
                    if (moveMonitor)
                    {
                        var current = Screen.FromControl(preview);
                        Check((int)Get(preview,"_monitorRevision")! > firstMonitorRevision &&
                            (string)Get(preview,"_monitorDevice")! == current.DeviceName,
                            $"window moved to {current.DeviceName}, {firstMonitorHz} Hz -> {Get(preview,"_monitorHz")} Hz");
                        var gpu=(D3D12PreviewRenderer)Get(preview,"_gpuRenderer")!;
                        var swap=(Vortice.DXGI.IDXGISwapChain3)Get(gpu,"_swapChain")!;
                        Check(swap.MaximumFrameLatency==(gpu.RecoveringPace ? 2u : 1u),"presentation queue follows new display timing");
                    }
                    if (smoothing)
                    {
                        var stats=(PreviewStatus)Get(preview,"_previewStatus")!;
                        int refresh=(int)Get(preview,"_monitorHz")!;
                        Console.WriteLine($"Smoothing on {refresh} Hz monitor: {stats.InputFps:0.00} Hz captured, {stats.OutputFps:0.00} fps submitted; {stats.AgeMs:0.0} ms average age");
                        if (refresh >= inputRate*2)
                            Check(renderer.Contains("motion 2x") && stats.OutputFps>1.6*inputRate, "2x motion reaches fullscreen swap chain");
                        else Check(!renderer.Contains("motion 2x"),"smoothing paused at refresh limit");
                        liveSettings.MotionMultiplier = 1;
                        ChangeFilter(liveSettings.Scaling.Filter);
                    }
                    if (!windowed) Call(preview, "ToggleFullscreen");
                    if (upscalers)
                    {
                        if (nativeNr || nativeDlss && !args.Contains("--reshade"))
                        {
                            var gpu = (D3D12PreviewRenderer)Get(preview,"_gpuRenderer")!;
                            var swap = (Vortice.DXGI.IDXGISwapChain3)Get(gpu, "_swapChain")!;
                            Check(sawLoading && !gpu.LoadingModel && swap.MaximumFrameLatency == (gpu.RecoveringPace ? 2u : 1u),
                                "spatial frames submitted during warmup; latency returns to the active pacing policy");
                        }
                        var current = (PreviewRenderSettings)Get(preview, "_renderSettings")!;
                        Check(current.Scaling.Filter == (nativeDlss || nativeNr ? nativeFilter : ScalingFilter.AnimeLineArt), "live settings watcher applied requested scaler without restarting");
                        if (nativeNr) Check(current.Scaling.Neural.Intensity == .6 && current.Scaling.Neural.Style == NeuralStyle.Cinematic && renderer.Contains("DLSS 5 NR"), "native NR style and intensity changed live through atomic settings replacement: " + renderer);
                        if (nativeDlss) Check(current.Scaling.DlssSharpness == .63, "DLSS sharpness changed through live settings IPC without relaunch");
                        if (nativeDlss) Check(current.Scaling.DlssModel == DlssModel.Auto && current.Scaling.DlssDetailProtection == .73 &&
                            current.Scaling.DlssMotionQuality == (args.Contains("--high-motion") ? DlssMotionQuality.High : DlssMotionQuality.Medium),
                            "model, motion and protection changed through live settings IPC without relaunch");
                        if (nativeDlss) Check(args.Contains("--reshade") ? renderer.Contains("native DLSS bypassed") : renderer.Contains("native DLSS") && renderer.Contains("preset"),
                            args.Contains("--reshade") ? "ReShade owns NGX without a conflicting native session: " + renderer : "native NGX DLSS is active, not a fallback: " + renderer);
                        if (nativeDlss && !windowed && !args.Contains("--reshade"))
                        {
                            var panel = (Control)Get(preview, "_previewPanel")!;
                            // The window has just left fullscreen; compare against the
                            // monitor surface reported before that transition.
                            var fullSize = Screen.FromControl(panel).Bounds.Size;
                            Check(renderer.Contains($"surface={fullSize.Width}x{fullSize.Height}"), "fullscreen native output uses physical monitor pixels despite a 720p processing cap");
                        }
                        liveSettings.LowLatencyMode = false;
                        liveSettings.FrameBufferCount = 2;
                        ChangeFilter(ScalingFilter.SharpBilinear);
                        stage = second;
                    }
                    else
                    {
                        var settings = (PreviewRenderSettings)Get(preview, "_renderSettings")!;
                        settings.LowLatencyMode = false;
                        if (testClosure)
                        {
                            liveSettings.CaptureOverlay.DirectTransfer=false;
                            liveSettings.CaptureOverlay.DesktopFps=30;
                            ChangeFilter(liveSettings.Scaling.Filter);
                        }
                        stage = second;
                    }
                }
                else
                {
                    if (hdrEffects) Check(renderer.Contains("HDR") && !renderer.Contains("HDR effects"),
                        "disabling the HDR working path live restores direct HDR presentation");
                    if (testClosure)
                    {
                        var capture = (WindowsGraphicsCaptureMirror)Get(preview,"_graphicsCapture")!;
                        Check((int)Get(capture, "_captureRate")! == 30,"Windows capture changes rate live without restart");
                        if (args.Contains("--require-direct")) Check(!renderer.Contains("GPU transfer"),"live buffered mode returns to staging transfer");
                        cancel.Cancel();
                        try { producer!.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
                        closedAt=Stopwatch.GetTimestamp();
                        source.Close();
                        return;
                    }
                    tick.Stop(); cancel.Cancel(); preview.Close();
                }
            }
            catch (Exception ex) { error = ex; tick.Stop(); cancel.Cancel(); preview.Close(); }
        };
        Application.Run(preview);
        cancel.Cancel();
        try { producer?.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        if (wgc && !source.IsDisposed) source.Close();
        if (error != null) throw error;
        if (testClosure) Check(closedAt>0 && preview.IsDisposed,"closing only the captured window stops the entire preview");
        if (ipc != null) Check(blocked!.Length==0 && Get(preview,"_settingsWatcher")==null,
            "paired preview loaded and changed settings without disk access");
        Check(renderer.StartsWith("D3D12"), "DX12 rendered through resize/fullscreen/buffer-mode changes: " + renderer);
        Check(((TaskCompletionSource)Get(preview, "_renderStopped")!).Task.IsCompleted,
            "render worker shut down without blocking the window thread");
        Console.WriteLine("Smoke log: " + Path.Combine(AppContext.BaseDirectory, "MirrorDeck.log"));
    }
    private sealed class SampleWindow : Form
    {
        protected override bool ShowWithoutActivation => true;
    }
}
