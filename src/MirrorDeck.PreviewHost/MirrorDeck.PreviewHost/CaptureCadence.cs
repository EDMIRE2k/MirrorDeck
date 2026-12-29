using System;
using System.Diagnostics;

namespace MirrorDeck.PreviewHost;

/// <summary>Limits GPU-to-CPU copies rather than discarding expensive completed frames.</summary>
internal struct CaptureCadence
{
    private int _rate;
    private long _next;
    private long _period;

    // Called when swapping the pending surface and on the deadline timer.
    // Near the expected time, accept a normal producer immediately. A burst
    // replaces the waiting surface until the deadline, including its last change.
    public long Delay(int rate, long now)
    {
        if (_rate != rate)
        {
            _rate = rate;
            _period = rate > 0 ? Stopwatch.Frequency / rate : 0;
            _next = 0;
        }
        return Math.Max(0, _next - now);
    }

    public void Submitted(long now)
    {
        if (_period == 0) return;
        // One frame of credit absorbs compositor jitter. Never accumulate
        // enough credit during a pause to send a backlog on resume.
        _next = Math.Max(now, _next + _period);
    }
}
