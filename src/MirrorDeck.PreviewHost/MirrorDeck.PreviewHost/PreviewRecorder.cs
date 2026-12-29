using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MirrorDeck.Core.Models;

namespace MirrorDeck.PreviewHost;

internal sealed class PreviewRecorder : IOutputSink
{
    private readonly RecordingSettings _settings;
    private readonly string _adapter;
    private readonly string? _audioChannel;
    private readonly Func<int>? _appProcess;
    private readonly bool _replay;
    private readonly Action _redraw;
    private readonly CancellationTokenSource _abort = new();
    private readonly AutoResetEvent _ready = new(false);
    private readonly object _sync = new();
    private readonly Queue<OutputFrame> _queue = new(3);
    private volatile bool _stopped, _paused, _listening;
    private volatile int _frames;
    private int _missed;
    private long _last;
    private volatile string _label = "Checking encoder";
    private volatile string? _file, _error;
    private volatile ReplayBuffer? _parts;
    public Task Completion { get; }

    public PreviewRecorder(RecordingSettings settings, string adapter, bool replay, string? audioChannel, Action redraw, Func<int>? appProcess = null)
    {
        _settings = settings.Copy();
        _adapter = adapter;
        _audioChannel = audioChannel;
        _appProcess = appProcess;
        _replay = replay;
        _redraw = redraw;
        Completion = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public RecordingStatus Status
    {
        get
        {
            bool done = Completion.IsCompleted;
            var parts = _parts;
            string? last = parts?.LastFile ?? _file;
            var state = done ? RecorderState.Idle : _stopped ? RecorderState.Saving : _frames == 0 ? RecorderState.Starting :
                _replay ? RecorderState.Buffering : _paused ? RecorderState.Paused : RecorderState.Recording;
            double elapsed = _frames / (double)_settings.FrameRate;
            string message = _error ?? parts?.Failure ?? (done ? last == null ? "Stopped" : "Saved " + Path.GetFileName(last) : _label);
            return new(state, _replay ? Math.Min(elapsed, _settings.ReplaySeconds) : elapsed,
                Volatile.Read(ref _missed), message, last, _audioChannel != null || _appProcess != null, parts?.Saving == true, _appProcess != null);
        }
    }

    public void Pause()
    {
        if (_replay || _stopped || _frames == 0) return;
        _paused = !_paused;
        Wake();
        if (!_paused) _redraw();
    }
    public void SaveReplay() => _parts?.Save();
    public void Stop()
    {
        _stopped = true;
        Wake();
    }
    public void Cancel()
    {
        Stop();
        try { _abort.Cancel(); } catch (ObjectDisposedException) { }
    }
    public void Fail(string message) { _error = message; Stop(); }

    private void Wake()
    {
        lock (_sync) if (_listening) _ready.Set();
    }
    public bool WantsFrame(long ticks)
    {
        if (!_listening || _stopped || _paused || ticks - _last < Stopwatch.Frequency * 3 / (4 * _settings.FrameRate)) return false;
        _last = ticks;
        return true;
    }
    public void Submit(OutputFrame frame)
    {
        lock (_sync)
        {
            if (!_listening || _stopped || _paused) { frame.Dispose(); return; }
            if (_queue.Count == 3)
            {
                _queue.Dequeue().Dispose();
                if (_frames > 0) _missed++;
            }
            _queue.Enqueue(frame);
            _ready.Set();
        }
    }

    private OutputFrame? Take(bool flush = false)
    {
        lock (_sync)
        {
            if (flush) while (_queue.Count > 1) _queue.Dequeue().Dispose();
            return _queue.TryDequeue(out var frame) ? frame : null;
        }
    }

    private void Run()
    {
        OutputFrame? current = null;
        string? temporary = null;
        try
        {
            string folder = Directory.CreateDirectory(_settings.OutputFolder()).FullName;
            using var audio = _audioChannel == null ? null : new RecordingAudio(_audioChannel, false);
            _listening = true;
            _label = "Waiting for a frame";
            _redraw();
            long start = Stopwatch.GetTimestamp();
            while (!_stopped && (current = Take()) == null)
            {
                if (Stopwatch.GetElapsedTime(start).TotalSeconds > 6)
                    throw new TimeoutException("No preview frames. Restore the preview and try again.");
                _ready.WaitOne(100);
            }
            if (current == null || _stopped) return;
            int w = current.Width, h = current.Height;
            if (w < 16 || h < 16) throw new InvalidOperationException("Enlarge the preview before recording.");
            _label = "Starting encoder";
            string codec = MovieTools.ChooseEncoder(_settings, _adapter, w, h, _abort.Token).GetAwaiter().GetResult();
            if (_stopped) return;
            using var sound = _appProcess == null ? null : new ApplicationSound(_appProcess());
            bool withSound = audio != null || sound != null;
            if (_stopped) return;
            _label = $"{MovieTools.Label(codec)}   {w & ~1} x {h & ~1}   {_settings.FrameRate} fps";
            int rate = _settings.FrameRate;
            string name = MovieTools.Name(folder, "Recording", _settings.Extension());
            temporary = Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".partial" + _settings.Extension());
            var args = new List<string> { "-f", "rawvideo", "-pixel_format", "bgra", "-video_size", $"{w}x{h}",
                "-framerate", rate.ToString(), "-i", "pipe:0" };
            if (withSound) args.AddRange(["-probesize", "32", "-analyzeduration", "0", "-f", "s16le",
                "-ar", RecordingAudio.SampleRate.ToString(), "-ac", "2", "-i", "{PCM}", "-c:a", "aac", "-b:a", "192k"]);
            args.AddRange(MovieTools.EncoderArgs(codec, _settings.BitRate, rate));
            if (_replay)
            {
                _parts = new ReplayBuffer(_settings, folder, _abort.Token);
                args.AddRange(["-f", "segment", "-segment_time", "1", "-reset_timestamps", "1", "-segment_format", "matroska", _parts.Pattern]);
            }
            else args.Add(temporary);
            using var encoder = new MovieWriter(args.ToArray(), withSound, _abort.Token);
            short[]? pcm = !withSound ? null : new short[RecordingAudio.SampleRate * 2 / rate];
            long next = Stopwatch.GetTimestamp();
            var recent = Take(true);
            if (recent != null) { current.Dispose(); current = Fit(recent, w, h); }
            double period = Stopwatch.Frequency / (double)rate;
            bool wasPaused = false;
            while (!_stopped)
            {
                if (_paused)
                {
                    if (!wasPaused) Take(true)?.Dispose();
                    wasPaused = true;
                    _ready.WaitOne(50);
                    continue;
                }
                if (wasPaused)
                {
                    next = Stopwatch.GetTimestamp();
                    audio?.Reset();
                    sound?.Reset(pcm!);
                    wasPaused = false;
                }
                long now = Stopwatch.GetTimestamp();
                if (next > now)
                {
                    _ready.WaitOne((int)Math.Max(1, (next - now) * 1000 / Stopwatch.Frequency));
                    continue;
                }
                var fresh = Take();
                if (fresh != null)
                {
                    current.Dispose();
                    current = Fit(fresh, w, h);
                }
                if (pcm != null)
                {
                    if (sound != null) sound.Pull(pcm);
                    else audio!.Pull(pcm);
                }
                encoder.Write(current.Data.AsSpan(0, current.Length), pcm);
                _frames++;
                _parts?.Tick(_frames);
                next += (long)Math.Round(period);
                // A blocked encoder must not accumulate a backlog of stale frames.
                if (now - next > Stopwatch.Frequency / 2)
                {
                    Interlocked.Add(ref _missed, (int)((now - next) / period));
                    next = now;
                    audio?.Reset();
                    sound?.Reset(pcm!);
                }
            }
            _listening = false;
            encoder.Finish();
            if (_parts != null) _parts.Complete(_frames);
            else if (_frames > 0)
            {
                File.Move(temporary, name);
                _file = name;
            }
        }
        catch (OperationCanceledException) { _error ??= "Recording canceled."; }
        catch (Exception ex) { _error ??= ex.Message; }
        finally
        {
            lock (_sync)
            {
                _listening = false;
                while (_queue.TryDequeue(out var held)) held.Dispose();
                _ready.Dispose();
            }
            _stopped = true;
            current?.Dispose();
            _parts?.Dispose();
            _abort.Dispose();
            if (temporary != null && File.Exists(temporary))
            {
                try
                {
                    if (new FileInfo(temporary).Length == 0) File.Delete(temporary);
                    else _error = (_error ?? "Recording interrupted.") + " Partial: " + Path.GetFileName(temporary);
                }
                catch (IOException) { }
            }
        }
    }

    private static unsafe OutputFrame Fit(OutputFrame source, int w, int h)
    {
        if (source.Width == w && source.Height == h) return source;
        using (source)
        {
            var result = new OutputFrame(w, h, source.Timestamp);
            fixed (byte* src = source.Data, dst = result.Data)
            {
                using var from = new Bitmap(source.Width, source.Height, source.Width * 4, PixelFormat.Format32bppRgb, (nint)src);
                using var to = new Bitmap(w, h, w * 4, PixelFormat.Format32bppRgb, (nint)dst);
                using var g = Graphics.FromImage(to);
                g.Clear(Color.Black);
                g.InterpolationMode = InterpolationMode.Bilinear;
                double scale = Math.Min(w / (double)source.Width, h / (double)source.Height);
                int x = Math.Max(1, (int)Math.Round(source.Width * scale));
                int y = Math.Max(1, (int)Math.Round(source.Height * scale));
                g.DrawImage(from, (w - x) / 2, (h - y) / 2, x, y);
            }
            return result;
        }
    }
}
