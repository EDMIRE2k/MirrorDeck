using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MirrorDeck.Core.Models;
using MirrorDeck.Core.Services;
using MirrorDeck.Settings.Persistence;

namespace MirrorDeck.App.Services;

public sealed class ExternalPreviewSession : IVideoPreviewSession, IAsyncDisposable
{
	[Flags]
	private enum SetWindowPosFlags : uint
	{
		NoMove = 2u,
		NoZOrder = 4u,
		NoActivate = 0x10u
	}

	private readonly IAppLogger _logger;

	private readonly object _sync = new object();

	private volatile Process? _process;
    private PreviewStatusChannel? _channel;
    private volatile byte[]? _renderSnapshot;
    public nint SettingsWindow { get; set; }
    public IAudioPassthroughSession? Input { get; set; }
    private RecordingAudio? _tap;
    private bool _encoding;
    private int _recordRequest;
    private long _requestedAt;

    private void EndAudio()
    {
        if (Input != null) Input.RecordingTap = null;
        _tap?.Dispose();
        _tap = null;
    }

    public void StartRecording(bool replay, bool audio, bool app, VideoDeviceInfo? approved)
    {
        lock (_sync)
        {
            if (_encoding || _channel == null || _process is not { HasExited: false }) return;
            if (app && (approved == null || !ReferenceEquals(approved, ActiveSource) ||
                !IsMedia && (approved.WindowIdentity == null || !MirrorDeck.Capture.Desktop.DesktopCaptureDeviceEnumerator.MatchesWindow(approved))))
                throw new InvalidOperationException("The source changed. Check the preview before recording.");
            if (!app && audio && !IsMedia && Input is { IsRunning: true })
            {
                _tap = new RecordingAudio(_channel.Name, true);
                Input.RecordingTap = _tap;
            }
            _recordRequest = SendValue(replay ? PreviewCommand.ArmReplay : PreviewCommand.Record, app ? 2 : _tap != null ? 1 : 0);
            _requestedAt = Environment.TickCount64;
            _encoding = _recordRequest > 0;
            if (!_encoding)
            {
                EndAudio();
                throw new InvalidOperationException("Preview unavailable. Wait for the first frame and try again.");
            }
        }
    }
    public bool IsMedia { get; private set; }
    public VideoDeviceInfo? ActiveSource { get; private set; }
    public PreviewStatus? PollStatus()
    {
        if (!Monitor.TryEnter(_sync)) return null;
        try
        {
            var status = _process is { HasExited:false } ? _channel?.Read() : null;
            if (_encoding && (status?.Recording.State == RecorderState.Idle &&
                (status.RecordingRequest == _recordRequest || Environment.TickCount64 - _requestedAt > 6000) ||
                _process?.HasExited == true))
            {
                _encoding = false;
                EndAudio();
            }
            return status;
        }
        finally { Monitor.Exit(_sync); }
    }

    public bool Receive(PreviewCommand command, int ticket, out long value)
    {
        value = 0;
        if (!Monitor.TryEnter(_sync)) return false;
        try { return _process is { HasExited: false } && _channel?.TryReceive(command,ticket,out value) == true; }
        finally { Monitor.Exit(_sync); }
    }

    public int? ProcessId
    {
        get
        {
            var process = _process;
            try { return process is { HasExited: false } ? process.Id : null; }
            catch (InvalidOperationException) { return null; }
        }
    }

    public bool PublishRenderSettings(byte[] snapshot)
    {
        // Keep the first revision available even while a previous host exits.
        _renderSnapshot = snapshot;
        if (!Monitor.TryEnter(_sync)) return false;
        try
        {
            if (_channel == null || _process is not { HasExited:false }) return false;
            _channel.PublishRenderSettings(snapshot);
            SendCommand(PreviewCommand.SettingsChanged);
            return true;
        }
        finally { Monitor.Exit(_sync); }
    }

	private int _lastWidth = 1280;

	private int _lastHeight = 720;

	public static string RenderSettingsPath => MirrorDeckStorage.GetPreviewRenderSettingsPath();

    // A recording can take several seconds to finish. A WPF binding must
    // never wait for the process shutdown critical section.
    public bool IsRunning => ProcessId.HasValue;

	public static string PreviewHostDirectory => Path.GetDirectoryName(ResolvePreviewHostPath());

