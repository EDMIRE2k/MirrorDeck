using System;
using System.Diagnostics;
using System.Drawing;
using MirrorDeck.Core.Models;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace MirrorDeck.PreviewHost;

internal sealed partial class D3D12PreviewRenderer
{
    private bool _processFullPicture;
    private D3D12PreviewRenderer? _processed, _motionMap;
    private ID3D12PipelineState? _estimate, _interpolate;
    private string _smoothingStatus = "";
    private bool _motionFailed;
    private PreviewRenderSettings? _lastMotionSettings;
    private long _lastSource;
    private Size _motionInput;
    private int[]? _probes;
    private readonly record struct MotionConstants(float PixelX, float PixelY, float Time, float SearchScale);
    public string MotionStatus => _smoothingStatus;
    public bool Smoothing => _processed != null;

    private void ReleaseMotion()
    {
        _motionMap?.Dispose();
        _processed?.Dispose();
        _estimate?.Dispose();
        _interpolate?.Dispose();
        _motionMap = _processed = null;
        _estimate = _interpolate = null;
        _lastMotionSettings = null;
        _lastSource = 0;
        _smoothingStatus = "";
    }

    public void StopMotion()
    {
        if (_processed != null) { WaitForGpu(); ReleaseMotion(); }
        _motionFailed = false;
        _smoothingStatus = "";
    }

    private bool HasMotion(CapturedFrame source, bool skipStatic)
    {
        const int columns = 32, rows = 18;
        _probes ??= new int[columns * rows];
        Span<int> distribution = stackalloc int[48];
        distribution.Clear();
        int total = 0, bigChanges = 0, maximum = 0;
        for (int y = 0; y < rows; ++y)
        {
            int row = ((2*y+1)*source.Height/(rows*2)) * source.Stride;
            for (int x = 0; x < columns; ++x)
            {
                int offset = row + ((2*x+1)*source.Width/(columns*2)) * 4;
                var bytes = source.Pixels;
                int color = bytes[offset] | bytes[offset+1] << 8 | bytes[offset+2] << 16;
                int index = y*columns+x;
                int old = _probes[index];
                _probes[index] = color;
                for (int channel = 0; channel < 3; channel++)
                {
                    int shift = channel*8+4;
                    distribution[16*channel+((color>>shift)&15)]++;
                    distribution[16*channel+((old>>shift)&15)]--;
                }
                int distance = (Math.Abs((color&255)-(old&255)) +
                    Math.Abs(((color>>8)&255)-((old>>8)&255))*2 + Math.Abs((color>>16)-(old>>16))) / 4;
                maximum = Math.Max(distance,maximum);
                total += distance;
                if (distance > 45) bigChanges++;
            }
        }
        int shiftCount = 0;
        foreach (var value in distribution) shiftCount += Math.Abs(value);
        bool cut = (total > columns*rows*42 || bigChanges > columns*rows*.55) &&
            shiftCount > columns*rows*6*.30;
        return (!skipStatic || maximum > 1) && !cut;
    }

    // The processing stage alternates two textures on the presentation queue.
    // The previous one stays valid until this pair has been fully submitted.
    // Zero requests the original direct rendering path, one presents a real frame only.
    public int PrepareMotion(CapturedFrame source, Size target, PreviewRenderSettings settings, int factor, bool reset)
    {
        if (factor < 2 || source.PixelFormat != CapturePixelFormat.Bgra8 || settings.Picture.View != ComparisonView.Enhanced)
        {
            StopMotion();
            return 0;
        }
        if (_motionFailed) return 0;
        try
        {
            if (_processed == null)
            {
                WaitForGpu();
                ReleaseLayers();
                ReleaseDlss();
                ReleaseFsr();
                ConfigureHdr(false,settings);
                _estimate = CreatePipelineState("Motion","Estimate");
                _interpolate = CreatePipelineState("Motion","Interpolate");
                _processed = new D3D12PreviewRenderer(0,target,_log,this) { _processFullPicture = true };
            }
            var child = _processed;
            child.RenderCaptured(source,target,settings);
            Viewport = child.Viewport;
            bool sameSize = Width == child.Width && Height == child.Height &&
                _motionInput.Width == source.Width && _motionInput.Height == source.Height;
            _processingMaxHeight = 0;
            Resize(new Size(child.Width,child.Height));
            long delta = source.SourceTicks - _lastSource;
            bool valid = HasMotion(source,settings.SkipStaticFrames) && !reset && sameSize &&
                _lastMotionSettings == settings && delta > 0 && delta <= Stopwatch.Frequency/10;
            _lastMotionSettings = settings;
            _lastSource = source.SourceTicks;
            _motionInput = new(source.Width,source.Height);
            if (!valid) { _smoothingStatus = " / real frames"; return 1; }
            Size blocks = new((Width+7)/8,(Height+7)/8);
            _motionMap ??= new D3D12PreviewRenderer(0,blocks,_log,this);
            _motionMap.Resize(blocks);
            _motionMap.MotionPass(child,null,_estimate!,0,false);
            _smoothingStatus = " / motion " + factor + "x";
            return Math.Clamp(factor,2,4);
        }
        catch (Exception ex)
        {
            _log("Motion interpolation unavailable; returning to direct output. " + ex.Message);
            WaitForGpu();
            ReleaseMotion();
            _motionFailed = true;
            _smoothingStatus = " / motion unavailable";
            return 0;
        }
    }

    public void DrawMotion(float time, bool vsync)
    {
        var map = time < 1 && _motionMap != null ? _motionMap._renderTargets[1u-_motionMap._backBufferIndex] : null;
        MotionPass(_processed!,map,_interpolate!,time,vsync);
    }

    private void MotionPass(D3D12PreviewRenderer source, ID3D12Resource? map,
        ID3D12PipelineState pipeline, float time, bool vsync)
    {
        var prior = source._renderTargets[source._backBufferIndex];
        var current = source._renderTargets[1u-source._backBufferIndex];
        var allocator = _commandAllocators[_backBufferIndex];
        allocator.Reset();
        _commandList.Reset(allocator,pipeline);
        BindSource(prior,Format.B8G8R8A8_UNorm,0);
        BindSource(current,Format.B8G8R8A8_UNorm,1);
        BindSource(map ?? current,Format.B8G8R8A8_UNorm,2);
        void Transition(ResourceStates from, ResourceStates to)
        {
            _commandList.ResourceBarrierTransition(prior,from,to);
            _commandList.ResourceBarrierTransition(current,from,to);
            if (map != null) _commandList.ResourceBarrierTransition(map,from,to);
        }
        Transition(ResourceStates.Common,ResourceStates.PixelShaderResource);
        DrawToTarget(new MotionConstants(1f/source.Width,1f/source.Height,time,Math.Max(1,source.Height/1080f)));
        Transition(ResourceStates.PixelShaderResource,ResourceStates.Common);
        SubmitTarget(vsync);
    }
}
