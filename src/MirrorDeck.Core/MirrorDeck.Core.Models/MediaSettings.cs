using System;
using System.IO;

namespace MirrorDeck.Core.Models;

public sealed class MediaSettings
{
    public const string DeviceId = "mirrordeck:media";
    public double Speed { get; set; } = 1;
    public bool Loop { get; set; }
    public bool AutoAdvance { get; set; } = true;
    public bool Resume { get; set; } = true;
    public double Volume { get; set; } = .75;
    public bool Muted { get; set; }
    public int SubtitleDelayMs { get; set; }
    public double SubtitleScale { get; set; } = 1;
    public MediaSettings Copy() => (MediaSettings)MemberwiseClone();

    public static bool IsImage(string path) => Path.GetExtension(path).ToLowerInvariant() is ".png" or ".bmp" or ".jpg" or ".jpeg" or ".gif" or ".tif" or ".tiff";
    public static bool IsNetwork(string path) => Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && string.IsNullOrEmpty(uri.UserInfo);
    public static string DisplayName(string path) => IsNetwork(path) ? new Uri(path).Host + " stream" : Path.GetFileName(path);
}

public sealed record MediaRequest(string Path, string? Subtitle = null, double StartAt = 0);
