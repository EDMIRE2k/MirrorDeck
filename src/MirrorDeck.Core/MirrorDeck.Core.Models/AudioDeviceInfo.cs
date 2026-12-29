namespace MirrorDeck.Core.Models;

public sealed record AudioDeviceInfo(string Id, string Name, AudioDeviceDirection Direction)
{
    public const string DefaultOutputId = "mirrordeck:default-output";
    public const string DirectShowPrefix = "mirrordeck:dshow-audio:";
    public bool IsDirectShow => Id.StartsWith(DirectShowPrefix, System.StringComparison.Ordinal);
	public override string ToString()
	{
		return Name + (IsDirectShow ? " (DirectShow)" : "");
	}
}
