using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using MirrorDeck.Core.Models;

namespace MirrorDeck.PreviewHost;

// Created, polled and released on the recording thread. Never fall back to
// endpoint loopback: only the application the user approved may be captured.
internal sealed class ApplicationSound : IDisposable
{
    private nint _reader;

    public static int VerifyWindow(string device, string? identity)
    {
        if (identity != null && device.StartsWith(DesktopCaptureSourceIds.WindowPrefix, StringComparison.Ordinal) &&
            long.TryParse(device.AsSpan(DesktopCaptureSourceIds.WindowPrefix.Length), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long handle) &&
            GetWindowThreadProcessId((nint)handle, out int pid) != 0 && pid > 0)
        {
            using var process = Process.GetProcessById(pid);
            if (identity == $"{pid}-{process.StartTime.ToUniversalTime().Ticks}-{handle:X}") return pid;
        }
        throw new InvalidOperationException("Window changed. Select the source again before recording audio.");
    }

    public ApplicationSound(int process)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10,0,20348) || process <= 0)
            throw new NotSupportedException("Recording app audio requires Windows 11 or newer.");
        Check(MdApplicationAudioStart(process, out _reader));
    }

    public void Pull(short[] data) => Check(MdApplicationAudioRead(_reader, data, data.Length, 0));
    public void Reset(short[] data) => Check(MdApplicationAudioRead(_reader, data, data.Length, 1));

    public void Dispose()
    {
        if (_reader != 0) MdApplicationAudioStop(_reader);
        _reader = 0;
    }

    private static void Check(int hr)
    {
        if (hr < 0) throw new InvalidOperationException($"App audio unavailable (0x{hr:X8}). Check the source or turn off app audio.");
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowThreadProcessId(nint handle, out int process);
    [DllImport("MirrorDeck.AppAudio.dll", ExactSpelling=true)]
    private static extern int MdApplicationAudioStart(int process, out nint reader);
    [DllImport("MirrorDeck.AppAudio.dll", ExactSpelling=true)]
    private static extern int MdApplicationAudioRead(nint reader, [Out] short[] pcm, int samples, int reset);
    [DllImport("MirrorDeck.AppAudio.dll", ExactSpelling=true)]
    private static extern void MdApplicationAudioStop(nint reader);
}
