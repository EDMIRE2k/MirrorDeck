using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace MirrorDeck.PreviewHost;

internal sealed class CapturedFrame : IDisposable
{
    public byte[] Pixels { get; }
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public bool BottomUp { get; }
    public long ArrivalTicks { get; }
    public long SourceTicks { get; }
    public MirrorDeck.Core.Models.CapturePixelFormat PixelFormat { get; }
    public GpuCaptureBridge.Slot? Gpu { get; }
    private bool _disposed;

    public CapturedFrame(byte[] pixels, int width, int height, int stride, bool bottomUp, long arrival, long source,
        MirrorDeck.Core.Models.CapturePixelFormat pixelFormat = MirrorDeck.Core.Models.CapturePixelFormat.Bgra8,
        GpuCaptureBridge.Slot? gpu = null)
    {
        Pixels = pixels; Width = width; Height = height; Stride = stride;
        BottomUp = bottomUp; ArrivalTicks = arrival; SourceTicks = source;
        PixelFormat = pixelFormat;
        Gpu = gpu;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (Gpu != null) Gpu.Release();
        else ArrayPool<byte>.Shared.Return(Pixels);
    }
}

// Called under the capture queue lock. Map capture clocks to a monotonic host clock,
// preserving fractional frame rates and resetting on source restarts/discontinuities.
internal sealed class CaptureClock
{
    private double _previous = double.NaN;
    private double _origin;
    private long _hostOrigin;
    private long _previousArrival;

    public long Map(double seconds, long arrival)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return arrival;
        if (!double.IsFinite(_previous) || seconds <= _previous || seconds - _previous > 1
            || arrival - _previousArrival > Stopwatch.Frequency)
        {
            _origin = seconds;
            _hostOrigin = arrival;
        }
        long mapped = _hostOrigin + (long)((seconds - _origin) * Stopwatch.Frequency);
        if (mapped > arrival)
        {
            _hostOrigin -= mapped - arrival;
            mapped = arrival;
        }
        _previous = seconds;
        _previousArrival = arrival;
        return mapped;
    }
}

// Queue ownership is explicit: enqueuing transfers ownership; taking transfers it
// to the render worker. Metadata travels with pixels even during source resize.
internal sealed class CaptureFrameQueue : IDisposable
{
    private readonly Queue<CapturedFrame> _frames = new();
    public long Dropped { get; private set; }
    public int Count => _frames.Count;

    public void Enqueue(CapturedFrame frame, int capacity)
    {
        while (_frames.Count >= Math.Clamp(capacity, 1, 8)) Drop();
        _frames.Enqueue(frame);
    }

    public bool TryTake(long now, long delay, bool latest, out CapturedFrame? frame, out long waitTicks)
    {
        frame = null;
        waitTicks = 0;
        if (_frames.Count == 0) return false;
        if (latest)
            while (_frames.Count > 1) Drop();
        else
            while (_frames.Count > 1 && now - _frames.Peek().SourceTicks > Math.Max(Stopwatch.Frequency / 5, delay * 3)) Drop();
        waitTicks = _frames.Peek().SourceTicks + delay - now;
        if (waitTicks > 0) return false;
        frame = _frames.Dequeue();
        return true;
    }

    public long NextDue(long delay) => _frames.Count == 0 ? long.MaxValue : _frames.Peek().SourceTicks + delay;
    private void Drop() { _frames.Dequeue().Dispose(); Dropped++; }
    public void Dispose() { while (_frames.Count > 0) _frames.Dequeue().Dispose(); }
}

// Allow a second outstanding present only after the display wait has actually
// cost us multiple input frames. Keep that decision until the surface changes:
// a successful recovery is not evidence that the bottleneck went away.
internal sealed class PresentationPressure
{
    private long _dropped;
    private int _samples, _misses, _monitor;
    private System.Drawing.Size _size;
    private bool _relaxed;

