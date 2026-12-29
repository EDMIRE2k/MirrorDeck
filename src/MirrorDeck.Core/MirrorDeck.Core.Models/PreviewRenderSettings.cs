using System;

namespace MirrorDeck.Core.Models;

public sealed partial class PreviewRenderSettings
{
    public PreviewRenderSettings HdrWorkingCopy(bool protectNeural)
    {
        var pass = (PreviewRenderSettings)MemberwiseClone();
        pass.Output = new() { AspectMode=AspectMode.Stretch, PreserveAspectRatio=false };
        pass.Scaling = Scaling.Copy();
        pass.Scaling.IntegerScaling=false;
        pass.Scaling.BlackBars=false;
        // Framing, comparison and global masks belong to the HDR composite.
        pass.Picture = protectNeural ? new PictureTools
        {
            ProtectNeuralLayersOnly=true, Protection=Picture.Protection, Left=Picture.Left, Top=Picture.Top,
            Width=Picture.Width, Height=Picture.Height, Feather=Picture.Feather
        } : new();
        return pass;
    }

    public PreviewRenderSettings WithPictureEdit(PreviewCommand command, long payload)
    {
        var copy = (PreviewRenderSettings)MemberwiseClone();
        copy.Scaling = Scaling.Copy();
        copy.Output = Output.Copy();
        copy.Picture = Picture.Copy();
        return QuickPictureEdit.Set(command,payload,copy.Scaling,copy.Picture,copy.Output) ? copy : this;
    }

    public PreviewRenderSettings WithFraming(long value)
    {
        var next = (PreviewRenderSettings)MemberwiseClone();
        next.Picture = Picture.Copy();
        next.Picture.ApplyFraming(value);
        return next;
    }

    public PictureTools Picture { get; set; } = new();
    public string GraphicsAdapter { get; set; } = "";
    public string? LookName { get; set; }
    public bool HasLooks { get; set; }
    public EffectChain Chain { get; set; } = new();
    public bool MonitorMuted { get; set; }
    public bool MonitorAvailable { get; set; } = true;
    public double MonitorVolume { get; set; }
    public DeckMotion Motion { get; set; }
    public int Accent { get; set; } = 0xff9a4b;
    public RecordingSettings Recording { get; set; } = new();
    public MediaSettings Media { get; set; } = new();
    public PreviewWindowSettings Window { get; set; } = new();
    public int WindowWidth { get; set; }
    public int WindowHeight { get; set; }
	public bool DisableProcessing { get; set; }

	public bool LowLatencyMode { get; set; } = true;

	public int FrameBufferCount { get; set; }

	public bool VSyncEnabled { get; set; }

	public int FpsCap { get; set; }
    public int MotionMultiplier { get; set; } = 1;
    public bool SkipStaticFrames { get; set; } = true;

	public bool DropLateFrames { get; set; } = true;

	public OutputSettings Output { get; set; } = new OutputSettings();

	public ScalingSettings Scaling { get; set; } = new ScalingSettings();

	public ColorSettings Color { get; set; } = new ColorSettings();

	public EnhancementSettings Enhancement { get; set; } = new EnhancementSettings();

	public CaptureOverlaySettings CaptureOverlay { get; set; } = new CaptureOverlaySettings();

	public HotkeySettings Hotkeys { get; set; } = new HotkeySettings();

	public static PreviewRenderSettings From(MirrorDeckSettings settings)
	{
		return new PreviewRenderSettings
		{
            GraphicsAdapter = settings.GraphicsAdapter,
            Window = new PreviewWindowSettings
            {
                AlwaysOnTop = settings.PreviewWindow.AlwaysOnTop, Borderless = settings.PreviewWindow.Borderless,
                ShowRecorder = settings.PreviewWindow.ShowRecorder,
                ShowNotices = settings.PreviewWindow.ShowNotices,
                Opacity = settings.PreviewWindow.Opacity, ShowControls = settings.PreviewWindow.ShowControls, ClickToPause = settings.PreviewWindow.ClickToPause
            },
            MonitorMuted = settings.Audio.Muted || !settings.Audio.Enabled,
            MonitorAvailable = settings.Audio.Enabled &&
                (settings.CaptureSourceType == CaptureSourceType.VideoDevices || settings.MonitorExternalInput),
            MonitorVolume = settings.Audio.Volume, Motion = settings.Appearance.Motion,
            Accent = settings.Appearance.AccentRgb,
			DisableProcessing = (!settings.Enhancement.Enabled || settings.Latency.DisableProcessing),
			LowLatencyMode = settings.Latency.LowLatencyMode,
			FrameBufferCount = settings.Latency.FrameBufferCount,
			VSyncEnabled = settings.Latency.VSyncEnabled,
			FpsCap = settings.Latency.FpsCap,
            MotionMultiplier = Math.Clamp(settings.Latency.MotionMultiplier, 1, 4),
            SkipStaticFrames = settings.Latency.SkipStaticFrames,
			DropLateFrames = settings.Latency.DropLateFrames,
            Output = settings.Output.Copy(),
			Scaling = new ScalingSettings
			{
                Neural = (settings.Scaling.Neural ?? new()).Copy(),
				Filter = settings.Scaling.Filter,
				IntegerScaling = settings.Scaling.IntegerScaling,
				BlackBars = settings.Scaling.BlackBars,
				Sharpness = settings.Scaling.Sharpness,
				Debanding = settings.Scaling.Debanding,
				UpscaleStrength = settings.Scaling.UpscaleStrength,
                DlssOutputResolution = settings.Scaling.DlssOutputResolution,
                FsrOutputResolution = settings.Scaling.FsrOutputResolution,
                FsrSharpness = settings.Scaling.FsrSharpness,
                XeOutputResolution = settings.Scaling.XeOutputResolution,
                XeSharpness = settings.Scaling.XeSharpness,
                DlssSharpness = settings.Scaling.DlssSharpness,
                DlssModel = settings.Scaling.DlssModel,
                DlssMotionQuality = settings.Scaling.DlssMotionQuality,
                DlssDetailProtection = settings.Scaling.DlssDetailProtection
			},
            Picture = settings.Picture.Copy(),
            Chain = settings.Chain.ForRendering(),
            Recording = settings.Recording.Copy(),
            Media = settings.Media.Copy(),
            Color = settings.Color.Copy(),
			Enhancement = new EnhancementSettings
			{
				Enabled = settings.Enhancement.Enabled,
				CleanUpscalingEnabled = settings.Enhancement.CleanUpscalingEnabled,
				CleanUpscalingStrength = settings.Enhancement.CleanUpscalingStrength,
				Denoise = settings.Enhancement.Denoise,
				EdgeRestore = settings.Enhancement.EdgeRestore
			},
			CaptureOverlay = new CaptureOverlaySettings
			{
                DesktopFps = settings.CaptureOverlay.DesktopFps,
                DirectTransfer = settings.CaptureOverlay.DirectTransfer,
				ShowFramerate = settings.CaptureOverlay.ShowFramerate,
				FramerateCorner = settings.CaptureOverlay.FramerateCorner,
				FramerateScale = Math.Clamp(settings.CaptureOverlay.FramerateScale, 0.75, 2.0),
				CaptureMousePointer = settings.CaptureOverlay.CaptureMousePointer
			},
            Hotkeys = settings.Hotkeys.Copy()
		};
	}
}
