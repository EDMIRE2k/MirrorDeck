using System;
using System.Buffers;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using MirrorDeck.Core.Models;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Media.Core;
using Windows.Media.Playback;
using WinRT;

namespace MirrorDeck.PreviewHost;

// A dedicated Windows decoder owns the media clock and audio sync. Only the final BGRA
// surface is passed to the same bounded queue as a capture card or desktop frame.
internal sealed class MediaFrameSource : IDisposable
{
    private readonly object _gate = new();
    private readonly Action<byte[],int,int,int,double> _frame;
    private readonly Action<string> _error;
    private readonly Action _ended;
    private readonly Action<string>? _trace;
    private MediaPlaybackState? _lastState;
    private readonly MediaRequest _request;
    private MediaPlayer? _player;
    private MediaSource? _source;
    private MediaPlaybackItem? _item;
    private ID3D11Device? _device;
    public volatile GpuCaptureBridge? Transfer;
    private ID3D11DeviceContext? _context;
    private ID3D11Texture2D? _target, _readback;
    private IDirect3DSurface? _surface;
    private int _width, _height;
    private volatile bool _disposed, _atEnd;
    private bool _waitingForDisplay, _startPaused;
    private double _speed = 1;
    private int _faulted;
    private volatile CaptionTrack? _captions;
    private volatile bool _showCaptions;
    private readonly CancellationTokenSource _cancelCaptions = new();
    private int _captionRequest;

    public async System.Threading.Tasks.Task AttachCaptionAsync(string file)
    {
        int request = Interlocked.Increment(ref _captionRequest);
        var track = await CaptionTrack.LoadAsync(file,_cancelCaptions.Token).ConfigureAwait(false);
        if (_disposed || request!=_captionRequest) return;
        _captions = track;
        _showCaptions = true;
    }
    internal bool IsImage => MediaSettings.IsImage(_request.Path) && !MediaSettings.IsNetwork(_request.Path);

    public MediaFrameSource(MediaRequest request, Action<byte[],int,int,int,double> frame, Action<string> error, Action ended,
        Action<string>? trace = null)
    {
        _request = request; _frame = frame; _error = error; _ended = ended;
        _trace = trace;
    }

    public void Start(MediaSettings settings,bool waitForDisplay=false)
    {
        var path = _request.Path;
        bool live = MediaSettings.IsNetwork(path);
        if (!live && (!Path.IsPathFullyQualified(path) || !File.Exists(path)))
            throw new FileNotFoundException("The selected file is no longer available.");
        if (IsImage)
        {
            using var image = OpenStill(path);
            var data = ReadStill(image);
            _frame(data,image.Width,image.Height,image.Width*4,0);
            return;
        }
        WindowsGraphicsCaptureMirror.CreateD3DDevice(out _device, out _context);
        _player = new MediaPlayer { AutoPlay = false, IsVideoFrameServerEnabled = true };
        // This frame server has its own transport. Do not take over the
        // system media controls or join another player's playback session.
        _player.CommandManager.IsEnabled = false;
        _source = MediaSource.CreateFromUri(new Uri(path, UriKind.Absolute));
        if (!string.IsNullOrWhiteSpace(_request.Subtitle))
            _ = AttachCaptionAsync(_request.Subtitle).ContinueWith(t =>
            {
                if (!_disposed && t.Exception != null) _error("Subtitle: " + t.Exception.GetBaseException().Message);
            }, System.Threading.Tasks.TaskScheduler.Default);
        _item = new MediaPlaybackItem(_source);
        _player.MediaOpened += Opened;
        _player.MediaFailed += Failed;
        _player.MediaEnded += Ended;
        _player.VideoFrameAvailable += FrameAvailable;
        Apply(settings);
        _waitingForDisplay = waitForDisplay;
        _player.Source = _item;
        if (!waitForDisplay) _player.Play();
    }

