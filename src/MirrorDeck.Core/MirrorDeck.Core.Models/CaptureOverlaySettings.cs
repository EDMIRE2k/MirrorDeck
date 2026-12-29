namespace MirrorDeck.Core.Models;

public sealed class CaptureOverlaySettings
{
    private int _desktopFps = 60;
    public bool DirectTransfer { get; set; } = true;
    public int DesktopFps
    {
        get => _desktopFps;
        set => _desktopFps = value is 0 or 30 or 60 or 120 ? value : 60;
    }

	public bool ShowFramerate { get; set; }

	public OverlayCorner FramerateCorner { get; set; }

	public double FramerateScale { get; set; } = 1.0;

	public bool CaptureMousePointer { get; set; } = true;
}
