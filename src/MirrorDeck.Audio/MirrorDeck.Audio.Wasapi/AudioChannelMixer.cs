using System;
using NAudio.Wave;

namespace MirrorDeck.Audio.Wasapi;

public sealed class AudioChannelMixer : ISampleProvider
{
    private readonly ISampleProvider _source;
    private float[] _input = Array.Empty<float>();
    public WaveFormat WaveFormat { get; }
    public AudioChannelMixer(ISampleProvider source, int channels)
    {
        if (channels < 1 || channels > 32 || source.WaveFormat.Channels < 1 || source.WaveFormat.Channels > 32)
            throw new ArgumentOutOfRangeException(nameof(channels));
        _source = source;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, channels);
    }
    public int Read(float[] buffer, int offset, int count)
    {
        int incoming = _source.WaveFormat.Channels, outgoing = WaveFormat.Channels;
        if (incoming == outgoing) return _source.Read(buffer, offset, count);
        int needed = count / outgoing * incoming;
        if (_input.Length < needed) _input = new float[needed];
        int frames = _source.Read(_input, 0, needed) / incoming;
        Array.Clear(buffer, offset, frames * outgoing);
        for (int frame = 0; frame < frames; frame++)
        {
            int s = frame * incoming, d = offset + frame * outgoing;
            float left = _input[s], right = incoming == 1 ? left : _input[s + 1];
            if (incoming > 2 && outgoing <= 2)
            {
                // Standard Windows surround order: L/R, center, LFE, surrounds.
                // Fold dialogue and surround content with headroom; omit LFE.
                float weight = 1;
                if (incoming != 4)
                {
                    weight += .7071f;
                    left += _input[s + 2] * .7071f; right += _input[s + 2] * .7071f;
                }
                int surrounds = incoming == 4 ? 2 : incoming == 5 ? 3 : 4;
                for (int c = surrounds; c < incoming; c++)
                {
                    if ((c - surrounds) % 2 == 0) { left += _input[s + c] * .5f; weight += .5f; }
                    else right += _input[s + c] * .5f;
                }
                left /= weight; right /= weight;
            }
            if (outgoing == 1) buffer[d] = (left + right) * .5f;
            else
            {
                buffer[d] = left; buffer[d + 1] = right;
                if (incoming > 2 && outgoing > 2)
                    Array.Copy(_input, s + 2, buffer, d + 2, Math.Min(incoming, outgoing) - 2);
            }
        }
        return frames * outgoing;
    }
}