    public void DisplayReady()
    {
        if (!_waitingForDisplay || _disposed || _player==null) return;
        _waitingForDisplay=false;
        if (!_startPaused && _faulted==0)
        {
            try { _player.Play(); }
            catch (Exception ex) { _error("Unable to start playback: " + ex.Message); }
        }
    }

    public void Apply(MediaSettings settings)
    {
        if (_player == null || _disposed) return;
        if (_player.IsMuted != settings.Muted) _player.IsMuted = settings.Muted;
        double volume = Math.Clamp(settings.Volume,0,1);
        if (Math.Abs(_player.Volume-volume) > .0001) _player.Volume = volume;
        if (_player.IsLoopingEnabled != settings.Loop) _player.IsLoopingEnabled = settings.Loop;
        _speed = Math.Clamp(settings.Speed, .25, 3);
        if (_player.PlaybackSession.CanPause && Math.Abs(_player.PlaybackSession.PlaybackRate - _speed) > .001)
            _player.PlaybackSession.PlaybackRate = _speed;
    }

    private void Opened(MediaPlayer player, object args)
    {
        if (_disposed) return;
        try
        {
            var session = player.PlaybackSession;
            if (session.CanSeek && _request.StartAt > .25 && _request.StartAt < session.NaturalDuration.TotalSeconds - 1)
                session.Position = TimeSpan.FromSeconds(_request.StartAt);
            session.PlaybackRate = _speed;
        }
        catch (Exception ex) { _error("Media options unavailable: " + ex.Message); }
    }

