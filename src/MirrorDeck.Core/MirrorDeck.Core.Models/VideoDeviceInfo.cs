namespace MirrorDeck.Core.Models;

public sealed record VideoDeviceInfo(string Id, string Name)
{
    public int WindowProcess { get; init; }
    public string? WindowIdentity { get; init; }
    public string? RemoteClient { get; init; }
    public bool IsBrowser { get; init; }

	public override string ToString()
	{
		return Name;
	}
}
