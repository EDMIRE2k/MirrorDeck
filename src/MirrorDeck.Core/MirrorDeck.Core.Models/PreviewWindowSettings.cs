namespace MirrorDeck.Core.Models;

public sealed class PreviewWindowSettings
{
    public bool AlwaysOnTop { get; set; }
    public bool Borderless { get; set; }
    public double Opacity { get; set; } = 1;
    public bool ShowControls { get; set; } = true;
    public bool ShowRecorder { get; set; } = true;
    public bool ShowNotices { get; set; } = true;
    public bool ClickToPause { get; set; } = true;
}

public enum PreviewCommand
{
    Fullscreen = 1, Screenshot = 2, Compare, Freeze, Mute, Overlay, Topmost, Relaunch,
    SeekMilliseconds, AudioTrack, SubtitleTrack, Previous, Next, PlayPause,
    Record, PauseRecording, ArmReplay, SaveReplay, StopRecording,
    OpenSettings, CycleSpeed, VolumeUp, VolumeDown, PrevProfile, NextProfile, ToggleEffects, ToggleChain, LoadCaption, StartCamera, StopCamera, LockControls,
    Framing, QuickPicture, Mix, Sharpness, Intensity, PaperWhite, CompareMode, SettingsChanged, CompareStage, GpuTiming,
    PickRegion, Region, Notice
}
