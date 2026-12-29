using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using MirrorDeck.Core.Models;

namespace MirrorDeck.App.Services;

// A saved queue is an explicit, local project, not an auto-executed job.
// Never import output paths, GPU identities or application settings.
public static class ExportQueueFile
{
    private const int MaxBytes=16*1024*1024;
    private const string Schema="MirrorDeck.Queue/1";
    private static readonly JsonSerializerOptions Options=new()
    {
        MaxDepth=16, IgnoreReadOnlyProperties=true,
        UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow
    };

    private sealed record FileData(string Format,ExportRequest[] Jobs);

    private static ExportRequest Project(ExportRequest job,string folder,string gpu)
    {
        static void Require(bool valid)
        {
            if (!valid) throw new InvalidDataException("Invalid or unsupported export job.");
        }
        static bool Tracks(int[]? tracks) => tracks==null || (tracks.Length<=256 && tracks.All(i=>i>=0) &&
            tracks.Distinct().Count()==tracks.Length);
        if (job?.Settings is not { Output: { } output, Recording: { } movie } s ||
            string.IsNullOrWhiteSpace(job.Input)) throw new InvalidDataException("Incomplete export job.");
        if (!MediaQueue.SupportedLocalFile(job.Input) || !MediaQueue.FixedFile(job.Input,true) ||
            job.Sidecar != null && !MediaQueue.Caption(job.Sidecar,true))
            throw new InvalidDataException($"Missing or unsupported local file or subtitle: {Path.GetFileName(job.Input)}");
        Require(job.Height is 0 or 720 or 1080 or 1440 or 2160 && double.IsFinite(job.Start) && job.Start>=0 &&
            double.IsFinite(job.End) && (job.End==0 || job.End>job.Start) && Enum.IsDefined(job.Sound) &&
            Tracks(job.AudioTracks) && Tracks(job.SubtitleTracks) &&
            (job.Sound!=ExportSound.Selected || job.AudioTracks is { Length:>0 }));
        Require(Enum.IsDefined(movie.Encoder) && Enum.IsDefined(movie.Container) && movie.FrameRate is 30 or 60 &&
            movie.BitRate is >=4 and <=120 && Enum.IsDefined(output.AspectMode));
        var look=new PictureLook(s.Scaling,s.Enhancement,s.Color,s.Picture,s.Chain);
        LookFile.Validate(look,allowComparison:true);
        foreach(var color in look.Colors())
            if (!string.IsNullOrEmpty(color.Lut)) _=CubeLut.StoragePath(".",color.Lut);
        var safe=new PreviewRenderSettings
        {
            Scaling=s.Scaling, Color=s.Color, Picture=s.Picture, Enhancement=s.Enhancement, Chain=s.Chain.ForRendering(),
            DisableProcessing=s.DisableProcessing, GraphicsAdapter=gpu,
            Output=new() { PreserveAspectRatio=output.PreserveAspectRatio, AspectMode=output.AspectMode },
            Recording=new() { Encoder=movie.Encoder, Container=movie.Container, FrameRate=movie.FrameRate,
                BitRate=movie.BitRate, Folder=folder }
        };
        return job with { Settings=safe };
    }

    public static void Save(string file,ExportRequest[] jobs)
    {
        if (jobs.Length is <1 or >100) throw new InvalidDataException("Save between 1 and 100 unfinished jobs.");
        var data=new FileData(Schema,jobs.Select(j=>Project(j,"","")).ToArray());
        byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(data,Options);
        if (bytes.Length>MaxBytes) throw new InvalidDataException("This queue is too large.");
        string stage=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!,Guid.NewGuid().ToString("N")+".tmp");
        try
        {
            using (var stream=new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                stream.Write(bytes);
            File.Move(stage,file,true);
        }
        finally { if (File.Exists(stage)) File.Delete(stage); }
    }

    public static ExportRequest[] Load(string file,string folder,string gpu)
    {
        using var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);
        if (stream.Length is <1 or >MaxBytes) throw new InvalidDataException("Invalid export queue size.");
        var data=JsonSerializer.Deserialize<FileData>(stream,Options);
        if (data is not { Format:Schema, Jobs.Length: >0 and <=100 }) throw new InvalidDataException("Not a MirrorDeck export queue.");
        return data.Jobs.Select(j=>Project(j,folder,gpu)).ToArray();
    }
}
