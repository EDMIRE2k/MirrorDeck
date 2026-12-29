using System;
using System.Buffers;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MirrorDeck.Core.Models;
using MirrorDeck.Rendering;

namespace MirrorDeck.PreviewHost;

internal static class MovieExport
{
    private const string Formats = "mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,avi,asf,flv,mpeg,mpegvideo,mpegts,ogg";
    private static string Number(double value) => value.ToString("0.########", CultureInfo.InvariantCulture);

    // Line-delimited JSON over inherited pipes: no project files, network listener or
    // command-line paths. EOF cancels a worker left behind by an unexpected app exit.
    public static int Worker(bool inspect = false)
    {
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        using var abort = new CancellationTokenSource();
        using var play = new ManualResetEventSlim(true);
        void Report(ExportProgress p) => output.WriteLine(JsonSerializer.Serialize(p));
        try
        {
            string? request = input.ReadLine();
            if (request == null || request.Length > 128000) throw new InvalidDataException("Invalid export request.");
            if (inspect)
            {
                var file = JsonSerializer.Deserialize<string>(request) ?? throw new InvalidDataException("Missing video path.");
                output.WriteLine(JsonSerializer.Serialize(Inspect(file, abort.Token)));
                return 0;
            }
            var job = JsonSerializer.Deserialize<ExportRequest>(request) ?? throw new InvalidDataException("Empty export job.");
            _ = Task.Run(() =>
            {
                try
                {
                    while (input.ReadLine() is string command)
                    {
                        if (command == "pause") play.Reset();
                        else if (command == "resume") play.Set();
                        else break;
                    }
                    abort.Cancel();
                }
                catch (ObjectDisposedException) { }
                catch (IOException) { abort.Cancel(); }
            });
            Export(job, Report, abort.Token, play);
            return 0;
        }
        catch (Exception ex)
        {
            try { Report(new(abort.IsCancellationRequested ? "Canceled" : ex.GetBaseException().Message, Failed: true)); }
            catch (IOException) { }
            return 1;
        }
    }

    internal static ExportInfo Inspect(string file, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(file) || MediaSettings.IsNetwork(file) || !File.Exists(file))
            throw new FileNotFoundException("Choose a local video or image.");
        if (MediaSettings.IsImage(file))
        {
            using var image = MediaFrameSource.OpenStill(file);
            return new(image.Width,image.Height,0,0,false,[],0);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(20000);
        var json = MovieTools.RunAsync(["-protocol_whitelist", "file", "-format_whitelist", Formats, "-show_entries",
            "stream=index,codec_type,codec_name,width,height,avg_frame_rate,color_transfer:stream_side_data=rotation:stream_tags=language,title:stream_disposition=attached_pic:format=duration",
            "-of", "json", file], timeout.Token, probe:true).GetAwaiter().GetResult();
        using var doc = JsonDocument.Parse(json);
        var streams = doc.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        var video = streams.FirstOrDefault(x => x.GetProperty("codec_type").GetString()=="video" &&
            (!x.TryGetProperty("disposition",out var disp) || !disp.TryGetProperty("attached_pic",out var pic) || pic.GetInt32()!=1));
        if (video.ValueKind == JsonValueKind.Undefined) throw new InvalidDataException("The selected file has no video.");
        int w = video.GetProperty("width").GetInt32(), h = video.GetProperty("height").GetInt32();
        if (video.TryGetProperty("side_data_list",out var rotation) &&
            rotation.EnumerateArray().Any(x => x.TryGetProperty("rotation",out var angle) && Math.Abs(angle.GetInt32()) % 180 == 90))
            (w,h) = (h,w);
        if (w < 16 || h < 16 || w > 8192 || h > 8192 || (long)w*h > 34000000)
            throw new NotSupportedException("The source resolution is outside the 8K processing limit.");
        var format = doc.RootElement.GetProperty("format");
        if (!format.TryGetProperty("duration", out var duration) ||
            !double.TryParse(duration.GetString(), CultureInfo.InvariantCulture, out double seconds) || !double.IsFinite(seconds) || seconds <= 0)
            throw new InvalidDataException("The file has no usable duration.");
        string[] parts = video.GetProperty("avg_frame_rate").GetString()!.Split('/');
        double rate = parts.Length == 2 && double.TryParse(parts[0],CultureInfo.InvariantCulture,out var n) &&
            double.TryParse(parts[1],CultureInfo.InvariantCulture,out var d) && d > 0 ? n/d : 0;
        int skipped = 0, audio = 0, subtitles = 0;
        var tracks = new List<ExportTrack>();
        foreach (var stream in streams)
        {
            string? type = stream.GetProperty("codec_type").GetString();
            if (type is not ("audio" or "subtitle")) continue;
            string codec = stream.TryGetProperty("codec_name", out var c) ? c.GetString() ?? "" : "";
            bool sound = type == "audio";
            if (!sound && codec is not ("subrip" or "mov_text" or "webvtt" or "ass" or "ssa" or "text"))
            {
                skipped++;
                continue;
            }
            string name = sound ? "Audio " + ++audio : "Subtitle " + ++subtitles;
            if (stream.TryGetProperty("tags",out var tags))
            {
                foreach (string tag in new[] { "language", "title" })
                    if (tags.TryGetProperty(tag, out var value) && value.GetString() is { Length: > 0 } label && label != "und")
                        name += "   /   " + label[..Math.Min(60, label.Length)].Replace('\r',' ').Replace('\n',' ');
            }
            if (tracks.Count >= 96) throw new NotSupportedException("A maximum of 96 tracks is supported.");
            tracks.Add(new(stream.GetProperty("index").GetInt32(),name + "   /   " + codec.ToUpperInvariant(),sound));
        }
        return new(w,h,seconds,rate,video.TryGetProperty("color_transfer",out var trc) && trc.GetString() is "smpte2084" or "arib-std-b67",
            tracks.ToArray(),skipped);
    }

