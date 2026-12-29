using System;
using System.IO.MemoryMappedFiles;
using System.Threading;

namespace MirrorDeck.Core.Models;

// A single WASAPI writer publishes stereo PCM, independent of the video clock.
// This channel is opened only on explicit recording requests with audio enabled.
public sealed class RecordingAudio : IDisposable
{
    public const int SampleRate = 48000;
    private const int Capacity = SampleRate * 2 * 3;
    private const int Header = 16;
    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private readonly short[] _block = new short[8192];
    private readonly object _sync = new();
    private long _written, _read = -1;
    private int _phase;
    private bool _closed;

    public RecordingAudio(string channel, bool writer)
    {
        string name = channel + ".SelectedInput";
        _file = writer ? MemoryMappedFile.CreateNew(name, Header + Capacity * 2)
            : MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
        _view = _file.CreateViewAccessor(0, Header + Capacity * 2, writer ? MemoryMappedFileAccess.ReadWrite : MemoryMappedFileAccess.Read);
    }

    private static short Sample(float n) => (short)(Math.Clamp(n, -1, 1) * 32767);

    public void Push(float[] samples, int offset, int count, int rate, int channels)
    {
        if (rate < 8000 || channels < 1 || !Monitor.TryEnter(_sync)) return;
        try
        {
            if (_closed) return;
            int end = offset + count - channels;
            int used = 0;
            // Input has already been resampled to the mix format by the monitor.
            for (int i = offset; i <= end; i += channels)
            {
                _phase += SampleRate;
                while (_phase >= rate)
                {
                    _phase -= rate;
                    _block[used++] = Sample(samples[i]);
                    _block[used++] = Sample(samples[i + (channels == 1 ? 0 : 1)]);
                    if (used == _block.Length) { Write(used); used = 0; }
                }
            }
            if (used != 0) Write(used);
        }
        finally { Monitor.Exit(_sync); }
    }

    private void Write(int count)
    {
        int start = (int)(_written % Capacity);
        int first = Math.Min(count, Capacity - start);
        _view.WriteArray(Header + start * 2, _block, 0, first);
        if (first < count) _view.WriteArray(Header, _block, first, count - first);
        _written += count;
        Thread.MemoryBarrier();
        _view.Write(0, _written);
    }

    public void Reset() => _read = -1;

    public void Pull(short[] samples)
    {
        int count = samples.Length;
        long available = _view.ReadInt64(0);
        Thread.MemoryBarrier();
        if (_read < 0 || available - _read > SampleRate / 3)
            _read = Math.Max(0, available - count * 2);
        int n = (int)Math.Clamp(available - _read, 0, count);
        int start = (int)(_read % Capacity);
        int first = Math.Min(n, Capacity - start);
        if (first > 0) _view.ReadArray(Header + start * 2, samples, 0, first);
        if (first < n) _view.ReadArray(Header, samples, first, n - first);
        if (n < count) Array.Clear(samples, n, count - n);
        _read += n;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_closed) return;
            _closed = true;
            _view.Dispose();
            _file.Dispose();
        }
    }
}
