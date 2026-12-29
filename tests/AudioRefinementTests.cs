using MirrorDeck.Audio.Wasapi;
using MirrorDeck.Core.Models;
using MirrorDeck.Core.Services;
using NAudio.Wave;

internal static class AudioRefinementTests
{
    public static void Run(Action<bool, string> check)
    {
        var mic = new AudioDeviceInfo("mic", "Microphone (NVIDIA Broadcast)", AudioDeviceDirection.Input);
        var card = new AudioDeviceInfo("card", "AVerMedia Live Gamer 4K", AudioDeviceDirection.Input);
        var legacy = new AudioDeviceInfo(AudioDeviceInfo.DirectShowPrefix + "card", card.Name, AudioDeviceDirection.Input);
        var video = new VideoDeviceInfo("card-video", card.Name);
        check(AudioSourceSelection.Choose(new[] { mic }, null, video) == null, "fresh setup never chooses an unrelated microphone");
        check(AudioSourceSelection.Choose(new[] { mic, card }, null, video) == card, "capture-card audio is matched by source identity words");
        check(AudioSourceSelection.Choose(new[] { mic, legacy }, null, video) == legacy, "DirectShow-only capture audio is selectable automatically");
        check(AudioSourceSelection.Choose(new[] { legacy, card }, null, video) == card, "duplicate backend routes prefer WASAPI");
        check(AudioSourceSelection.Choose(new[] { mic, card }, "mic", video) == mic, "saved microphone choice is respected");
        check(AudioSourceSelection.Choose(new[] { mic }, "missing", video) == null, "missing saved input never silently selects another device");
        check(AudioSourceSelection.Choose(new[] { card, card with { Id = "second", Name = "AVerMedia Live Gamer 4K 2" } }, null, video) == null, "ambiguous cards require explicit selection");
        var usb = new VideoDeviceInfo("usb", "Guermok USB3 Video");
        var digital = new AudioDeviceInfo("digital", "Digital Audio Interface (USB Audio)", AudioDeviceDirection.Input);
        check(AudioSourceSelection.Choose(new[] { mic, digital }, null, usb) == digital, "single generic USB game-audio route is matched");
        check(AudioSourceSelection.Choose(new[] { mic with { Name = "Microphone (USB Audio)" } }, null, usb) == null, "USB microphone is not mistaken for capture-card audio");
        check(AudioSourceSelection.Choose(new[] { digital }, null, new VideoDeviceInfo("mirrordeck:window:123", "Game")) == null, "window capture does not automatically capture a microphone");
        foreach (int channels in new[] { 1, 2, 4, 6, 8 })
        {
            var source = new Samples(channels, Enumerable.Repeat(.25f, channels * 100).ToArray());
            var mixer = new AudioChannelMixer(source, 2);
            var output = new float[200];
            check(mixer.Read(output, 0, output.Length) == 200 && output.All(v => Math.Abs(v - .25f) < .001), $"{channels}-channel audio maps to stereo with consistent level");
            check(mixer.Read(output, 0, output.Length) == 0, "audio mixer preserves end-of-stream");
        }
        var surround = new AudioChannelMixer(new Samples(6, new float[] { 0, 0, 1, 0, 0, 0 }), 2);
        var stereo = new float[2]; surround.Read(stereo, 0, 2);
        check(stereo[0] > .3 && stereo[0] == stereo[1], "surround center-channel dialogue survives stereo downmix");
        var wide = new AudioChannelMixer(new Samples(2, new float[] { .2f, .3f }), 8);
        var eight = new float[8]; wide.Read(eight, 0, 8);
        check(eight[0] == .2f && eight[1] == .3f && eight.Skip(2).All(v => v == 0), "stereo routes to a multichannel output without inventing surround content");
        CheckFailureCleanup(check).GetAwaiter().GetResult();
        var callbackType = typeof(WasapiAudioPassthroughSession).Assembly.GetType("MirrorDeck.Audio.Wasapi.DirectShowAudioCapture")!;
        object callback = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(callbackType);
        nint pointer = System.Runtime.InteropServices.Marshal.GetComInterfaceForObject(callback, typeof(DirectShowLib.ISampleGrabberCB));
        try { check(pointer != 0, "DirectShow audio callback exposes the native sample-grabber COM interface"); }
        finally { System.Runtime.InteropServices.Marshal.Release(pointer); }
    }
    private static async Task CheckFailureCleanup(Action<bool, string> check)
    {
        await using var session = new WasapiAudioPassthroughSession(new Logger());
        foreach (string id in new[] { "missing-endpoint-for-test", AudioDeviceInfo.DirectShowPrefix + "missing-for-test" })
        {
            try { await session.StartAsync(new AudioDeviceInfo(id, "Missing test input", AudioDeviceDirection.Input), null, new()); }
            catch (Exception) { }
            check(!session.IsRunning && !session.Status.Receiving && session.Status.Peak == 0, "failed audio start leaves no active route or stale meter");
            await session.StopAsync();
            check(session.Status.Detail == "Audio stopped", "audio route can stop cleanly after initialization failure");
        }
    }
    private sealed class Samples(int channels, float[] values) : ISampleProvider
    {
        private int _offset;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, channels);
        public int Read(float[] buffer, int offset, int count)
        {
            int n = Math.Min(count, values.Length - _offset);
            Array.Copy(values, _offset, buffer, offset, n); _offset += n; return n;
        }
    }
    private sealed class Logger : IAppLogger
    {
        public string LogPath => "test.log";
        public event EventHandler<AppLogEntryEventArgs>? MessageLogged { add { } remove { } }
        public void Info(string message) { }
        public void Error(string message, Exception? exception = null) { }
    }
}
