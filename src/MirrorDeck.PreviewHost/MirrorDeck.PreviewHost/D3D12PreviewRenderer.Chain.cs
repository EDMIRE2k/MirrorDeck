using System;
using System.Collections.Generic;
using System.Linq;
using MirrorDeck.Core.Models;
using MirrorDeck.Rendering;
using Vortice.Direct3D12;
using Size = System.Drawing.Size;

namespace MirrorDeck.PreviewHost;

internal sealed partial class D3D12PreviewRenderer
{
    private readonly bool _shared;
    private sealed record Stage(Guid Id, EffectKind Kind, D3D12PreviewRenderer Renderer, PreviewRenderSettings Settings);
    private List<Stage>? _layers;
    private PreviewRenderSettings? _chainSnapshot, _finish;
    private string _chainLabel = "";
    private int _inputW, _inputH;

    private void ReleaseLayers()
    {
        if (_layers != null)
            foreach (var stage in _layers) stage.Renderer.Dispose();
        _layers = null;
        _chainSnapshot = null;
        _finish = null;
    }

    private void ConfigureLayers(PreviewRenderSettings settings, Size source)
    {
        if (_chainSnapshot == settings) return;
        var enabled = settings.Chain.Layers.Where(n => n.Enabled && (n.Kind != EffectKind.Neural || _gpu.SupportsDlss))
            .Take(EffectChain.MaxLayers).ToArray();
        bool changed = _layers == null || !_layers.Select(n=>n.Id).SequenceEqual(enabled.Select(n=>n.Id));
        if (changed)
        {
            WaitForGpu();
            if (_layers != null)
            {
                foreach (var old in _layers)
                    if (!enabled.Any(n => n.Id == old.Id)) old.Renderer.Dispose();
            }
        }
        var plan = new List<Stage>();
        bool neuralMask = settings.Picture.ProtectNeuralLayersOnly && settings.Picture.Protection != ProtectionRegion.Off &&
            enabled.Any(n => n.Kind == EffectKind.Neural);
        try
        {
            foreach (var layer in enabled)
            {
                var pass = layer.Build();
                if (neuralMask && layer.Kind == EffectKind.Neural)
                {
                    var mask = settings.Picture;
                    pass.Picture = new()
                    {
                        Protection = mask.Protection, Left = mask.Left, Top = mask.Top,
                        Width = mask.Width, Height = mask.Height, Feather = mask.Feather
                    };
                }
                pass.Scaling.Filter = PreviewGpu.Validate(pass.Scaling.Filter,_gpu.SupportsDlss,_gpu.SupportsFsr41,_gpu.SupportsXeSS);
                // Keep layer IDs, GPU contexts and downstream resolution stable
                // while comparing a group with its neutral equivalent.
                var group = layer.Kind switch
                {
                    EffectKind.Scale => PictureStages.Scale,
                    EffectKind.Neural => PictureStages.Neural,
                    EffectKind.Clean => PictureStages.Cleanup,
                    _ => PictureStages.Color
                };
                if ((settings.Bypassed & group) != 0)
                {
                    pass = pass.WithStageBypass(group);
                    if (group == PictureStages.Scale) pass.Scaling.Sharpness = 0;
                }
                var gpu = _layers?.FirstOrDefault(n=>n.Id == layer.Id)?.Renderer
                    ?? new D3D12PreviewRenderer(0, source, _log, this);
                plan.Add(new(layer.Id,layer.Kind,gpu,pass));
            }
        }
        catch
        {
            foreach (var pass in plan) pass.Renderer.Dispose();
            throw;
        }
        _layers = plan;
        _chainLabel = $" / Chain: {plan.Count} active";
        _finish = new()
        {
            Window = settings.Window, Output = settings.Output, Picture = settings.Picture.Copy(), VSyncEnabled = settings.VSyncEnabled,
            Color = new() { Bypass = true },
            Scaling = new() { Sharpness = 0, BlackBars = settings.Scaling.BlackBars, IntegerScaling = settings.Scaling.IntegerScaling }
        };
        if (neuralMask) _finish.Picture.Protection = ProtectionRegion.Off;
        _chainSnapshot = settings;
    }

    private bool RenderChain(byte[] frame,int width,int height,int stride,bool flipped,Size target,PreviewRenderSettings settings,
        ID3D12Resource? input=null)
    {
        if (_chainSnapshot == settings && _layers == null) return false;
        try
        {
            ConfigureLayers(settings,new Size(width,height));
            var finish = _finish!;
            var (tw,th) = OutputSettings.GetProcessingSize(target.Width,target.Height,settings.Output.ProcessingMaxHeight);
            var sized = DlssOutputSizing.Resolve(DlssOutputResolution.CurrentMonitor,width,height,tw,th,tw,th);
            int w=width, h=height;
            ID3D12Resource? previous = input;
            string? warning = null;
            foreach (var stage in _layers!)
            {
                var size = stage.Kind == EffectKind.Scale ? new Size(sized.Width,sized.Height) : new Size(w,h);
                var gpu = stage.Renderer;
                gpu.RenderCore(frame,w,h,stride,previous == null && flipped,size,stage.Settings,CapturePixelFormat.Bgra8,previous);
                previous = gpu._renderTargets[1u - gpu._backBufferIndex];
                w = size.Width;
                h = size.Height;
                if (gpu._dlssFailed || gpu._fsrFailed || gpu._loading != null || gpu._dlssStatus.Contains("bypass",StringComparison.OrdinalIgnoreCase))
                    warning = gpu._dlssStatus;
                if (gpu._lut.Missing) warning = " / LUT bypassed (missing or invalid)";
            }
            // The final composite keeps an independent binding to the original
            // capture at its own dimensions, even when SR changed the layer size.
            _inputW = width; _inputH = height;
            if (previous == null)
            {
                finish.DisableProcessing = true;
                RenderCore(frame,width,height,stride,flipped,target,finish,CapturePixelFormat.Bgra8);
            }
            else RenderCore(frame,w,h,stride,false,target,finish,CapturePixelFormat.Bgra8,previous,flipped);
            _dlssStatus = warning == null ? _chainLabel : _chainLabel + warning;
            return true;
        }
        catch (Exception ex)
        {
            _log("Chain unavailable; using the normal image profile. " + ex.Message);
            WaitForGpu();
            ReleaseLayers();
            _chainSnapshot = settings;
            return false;
        }
    }
}
