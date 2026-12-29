using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Vortice.Direct3D12;

namespace MirrorDeck.PreviewHost;

// One serialized loader per live preview, shared by all its effect layers. Only
// the render thread schedules and takes ownership of contexts. No captured
// buffers, allocator lists or swap-chain targets cross into the loader.
internal sealed class DlssLoader(Action redraw)
{
    private Task _tail = Task.CompletedTask;
    private int _pending;
    public bool Loading => Volatile.Read(ref _pending) != 0;
    internal Action Redraw => redraw;

    internal Task<NativeDlss> Load(ID3D12Device device, ID3D12CommandQueue queue, Action<string> log,
        NativeDlss.Shape shape, NativeDlss? current, CancellationToken token)
    {
        // Hold COM references even if the renderer is replaced during startup.
        var retainedDevice = device.QueryInterface<ID3D12Device>();
        var retainedQueue = queue.QueryInterface<ID3D12CommandQueue>();
        Interlocked.Increment(ref _pending);
        var job = _tail.ContinueWith(_ =>
        {
            using var d = retainedDevice;
            using var q = retainedQueue;
            try
            {
                var start = Stopwatch.GetTimestamp();
                token.ThrowIfCancellationRequested();
                if (current != null && current.Neural != shape.Neural)
                {
                    current.Dispose();
                    current = null;
                }
                current ??= new NativeDlss(d,q,log,shape.Neural);
                token.ThrowIfCancellationRequested();
                current.Prepare(shape);
                log($"Model ready in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:0}ms: {current.Status}");
                return current;
            }
            catch { current?.Dispose(); throw; }
        }, TaskScheduler.Default);
        _tail = job.ContinueWith(_ =>
        {
            Interlocked.Decrement(ref _pending);
            redraw();
        }, TaskScheduler.Default);
        return job;
    }

    internal void Discard(Task<NativeDlss> pending)
    {
        _tail = _tail.ContinueWith(prior =>
        {
            if (pending.IsCompletedSuccessfully) pending.Result.Dispose();
            else _ = pending.Exception;
        }, TaskScheduler.Default);
    }

    public void Drain() => _tail.GetAwaiter().GetResult();
}

internal sealed partial class D3D12PreviewRenderer
{
    private readonly DlssLoader? _loader;
    private Task<NativeDlss>? _loading;
    private CancellationTokenSource? _loadingStop;
    private NativeDlss.Shape _shape;

    private NativeDlss? GetDlss(NativeDlss.Shape shape)
    {
        if (_loader == null)
        {
            // Offscreen export must never substitute a startup frame.
            if (_dlss != null && _dlss.Neural != shape.Neural) { WaitForGpu(); ReleaseDlss(); }
            return _dlss ??= new NativeDlss(_device,_commandQueue,_log,shape.Neural);
        }
        if (_loading != null)
        {
            if (!_loading.IsCompleted) return null;
            var completed = _loading;
            _loading = null;
            _loadingStop!.Dispose();
            _loadingStop = null;
            if (completed.IsCompletedSuccessfully || _shape == shape) _dlss = completed.GetAwaiter().GetResult();
            else _ = completed.Exception;
        }
        if (_dlss != null && _shape == shape) return _dlss;
        _shape = shape;
        _loadingStop = new();
        _loading = _loader.Load(_device,_commandQueue,_log,shape,_dlss,_loadingStop.Token);
        _dlss = null;
        return null;
    }

    private void SuspendDlss()
    {
        if (_loading != null) ReleaseDlss();
        _dlss?.Suspend();
        _shape = default;
    }

    private void ReleaseDlss()
    {
        _loadingStop?.Cancel();
        _loadingStop?.Dispose();
        _loadingStop = null;
        if (_loading != null) _loader!.Discard(_loading);
        _loading = null;
        _dlss?.Dispose();
        _dlss = null;
        _shape = default;
    }
}
