using System;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using MirrorDeck.Core.Models;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace MirrorDeck.PreviewHost;

internal sealed partial class D3D12PreviewRenderer
{
    private Format _surfaceFormat = Format.B8G8R8A8_UNorm;
    private Format _sourceFormat = Format.B8G8R8A8_UNorm;
    private ID3D12PipelineState? _hdrPipeline;
    private bool _hdrDisplay;
    private long _nextHdrProbe;
    private string _hdrStatus = "";
    private D3D12PreviewRenderer? _hdrGuide, _hdrEffects;
    private ID3D12PipelineState? _guidePipeline, _reconstruct;
    private PreviewRenderSettings? _hdrSnapshot, _effectPass;
    private bool _hdrEffectsFailed, _neuralMask;
    public bool ApplyingHdrEffects => _hdrGuide!=null && !_hdrEffectsFailed;

    private void ConfigureHdr(bool enabled, PreviewRenderSettings settings)
    {
        var desired = enabled ? Format.R16G16B16A16_Float : Format.B8G8R8A8_UNorm;
        if (_surfaceFormat != desired)
        {
            if (enabled && _hdrPipeline == null)
            {
                _hdrPipeline = CreatePipelineState("HdrPreview","PSMain",desired);
            }
            _surfaceFormat = desired;
            var size = new System.Drawing.Size(_targetWidth, _targetHeight);
            _targetWidth = 0;
            Resize(size);
            var space = (ColorSpaceType)(enabled ? 1 : 0); // linear scRGB / gamma-encoded SDR
            if (((int)_swapChain.CheckColorSpaceSupport(space) & 1) == 0)
                throw new NotSupportedException("The display pipeline does not support the requested HDR color space.");
            _swapChain.SetColorSpace1(space);
            _nextHdrProbe = 0;
        }
        if (!enabled) { _hdrStatus = ""; return; }
        if (Stopwatch.GetTimestamp() >= _nextHdrProbe)
        {
            _nextHdrProbe = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
            try
            {
                using var output = _swapChain.GetContainingOutput();
                using var advanced = output.QueryInterfaceOrNull<IDXGIOutput6>();
                _hdrDisplay = advanced != null && (int)advanced.Description1.ColorSpace == 12;
            }
            catch { _hdrDisplay = false; }
        }
        _hdrStatus = _hdrDisplay && !settings.Output.HdrToneMapToSdr
            ? " / HDR scRGB 16-bit" : " / HDR to SDR tone mapping";
        if (_hdrEffectsFailed) _hdrStatus += " / HDR effects unavailable";
    }

    private void ReleaseHdrEffects()
    {
        _hdrEffects?.Dispose();
        _hdrGuide?.Dispose();
        _guidePipeline?.Dispose();
        _reconstruct?.Dispose();
        _hdrGuide = _hdrEffects = null;
        _guidePipeline = _reconstruct = null;
        _hdrSnapshot = _effectPass = null;
    }

    // The first pass keeps the raw FP16/P010 upload alive for the final
    // reconstruction. Only the working copy enters the SDR effect chain.
    private void DrawGuide(byte[] frame,int stride,Format format,Size size,ShaderConstants c,ID3D12PipelineState pipeline,ID3D12Resource? direct)
    {
        Resize(size);
        int rows = format==Format.R16_UNorm ? size.Height*3/2 : size.Height;
        if (direct==null) EnsureSourceTexture(size.Width,rows,format);
        else if (_sourceTexture!=null) TrimUploads();
        var allocator = _commandAllocators[_backBufferIndex];
        allocator.Reset();
        _commandList.Reset(allocator,pipeline);
        if (direct==null) UploadInput(frame,stride,rows);
        else _commandList.ResourceBarrierTransition(direct,ResourceStates.Common,ResourceStates.PixelShaderResource);
        for (int i=0;i<ViewsPerFrame;i++) BindSource(direct ?? _sourceTexture!,format,i);
        DrawToTarget(c);
        if (direct!=null) _commandList.ResourceBarrierTransition(direct,ResourceStates.PixelShaderResource,ResourceStates.Common);
        SubmitTarget(false);
    }

