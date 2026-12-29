using System;
using System.IO;

namespace MirrorDeck.Core.Models;

public enum MovieEncoder { Automatic, Nvidia, Radeon, Intel, Windows }
public enum MovieContainer { Mp4, Mkv }
public enum RecorderState { Idle, Starting, Recording, Paused, Buffering, Saving }

public sealed class RecordingSettings
{
    public string Folder { get; set; } = "";
    public MovieEncoder Encoder { get; set; }
    public MovieContainer Container { get; set; }
    public int FrameRate { get; set; } = 60;
    public int BitRate { get; set; } = 24;
    public int ReplaySeconds { get; set; } = 30;
    public bool IncludeInput { get; set; }
    public bool IncludeApp { get; set; }
    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "MirrorDeck");
    public string OutputFolder() => Path.IsPathFullyQualified(Folder ?? "") ? Path.GetFullPath(Folder!) : DefaultFolder;
    public string Extension() => Container == MovieContainer.Mkv ? ".mkv" : ".mp4";

    public RecordingSettings Copy() => new()
    {
        Folder = Folder ?? "", Encoder = Encoder, Container = Container,
        FrameRate = FrameRate == 30 ? 30 : 60,
        BitRate = Math.Clamp(BitRate, 4, 120),
        ReplaySeconds = Math.Clamp(ReplaySeconds, 5, 300), IncludeInput = IncludeInput, IncludeApp = IncludeApp
    };
}

public sealed record RecordingStatus(RecorderState State = RecorderState.Idle, double Seconds = 0,
    int Dropped = 0, string Detail = "", string? LastFile = null, bool Audio = false, bool SavingReplay = false, bool AppAudio = false);
