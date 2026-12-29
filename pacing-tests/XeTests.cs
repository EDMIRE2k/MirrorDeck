using MirrorDeck.Core.Models;
using MirrorDeck.PreviewHost;
using MirrorDeck.Rendering;
using System.Diagnostics;

internal static class XeTests
{
    internal static void Run(Action<bool,string> check)
    {
        var info=PreviewGpu.Detect();
        check(info.SupportsXeSS,"Intel runtime created a context on " + info.Name);
        check(!PreviewGpu.Filters(false,false).Contains(ScalingFilter.XeSS),"no XeSS menu without confirmed support");
        check(!PreviewGpu.Filters(false,false,true).Any(PreviewGpu.IsDlss),"XeSS does not expose RTX-only options");
        using var window=new Form { ClientSize=new Size(1920,1080),ShowInTaskbar=false };
        check(!string.IsNullOrEmpty(info.Id),"DXGI hardware adapter has an explicit choice");
        using (var automatic = new D3D12PreviewRenderer(0,new Size(320,240),Console.WriteLine,adapterId:"unplugged"))
            check(automatic.AdapterName==info.Name,"missing adapter recovered on the default DX12 device");
        using var gpu=new D3D12PreviewRenderer(window.Handle,new Size(1920,1080),Console.WriteLine,adapterId:info.Id);
        check(gpu.AdapterName==info.Name,"preview honors the selected DXGI device");
        var settings=new PreviewRenderSettings();
        settings.Scaling.Sharpness=0;
        settings.Scaling.XeSharpness=0;
        var pixels=ScalingTests.Pattern(1920,1080);
        foreach (var size in new Size[]{new(2560,1440),new(3840,2160)})
        {
            settings.Scaling.Filter=ScalingFilter.Bilinear;
            gpu.Render(pixels,1920,1080,7680,false,size,settings);
            using var original=NativeDlssTests.ReadBack(gpu);
            settings.Scaling.Filter=ScalingFilter.XeSS;
            var timer=Stopwatch.StartNew();
            for(int frame=0;frame<40;frame++)
            {
                if(frame==10) timer.Restart();
                gpu.Render(pixels,1920,1080,7680,false,size,settings);
            }
            double ms=timer.Elapsed.TotalMilliseconds/30;
            check(gpu.BackendName.Contains("XeSS-SR capture"),"XeSS-SR dispatching at "+size);
            using var output=NativeDlssTests.ReadBack(gpu);
            var delta=ScalingTests.Difference(original,output);
            Console.WriteLine($"XeSS-SR: {size} mean change={delta:F3}; {ms:F2} ms per render");
            check(delta>.01 && delta<48,"XeSS output distinct from spatial and not blank");
            gpu.Render(pixels,1920,1080,7680,false,size,settings.WithStageBypass(PictureStages.Scale));
            using var compared=NativeDlssTests.ReadBack(gpu);
            check(ScalingTests.Difference(original,compared)<.001,"temporary scaler comparison returns to the reference pixels");
            gpu.Render(pixels,1920,1080,7680,false,size,settings);
            check(gpu.BackendName.Contains("XeSS-SR capture"),"XeSS resumes after comparison");
            output.Save(Path.Combine(AppContext.BaseDirectory,$"xe-{size.Height}.png"));
        }
        gpu.Render(pixels,1920,1080,7680,false,new Size(640,360),settings);
        check(gpu.BackendName.Contains("downscaling"),"no upscaler when the display is smaller than the source");
    }
}
