using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace MirrorDeck.PreviewHost;

internal sealed class MovieWriter : IDisposable
{
    private readonly NamedPipeServerStream? _pipe;
    private readonly Channel<byte[]>? _samples;
    private readonly Process _encoder;
    private readonly Task<string> _errors;
    private readonly Task? _audioWorker;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenRegistration _abort;
    private bool _complete;

    public MovieWriter(string[] args, bool sound, CancellationToken abort)
    {
        string name = "MirrorDeck.Audio." + Guid.NewGuid().ToString("N");
        if (sound)
        {
            _pipe = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 0, 256 * 1024);
            _samples = Channel.CreateBounded<byte[]>(180);
            args = Array.ConvertAll(args, a => a == "{PCM}" ? @"\\.\pipe\" + name : a);
        }
        try
        {
            _encoder = MovieTools.Start(args, input: true);
            _errors = _encoder.StandardError.ReadToEndAsync();
            _abort = abort.Register(() => MovieTools.Kill(_encoder));
            if (sound) _audioWorker = WriteAudioAsync();
        }
        catch { _pipe?.Dispose(); throw; }
    }

    private async Task WriteAudioAsync()
    {
        try
        {
            await _pipe!.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
            await foreach (byte[] pcm in _samples!.Reader.ReadAllAsync(_stop.Token))
                await _pipe.WriteAsync(pcm, _stop.Token).ConfigureAwait(false);
        }
        finally { _pipe?.Dispose(); }
    }

    public void Write(ReadOnlySpan<byte> pixels, short[]? audio = null)
    {
        try
        {
            if (audio != null && !_samples!.Writer.TryWrite(MemoryMarshal.AsBytes(audio.AsSpan()).ToArray()))
                throw new IOException("The audio encoder could not keep up.");
            if (_audioWorker is { IsFaulted: true }) _audioWorker.GetAwaiter().GetResult();
            _encoder.StandardInput.BaseStream.Write(pixels);
        }
        catch (IOException) when (_encoder.WaitForExit(150))
        {
            throw new IOException(MovieTools.Error(_errors.GetAwaiter().GetResult()));
        }
    }

    public void Finish()
    {
        _samples?.Writer.TryComplete();
        _encoder.StandardInput.Close();
        if (!_encoder.WaitForExit(12000)) throw new TimeoutException("The encoder did not finish in time.");
        if (_encoder.ExitCode != 0) throw new IOException(MovieTools.Error(_errors.GetAwaiter().GetResult()));
        _audioWorker?.GetAwaiter().GetResult();
        _complete = true;
    }

    public void Dispose()
    {
        _abort.Dispose();
        _stop.Cancel();
        _samples?.Writer.TryComplete();
        if (!_complete) MovieTools.Kill(_encoder);
        _pipe?.Dispose();
        _encoder.Dispose();
        _stop.Dispose();
    }
}
