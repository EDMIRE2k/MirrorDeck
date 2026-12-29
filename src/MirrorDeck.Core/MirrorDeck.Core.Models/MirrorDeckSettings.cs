using System;
using System.Collections.Generic;

namespace MirrorDeck.Core.Models;

public enum StartupAction { Nothing, LastCapture, LocalQueue }

public sealed class MirrorDeckSettings
{
    public AppearanceSettings Appearance { get; set; } = new();
    public string GraphicsAdapter { get; set; } = "";
    public EffectChain Chain { get; set; } = new();
    public PictureTools Picture { get; set; } = new();
    public RecordingSettings Recording { get; set; } = new();
    public MediaSettings Media { get; set; } = new();
    public PreviewWindowSettings PreviewWindow { get; set; } = new();
	public CaptureSourceType CaptureSourceType { get; set; }

	public string? SelectedVideoDeviceId { get; set; }
    public string? LastWindowIdentity { get; set; }
    public bool MonitorExternalInput { get; set; }

	public int? SelectedVideoFormatIndex { get; set; }

	public Dictionary<string, VideoFormatInfo> VideoFormatPreferences { get; set; } = new Dictionary<string, VideoFormatInfo>(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, VideoFormatInfo> BeforeHdr { get; set; } = new(StringComparer.OrdinalIgnoreCase);

	public string? SelectedAudioInputDeviceId { get; set; }

	public string? SelectedAudioOutputDeviceId { get; set; }

	public OutputSettings Output { get; set; } = new OutputSettings();

	public ScalingSettings Scaling { get; set; } = new ScalingSettings();

	public ColorSettings Color { get; set; } = new ColorSettings();

	public EnhancementSettings Enhancement { get; set; } = new EnhancementSettings();

	public AudioSettings Audio { get; set; } = new AudioSettings();

	public LatencySettings Latency { get; set; } = new LatencySettings();

	public WindowSettings Window { get; set; } = new WindowSettings();

	public HotkeySettings Hotkeys { get; set; } = new HotkeySettings();

	public CaptureOverlaySettings CaptureOverlay { get; set; } = new CaptureOverlaySettings();

	public bool OpenLastDeviceOnStartup { get; set; } = true;
    public bool RestoreQueueOnStartup { get; set; }
    public string StartPage { get; set; } = "Capture + Audio";
    public string? LastPage { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public StartupAction Launch
    {
        get => RestoreQueueOnStartup ? StartupAction.LocalQueue :
            OpenLastDeviceOnStartup ? StartupAction.LastCapture : StartupAction.Nothing;
        set
        {
            RestoreQueueOnStartup = value == StartupAction.LocalQueue;
            OpenLastDeviceOnStartup = value == StartupAction.LastCapture;
        }
    }
    public bool CheckForUpdatesOnStartup { get; set; } = true;

	public bool StartFullscreen { get; set; }

	public bool StartMuted { get; set; }
}
