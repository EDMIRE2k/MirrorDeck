using System;
using System.Threading;
using System.Threading.Tasks;
using MirrorDeck.Core.Models;

namespace MirrorDeck.Core.Services;

public interface IAudioPassthroughSession : IAsyncDisposable
{
	bool IsRunning { get; }
    RecordingAudio? RecordingTap { set { } }
    AudioSessionStatus Status => new(IsRunning, false, 0, IsRunning ? "Audio running" : "Audio stopped");

	Task StartAsync(AudioDeviceInfo inputDevice, AudioDeviceInfo? outputDevice, AudioSettings settings, CancellationToken cancellationToken = default(CancellationToken));

	Task StopAsync(CancellationToken cancellationToken = default(CancellationToken));

	void UpdateSettings(AudioSettings settings);
}