    private sealed class ExportSink(MovieWriter encoder) : IOutputSink
    {
        public string? Error { get; private set; }
        public long Frames { get; private set; }
        public bool WantsFrame(long ticks) => true;
        public void Submit(OutputFrame frame)
        {
            using (frame)
            {
                try { encoder.Write(frame.Data.AsSpan(0,frame.Length)); Frames++; }
                catch (Exception ex) { Fail(ex.Message); }
            }
        }
        public void Fail(string message) => Error = message;
    }

    private sealed class ImageSink(string path) : IOutputSink
    {
        public bool Saved { get; private set; }
        public string? Error { get; private set; }
        public bool WantsFrame(long ticks) => !Saved;
        public void Fail(string message) => Error = message;
        public unsafe void Submit(OutputFrame frame)
        {
            try
            {
                fixed (byte* pixels = frame.Data)
                {
                    using var image = new Bitmap(frame.Width,frame.Height,frame.Width*4,PixelFormat.Format32bppRgb,(nint)pixels);
                    using var file = new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                    image.Save(file,ImageFormat.Png);
                    Saved = true;
                }
            }
            catch (Exception ex) { Fail(ex.Message); }
            finally { frame.Dispose(); }
        }
    }

    private static void ExportImage(ExportRequest job, Size target, string folder, string label,
        Action<ExportProgress> report, CancellationToken token, ManualResetEventSlim? play)
    {
        string stage = Path.Combine(folder,"." + Guid.NewGuid().ToString("N") + ".partial.png");
        string final = MovieTools.Name(folder,label,".png");
        using var image = MediaFrameSource.OpenStill(job.Input);
        var frame = MediaFrameSource.ReadStill(image);
        try
        {
            var sink = new ImageSink(stage);
            string? fallback = null;
            using var renderer = new D3D12PreviewRenderer(0,target,message =>
            {
                if (message.Contains("unavailable",StringComparison.OrdinalIgnoreCase) ||
                    message.Contains("fallback",StringComparison.OrdinalIgnoreCase)) fallback = message;
            },adapterId:job.Settings.GraphicsAdapter);
            void Check()
            {
                token.ThrowIfCancellationRequested();
                if (play is { IsSet:false }) { report(new("Paused")); play.Wait(token); }
            }
            Check();
            report(new($"Rendering PNG   /   {target.Width} x {target.Height}",.25));
            renderer.Output = sink;
            renderer.Render(frame,image.Width,image.Height,image.Width*4,false,target,job.Settings);
            if (fallback != null) throw new IOException(fallback);
            renderer.DrainOutput();
            if (!sink.Saved) throw new IOException(sink.Error ?? "No image returned by the renderer.");
            Check();
            File.Move(stage,final);
            report(new("Complete",1,final));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
            try { File.Delete(stage); }
            catch (IOException) { }
        }
    }

