using System.Text.Json;
using MirrorDeck.Core.Models;
using MirrorDeck.PreviewHost;

internal static class ExportTests
{
    internal static void Run(string[] args, Action<bool,string> check)
    {
        var folder = Directory.CreateDirectory(Path.GetFullPath("artifacts/export-test-" + Guid.NewGuid().ToString("N"))).FullName;
        var file = Path.GetFullPath(args[Array.IndexOf(args,"--export") + 1]);
        var captions = Path.Combine(folder,"sub.srt");
        File.WriteAllText(captions,"1\n00:00:01,200 --> 00:00:01,800\nHello\n\n");
        var render = PreviewRenderSettings.From(new MirrorDeckSettings());
        render.Color.Saturation = 0;
        render.Recording.Folder = folder;
        if (args.Contains("--mkv")) render.Recording.Container = MovieContainer.Mkv;
        if (args.Contains("--dlss")) render.Scaling.Filter = ScalingFilter.Dlss45;
        if (args.Contains("--nr")) render.Scaling.Filter = ScalingFilter.Dlss5;
        var job = new ExportRequest(file,render,720,1,2,Sidecar:captions);
        string? result = null;
        MovieExport.Export(job,status => { Console.WriteLine(status); result=status.Output; },default);
        check(result!=null && File.Exists(result),"encoder writes new movie");
        string json=MovieTools.RunAsync(["-show_streams","-count_frames","-of","json",result!],default,probe:true).Result;
        using var doc=JsonDocument.Parse(json);
        var streams=doc.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        check(streams.Length==3 && streams[1].GetProperty("codec_name").GetString()=="aac" && streams[2].GetProperty("codec_type").GetString()=="subtitle","audio and subtitle streams muxed");
        check(streams[0].GetProperty("width").GetInt32()==1280 && streams[0].GetProperty("height").GetInt32()==720,"offscreen render target is exactly 720p");
        check(streams[0].GetProperty("nb_read_frames").GetString()=="60","trim has exactly 60 frames");
        string png=Path.Combine(folder,"export.png");
        MovieTools.RunAsync(["-i",result!,"-frames:v","1",png],default).Wait();
        using var image=new Bitmap(png);
        var c=image.GetPixel(90,120);
        check(Math.Abs(c.R-c.G)<6 && Math.Abs(c.R-c.B)<6 && c.R>4,"saved clip has processed pixels");
        using var abort = new CancellationTokenSource();
        try
        {
            MovieExport.Export(job with { End = 4 },p=>{if(p.Fraction>0)abort.Cancel();},abort.Token);
            check(false,"canceled export must stop");
        }
        catch(Exception) when (abort.IsCancellationRequested) { }
        check(Directory.GetFiles(folder).Length==3,"cancel leaves no partial outputs");
        if (args.Contains("--tracks"))
        {
            string source = Path.Combine(folder,"Multi track.mkv");
            MovieTools.RunAsync(["-i",file,"-i",captions,"-map","0:v:0","-map","0:a:0","-map","0:a:0",
                "-map","1:0","-map","1:0","-metadata:s:a:0","language=eng","-metadata:s:a:1","language=jpn",
                "-metadata:s:s:0","language=fra","-metadata:s:s:1","language=deu","-c","copy",source],default).Wait();
            var info=MovieExport.Inspect(source,default);
            check(info.Tracks.Length==4 && info.Tracks[1].Name.Contains("jpn"),"source inspector returns track language and IDs");
            var chosen = job with { Input=source, Sidecar=null, Sound=ExportSound.Selected,
                AudioTracks=[info.Tracks[1].Index],SubtitleTracks=[info.Tracks[3].Index] };
            MovieExport.Export(chosen,p=>result=p.Output,default);
            var dst = MovieExport.Inspect(result!,default);
            check(dst.Tracks.Length==2 && dst.Tracks[0].Name.Contains("jpn") && dst.Tracks[1].Name.Contains("deu"),
                "selected audio and subtitle tracks only, with language metadata");
            try
            {
                MovieExport.Export(chosen with { AudioTracks=[77] },p=>{},default);
                check(false,"cannot select missing track");
            }
            catch(InvalidDataException ex) { check(ex.Message.Contains("missing"),"missing track fails explicitly"); }
        }
        string inputImage = Path.Combine(folder,"Odd portrait.png");
        using (var portrait = new Bitmap(197,331))
        {
            using var graphics = Graphics.FromImage(portrait);
            graphics.Clear(Color.OrangeRed);
            graphics.FillRectangle(Brushes.Blue,0,251,197,80);
            portrait.Save(inputImage,System.Drawing.Imaging.ImageFormat.Png);
        }
        var originalBytes=File.ReadAllBytes(inputImage);
        var dimensions=MovieExport.Inspect(inputImage,default);
        check(dimensions.Width==197 && dimensions.Height==331 && dimensions.Tracks.Length==0,
            "image metadata is available without a video decoder");
        var stillSettings=PreviewRenderSettings.From(new());
        stillSettings.Recording.Folder=folder;
        stillSettings.Color.Saturation=0;
        stillSettings.Scaling.Sharpness=0;
        var still = new ExportRequest(inputImage,stillSettings);
        MovieExport.Export(still,p=>result=p.Output,default);
        using(var first=new Bitmap(result!))
        {
            var top=first.GetPixel(60,50);
            var bottom=first.GetPixel(60,310);
            check(first.Width==197 && first.Height==331 && top.R==top.B && top.R>95 && bottom.R<45,
                "PNG keeps odd dimensions, orientation and exact graded pixels");
        }
        var keep=result;
        MovieExport.Export(still with {Height=720},p=>result=p.Output,default);
        using(var resized=new Bitmap(result!))
            check(resized.Width==429 && resized.Height==720 && result!=keep && File.Exists(keep),
                "portrait resize preserves aspect and keeps the previous file");
        using var cancelPng = new CancellationTokenSource();
        int files=Directory.GetFiles(folder).Length;
        try
        {
            MovieExport.Export(still,p=>{ if (p.Fraction>0) cancelPng.Cancel(); }, cancelPng.Token);
            check(false,"still cancel should not complete");
        }
        catch (OperationCanceledException) { }
        check(files==Directory.GetFiles(folder).Length && originalBytes.SequenceEqual(File.ReadAllBytes(inputImage)),
            "image cancellation removes staging files and leaves original bytes intact");
    }
}