    public bool Observe(int monitor, System.Drawing.Size size, bool eligible, long dropped, long waited, double sourceFps)
    {
        if (!eligible || _size != size || _monitor != monitor || dropped < _dropped)
        {
            _relaxed = false;
            _samples = _misses = 0;
            _dropped = dropped;
            _size = size;
            _monitor = monitor;
            return false;
        }
        if (!_relaxed)
        {
            if (dropped > _dropped && waited >= Stopwatch.Frequency * .35 / Math.Clamp(sourceFps, 10, 240))
                _misses++;
            if (_misses >= 2) _relaxed = true;
            if (++_samples >= 24) _samples = _misses = 0;
        }
        _dropped = dropped;
        return _relaxed;
    }
}

internal sealed class FramePacingMetrics
{
    private readonly object _sync = new();
    private readonly List<double> _arrivals = new();
    private readonly List<double> _submits = new();
    private readonly List<double> _ages = new();
    private readonly List<double> _work = new();
    private readonly List<double> _displaySteps = new();
    private DisplayedFrameStatistics? _lastDisplay;
    private long _lastArrival, _lastSubmit;
    private long _presentationTicks;
    private int _presentationCount;
    private int _captured, _submitted, _repeated;
    private readonly List<double> _gpu = new(20);

    public void Gpu(double elapsedMs)
    {
        lock (_sync) Add(_gpu,elapsedMs);
    }

    public void Capture(long now)
    {
        lock (_sync)
        {
            if (_lastArrival != 0) Add(_arrivals, Milliseconds(now - _lastArrival));
            _lastArrival = now; _captured++;
        }
    }

    public void Submit(long started, long completed, long source, bool repeated)
    {
        lock (_sync)
        {
            if (_lastSubmit != 0) Add(_submits, Milliseconds(started - _lastSubmit));
            _lastSubmit = started;
            Add(_ages, Milliseconds(started - source));
            Add(_work, Milliseconds(completed - started));
            _submitted++; if (repeated) _repeated++;
        }
    }

    public void PresentWait(long ticks)
    {
        lock (_sync)
        {
            _presentationTicks += ticks;
            _presentationCount++;
        }
    }

    public (string Text, double Fps, double CaptureRate, double Age, double Submit, double IntervalP95, double Queue, double Wait) Snapshot(double seconds)
    {
        lock (_sync)
        {
            var captureRate = _captured / seconds;
            double age = _ages.Count == 0 ? 0 : _ages.Average();
            double submit = _work.Count == 0 ? 0 : _work.Average();
            double wait = Milliseconds(_presentationTicks) / Math.Max(1, _presentationCount);
            _presentationCount = 0;
            _presentationTicks = 0;
            double queue = _gpu.Count == 0 ? 0 : _gpu.Average();
            _gpu.Clear();
            string text = $"capture={_captured / seconds:0.00}fps, submitted={_submitted / seconds:0.00}fps, redraws={_repeated}, "
                + $"arrivalMs[{Summarize(_arrivals)}], submitIntervalMs[{Summarize(_submits, out double p95)}], "
                + $"frameAgeMs[{Summarize(_ages)}], renderAndPresentCpuMs[{Summarize(_work)}], "
                + $"presentationWaitMs={wait:0.00}, displayRefreshSteps[{Summarize(_displaySteps)}]";
            double fps = (_submitted - _repeated) / seconds;
            _captured = _submitted = _repeated = 0;
            return (text, fps, captureRate, age, submit, p95, queue, wait);
        }
    }

    public void Display(DisplayedFrameStatistics? statistics)
    {
        lock (_sync)
        {
            if (statistics is { } current && _lastDisplay is { } previous
                && current.Presents == previous.Presents + 1 && current.Refreshes >= previous.Refreshes)
                Add(_displaySteps, current.Refreshes - previous.Refreshes);
            _lastDisplay = statistics;
        }
    }

    private static string Summarize(List<double> values) => Summarize(values, out _);

    private static string Summarize(List<double> values, out double p95)
    {
        p95 = 0;
        if (values.Count == 0) return "n/a";
        values.Sort();
        // Nearest rank for both percentiles, including sparse DXGI observations.
        p95 = values[(values.Count * 95 - 1) / 100];
        string text = $"p50={values[(values.Count - 1) / 2]:0.00},p95={p95:0.00},max={values[^1]:0.00}";
        values.Clear(); return text;
    }
    private static void Add(List<double> samples, double value) { if (samples.Count < 2048) samples.Add(value); }
    private static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
}
