using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace MirrorDeck.PreviewHost;

internal sealed class FrameDeadlineWait : IDisposable
{
    private readonly EventWaitHandle? _timer;
    private WaitHandle[]? _waitSet;
    public FrameDeadlineWait()
    {
        nint handle = CreateWaitableTimerExW(0, null, 2, 0x1F0003);
        if (handle == 0) handle = CreateWaitableTimerExW(0, null, 0, 0x1F0003);
        if (handle == 0) return;
        _timer = new EventWaitHandle(false, EventResetMode.AutoReset);
        _timer.SafeWaitHandle = new SafeWaitHandle(handle, true);
    }
    public void Wait(long ticks, CancellationToken cancellation, WaitHandle changed)
    {
        cancellation.ThrowIfCancellationRequested();
        ticks = Math.Clamp(ticks, 1, Stopwatch.Frequency / 10);
        long due = -Math.Max(1, (long)Math.Ceiling(ticks * 10000000.0 / Stopwatch.Frequency));
        bool armed = _timer != null && SetWaitableTimer(_timer.SafeWaitHandle, ref due, 0, 0, 0, false);
        var cancel = cancellation.WaitHandle;
        if (_waitSet == null || _waitSet[0] != cancel || _waitSet[1] != changed || _waitSet.Length != (armed ? 3 : 2))
            _waitSet = armed ? [cancel, changed, _timer!] : [cancel, changed];
        WaitHandle.WaitAny(_waitSet, armed ? Timeout.Infinite : Math.Max(1, (int)Math.Ceiling(ticks * 1000.0 / Stopwatch.Frequency)));
        cancellation.ThrowIfCancellationRequested();
    }
    public void Dispose() => _timer?.Dispose();
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint access);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, nint completion, nint arg, bool resume);
}
