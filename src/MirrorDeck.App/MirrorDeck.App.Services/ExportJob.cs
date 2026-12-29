using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using MirrorDeck.Core.Models;

namespace MirrorDeck.App.Services;

public sealed class ExportJob(ExportRequest request) : ObservableObject
{
    public ExportRequest Request { get; private set; } = request;
    public string Name => Path.GetFileName(Request.Input);
    public bool IsImage => MediaSettings.IsImage(Request.Input);
    public string Description => (Request.Height > 0 ? Request.Height + "p" : "Original size") + "   /   " +
        (IsImage ? "" : (Request.OriginalRate ? "Source fps" : Request.Settings.Recording.FrameRate + " fps") + "   /   ") +
        (Request.Settings.DisableProcessing ? "Original" : Request.Settings.Chain.Enabled ? "Chain" : Request.Settings.Scaling.Filter.ToString()) +
        "   /   " + (IsImage ? "PNG" : Request.Settings.Recording.Container.ToString().ToUpperInvariant()) +
        (Request.Start > 0 || Request.End > 0 ? $"   /   {Request.Start:0.###} to " + (Request.End > 0 ? $"{Request.End:0.###} s" : "end") : "");
    public ExportInfo? Source { get; private set; }
    private ExportProgress _progress = new("Queued");
    private StreamWriter? _commands;
    public bool Paused { get; private set; }
    public ExportProgress Progress { get => _progress; private set => SetProperty(ref _progress, value); }
    public void Reset() => Progress = new("Queued");
    public bool Pending => Progress.Message == "Queued";

    public void Edit(ExportRequest next)
    {
        Request = next;
        OnPropertyChanged(nameof(Description));
        Reset();
    }

    private static ProcessStartInfo StartInfo(string? executable, string command)
    {
        var info = new ProcessStartInfo(executable ?? Path.Combine(ExternalPreviewSession.PreviewHostDirectory,"MirrorDeck.PreviewHost.exe"))
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            CreateNoWindow = true, StandardInputEncoding = new System.Text.UTF8Encoding(false),
            StandardOutputEncoding = System.Text.Encoding.UTF8
        };
        info.WorkingDirectory = Path.GetDirectoryName(info.FileName)!;
        info.ArgumentList.Add(command);
        return info;
    }

    public async Task<ExportInfo> InspectAsync(CancellationToken token, string? executable = null)
    {
        if (Source != null) return Source;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(25000);
        using var child = Process.Start(StartInfo(executable,"--inspect")) ?? throw new IOException("Cannot inspect this file.");
        using var stop = limit.Token.Register(() =>
        {
            try { if (!child.HasExited) child.Kill(true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(Request.Input));
        child.StandardInput.Close();
        string? data = await child.StandardOutput.ReadLineAsync(limit.Token);
        await child.WaitForExitAsync(limit.Token);
        if (data == null) throw new IOException("No video information returned.");
        if (child.ExitCode != 0) throw new IOException(JsonSerializer.Deserialize<ExportProgress>(data)?.Message ?? "Cannot read tracks.");
        return Source = JsonSerializer.Deserialize<ExportInfo>(data) ?? throw new IOException("No video found.");
    }

    public void TogglePause()
    {
        if (_commands == null) return;
        _commands.WriteLine(Paused ? "resume" : "pause");
        _commands.Flush();
        Paused = !Paused;
    }

    public async Task RunAsync(CancellationToken token, string? executable = null)
    {
        token.ThrowIfCancellationRequested();
        var info = StartInfo(executable, "--export");
        Progress = new("Starting");
        using var child = Process.Start(info) ?? throw new IOException("The export process could not start.");
        try
        {
            try { child.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (System.ComponentModel.Win32Exception) { }
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(Request));
            await child.StandardInput.FlushAsync();
            _commands = child.StandardInput;
            using var cancel = token.Register(() => { try { child.StandardInput.Close(); } catch (Exception) { } });
            string? line;
            while ((line = await child.StandardOutput.ReadLineAsync(token)) != null)
            {
                var update = JsonSerializer.Deserialize<ExportProgress>(line);
                if (update != null) Progress = update;
            }
            await child.WaitForExitAsync(token);
            if (Progress.Output == null && !Progress.Failed)
                throw new IOException("The export process stopped. Check the input and encoder.");
        }
        catch (Exception ex)
        {
            if (Progress.Output == null) Progress = new(token.IsCancellationRequested ? "Canceled" : ex.Message, Failed: true);
        }
        finally
        {
            _commands = null;
            Paused = false;
            if (!child.HasExited)
            {
                try { child.StandardInput.Close(); } catch (IOException) { }
                using var grace = new CancellationTokenSource(7000);
                try { await child.WaitForExitAsync(grace.Token); }
                catch (OperationCanceledException)
                {
                    if (!child.HasExited) child.Kill(true);
                    await child.WaitForExitAsync();
                }
            }
        }
    }
    public void Fail(string error) => Progress = new(error, Failed:true);
}
