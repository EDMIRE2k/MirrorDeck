using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MirrorDeck.Core.Models;
using MirrorDeck.Core.Services;
using NAudio.CoreAudioApi;
using DirectShowLib;

namespace MirrorDeck.Audio.Wasapi;

public sealed class WasapiAudioDeviceEnumerator : IAudioDeviceEnumerator
{
	public Task<IReadOnlyList<AudioDeviceInfo>> GetInputDevicesAsync(CancellationToken cancellationToken = default(CancellationToken))
	{
        return Task.Run<IReadOnlyList<AudioDeviceInfo>>(() =>
        {
            var inputs = Enumerate(DataFlow.Capture, AudioDeviceDirection.Input, cancellationToken).ToList();
            DsDevice[] devices;
            try { devices = DsDevice.GetDevicesOfCat(FilterCategory.AudioInputDevice); }
            catch (System.Runtime.InteropServices.COMException) { return inputs; }
            try
            {
                foreach (var device in devices)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    inputs.Add(new AudioDeviceInfo(AudioDeviceInfo.DirectShowPrefix + device.DevicePath, device.Name, AudioDeviceDirection.Input));
                }
            }
            finally { foreach (var device in devices) device.Dispose(); }
            return inputs;
        }, cancellationToken);
	}

	public Task<IReadOnlyList<AudioDeviceInfo>> GetOutputDevicesAsync(CancellationToken cancellationToken = default(CancellationToken))
	{
        return Task.Run<IReadOnlyList<AudioDeviceInfo>>(() => new[] { new AudioDeviceInfo(AudioDeviceInfo.DefaultOutputId, "Windows default output", AudioDeviceDirection.Output) }
            .Concat(Enumerate(DataFlow.Render, AudioDeviceDirection.Output, cancellationToken)).ToArray(), cancellationToken);
	}

	private static IReadOnlyList<AudioDeviceInfo> Enumerate(DataFlow dataFlow, AudioDeviceDirection direction, CancellationToken cancellationToken)
	{
		using MMDeviceEnumerator mMDeviceEnumerator = new MMDeviceEnumerator();
        string? defaultId = null;
        try { using var endpoint = mMDeviceEnumerator.GetDefaultAudioEndpoint(dataFlow, Role.Multimedia); defaultId = endpoint.ID; }
        catch (System.Runtime.InteropServices.COMException) { }
		return mMDeviceEnumerator.EnumerateAudioEndPoints(dataFlow, DeviceState.Active).Select((MMDevice device) =>
		{
            using var owned = device;
			cancellationToken.ThrowIfCancellationRequested();
			return new AudioDeviceInfo(device.ID, device.FriendlyName, direction);
		}).OrderBy(device => device.Id == defaultId ? 0 : 1).ThenBy((AudioDeviceInfo device) => device.Name, StringComparer.CurrentCultureIgnoreCase)
			.ToArray();
	}
}
