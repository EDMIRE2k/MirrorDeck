using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace MirrorDeck.Core.Models;

public static class AudioSourceSelection
{
    public static AudioDeviceInfo? Choose(IEnumerable<AudioDeviceInfo> devices, string? savedId, VideoDeviceInfo? video)
    {
        var inputs = devices.ToArray();
        if (!string.IsNullOrWhiteSpace(savedId))
            return inputs.FirstOrDefault(d => string.Equals(d.Id, savedId, StringComparison.OrdinalIgnoreCase));
        if (video == null || DesktopCaptureSourceIds.GetSourceType(video.Id) != CaptureSourceType.VideoDevices) return null;
        var words = Regex.Matches(video.Name.ToLowerInvariant(), "[a-z0-9]+")
            .Select(m => m.Value).Where(w => w.Length >= 3 && w is not ("usb" or "video" or "device" or "capture" or "audio" or "digital" or "interface")).ToArray();
        var matching = inputs.Where(d => words.Any(w => Regex.IsMatch(d.Name, @"\b" + Regex.Escape(w) + @"\b", RegexOptions.IgnoreCase))).ToArray();
        if (matching.Length == 1) return matching[0];
        // Prefer the lower-overhead WASAPI route only when both names describe
        // the same source. Ambiguity never falls back to a microphone.
        if (matching.Length == 2 && matching[0].Name.Equals(matching[1].Name, StringComparison.OrdinalIgnoreCase))
            return matching.FirstOrDefault(d => !d.IsDirectShow) ?? matching[0];
        if (matching.Length != 0) return null;
        var generic = inputs.Where(d => (d.Name.Contains("Digital Audio Interface", StringComparison.OrdinalIgnoreCase)
            || d.Name.Contains("USB Audio", StringComparison.OrdinalIgnoreCase)) && !Regex.IsMatch(d.Name, @"\b(mic|microphone)\b", RegexOptions.IgnoreCase)).ToArray();
        if (!video.Name.Contains("USB", StringComparison.OrdinalIgnoreCase)) return null;
        if (generic.Length == 1) return generic[0];
        return generic.Length == 2 && generic[0].Name.Equals(generic[1].Name, StringComparison.OrdinalIgnoreCase)
            ? generic.FirstOrDefault(d => !d.IsDirectShow) : null;
    }
}