    private void Failed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        if (!_disposed) _error("Windows could not play this source: " + args.ErrorMessage);
    }

    private void Ended(MediaPlayer sender, object args)
    {
        if (_disposed || sender.IsLoopingEnabled) return;
        _atEnd = true;
        _ended();
    }

    public void Toggle(string origin = "transport")
    {
        if (_player == null) return;
        if (_waitingForDisplay) { _startPaused=!_startPaused; return; }
        _trace?.Invoke($"Media toggle ({origin}): {_player.PlaybackSession.PlaybackState} at {_player.PlaybackSession.Position.TotalSeconds:F2}s");
        if (_atEnd) { Seek(0); _player.Play(); }
        else if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing) _player.Pause();
        else _player.Play();
    }

    public void Seek(double seconds)
    {
        if (_player?.PlaybackSession is not { CanSeek: true } session) return;
        _atEnd = false;
        session.Position = TimeSpan.FromSeconds(Math.Clamp(seconds,0,session.NaturalDuration.TotalSeconds));
    }

    public void SeekBy(double offset) => Seek((_player?.PlaybackSession.Position.TotalSeconds ?? 0)+offset);

    public void SelectAudio(int index)
    {
        if (_item != null && index >= 0 && index < _item.AudioTracks.Count) _item.AudioTracks.SelectedIndex = index;
    }

    public void SelectSubtitle(int index)
    {
        if (_item == null) return;
        var choices = CaptionIndexes();
        _showCaptions = _captions != null && index == choices.Length;
        int actual = index >= 0 && index < choices.Length ? choices[index] : -1;
        for (int i=0;i<_item.TimedMetadataTracks.Count;i++)
        {
            var track = _item.TimedMetadataTracks[i];
            if (track.TimedMetadataKind is not (TimedMetadataKind.Subtitle or TimedMetadataKind.Caption)) continue;
            _item.TimedMetadataTracks.SetPresentationMode((uint)i, i == actual ? TimedMetadataTrackPresentationMode.ApplicationPresented : TimedMetadataTrackPresentationMode.Disabled);
        }
    }

    private int[] CaptionIndexes() => _item!.TimedMetadataTracks.Select((t,i) =>
        t.TimedMetadataKind is TimedMetadataKind.Subtitle or TimedMetadataKind.Caption ? i : -1)
        .Where(i=>i>=0).Take(31).ToArray();

    private static string TrackName(string label, string lang, int index)
    {
        string text = !string.IsNullOrWhiteSpace(label) ? label : !string.IsNullOrWhiteSpace(lang) ? lang : "Track";
        return $"{index+1}. {text[..Math.Min(64,text.Length)]}";
    }

    public PreviewStatus Report(PreviewStatus last, MediaSettings settings, out string caption)
    {
        caption = "";
        if (_player == null || _item == null || _disposed) return last;
        var session = _player.PlaybackSession;
        var state = session.PlaybackState;
        if (_trace != null && state != _lastState)
        {
            _lastState = state;
            _trace($"Media state: {state} at {session.Position.TotalSeconds:F2}s; loop={_player.IsLoopingEnabled}.");
        }
        var audio = _item.AudioTracks.Take(32).Select((track,i) => TrackName(track.Label,track.Language,i)).ToArray();
        var choices=CaptionIndexes();
        var subs=choices.Select((i,n) => TrackName(_item.TimedMetadataTracks[i].Label,_item.TimedMetadataTracks[i].Language,n)).ToList();
        var external = _captions;
        if (external != null) subs.Add(external.Name);
        int sub = -1;
        if (_showCaptions && external != null)
        {
            sub = choices.Length;
            caption = external.At(session.Position.TotalSeconds-Math.Clamp(settings.SubtitleDelayMs,-10000,10000)/1000d);
        }
        else for (int i = 0; i < choices.Length; ++i)
        {
            int index = choices[i];
            if (_item.TimedMetadataTracks.GetPresentationMode((uint)index) != TimedMetadataTrackPresentationMode.ApplicationPresented) continue;
            sub = i;
            var track = _item.TimedMetadataTracks[index];
            caption = string.Join("\n", track.ActiveCues.OfType<TimedTextCue>().Take(3)
                .SelectMany(cue => cue.Lines).Take(4).Select(line => line.Text));
            break;
        }
        return last with
        {
            Position = session.Position.TotalSeconds, Duration = session.NaturalDuration.TotalSeconds,
            Paused = state == MediaPlaybackState.Paused, Ended = _atEnd,
            AudioTracks = audio, AudioTrack = _item.AudioTracks.SelectedIndex, Subtitles = subs.ToArray(), Subtitle = sub
        };
    }

    internal static Bitmap OpenStill(string path)
    {
        var bitmap = new Bitmap(path);
        try
        {
            CheckSize(bitmap.Width,bitmap.Height);
            const int orientation = 0x112;
            if (bitmap.PropertyIdList.Contains(orientation) &&
                bitmap.GetPropertyItem(orientation)?.Value is { Length: > 0 } data)
            {
                bitmap.RotateFlip(data[0] switch
                {
                    2 => RotateFlipType.RotateNoneFlipX, 3 => RotateFlipType.Rotate180FlipNone,
                    4 => RotateFlipType.Rotate180FlipX, 5 => RotateFlipType.Rotate90FlipX,
                    6 => RotateFlipType.Rotate90FlipNone, 7 => RotateFlipType.Rotate270FlipX,
                    8 => RotateFlipType.Rotate270FlipNone, _ => RotateFlipType.RotateNoneFlipNone
                });
            }
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }

    internal static byte[] ReadStill(Bitmap bitmap)
    {
        int w = bitmap.Width, h = bitmap.Height, stride = checked(w*4);
        using var surface = new Bitmap(w,h,PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(surface))
        {
            graphics.Clear(Color.Black);
            graphics.DrawImageUnscaled(bitmap,0,0);
        }
        var bits = surface.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
        var data = ArrayPool<byte>.Shared.Rent(stride*h);
        try { Marshal.Copy(bits.Scan0,data,0,stride*h); return data; }
        catch { ArrayPool<byte>.Shared.Return(data); throw; }
        finally { surface.UnlockBits(bits); }
    }

    private static void CheckSize(int width, int height)
    {
        if (width is <= 0 or > 8192 || height is <= 0 or > 8192 || (long)width*height > 35400000)
            throw new InvalidDataException("The media dimensions exceed the supported 8K frame size.");
    }

    private void PrepareSurface(int w, int h)
    {
        if (_width == w && _height == h && _surface != null) return;
        CheckSize(w,h);
        ReleaseSurfaces();
        var description = new Texture2DDescription
        {
            Width=(uint)w, Height=(uint)h, MipLevels=1, ArraySize=1,
            Format=Format.B8G8R8A8_UNorm, SampleDescription=SampleDescription.Default,
            Usage=ResourceUsage.Default, BindFlags=BindFlags.RenderTarget|BindFlags.ShaderResource
        };
        _target = _device!.CreateTexture2D(description);
        using var dxgi = _target.QueryInterface<IDXGISurface>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11SurfaceFromDXGISurface(dxgi.NativePointer, out nint pointer));
        try { _surface = MarshalInterface<IDirect3DSurface>.FromAbi(pointer); }
        finally { Marshal.Release(pointer); }
        _width = w; _height = h;
    }

    private void FrameAvailable(MediaPlayer player, object args)
    {
        if (_disposed || Volatile.Read(ref _faulted) != 0 || !Monitor.TryEnter(_gate)) return;
        try
        {
            if (_disposed) return;
            int w = (int)player.PlaybackSession.NaturalVideoWidth, h = (int)player.PlaybackSession.NaturalVideoHeight;
            if (w == 0 || h == 0) return;
            PrepareSurface(w,h);
            player.CopyFrameToVideoSurface(_surface);
            if (Transfer?.TrySend(_device!,_context!,_target!,double.NaN)==true)
            {
                _readback?.Dispose();
                _readback=null;
                return;
            }
            if (_readback==null)
            {
                var desc = _target!.Description;
                desc.Usage=ResourceUsage.Staging;
                desc.CPUAccessFlags=CpuAccessFlags.Read;
                desc.BindFlags=BindFlags.None;
                _readback = _device!.CreateTexture2D(desc);
            }
            _context!.CopyResource(_readback, _target);
            _context.Map(_readback!,0,MapMode.Read,Vortice.Direct3D11.MapFlags.None,out var mapped).CheckError();
            int stride = w*4;
            var data = ArrayPool<byte>.Shared.Rent(stride*h);
            try
            {
                if (mapped.RowPitch == stride) Marshal.Copy(mapped.DataPointer,data,0,h*stride);
                else for(int i=0;i<h;i++) Marshal.Copy(mapped.DataPointer+i*(int)mapped.RowPitch,data,i*stride,stride);
            }
            catch { ArrayPool<byte>.Shared.Return(data); throw; }
            finally { _context.Unmap(_readback!,0); }
            _frame(data,w,h,stride,double.NaN);
        }
        catch (Exception ex)
        {
            if (!_disposed && Interlocked.Exchange(ref _faulted,1)==0) _error("Frame decoding failed: " + ex.Message);
        }
        finally { Monitor.Exit(_gate); }
    }

    private void ReleaseSurfaces()
    {
        _surface?.Dispose(); _surface=null;
        _target?.Dispose(); _target=null;
        _readback?.Dispose(); _readback=null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cancelCaptions.Cancel();
        _cancelCaptions.Dispose();
        if (_player != null)
        {
            _player.VideoFrameAvailable -= FrameAvailable;
            _player.MediaFailed -= Failed;
            _player.MediaOpened -= Opened;
            _player.MediaEnded -= Ended;
            _player.Dispose();
        }
        lock (_gate)
        {
            _source?.Dispose();
            ReleaseSurfaces();
            _context?.Dispose();
            _device?.Dispose();
        }
    }

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11SurfaceFromDXGISurface(nint dxgiSurface, out nint graphicsSurface);
}
