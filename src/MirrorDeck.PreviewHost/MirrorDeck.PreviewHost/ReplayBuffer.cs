using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MirrorDeck.Core.Models;

namespace MirrorDeck.PreviewHost;

internal sealed class ReplayBuffer : IDisposable
{
    private readonly RecordingSettings _settings;
    private readonly string _folder;
    private readonly string _parts;
    private readonly CancellationToken _stop;
    private volatile bool _save;
    private volatile string? _lastFile, _failure;
    private Task? _commit;
    private int _partAtRequest;
    private long _lastChecked;

    public ReplayBuffer(RecordingSettings settings, string folder, CancellationToken stop)
    {
        _settings = settings;
        _folder = folder;
        _stop = stop;
        _parts = Path.Combine(folder, ".replay-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_parts);
    }

    public string Pattern => Path.Combine(_parts, "%08d.mkv");
    public bool Saving => _save || _commit is { IsCompleted: false };
    public string? LastFile => _lastFile;
    public string? Failure => _failure;

    private string[] Segments() => Directory.GetFiles(_parts, "????????.mkv")
        .Where(p => Path.GetFileNameWithoutExtension(p).All(char.IsAsciiDigit))
        .Order(StringComparer.Ordinal).ToArray();

    public void Save()
    {
        if (Saving) return;
        _failure = null;
        _partAtRequest = -1;
        _save = true;
    }

    // Only sealed segments can be copied; the muxer may still be writing the last file.
    public void Tick(int frames, bool final = false)
    {
        if (!final && frames - _lastChecked < _settings.FrameRate / 4) return;
        _lastChecked = frames;
        string[] parts = Segments();
        int count = parts.Length - (final ? 0 : 1);
        if (count <= 0) return;
        int keep = _settings.ReplaySeconds;
        if (_save)
        {
            int last = int.Parse(Path.GetFileNameWithoutExtension(parts[count - 1]));
            if (_partAtRequest == -1) _partAtRequest = last;
            if (final || last > _partAtRequest)
            {
                var snapshot = Path.Combine(_parts, "commit-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(snapshot);
                string[] paths = parts.Take(count).TakeLast(keep).ToArray();
                _commit = Task.Run(async () =>
                {
                    try
                    {
                        string[] list = new string[paths.Length];
                        for (int i = 0; i < paths.Length; i++)
                        {
                            string name = $"{i:D8}.mkv";
                            File.Copy(paths[i], Path.Combine(snapshot, name));
                            list[i] = "file '" + name + "'" + (i + 1 == paths.Length ? "" : "\nduration 1");
                        }
                        await File.WriteAllLinesAsync(Path.Combine(snapshot, "parts.txt"), list, _stop);
                        string destination = MovieTools.Name(_folder, "Replay", _settings.Extension());
                        string temporary = Path.Combine(snapshot, "joined" + _settings.Extension());
                        await MovieTools.RunAsync(["-f", "concat", "-safe", "1", "-protocol_whitelist", "file",
                            "-i", "parts.txt", "-map", "0:v", "-map", "0:a?", "-c", "copy", temporary], _stop, snapshot);
                        File.Move(temporary, destination);
                        _lastFile = destination;
                    }
                    catch (Exception ex) { _failure = ex.Message; }
                    finally { Clear(snapshot); }
                });
                _save = false;
            }
        }
        if (!Saving)
            foreach (string obsolete in parts.Take(count - keep - 1)) File.Delete(obsolete);
    }

    public void Complete(int frames)
    {
        Tick(frames, true);
        _commit?.GetAwaiter().GetResult();
    }

    private static void Clear(string path)
    {
        // Remove only known files from the private, per-session scratch folder.
        try
        {
            foreach (string file in Directory.GetFiles(path))
            {
                string name = Path.GetFileName(file);
                if (name is "parts.txt" or "joined.mp4" or "joined.mkv" ||
                    name.EndsWith(".mkv", StringComparison.Ordinal) && name.Length == 12 && name[..8].All(char.IsAsciiDigit))
                    File.Delete(file);
            }
            Directory.Delete(path, false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        _commit?.GetAwaiter().GetResult();
        Clear(_parts);
    }
}
