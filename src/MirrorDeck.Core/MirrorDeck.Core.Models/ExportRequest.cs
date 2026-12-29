using System;

namespace MirrorDeck.Core.Models;

public enum ExportSound { All, First, None, Selected }

public sealed record ExportTrack(int Index, string Name, bool Sound);
public sealed record ExportInfo(int Width, int Height, double Seconds, double Rate,
    bool Hdr, ExportTrack[] Tracks, int UnsupportedCaptions);

public sealed record ExportRequest(string Input, PreviewRenderSettings Settings, int Height = 0,
    double Start = 0, double End = 0, ExportSound Sound = ExportSound.All,
    bool Subtitles = true, string? Sidecar = null, bool OriginalRate = true,
    int[]? AudioTracks = null, int[]? SubtitleTracks = null, bool IncludeSidecar = true);

public sealed record ExportProgress(string Message, double Fraction = 0, string? Output = null, bool Failed = false);