    public static void Export(ExportRequest job, Action<ExportProgress> report, CancellationToken token, ManualResetEventSlim? play = null)
    {
        token.ThrowIfCancellationRequested();
        bool still = MediaSettings.IsImage(job.Input);
        report(new(still ? "Reading image" : "Reading video"));
        var info = Inspect(job.Input, token);
        var settings = job.Settings;
        settings.Output.ProcessingMaxHeight = 0;
        settings.VSyncEnabled = false;
        settings.MotionMultiplier = 1;
        var options = settings.Recording.Copy();
        double start = Math.Max(0,job.Start), end = job.End > 0 ? Math.Min(info.Seconds,job.End) : info.Seconds;
        if (!still && (end - start < .05 || !double.IsFinite(end - start))) throw new InvalidDataException("Choose a valid trim range.");
        double seconds = end - start;
        double rate = job.OriginalRate && info.Rate is >= 1 and <= 240 ? info.Rate : options.FrameRate;
        int h = job.Height is 720 or 1080 or 1440 or 2160 ? job.Height : info.Height;
        int w = (int)Math.Round(info.Width * (double)h / info.Height);
        if (w > 8192 || h > 8192 || w*h > 35400000 || w < (still ? 1 : 16)) throw new NotSupportedException("Select a smaller output size.");
        Size target = still ? new(w,h) : new(w & ~1, h & ~1);
        if (settings.Scaling.Filter == ScalingFilter.Dlss45) settings.Scaling.DlssOutputResolution = DlssOutputResolution.PreviewWindow;
        if (settings.Scaling.Filter == ScalingFilter.Fsr41) settings.Scaling.FsrOutputResolution = DlssOutputResolution.PreviewWindow;
        if (settings.Scaling.Filter == ScalingFilter.XeSS) settings.Scaling.XeOutputResolution = DlssOutputResolution.PreviewWindow;
        string folder = Directory.CreateDirectory(options.OutputFolder()).FullName;
        string stem = Path.GetFileNameWithoutExtension(job.Input);
        string label = stem[..Math.Min(80,stem.Length)] + " - MirrorDeck";
        if (still)
        {
            ExportImage(job,target,folder,label,report,token,play);
            return;
        }
        string final = MovieTools.Name(folder,label,options.Extension());
        string stage = Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".partial" + options.Extension());
        var seek = new[] { "-ss",Number(start),"-t",Number(seconds),"-protocol_whitelist","file","-format_whitelist",Formats,"-i",job.Input };
        string filters = $"fps={Number(rate)}";
        if (info.Hdr)
            filters += ",zscale=t=linear:npl=203,format=gbrpf32le,zscale=p=bt709,tonemap=tonemap=mobius:desat=2,zscale=t=bt709:m=bt709:r=tv";
        string? fallback = null;
        using var renderer = new D3D12PreviewRenderer(0,target,message =>
        {
            if (message.Contains("unavailable",StringComparison.OrdinalIgnoreCase) || message.Contains("fallback",StringComparison.OrdinalIgnoreCase))
                fallback = message;
        },adapterId: settings.GraphicsAdapter);
        report(new("Starting encoder"));
        string codec = MovieTools.ChooseEncoder(options,renderer.AdapterName,target.Width,target.Height,token).GetAwaiter().GetResult();
        string detail = $"{target.Width} x {target.Height}   /   {MovieTools.Label(codec)}" + (info.Hdr ? "   /   HDR to SDR" : "");
        var args = new List<string> { "-f","rawvideo","-pixel_format","bgra","-video_size",$"{target.Width}x{target.Height}",
            "-framerate", Number(rate), "-i","pipe:0" };
        int[] Choose(bool sound, int[]? selected)
        {
            var available = info.Tracks.Where(t => t.Sound == sound).Select(t=>t.Index).ToArray();
            if (selected == null) return available;
            if (selected.Except(available).Any()) throw new InvalidDataException("A selected track is missing. Check the source file.");
            return available.Intersect(selected).ToArray();
        }
        int[] sounds = job.Sound switch
        {
            ExportSound.None => [],
            ExportSound.First => Choose(true,null).Take(1).ToArray(),
            ExportSound.Selected when job.AudioTracks is not { Length: > 0 } => throw new InvalidDataException("Choose an audio track or select None."),
            ExportSound.Selected => Choose(true,job.AudioTracks),
            _ => Choose(true,null)
        };
        int[] texts = job.Subtitles ? Choose(false,job.SubtitleTracks) : [];
        bool audio = sounds.Length != 0, captions = texts.Length != 0;
        bool sidecar = job.Subtitles && job.IncludeSidecar && job.Sidecar != null;
        if (sidecar && (!File.Exists(job.Sidecar) ||
            Path.GetExtension(job.Sidecar)!.ToLowerInvariant() is not (".srt" or ".vtt" or ".ass" or ".ssa")))
            throw new InvalidDataException("Check the external subtitle file or deselect that track.");
        if (audio || captions) args.AddRange(seek);
        if (sidecar) args.AddRange(["-ss", Number(start), "-t", Number(seconds), "-protocol_whitelist", "file",
            "-format_whitelist","srt,webvtt,ass","-i",job.Sidecar!]);
        args.AddRange(["-map","0:v:0"]);
        foreach (int track in sounds) args.AddRange(["-map","1:" + track]);
        if (audio) args.AddRange(["-c:a","aac","-b:a","192k"]);
        foreach (int track in texts) args.AddRange(["-map","1:" + track]);
        if (sidecar) args.AddRange(["-map", audio || captions ? "2:s:0" : "1:s:0"]);
        if (sidecar || captions) args.AddRange(["-c:s", options.Container == MovieContainer.Mkv ? "srt" : "mov_text"]);
        args.AddRange(MovieTools.EncoderArgs(codec, options.BitRate, (int)Math.Round(rate*2)));
        if (options.Container == MovieContainer.Mp4) args.AddRange(["-movflags","+faststart"]);
        args.AddRange(["-t", Number(seconds),stage]);
        try
        {
            using var writer = new MovieWriter(args.ToArray(),false,token);
            var sink = new ExportSink(writer);
            renderer.Output = sink;
            using var decoder = MovieTools.Start([..seek, "-map","0:V:0","-vf",filters,"-pix_fmt","bgra","-f","rawvideo","pipe:1"],output:true);
            using var registration = token.Register(() => MovieTools.Kill(decoder));
            try
            {
                var errors = decoder.StandardError.ReadToEndAsync();
                var frame = new byte[checked(info.Width * info.Height * 4)];
                long last = 0;
                while (decoder.StandardOutput.BaseStream.ReadAtLeast(frame,frame.Length,false) is int length && length > 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (play is { IsSet: false })
                    {
                        report(new("Paused", Math.Clamp(sink.Frames / (seconds * rate),0,.99)));
                        play.Wait(token);
                        last = 0;
                    }
                    if (length != frame.Length) throw new InvalidDataException("Decoder returned an incomplete video frame.");
                    renderer.Render(frame,info.Width,info.Height,info.Width*4,false,target,settings);
                    if (sink.Error != null || fallback != null) throw new IOException(sink.Error ?? fallback);
                    if (Environment.TickCount64 - last > 250)
                    {
                        report(new(detail, Math.Clamp(sink.Frames / (seconds * rate),0,.99)));
                        last = Environment.TickCount64;
                    }
                }
                token.ThrowIfCancellationRequested();
                if (!decoder.WaitForExit(10000) || decoder.ExitCode != 0)
                    throw new IOException(decoder.HasExited ? MovieTools.Error(errors.Result,"Cannot decode this file.") : "Decoder timeout.");
                renderer.DrainOutput();
                if (sink.Error != null || sink.Frames == 0) throw new IOException(sink.Error ?? "The decoder returned no frames.");
                report(new("Finishing file", .99));
                writer.Finish();
                token.ThrowIfCancellationRequested();
                File.Move(stage, final);
                report(new(job.Subtitles && info.UnsupportedCaptions > 0 ? $"Complete   /   {info.UnsupportedCaptions} non-text subtitles skipped" : "Complete", 1, final));
            }
            finally { MovieTools.Kill(decoder); }
        }
        finally
        {
            try { if (File.Exists(stage)) File.Delete(stage); }
            catch (IOException) { }
        }
    }
}