    private bool RenderHdrEffects(byte[] frame,int stride,CapturePixelFormat format,PreviewRenderSettings settings,ShaderConstants c)
    {
        if (_hdrEffectsFailed) return false;
        Size input = new((int)c.SourceWidth,(int)c.SourceHeight);
        Size size = new(Math.Clamp((int)Math.Round(c.ViewportWidth),1,8192),Math.Clamp((int)Math.Round(c.ViewportHeight),1,8192));
        try
        {
            if (_hdrGuide==null)
            {
                WaitForGpu();
                ReleaseLayers();
                ReleaseDlss();
                ReleaseFsr();
                _guidePipeline = CreatePipelineState("HdrPreview","WorkingCopy");
                _reconstruct = CreatePipelineState("HdrPreview","Reconstruct",Format.R16G16B16A16_Float);
                _hdrGuide = new(0,input,_log,this);
                _hdrEffects = new(0,size,_log,this);
                _log("HDR effects active: display-range processing with linear scRGB reconstruction.");
            }
            bool chain = settings.Chain.Enabled && settings.Chain.Layers.Count!=0;
            if (_hdrSnapshot!=settings)
            {
                _neuralMask = chain && _gpu.SupportsDlss && settings.Picture.ProtectNeuralLayersOnly &&
                    settings.Picture.Protection!=ProtectionRegion.Off &&
                    settings.Chain.Layers.Any(n=>n.Enabled && n.Kind==EffectKind.Neural);
                _effectPass = settings.HdrWorkingCopy(_neuralMask);
                _hdrSnapshot = settings;
            }
            var pass = _effectPass!;
            var work = _hdrEffects!;
            var sourceFormat = format==CapturePixelFormat.P010Hdr10 ? Format.R16_UNorm : Format.R16G16B16A16_Float;
            _hdrGuide.DrawGuide(frame,stride,sourceFormat,input,c,_guidePipeline!,_externalInput);
            var guide = _hdrGuide._renderTargets[_hdrGuide.PresentedBuffer];
            if (!chain && work._layers!=null) { work.WaitForGpu(); work.ReleaseLayers(); }
            bool layered = chain && work.RenderChain(Array.Empty<byte>(),input.Width,input.Height,0,false,size,pass,guide);
            if (!layered)
                work.RenderCore(Array.Empty<byte>(),input.Width,input.Height,0,false,size,pass,CapturePixelFormat.Bgra8,guide);
            var processed = work._renderTargets[work.PresentedBuffer];
            var allocator = _commandAllocators[_backBufferIndex];
            allocator.Reset();
            _commandList.Reset(allocator,_reconstruct);
            var raw = _externalInput ?? _hdrGuide._sourceTexture!;
            if (_externalInput!=null) _commandList.ResourceBarrierTransition(raw,ResourceStates.Common,ResourceStates.PixelShaderResource);
            BindSource(raw,sourceFormat,0);
            BindSource(guide,Format.B8G8R8A8_UNorm,1);
            BindSource(processed,Format.B8G8R8A8_UNorm,2);
            _commandList.ResourceBarrierTransition(guide,ResourceStates.Common,ResourceStates.PixelShaderResource);
            _commandList.ResourceBarrierTransition(processed,ResourceStates.Common,ResourceStates.PixelShaderResource);
            c.Picture = PictureConstants.Create(settings,false,0);
            if (_neuralMask && layered) c.Picture.Grade.W=0;
            DrawToTarget(c, reconstruct:true);
            _commandList.ResourceBarrierTransition(guide,ResourceStates.PixelShaderResource,ResourceStates.Common);
            _commandList.ResourceBarrierTransition(processed,ResourceStates.PixelShaderResource,ResourceStates.Common);
            _commandList.ResourceBarrierTransition(raw,ResourceStates.PixelShaderResource,
                _externalInput!=null ? ResourceStates.Common : ResourceStates.CopyDest);
            SubmitTarget(settings.VSyncEnabled);
            _dlssStatus = " / HDR effects" + work._dlssStatus + (work._lut.Missing ? " / LUT bypassed" : "");
            return true;
        }
        catch (Exception ex)
        {
            _log("HDR effects unavailable; restoring unprocessed HDR. "+ex.Message);
            WaitForGpu();
            ReleaseHdrEffects();
            _hdrEffectsFailed=true;
            _hdrStatus+=" / HDR effects unavailable";
            return false;
        }
    }
}
