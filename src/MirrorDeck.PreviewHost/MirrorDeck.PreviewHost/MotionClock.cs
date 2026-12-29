using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MirrorDeck.PreviewHost;

internal sealed class MotionClock
{
    private long _start, _previous;
    private int _samples;
    private double _rate;
    public long Period => (long)(Stopwatch.Frequency / Math.Max(1,System.Threading.Volatile.Read(ref _rate)));

    // Measure the producer, never the presentation thread: a resize, shader
    // compile or skipped frame is not a new input rate.
    public void Observe(long timestamp, double nominal)
    {
        if (_previous == 0 || timestamp <= _previous || timestamp-_previous > Stopwatch.Frequency/5)
        {
            _samples = 0;
            _start = timestamp;
            _rate = double.IsFinite(nominal) ? Math.Clamp(nominal,10,240) : 60;
        }
        else if (++_samples >= 16)
        {
            double measured = _samples * (double)Stopwatch.Frequency/(timestamp-_start);
            if (measured >= 10 && measured <= 240)
            {
                foreach (int clock in CommonRates)
                    if (Math.Abs(measured-clock) < clock * .03) { measured = clock; break; }
                if (Math.Abs(measured-_rate) > _rate*.04) _rate = measured;
            }
            _samples = 0;
            _start = timestamp;
        }
        _previous = timestamp;
    }

    public int Limit(int requested, int refresh, int cap)
    {
        double rate = System.Threading.Volatile.Read(ref _rate);
        if (rate < 1) return 1;
        double ceiling = cap > 0 ? Math.Min(cap,refresh) : refresh;
        return Math.Clamp((int)Math.Floor((ceiling+.05)/rate),1,Math.Clamp(requested,1,4));
    }

    private static readonly int[] CommonRates = [24,25,30,48,50,60,72,90,100,120,144,165,200,240];

    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DisplayMode
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(184)] public uint Frequency;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string display, int index, ref DisplayMode mode);

    public static int Refresh(Screen screen)
    {
        DisplayMode mode = new() { Size = (ushort)Marshal.SizeOf<DisplayMode>() };
        return EnumDisplaySettingsW(screen.DeviceName, -1, ref mode) && mode.Frequency is >= 20 and <= 1000
            ? (int)mode.Frequency : 60;
    }
}
