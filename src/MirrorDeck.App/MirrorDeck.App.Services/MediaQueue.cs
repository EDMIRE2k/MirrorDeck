using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MirrorDeck.Core.Models;
using MirrorDeck.Settings.Persistence;

namespace MirrorDeck.App.Services;

public sealed record MediaEntry(string Path, string? Subtitle = null)
{
    // Distinct playlist rows can refer to the same file.
    private readonly Guid _identity = Guid.NewGuid();
    public bool FromPlaylist { get; init; }
    public string Title => MediaSettings.DisplayName(Path);
    public string Kind => MediaSettings.IsNetwork(Path) ? "Stream" : MediaSettings.IsImage(Path) ? "Image" : "Video";
    public override string ToString() => Title;
}

public static class MediaQueue
{
    internal static bool CanLaunch(string path)
        => (SupportedLocalFile(path) || Path.GetExtension(path).ToLowerInvariant() is ".m3u" or ".m3u8") &&
            FixedFile(path, allowRemovable:true);

    private static readonly string[] VideoExtensions = [".mp4",".m4v",".mov",".mkv",".webm",".avi",".wmv",".ts",".mpeg",".mpg",".m2ts",".flv"];
    public static readonly string VideoPattern = string.Join(";", VideoExtensions.Select(ext => "*" + ext));
    public static readonly string ExportPattern = VideoPattern + ";*.png;*.bmp;*.jpg;*.jpeg;*.gif;*.tif;*.tiff";
    public static readonly string Filter = "Videos, images and playlists|" + ExportPattern + ";*.m3u;*.m3u8|All files|*.*";
    public static IEnumerable<MediaEntry> Expand(string path)
    {
        if (MediaSettings.IsNetwork(path)) { yield return new(path); yield break; }
        path = Path.GetFullPath(path);
        if (!CanLaunch(path)) yield break;
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".m3u" or ".m3u8")
        {
            if (new FileInfo(path).Length > 4*1024*1024) throw new InvalidDataException("Playlist exceeds 4 MB.");
            var lines = File.ReadLines(path).Take(8192).Select(s => s.Trim()).ToArray();
            if (lines.Any(s => s.StartsWith("#EXT-X-",StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Open the original HLS stream address in Stream URL.");
            foreach (string item in lines.Where(s => s.Length > 0 && s[0] != '#').Take(1000))
            {
                if (MediaSettings.IsNetwork(item)) { yield return new(item) { FromPlaylist = true }; continue; }
                // Resolve only local media, never nested playlists, UNC/device
                // paths or shell/protocol handlers embedded in an M3U.
                if (item.Replace('/','\\').StartsWith(@"\\",StringComparison.Ordinal) ||
                    item.AsSpan(Math.Min(item.Length,Path.IsPathFullyQualified(item) ? 2 : 0)).Contains(':')) continue;
                var file = Path.GetFullPath(item,Path.GetDirectoryName(path)!);
                if (!SupportedLocalFile(file) || !FixedFile(file, allowRemovable:true)) continue;
                yield return LocalEntry(file) with { FromPlaylist = true };
            }
            yield break;
        }
        yield return LocalEntry(path);
    }

    internal static bool SupportedLocalFile(string path) => MediaSettings.IsImage(path) ||
        VideoExtensions.Contains(Path.GetExtension(path),StringComparer.OrdinalIgnoreCase);

    private static MediaEntry LocalEntry(string path)
    {
        string? sidecar = new[] { ".srt", ".vtt", ".ass", ".ssa" }.Select(e => Path.ChangeExtension(path,e))
            .FirstOrDefault(candidate=>FixedFile(candidate, allowRemovable:true));
        return new(path, sidecar);
    }

    public static string[] NetworkHosts(IEnumerable<MediaEntry> entries) => entries
        .Where(m => m.FromPlaylist && MediaSettings.IsNetwork(m.Path))
        .Select(m => new Uri(m.Path).IdnHost).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    // Local playback history stays outside shareable profiles. Never write a
    // URL, mapped network drive, device path or playlist into a resume file.
    private sealed record Item(string Path, string? Subtitle, bool Selected);
    internal static bool FixedFile(string? path,bool allowRemovable=false)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32767 || !Path.IsPathFullyQualified(path) ||
            path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path.AsSpan(2).Contains(':')) return false;
        try
        {
            var drive = new DriveInfo(path[..3]);
            if (drive.DriveType != DriveType.Fixed && !(allowRemovable && drive.DriveType == DriveType.Removable)) return false;
            var file = new FileInfo(path);
            // Walk from the drive down, so no child lookup follows an
            // untrusted directory junction before it has been examined.
            string directory = drive.RootDirectory.FullName;
            foreach (string segment in Path.GetRelativePath(directory,file.DirectoryName!).Split(Path.DirectorySeparatorChar))
            {
                directory = Path.Combine(directory,segment);
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return false;
            }
            return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    internal static bool Caption(string? path, bool allowRemovable=false) =>
        path != null && Path.GetExtension(path).ToLowerInvariant() is ".srt" or ".vtt" or ".ass" or ".ssa" && FixedFile(path,allowRemovable);

    public static void SaveQueue(string directory, IEnumerable<MediaEntry> queue, MediaEntry? selected)
    {
        var items = queue.Take(1000).Where(entry => SupportedLocalFile(entry.Path) && FixedFile(entry.Path))
            .Select(entry => new Item(entry.Path, Caption(entry.Subtitle) ? entry.Subtitle : null, ReferenceEquals(entry,selected))).ToArray();
        string path = Path.Combine(directory,"media-queue.json");
        if (items.Length == 0) { File.Delete(path); return; }
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory,Guid.NewGuid().ToString("N")+".tmp");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(items));
            File.Move(temp,path,true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public static (MediaEntry[] Entries, int Selected) RestoreQueue(string directory)
    {
        var file = new FileInfo(Path.Combine(directory,"media-queue.json"));
        if (!file.Exists || file.Length > 4*1024*1024 || (file.Attributes & FileAttributes.ReparsePoint)!=0) return ([], -1);
        var items = JsonSerializer.Deserialize<Item?[]>(File.ReadAllText(file.FullName)) ?? [];
        var entries = new List<MediaEntry>();
        int selected = -1;
        foreach (var item in items.Take(1000))
        {
            if (item?.Path == null || !SupportedLocalFile(item.Path) || !FixedFile(item.Path)) continue;
            if (item.Selected) selected = entries.Count;
            entries.Add(new(item.Path,Caption(item.Subtitle) ? item.Subtitle : null));
        }
        return (entries.ToArray(),selected);
    }

    public static void ForgetHistory(string directory)
    {
        File.Delete(Path.Combine(directory,"media-queue.json"));
        File.Delete(Path.Combine(directory,"media-progress.json"));
    }

    private static string PositionFile => Path.Combine(MirrorDeckStorage.GetStorageDirectory(), "media-progress.json");
    private static Dictionary<string,double> ReadPositions()
    {
        try
        {
            if (File.Exists(PositionFile) && new FileInfo(PositionFile).Length < 64000)
                return JsonSerializer.Deserialize<Dictionary<string,double>>(File.ReadAllText(PositionFile)) ?? new();
        }
        catch (Exception) { }
        return new();
    }

    private static string Id(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())));

    public static double Restore(string path) => MediaSettings.IsNetwork(path) ? 0 : ReadPositions().GetValueOrDefault(Id(path));

    public static void Remember(string path, double position, double duration)
    {
        if (MediaSettings.IsNetwork(path) || duration <= 0 || !double.IsFinite(position)) return;
        var entries = ReadPositions();
        entries.Remove(Id(path));
        if (position > 2 && position < duration - 2) entries[Id(path)] = position;
        var temp = PositionFile + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(entries.TakeLast(100).ToDictionary(e => e.Key,e => e.Value)));
        File.Move(temp,PositionFile,true);
    }
}
