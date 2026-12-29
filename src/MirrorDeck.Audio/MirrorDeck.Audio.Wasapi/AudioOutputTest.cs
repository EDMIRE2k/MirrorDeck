using System;
using System.Threading.Tasks;
using MirrorDeck.Core.Models;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MirrorDeck.Audio.Wasapi;

public static class AudioOutputTest
{
    public static Task PlayAsync(AudioDeviceInfo? output) => Task.Run(async () =>
    {
        using var devices = new MMDeviceEnumerator();
        using var endpoint = output == null || output.Id == AudioDeviceInfo.DefaultOutputId
            ? devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : devices.GetDevice(output.Id);
        using var player = new WasapiOut(endpoint, AudioClientShareMode.Shared, true, 30);
        player.Init(new TestTone(endpoint.AudioClient.MixFormat.SampleRate, endpoint.AudioClient.MixFormat.Channels));
        player.Play();
        await Task.Delay(500).ConfigureAwait(false);
        player.Stop();
    });

    private sealed class TestTone(int rate, int channels) : ISampleProvider
    {
        private int _sample;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
        public int Read(float[] buffer, int offset, int count)
        {
            int length = Math.Min(count, Math.Max(0, rate * channels / 3 - _sample));
            for (int i = 0; i < length; i++, _sample++)
            {
                double time = (_sample / channels) / (double)rate;
                double envelope = Math.Min(1, time * 100) * Math.Min(1, Math.Max(0, 1.0 / 3 - time) * 100);
                buffer[offset + i] = (float)(.08 * envelope * Math.Sin(time * 440 * Math.PI * 2));
            }
            return length;
        }
    }
}
