using System;
using System.Linq;
using System.Collections.Generic;
using MirrorDeck.Core.Models;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace MirrorDeck.Rendering;

public sealed record PreviewGpuInfo(string Name, bool SupportsDlss, bool SupportsFsr41 = false, bool SupportsXeSS = false, string Id = "");
public sealed record GraphicsOption(string Id,string Name);

public static class PreviewGpu
{
    // Use the same DXGI high-performance order and physical identifiers in
    // both processes. The Windows LUID alone is not stable between restarts.
    private static IEnumerable<(string Key, IDXGIAdapter1 Device)> Hardware(IDXGIFactory4 factory)
    {
        using var preferred = factory.QueryInterfaceOrNull<IDXGIFactory6>();
        var seen = new Dictionary<string,int>();
        for (uint i = 0; ; i++)
        {
            IDXGIAdapter1 device;
            var result = preferred != null
                ? preferred.EnumAdapterByGpuPreference(i, GpuPreference.HighPerformance, out device)
                : factory.EnumAdapters1(i, out device);
            if (result.Failure) yield break;
            using (device)
            {
                var d = device.Description1;
                if ((d.Flags & AdapterFlags.Software) != 0) continue;
                string model = $"{d.VendorId:X4}:{d.DeviceId:X4}:{d.SubsystemId:X8}";
                int occurrence = seen.GetValueOrDefault(model);
                seen[model] = occurrence + 1;
                yield return ($"{model}:{occurrence}",device);
            }
        }
    }

    private static PreviewGpuInfo Describe(ID3D12Device2 device, IDXGIAdapter1 adapter, string key, bool probe)
    {
        var description = adapter.Description1;
        return new(description.Description, IsRtx(description.VendorId, description.Description),
            description.VendorId == 0x1002 && (!probe || Fsr41Api.IsSupported(device.NativePointer)),
            !probe || Fsr41Api.IsSupported(device.NativePointer,true),key);
    }

    public static ID3D12Device2 CreateDevice(IDXGIFactory4 factory, out PreviewGpuInfo info, bool probeRuntimes = true, string? adapterId = null)
    {
        foreach (var (key,adapter) in Hardware(factory))
        {
            if (!string.IsNullOrEmpty(adapterId) && key != adapterId) continue;
            if (D3D12.D3D12CreateDevice<ID3D12Device2>(adapter,FeatureLevel.Level_11_0,out var device).Failure || device == null) continue;
            info = Describe(device,adapter,key,probeRuntimes);
            return device;
        }
        if (!string.IsNullOrEmpty(adapterId)) return CreateDevice(factory,out info,probeRuntimes);
        throw new InvalidOperationException("No hardware Direct3D 12 device is available.");
    }

    public static PreviewGpuInfo[] DetectAll()
    {
        var found = new List<PreviewGpuInfo>();
        try
        {
            using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory4>(false);
            foreach (var (key,adapter) in Hardware(factory))
            {
                if (D3D12.D3D12CreateDevice<ID3D12Device2>(adapter,FeatureLevel.Level_11_0,out var device).Failure || device == null) continue;
                using (device) found.Add(Describe(device,adapter,key,true));
            }
        }
        catch (Exception) { }
        return found.Count == 0 ? [new("Unavailable",false)] : found.ToArray();
    }

    public static PreviewGpuInfo Detect() => DetectAll()[0];

    public static bool IsRtx(uint vendorId, string name) => vendorId == 0x10de &&
        name.Split(new[] { ' ', '-', '_' }, StringSplitOptions.RemoveEmptyEntries)
            .Any(token => token.Equals("RTX", StringComparison.OrdinalIgnoreCase));

    public static bool IsDlss(ScalingFilter filter) => filter is ScalingFilter.Dlss45 or ScalingFilter.Dlss5;
    public static ScalingFilter[] Filters(bool supportsDlss, bool supportsFsr41 = false, bool supportsXeSS = false) =>
        Enum.GetValues<ScalingFilter>().Where(filter=>Validate(filter,supportsDlss,supportsFsr41,supportsXeSS)==filter).ToArray();
    public static ScalingFilter Validate(ScalingFilter filter, bool supportsDlss, bool supportsFsr41 = false, bool supportsXeSS = false) =>
        !Enum.IsDefined(filter) || (IsDlss(filter) && !supportsDlss) || (filter == ScalingFilter.Fsr41 && !supportsFsr41) ||
        (filter == ScalingFilter.XeSS && !supportsXeSS) ? ScalingFilter.FsrEasu : filter;
}
