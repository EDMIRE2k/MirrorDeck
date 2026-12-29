namespace MirrorDeck.Core.Models;

public sealed class HotkeySettings
{
    public string ToggleEffects { get; set; } = "Ctrl+Shift+E";
    public string ToggleChain { get; set; } = "Ctrl+Shift+L";
    public string PreviousLook { get; set; } = "Ctrl+Alt+Left";
    public string NextLook { get; set; } = "Ctrl+Alt+Right";
    public HotkeySettings Copy() => (HotkeySettings)MemberwiseClone();

    public string Compare { get; set; } = "Ctrl+Alt+C";
    public string Freeze { get; set; } = "Ctrl+Space";
    public string Record { get; set; } = "Ctrl+Shift+R";
    public string Controls { get; set; } = "Ctrl+L";
    public string QuickPicture { get; set; } = "Home";
    public string Replay { get; set; } = "Ctrl+Shift+S";
	public string Fullscreen { get; set; } = "F11";

	public string Mute { get; set; } = "Ctrl+M";

	public string StatsOverlay { get; set; } = "Ctrl+T";

	public string AlwaysOnTop { get; set; } = "Ctrl+P";

	public string Screenshot { get; set; } = "Ctrl+S";

	public string RelaunchPreview { get; set; } = "Ctrl+R";
}