	public ExternalPreviewSession(IAppLogger logger)
	{
		_logger = logger;
	}

	public Task StartAsync(VideoDeviceInfo device, VideoFormatInfo? format, nint previewHandle, MirrorDeckSettings settings, CancellationToken cancellationToken = default(CancellationToken))
        => StartCoreAsync(device, format, settings, null, cancellationToken);

    public Task StartMediaAsync(MediaRequest media, MirrorDeckSettings settings, CancellationToken cancellationToken)
        => StartCoreAsync(new VideoDeviceInfo(MediaSettings.DeviceId, MediaSettings.DisplayName(media.Path)), null, settings, media, cancellationToken);

    private Task StartCoreAsync(VideoDeviceInfo device, VideoFormatInfo? format, MirrorDeckSettings settings, MediaRequest? media, CancellationToken cancellationToken)
	{
		return Task.Run(() =>
		{
			cancellationToken.ThrowIfCancellationRequested();
			lock (_sync)
			{
				if (device.WindowProcess > 0 && !MirrorDeck.Capture.Desktop.DesktopCaptureDeviceEnumerator.MatchesWindow(device))
                    throw new InvalidOperationException("This window changed. Rescan and choose the source again.");
                StopInternal(killOnly: false);
                ActiveSource = device;
                string text = ResolvePreviewHostPath();
				ProcessStartInfo processStartInfo = new ProcessStartInfo
				{
					FileName = text,
					WorkingDirectory = Path.GetDirectoryName(text),
					UseShellExecute = false
				};
				processStartInfo.ArgumentList.Add("--device");
				processStartInfo.ArgumentList.Add(device.Id);
                _channel = new PreviewStatusChannel { LocalWindow=SettingsWindow };
                if (_renderSnapshot is { } snapshot) _channel.PublishRenderSettings(snapshot);
                processStartInfo.Environment["MIRRORDECK_STATUS"] = _channel.Name;
                if (device.WindowIdentity != null)
                    processStartInfo.Environment["MIRRORDECK_WINDOW"] = device.WindowIdentity;
                else processStartInfo.Environment.Remove("MIRRORDECK_WINDOW");
                IsMedia = media != null;
                if (media != null)
                    processStartInfo.Environment["MIRRORDECK_MEDIA"] = System.Text.Json.JsonSerializer.Serialize(media);
				if ((object)format != null)
				{
					processStartInfo.ArgumentList.Add("--format");
					processStartInfo.ArgumentList.Add(format.Index.ToString());
					processStartInfo.ArgumentList.Add("--fps");
					processStartInfo.ArgumentList.Add(format.FramesPerSecond.ToString("R", CultureInfo.InvariantCulture));
				}
				processStartInfo.ArgumentList.Add("--width");
				processStartInfo.ArgumentList.Add(Math.Max(320, _lastWidth).ToString());
				processStartInfo.ArgumentList.Add("--height");
				processStartInfo.ArgumentList.Add(Math.Max(240, _lastHeight).ToString());
				processStartInfo.ArgumentList.Add("--settings");
				processStartInfo.ArgumentList.Add(RenderSettingsPath);
				processStartInfo.ArgumentList.Add("--parent-pid");
				processStartInfo.ArgumentList.Add(Environment.ProcessId.ToString());
                if (settings.StartFullscreen) processStartInfo.ArgumentList.Add("--fullscreen");
				if (settings.CaptureOverlay.CaptureMousePointer)
				{
					processStartInfo.ArgumentList.Add("--capture-cursor");
				}
				_process = Process.Start(processStartInfo) ?? throw new InvalidOperationException("MirrorDeck preview host process could not be started.");
                if (_renderSnapshot is { } latest) _channel.PublishRenderSettings(latest);
                var launched = _process;
				_process.EnableRaisingEvents = true;
				_process.Exited += (object? _, EventArgs _) =>
				{
                    try { _logger.Info("External preview host exited with code " + launched.ExitCode + "."); }
                    catch (InvalidOperationException) { _logger.Info("External preview host exited."); }
				};
				_logger.Info($"Started external preview host pid={_process.Id} in video capture mode for {device.Name} ({format?.DisplayName ?? "auto format"}).");
			}
		}, cancellationToken);
	}

