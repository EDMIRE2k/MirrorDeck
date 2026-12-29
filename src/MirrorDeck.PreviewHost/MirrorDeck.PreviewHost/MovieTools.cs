using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MirrorDeck.Core.Models;

namespace MirrorDeck.PreviewHost;

internal static class MovieTools
{
    public static string Root => Path.Combine(AppContext.BaseDirectory, "MediaTools");
    public static bool Available { get; } = File.Exists(Path.Combine(Root, "ffmpeg.exe"));
    public static Process Start(IEnumerable<string> args, bool input = false, bool output = false,
        string? workingFolder = null, bool probe = false)
    {
        var executable = Path.Combine(Root, probe ? "ffprobe.exe" : "ffmpeg.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("Media tools are missing. Repair MirrorDeck from the portable ZIP.");
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingFolder ?? Root, CreateNoWindow = true,
            UseShellExecute = false, RedirectStandardInput = input,
            RedirectStandardOutput = output, RedirectStandardError = true
        };
        info.ArgumentList.Add("-hide_banner");
        info.ArgumentList.Add("-loglevel");
        info.ArgumentList.Add("error");
        if (!probe) { info.ArgumentList.Add("-nostdin"); info.ArgumentList.Add("-n"); }
        foreach (string arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new IOException("Cannot start the local media encoder.");
    }

    public static void Kill(Process? process)
    {
        try
        {
            if (process == null) return;
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(3000);
        }
        catch (InvalidOperationException) { }
    }

    public static string Error(string errors, string fallback = "The media encoder stopped unexpectedly.")
    {
        string message = errors.Split(new[] {'\r', '\n'}, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault() ?? fallback;
        return message.Length > 240 ? message[..240] : message;
    }

    public static async Task<string> RunAsync(string[] args, CancellationToken cancellationToken,
        string? workingFolder = null, bool probe = false)
    {
        using var process = Start(args, output: true, workingFolder: workingFolder, probe: probe);
        using var registration = cancellationToken.Register(() => Kill(process));
        var errors = process.StandardError.ReadToEndAsync();
        var result = process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (process.ExitCode != 0) throw new IOException(Error(await errors.ConfigureAwait(false)));
        return await result.ConfigureAwait(false);
    }

    public static string Label(string encoder) => encoder switch
    {
        "h264_nvenc" => "NVIDIA NVENC", "h264_amf" => "AMD AMF", "h264_qsv" => "Intel Quick Sync",
        _ => "Windows H.264"
    };

    public static async Task<string> ChooseEncoder(RecordingSettings settings, string adapter, int width, int height, CancellationToken token)
    {
        var selected = settings.Encoder;
        if (selected == MovieEncoder.Automatic)
        {
            if (adapter.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) selected = MovieEncoder.Nvidia;
            else if (adapter.Contains("Intel", StringComparison.OrdinalIgnoreCase)) selected = MovieEncoder.Intel;
            else if (adapter.Contains("Radeon", StringComparison.OrdinalIgnoreCase)) selected = MovieEncoder.Radeon;
        }
        string codec = selected switch
        {
            MovieEncoder.Nvidia => "h264_nvenc", MovieEncoder.Radeon => "h264_amf",
            MovieEncoder.Intel => "h264_qsv", _ => "h264_mf"
        };
        try
        {
            await Check(codec).ConfigureAwait(false);
        }
        catch (IOException) when (settings.Encoder == MovieEncoder.Automatic && codec != "h264_mf")
        {
            codec = "h264_mf";
            await Check(codec).ConfigureAwait(false);
        }
        return codec;

        async Task Check(string name)
        {
            using var guard = CancellationTokenSource.CreateLinkedTokenSource(token);
            guard.CancelAfter(8000);
            await RunAsync(["-f", "lavfi", "-i", $"color=s={width & ~1}x{height & ~1}:r={settings.FrameRate}",
                "-frames:v", "1", "-pix_fmt", "nv12", "-c:v", name, "-bf", "0", "-g", settings.FrameRate.ToString(), "-f", "null", "-"], guard.Token).ConfigureAwait(false);
        }
    }

    public static string[] EncoderArgs(string codec, int mbps, int gop)
    {
        var args = new List<string>
        {
            "-vf", "crop=trunc(iw/2)*2:trunc(ih/2)*2,scale=out_color_matrix=bt709:out_range=tv,format=nv12",
            "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709",
            "-c:v", codec, "-b:v", $"{mbps}M", "-g", Math.Max(gop, 1).ToString(), "-bf", "0"
        };
        if (codec == "h264_nvenc") args.AddRange(["-preset", "p4", "-tune", "ll"]);
        return args.ToArray();
    }

    public static string Name(string folder, string label, string extension) =>
        Path.Combine(folder, $"{label} {DateTime.Now:yyyy-MM-dd HH-mm-ss-fff} {Guid.NewGuid().ToString("N")[..5]}{extension}");
}
