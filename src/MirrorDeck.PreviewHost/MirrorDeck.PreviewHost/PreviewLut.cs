using System;
using System.Threading;
using System.Threading.Tasks;
using MirrorDeck.Core.Models;
using MirrorDeck.Settings.Persistence;

namespace MirrorDeck.PreviewHost;

internal sealed class PreviewLut(Action? redraw = null) : IDisposable
{
    private string? _name;
    private Task<(CubeLut? Table, string? Error)>? _pending;
    private CancellationTokenSource? _cancel;
    public int Size { get; private set; }
    public bool Missing { get; private set; }

    public CubeLut? LoadIfChanged(PreviewRenderSettings settings, Action<string> log)
    {
        string? name = settings.DisableProcessing || settings.Color.Bypass || settings.Color.LutMix <= 0
            ? null : settings.Color.Lut;
        if (!string.Equals(name,_name,StringComparison.Ordinal))
        {
            Cancel();
            _name = name;
            Missing = false;
            Size = 0;
            if (string.IsNullOrWhiteSpace(name)) return null;
            if (redraw == null)
            {
                // Offline jobs must start with the requested look, not an
                // intermediate ungraded frame or an unnoticed fallback.
                var table = Read(name);
                Size = table.Size;
                return table;
            }
            BeginLoad(name, redraw);
        }
        if (_pending is not { IsCompletedSuccessfully: true }) return null;
        var parsed = _pending.Result;
        _pending = null;
        _cancel?.Dispose();
        _cancel = null;
        if (parsed.Table == null)
        {
            Missing = true;
            log("LUT unavailable; keeping the base grade: " + parsed.Error);
        }
        Size = parsed.Table?.Size ?? 0;
        return parsed.Table;
    }

    private static CubeLut Read(string name, CancellationToken token = default) =>
        CubeLut.Read(CubeLut.StoragePath(MirrorDeckStorage.GetStorageDirectory(), name), token);

    private void BeginLoad(string name, Action notify)
    {
        _cancel = new();
        var token = _cancel.Token;
        _pending = Task.Run<(CubeLut?, string?)>(() =>
        {
            try { return (Read(name, token), null); }
            catch (Exception ex) { return (null, ex.Message); }
        }, token);
        _ = _pending.ContinueWith(completed =>
        {
            if (!token.IsCancellationRequested && completed == Volatile.Read(ref _pending)) notify();
        }, TaskScheduler.Default);
    }

    private void Cancel()
    {
        _cancel?.Cancel();
        _cancel?.Dispose();
        _cancel = null;
        _pending = null;
    }

    public void Dispose() => Cancel();
}
