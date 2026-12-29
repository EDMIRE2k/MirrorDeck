using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text.Json;

namespace MirrorDeck.Core.Models;

public sealed record PreviewStatus
{
    public string Renderer { get; init; } = "Starting preview";
    public string? Error { get; init; }
    public bool Frozen { get; init; }
    public bool LoadingModel { get; init; }
    public bool HdrInput { get; init; }
    public bool HdrEffects { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanCompare => Width>0 && (!HdrInput || HdrEffects);
    public bool Fallback { get; init; }
    public RecordingStatus Recording { get; init; } = new();
    public int RecordingRequest { get; init; }
    public bool CanRecord { get; init; }
    public bool SharingCamera { get; init; }
    public string? CameraError { get; init; }
    public int SurfaceWidth { get; init; }
    public int SurfaceHeight { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public long TelemetryTick { get; init; }
    public double SampleSeconds { get; init; }
    public double InputFps { get; init; }
    public double OutputFps { get; init; }
    public double AgeMs { get; init; }
    public double SubmitMs { get; init; }
    public double PresentWaitMs { get; init; }
    public int DisplayHz { get; init; }
    public bool RecoveringPace { get; init; }
    public double QueueMs { get; init; }
    public double IntervalP95 { get; init; }
    public long Dropped { get; init; }
    public double Position { get; init; }
    public double Duration { get; init; }
    public bool Paused { get; init; }
    public bool Ended { get; init; }
    public string[] AudioTracks { get; init; } = [];
    public int AudioTrack { get; init; } = -1;
    public string[] Subtitles { get; init; } = [];
    public int Subtitle { get; init; } = -1;
}

// One preview process publishes a small, read-only-to-the-UI snapshot. Odd sequences
// are writes in progress, so the UI never waits for the video thread or a file lock.
public sealed class PreviewStatusChannel : IDisposable
{
    private const int Capacity = 32768;
    private const int Slots = 64, SlotBytes = 24, Mailbox = Slots * SlotBytes;
    private const int Windows = Capacity * 2 + 2 * Mailbox;
    private const int Render = Windows + 16, RenderCapacity = 512 * 1024;
    private const int Notice = Render + RenderCapacity, NoticeBytes=512;
    private const int TotalBytes = Notice + NoticeBytes;
    private int _noticeSerial;
    private int _renderSerial, _renderRead;
    private readonly int _inbox, _outbox;
    private int _sent, _received;
    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private int _serial;
    private int _lastRead;
    public string Name { get; }

    // Process.MainWindowHandle can refer to a splash screen or a popup.
    // Publish the actual command receiver in its own direction-specific slot.
    public nint LocalWindow { set => _view.Write(Windows + (_outbox > _inbox ? 8 : 0),(long)value); }
    public nint RemoteWindow(int processId)
    {
        var window = (nint)_view.ReadInt64(Windows + (_outbox > _inbox ? 0 : 8));
        return window != 0 && GetWindowThreadProcessId(window,out int owner)!=0 && owner==processId ? window : 0;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowThreadProcessId(nint hwnd, out int processId);

    public PreviewStatusChannel(string? name = null)
    {
        Name = name ?? "Local\\MirrorDeck.Status." + Guid.NewGuid().ToString("N");
        _file = name == null ? MemoryMappedFile.CreateNew(Name, TotalBytes) : MemoryMappedFile.OpenExisting(Name, MemoryMappedFileRights.ReadWrite);
        _view = _file.CreateViewAccessor(0, TotalBytes);
        _outbox = Capacity * 2 + (name == null ? 0 : Mailbox);
        _inbox = Capacity * 2 + (name == null ? Mailbox : 0);
    }

    // Window messages only wake the receiver. The command must also exist in
    // this preview's private channel, in order, and can be consumed only once.
    public int Issue(PreviewCommand command, long value = 0)
    {
        int ticket = ++_sent;
        int pos = _outbox + (ticket & (Slots - 1)) * SlotBytes;
        _view.Write(pos, 0);
        System.Threading.Thread.MemoryBarrier();
        _view.Write(pos + 4, (int)command);
        _view.Write(pos + 8, value);
        _view.Write(pos + 16, Environment.TickCount64);
        System.Threading.Thread.MemoryBarrier();
        _view.Write(pos, ticket);
        return ticket;
    }

    public bool TryReceive(PreviewCommand command, int ticket, out long value)
    {
        value = 0;
        if (ticket <= _received) return false;
        int pos = _inbox + (ticket & (Slots - 1)) * SlotBytes;
        if (_view.ReadInt32(pos) != ticket) return false;
        System.Threading.Thread.MemoryBarrier();
        if (_view.ReadInt32(pos + 4) != (int)command ||
            Environment.TickCount64 - _view.ReadInt64(pos + 16) is < 0 or > 5000) return false;
        long argument = _view.ReadInt64(pos + 8);
        System.Threading.Thread.MemoryBarrier();
        if (_view.ReadInt32(pos) != ticket) return false;
        _received = ticket;
        value = argument;
        return true;
    }

    public int SetNotice(string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text[..Math.Min(text.Length,120)]);
        _view.Write(Notice,0);
        System.Threading.Thread.MemoryBarrier();
        _view.Write(Notice+4,bytes.Length);
        _view.WriteArray(Notice+8,bytes,0,bytes.Length);
        System.Threading.Thread.MemoryBarrier();
        _view.Write(Notice,++_noticeSerial);
        return _noticeSerial;
    }

    public string? ReadNotice(int serial)
    {
        if (serial==0 || _view.ReadInt32(Notice)!=serial) return null;
        System.Threading.Thread.MemoryBarrier();
        int n=_view.ReadInt32(Notice+4);
        if (n<=0 || n>NoticeBytes-8) return null;
        var bytes=new byte[n];
        _view.ReadArray(Notice+8,bytes,0,n);
        System.Threading.Thread.MemoryBarrier();
        return _view.ReadInt32(Notice)==serial ? System.Text.Encoding.UTF8.GetString(bytes) : null;
    }

    public void SendCaption(string path)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(path);
        if (bytes.Length > Capacity - 4) throw new IOException("Subtitle path is too long.");
        _view.WriteArray(Capacity+4,bytes,0,bytes.Length);
        _view.Write(Capacity,bytes.Length);
    }

    public string? TakeCaption()
    {
        int n = _view.ReadInt32(Capacity);
        if (n<=0 || n>Capacity-4) return null;
        var bytes = new byte[n];
        _view.ReadArray(Capacity+4,bytes,0,n);
        _view.Write(Capacity,0);
        return System.Text.Encoding.UTF8.GetString(bytes);
    }

    // One writer per direction. A delayed notification reads only the latest
    // complete revision; a racing write is retried by the next notification.
    public bool HasRenderSettings => _view.ReadInt32(Render) != 0;
    public void PublishRenderSettings(byte[] utf8)
    {
        if (utf8.Length == 0 || utf8.Length > RenderCapacity - 8)
            throw new InvalidDataException("Preview settings exceed the message size.");
        _view.Write(Render,++_renderSerial);
        System.Threading.Thread.MemoryBarrier();
        _view.Write(Render+4,utf8.Length);
        _view.WriteArray(Render+8,utf8,0,utf8.Length);
        System.Threading.Thread.MemoryBarrier();
        _view.Write(Render,++_renderSerial);
    }

    public byte[]? ReadRenderSettings()
    {
        int seq = _view.ReadInt32(Render);
        if ((seq & 1)!=0 || seq==_renderRead) return null;
        System.Threading.Thread.MemoryBarrier();
        int length = _view.ReadInt32(Render+4);
        if (length<=0 || length>RenderCapacity-8) return null;
        var data = new byte[length];
        _view.ReadArray(Render+8,data,0,length);
        System.Threading.Thread.MemoryBarrier();
        if (_view.ReadInt32(Render)!=seq) return null;
        _renderRead=seq;
        return data;
    }

    public void Publish(PreviewStatus snapshot)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(snapshot);
        if (data.Length > Capacity - 8) return;
        _view.Write(0, ++_serial);
        System.Threading.Thread.MemoryBarrier();
        _view.Write(4, data.Length);
        _view.WriteArray(8, data, 0, data.Length);
        System.Threading.Thread.MemoryBarrier();
        _view.Write(0, ++_serial);
    }

    public PreviewStatus? Read()
    {
        int seq = _view.ReadInt32(0);
        if ((seq & 1) != 0 || seq == _lastRead) return null;
        System.Threading.Thread.MemoryBarrier();
        int length = _view.ReadInt32(4);
        if (length <= 0 || length > Capacity - 8) return null;
        byte[] data = new byte[length];
        _view.ReadArray(8, data, 0, length);
        System.Threading.Thread.MemoryBarrier();
        if (seq != _view.ReadInt32(0)) return null;
        _lastRead = seq;
        try { return JsonSerializer.Deserialize<PreviewStatus>(data); }
        catch (JsonException) { return null; }
    }

    public void Dispose()
    {
        _view.Dispose();
        _file.Dispose();
    }
}
