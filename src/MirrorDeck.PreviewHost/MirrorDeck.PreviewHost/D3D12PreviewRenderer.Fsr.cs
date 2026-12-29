using System;
using System.Drawing;
using MirrorDeck.Core.Models;
using MirrorDeck.Rendering;
using Vortice.Direct3D12;

namespace MirrorDeck.PreviewHost;

internal sealed partial class D3D12PreviewRenderer
{
    private nint _fsrContext;
    private ID3D12Resource? _fsrOutput;
    private (int W, int H, int Ow, int Oh) _fsrSize;
    private bool _fsrFailed, _intel;
    private (int W,int H,int Ow,int Oh) _failedSize;
    private bool SupportsTemporal(ScalingFilter filter) => filter switch
    {
        ScalingFilter.XeSS => _gpu.SupportsXeSS,
        ScalingFilter.Fsr41 => _gpu.SupportsFsr41,
        _ => false
    };

    private void ReleaseFsr()
    {
        _fsrOutput?.Dispose();
        _fsrOutput = null;
        Fsr41Api.Destroy(_fsrContext);
        _fsrContext = 0;
    }

    private bool PrepareFsr(int width, int height, Size target, PreviewRenderSettings settings, bool hdr, ref ShaderConstants constants)
    {
        bool intel=settings.Scaling.Filter==ScalingFilter.XeSS;
        string provider=intel ? "XeSS-SR" : "FSR 4.1.2";
        bool selected = !settings.DisableProcessing && settings.Scaling.Filter is ScalingFilter.Fsr41 or ScalingFilter.XeSS;
        bool requested = selected && !hdr && SupportsTemporal(settings.Scaling.Filter) && !ReShadeBootstrapper.LocalProxyLoaded;
        if (!requested)
        {
            if (_fsrContext != 0 && !hdr && (settings.Bypassed & PictureStages.Scale) != 0)
                Fsr41Api.InvalidateHistory(_fsrContext);
            else if (_fsrContext != 0) { WaitForGpu(); ReleaseFsr(); }
            if (selected)
            {
                constants.Filter = (float)ScalingFilter.FsrEasu;
                _dlssStatus = hdr ? $" / {provider} bypassed (HDR preservation)" : $" / {provider} unavailable; spatial fallback";
            }
            return false;
        }
        var resolution = intel ? settings.Scaling.XeOutputResolution : settings.Scaling.FsrOutputResolution;
        var monitor = resolution == DlssOutputResolution.CurrentMonitor
            ? System.Windows.Forms.Screen.FromHandle(_referenceWindow).Bounds.Size : target;
        var (ow, oh) = DlssOutputSizing.Resolve(resolution, width, height,
            (int)Math.Round(constants.ViewportWidth), (int)Math.Round(constants.ViewportHeight), monitor.Width, monitor.Height);
        if (_fsrFailed && _failedSize == (width,height,ow,oh))
        {
            constants.Filter=(float)ScalingFilter.FsrEasu;
            _dlssStatus=$" / {provider} failed; spatial fallback";
            return false;
        }
        _fsrFailed=false;
        if (ow < width || oh < height)
        {
            if (_fsrContext != 0) { WaitForGpu(); ReleaseFsr(); }
            constants.Filter = (float)ScalingFilter.Bilinear;
            _dlssStatus = $" / {provider} bypassed (downscaling)";
            return false;
        }
        try
        {
            if (_fsrContext == 0 || _intel!=intel || _fsrSize != (width,height,ow,oh))
            {
                WaitForGpu();
                ReleaseFsr();
                _fsrContext = Fsr41Api.Create(_device.NativePointer,width,height,ow,oh,intel);
                _intel=intel;
                _fsrSize = (width,height,ow,oh);
                _log($"{provider} initialized: {width}x{height} -> {ow}x{oh}. Experimental estimated capture motion, flat depth, no fabricated jitter.");
            }
            constants.SourceWidth = ow; constants.SourceHeight = oh; constants.BottomUp = 0;
            constants.Filter = (float)ScalingFilter.Bilinear;
            constants.Sharpness = intel ? (float)Math.Clamp(settings.Scaling.XeSharpness,0,1) : 0;
            _dlssStatus = $" / {provider} capture beta {width}x{height} -> {ow}x{oh}";
            return true;
        }
        catch (Exception ex)
        {
            _fsrFailed = true;
            _failedSize=(width,height,ow,oh);
            constants.Filter = (float)ScalingFilter.FsrEasu;
            _dlssStatus = $" / {provider} failed; spatial fallback";
            _log(provider+" initialization failed; keeping spatial rendering: " + ex.Message);
            return false;
        }
    }
}
