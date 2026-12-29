using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO.MemoryMappedFiles;
using System.Threading;
using System.Threading.Tasks;

namespace MirrorDeck.PreviewHost;

internal sealed class CameraPublisher : IOutputSink, IDisposable
{
    private const int W=1920,H=1080,Bytes=W*H*4,Header=64;
    private const string Name=@"Local\MirrorDeck.Camera.1";
    private readonly object _gate=new();
    private readonly AutoResetEvent _event=new(false);
    private readonly Task _thread;
    private volatile bool _closed;
    private OutputFrame? _next;
    private long _last;
    private volatile string? _error;
    public string? Error => _error;
    public bool Live => !_closed && _error == null;
    public PreviewRecorder? Recorder { get; set; }

    public CameraPublisher() => _thread=Task.Factory.StartNew(Work,CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);

    public bool WantsFrame(long ticks)
    {
        if (!Live || ticks-_last < Stopwatch.Frequency/80) return false;
        _last=ticks;
        return true;
    }
    public void Submit(OutputFrame frame)
    {
        var recorder = Recorder;
        if (recorder?.WantsFrame(frame.Timestamp) == true)
        {
            var copy=new OutputFrame(frame.Width,frame.Height,frame.Timestamp);
            frame.Data.AsSpan(0,frame.Length).CopyTo(copy.Data);
            recorder.Submit(copy);
        }
        lock(_gate)
        {
            if (!Live) { frame.Dispose(); return; }
            _next?.Dispose();
            _next=frame;
            _event.Set();
        }
    }
    public void Fail(string error) { _error=error; _closed=true; }

    private unsafe void Work()
    {
        try
        {
            using var owner=new Mutex(true,Name+".Owner",out bool mine);
            if (!mine) throw new InvalidOperationException("Another preview is sharing the camera.");
            try
            {
                using var file=MemoryMappedFile.CreateOrOpen(Name,Header+Bytes*2);
                using var view=file.CreateViewAccessor(0,Header+Bytes*2);
                byte* p=null;
                view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
                try
                {
                    view.Write(12,0);
                    view.Write(4,W); view.Write(8,H);
                    int seq=view.ReadInt32(0);
                    using var first=new Bitmap(W,H,W*4,PixelFormat.Format32bppRgb,(nint)(p+Header));
                    using var second=new Bitmap(W,H,W*4,PixelFormat.Format32bppRgb,(nint)(p+Header+Bytes));
                    bool ready=false;
                    while (!_closed)
                    {
                        _event.WaitOne(300);
                        OutputFrame? frame;
                        lock(_gate) { frame=_next; _next=null; }
                        if (frame==null)
                        {
                            if (ready) view.Write(16,Environment.TickCount64);
                            continue;
                        }
                        using(frame)
                        fixed (byte* data=frame.Data)
                        {
                            int slot=(seq+1)&1;
                            if (frame.Width==W && frame.Height==H)
                                Buffer.MemoryCopy(data,p+Header+Bytes*slot,Bytes,Bytes);
                            else
                            {
                                using var source=new Bitmap(frame.Width,frame.Height,frame.Width*4,PixelFormat.Format32bppRgb,(nint)data);
                                using var g=Graphics.FromImage(slot==0 ? first : second);
                                g.CompositingMode=CompositingMode.SourceCopy;
                                g.InterpolationMode=InterpolationMode.Bilinear;
                                g.Clear(Color.Black);
                                double scale=Math.Min(W/(double)frame.Width,H/(double)frame.Height);
                                int w=(int)Math.Round(frame.Width*scale),h=(int)Math.Round(frame.Height*scale);
                                g.DrawImage(source,(W-w)/2,(H-h)/2,w,h);
                            }
                        }
                        Thread.MemoryBarrier();
                        view.Write(0,++seq);
                        view.Write(16,Environment.TickCount64);
                        view.Write(12,1);
                        ready=true;
                    }
                }
                finally
                {
                    view.Write(12,0);
                    new Span<byte>(p+Header,Bytes*2).Clear();
                    view.SafeMemoryMappedViewHandle.ReleasePointer();
                }
            }
            finally { owner.ReleaseMutex(); }
        }
        catch (Exception ex) { Fail(ex.Message); }
    }

    public void Dispose()
    {
        lock(_gate)
        {
            _closed=true;
            _next?.Dispose();
            _next=null;
            _event.Set();
        }
        _thread.GetAwaiter().GetResult();
        _event.Dispose();
    }
}