	public Task StopAsync(CancellationToken cancellationToken = default(CancellationToken))
	{
		return Task.Run(() =>
		{
			cancellationToken.ThrowIfCancellationRequested();
			lock (_sync)
			{
				StopInternal(killOnly: false);
			}
		}, cancellationToken);
	}

	public void Resize(int width, int height)
	{
		_lastWidth = Math.Max(320, width);
		_lastHeight = Math.Max(240, height);
        // The preview applies client dimensions from its live-settings snapshot;
        // changing outer bounds here would also shrink a fullscreen preview.
	}

    public void SendCommand(PreviewCommand command) => SendValue(command, 0);

    public void Notify(string text)
    {
        if (!Monitor.TryEnter(_sync)) return;
        try
        {
            if (_channel!=null) SendValue(PreviewCommand.Notice,_channel.SetNotice(text));
        }
        finally { Monitor.Exit(_sync); }
    }

    public void AddCaption(string path)
    {
        lock (_sync)
        {
            _channel?.SendCaption(path);
            SendCommand(PreviewCommand.LoadCaption);
        }
    }

    public int SendValue(PreviewCommand command, int value)
    {
        if (!Monitor.TryEnter(_sync)) return 0;
        try
        {
            if (_channel == null || _process == null || _process.HasExited) return 0;
            nint window = _channel.RemoteWindow(_process.Id);
            if (window == 0) return 0;
            int ticket = _channel.Issue(command,value);
            return PostMessage(window, 0x804d, (nint)command, ticket) ? ticket : 0;
        }
        finally { Monitor.Exit(_sync); }
    }
    [DllImport("user32.dll")]
    private static extern bool PostMessage(nint hwnd, uint message, nint wParam, nint lParam);

	public async ValueTask DisposeAsync()
	{
		await StopAsync().ConfigureAwait(continueOnCapturedContext: false);
	}

	private void StopInternal(bool killOnly)
	{
        ActiveSource = null;
        int timeout = _encoding ? 18000 : 4000;
        EndAudio();
        _encoding = false;
        using var closingChannel = _channel;
        _channel = null;
        IsMedia = false;
		if (_process == null)
		{
			return;
		}
		bool exited = false;
		try
		{
			if (_process.HasExited)
			{
				exited = true;
				return;
			}
			if (!killOnly)
			{
                if (_process.MainWindowHandle == 0)
                {
                    if (_process.WaitForExit(100)) { exited = true; return; }
                    try { _process.WaitForInputIdle(1000); } catch (InvalidOperationException) { }
                    _process.Refresh();
                }
                if (!_process.HasExited)
                {
                    _logger.Info($"Closing paired host pid={_process.Id}.");
                    var host = closingChannel?.RemoteWindow(_process.Id) ?? 0;
                    if (host==0 || !PostMessage(host,0x10,0,0)) _process.CloseMainWindow();
                }
				if (_process.WaitForExit(timeout))
				{
					exited = true;
					_logger.Info("External preview host closed.");
					return;
				}
			}
			_process.Kill(entireProcessTree: true);
			if (!_process.WaitForExit(5000))
				throw new TimeoutException("The preview host did not exit within five seconds.");
			exited = true;
			_logger.Info("External preview host killed.");
		}
		catch (Exception exception)
		{
			_logger.Error("Stopping external preview host failed.", exception);
			throw;
		}
		finally
		{
			if (exited)
			{
				_process.Dispose();
				_process = null;
			}
		}
	}

	private static string ResolvePreviewHostPath()
	{
		string[] array = new string[3]
		{
			Path.Combine(AppContext.BaseDirectory, "PreviewHost", "MirrorDeck.PreviewHost.exe"),
			Path.Combine(AppContext.BaseDirectory, "MirrorDeck.PreviewHost.exe"),
			Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "MirrorDeck.PreviewHost", "bin", "Debug", "net8.0-windows", "MirrorDeck.PreviewHost.exe"))
		};
		string[] array2 = array;
		foreach (string text in array2)
		{
			if (File.Exists(text))
			{
				return text;
			}
		}
		throw new FileNotFoundException("MirrorDeck.PreviewHost.exe was not found. Build the full solution before running MirrorDeck.", array[0]);
	}

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, SetWindowPosFlags flags);
}
