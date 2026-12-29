using System;
using System.Runtime.InteropServices;
using DirectShowLib;
using NAudio.Wave;

namespace MirrorDeck.Audio.Wasapi;

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
internal sealed class DirectShowAudioCapture : IWaveIn, ISampleGrabberCB
{
    private IFilterGraph2? _graph;
    private ICaptureGraphBuilder2? _builder;
    private IBaseFilter? _source, _grabberFilter, _sink;
    private ISampleGrabber? _grabber;
    private byte[] _samples = Array.Empty<byte>();
    private volatile bool _running;
    public WaveFormat WaveFormat { get; set; } = new(48000, 16, 2);
    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    public DirectShowAudioCapture(string path)
    {
        var devices = DsDevice.GetDevicesOfCat(FilterCategory.AudioInputDevice);
        try
        {
            var device = Array.Find(devices, d => string.Equals(d.DevicePath, path, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("The DirectShow audio device is disconnected.");
            _graph = (IFilterGraph2)new FilterGraph();
            _builder = (ICaptureGraphBuilder2)new CaptureGraphBuilder2();
            DsError.ThrowExceptionForHR(_builder.SetFiltergraph(_graph));
            DsError.ThrowExceptionForHR(_graph.AddSourceFilterForMoniker(device.Mon, null, device.Name, out _source));
            _grabberFilter = (IBaseFilter)new SampleGrabber(); _grabber = (ISampleGrabber)_grabberFilter;
            DsError.ThrowExceptionForHR(_graph.AddFilter(_grabberFilter, "MirrorDeck PCM capture"));
            var requested = new AMMediaType { majorType = MediaType.Audio, subType = new Guid("00000001-0000-0010-8000-00aa00389b71"), formatType = FormatType.WaveEx };
            try { DsError.ThrowExceptionForHR(_grabber.SetMediaType(requested)); } finally { DsUtils.FreeAMMediaType(requested); }
            _sink = (IBaseFilter)new NullRenderer();
            DsError.ThrowExceptionForHR(_graph.AddFilter(_sink, "MirrorDeck audio sink"));
            DsError.ThrowExceptionForHR(_builder.RenderStream(PinCategory.Capture, MediaType.Audio, _source, _grabberFilter, _sink));
            var connected = new AMMediaType();
            try
            {
                DsError.ThrowExceptionForHR(_grabber.GetConnectedMediaType(connected));
                if (connected.formatType != FormatType.WaveEx || connected.formatPtr == IntPtr.Zero || connected.formatSize < 18)
                    throw new InvalidOperationException("The driver did not negotiate PCM audio.");
                WaveFormat = WaveFormat.MarshalFromPtr(connected.formatPtr);
                if (WaveFormat.SampleRate < 8000 || WaveFormat.SampleRate > 384000 || WaveFormat.Channels < 1 || WaveFormat.Channels > 32 || WaveFormat.BlockAlign < 1)
                    throw new InvalidOperationException("The driver returned an invalid audio format.");
            }
            finally { DsUtils.FreeAMMediaType(connected); }
            DsError.ThrowExceptionForHR(_grabber.SetBufferSamples(false));
            DsError.ThrowExceptionForHR(_grabber.SetOneShot(false));
            DsError.ThrowExceptionForHR(_grabber.SetCallback(this, 1));
        }
        catch { Dispose(); throw; }
        finally { foreach (var device in devices) device.Dispose(); }
    }
    public void StartRecording()
    {
        if (_graph == null) throw new ObjectDisposedException(nameof(DirectShowAudioCapture));
        _running = true;
        try { DsError.ThrowExceptionForHR(((IMediaControl)_graph).Run()); }
        catch { _running = false; throw; }
    }
    public void StopRecording()
    {
        bool stopped = _running; _running = false;
        if (_graph != null) ((IMediaControl)_graph).Stop();
        if (stopped) RecordingStopped?.Invoke(this, new StoppedEventArgs());
    }
    public int SampleCB(double time, IMediaSample sample) => 0;
    public int BufferCB(double time, IntPtr buffer, int length)
    {
        if (!_running || length <= 0 || length > WaveFormat.AverageBytesPerSecond * 2) return 0;
        try
        {
            if (_samples.Length < length) _samples = new byte[length];
            Marshal.Copy(buffer, _samples, 0, length);
            DataAvailable?.Invoke(this, new WaveInEventArgs(_samples, length));
        }
        catch (Exception ex) { _running = false; RecordingStopped?.Invoke(this, new StoppedEventArgs(ex)); }
        return 0;
    }
    public void Dispose()
    {
        StopRecording();
        _grabber?.SetCallback(null, 1); _grabber = null;
        foreach (var value in new object?[] { _sink, _grabberFilter, _source, _builder, _graph })
            if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        _sink = _grabberFilter = _source = null; _builder = null; _graph = null;
    }
}
