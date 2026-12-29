using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MirrorDeck.PreviewHost;

// Demux and convert with the same local subtitle decoder as exports. Parse only
// its normalized WebVTT output, not user-specific SRT/ASS/TTML dialects.
internal sealed class CaptionTrack
{
    private readonly List<(double From,double To,string Text)> _cues = [];
    private static readonly Regex Tags = new("<[^>]*>",RegexOptions.NonBacktracking);
    private static readonly string[] Formats = [@"hh\:mm\:ss\.fff",@"mm\:ss\.fff"];
    public string Name { get; }
    private CaptionTrack(string name) => Name = name;

    public static async Task<CaptionTrack> LoadAsync(string path,CancellationToken token)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > 8*1024*1024 || file.Extension.ToLowerInvariant() is not (".srt" or ".vtt" or ".ass" or ".ssa"))
            throw new InvalidDataException("Choose an SRT, VTT or ASS subtitle file smaller than 8 MB.");
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(token);
        guard.CancelAfter(12000);
        string text = await MovieTools.RunAsync(["-protocol_whitelist","file","-format_whitelist","srt,webvtt,ass",
            "-i",file.FullName,"-map","0:s:0","-c:s","webvtt","-f","webvtt","pipe:1"], guard.Token).ConfigureAwait(false);
        var result = new CaptionTrack(file.Name[..Math.Min(file.Name.Length,64)]);
        using var reader = new StringReader(text);
        while (reader.ReadLine() is string line)
        {
            if (!line.Contains(" --> ", StringComparison.Ordinal)) continue;
            string[] parts=line.Split(' ',StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length<3 || !TimeSpan.TryParseExact(parts[0],Formats,CultureInfo.InvariantCulture,out var start) ||
                !TimeSpan.TryParseExact(parts[2],Formats,CultureInfo.InvariantCulture,out var end)) continue;
            var lines=new List<string>();
            while (reader.ReadLine() is string cue && cue.Length!=0)
            {
                if (lines.Count < 4) lines.Add(WebUtility.HtmlDecode(Tags.Replace(cue[..Math.Min(512,cue.Length)],"")));
            }
            if (lines.Count>0) result._cues.Add((start.TotalSeconds,end.TotalSeconds,string.Join("\n",lines)));
        }
        if (result._cues.Count==0) throw new InvalidDataException("No readable subtitles in this file.");
        result._cues.Sort((a,b)=>a.From.CompareTo(b.From));
        return result;
    }

    public string At(double seconds)
    {
        int low=0,high=_cues.Count;
        while (low<high)
        {
            int mid=low+(high-low)/2;
            if (_cues[mid].From>seconds) high=mid;
            else low=mid+1;
        }
        for (int i=low-1;i>=Math.Max(0,low-4);i--)
            if (_cues[i].To>seconds) return _cues[i].Text;
        return "";
    }
}
