using MirrorDeck.Core.Models;
using MirrorDeck.PreviewHost;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Size = System.Drawing.Size;
using Color = System.Drawing.Color;

internal static class TransferTests
{
    internal static void Run(string[] args,Action<bool,string> check)
    {
        var size = new Size(640,360);
        using var window = new Form { ClientSize = size, ShowInTaskbar = false };
        WindowsGraphicsCaptureMirror.CreateD3DDevice(out var device,out var context);
        using var dev = device;
        using var dx11 = context;
        using var renderer = new D3D12PreviewRenderer(window.Handle,size,Console.WriteLine);
        using var queue = new CaptureFrameQueue();
        var settings = new MirrorDeckSettings();
        settings.Latency.VSyncEnabled=false;
        settings.Scaling.Sharpness=0;
        var bridge = renderer.Transfer((slot,t) =>
            queue.Enqueue(new(Array.Empty<byte>(),slot.Width,slot.Height,slot.Stride,false,0,0,
                slot.Format==Format.B8G8R8A8_UNorm ? CapturePixelFormat.Bgra8 : CapturePixelFormat.ScRgbFloat16,slot),1));
        ID3D11Texture2D Image(int w,int h,bool hdr=false)
            => dev.CreateTexture2D(new Texture2DDescription
            {
                Width=(uint)w,Height=(uint)h,ArraySize=1,MipLevels=1,
                Format=hdr ? Format.R16G16B16A16_Float : Format.B8G8R8A8_UNorm,
                SampleDescription=SampleDescription.Default,Usage=ResourceUsage.Default,
                BindFlags=BindFlags.ShaderResource | BindFlags.RenderTarget
            });
        void Send(ID3D11Texture2D image,float red)
        {
            using var rtv = dev.CreateRenderTargetView(image);
            dx11.ClearRenderTargetView(rtv,new Color4(red,.2f,.4f,1));
            if (!bridge.TrySend(dev,dx11,image,0)) throw new Exception("No shared texture slot.");
        }
        CapturedFrame Take()
        {
            if (!queue.TryTake(0,0,true,out var frame,out _) || frame?.Gpu==null) throw new Exception("No shared frame.");
            return frame;
        }
        Bitmap Draw(CapturedFrame frame)
        {
            renderer.RenderCaptured(frame,size,PreviewRenderSettings.From(settings));
            return NativeDlssTests.ReadBack(renderer);
        }

        var inputSize = args.Contains("--transfer-4k") ? new Size(3840,2160) : size;
        var startup = new byte[inputSize.Width*inputSize.Height*4];
        Array.Fill(startup,(byte)128);
        var source = typeof(D3D12PreviewRenderer).GetField("_sourceTexture",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
        void Staged()
        {
            renderer.Render(startup,inputSize.Width,inputSize.Height,inputSize.Width*4,false,size,PreviewRenderSettings.From(settings));
            using var bitmap = NativeDlssTests.ReadBack(renderer);
            check(bitmap.GetPixel(24,64).R==128 && source.GetValue(renderer)!=null,"buffered source upload supplies correct pixels");
        }
        Staged();
        using var first = Image(320,180);
        Send(first,.8f);
        using var held = Take();
        using (var pixels = Draw(held))
            check(pixels.GetPixel(36,48)==Color.FromArgb(255,204,51,102),"D3D11 to D3D12 preserves SDR RGB bytes");
        using var next = args.Contains("--transfer-4k") ? Image(inputSize.Width,inputSize.Height) : Image(480,270);
        for (int i=0;i<120;i++) Send(next,i%2==1 ? .4f : .1f);
        using (var pixels = Draw(held))
            check(pixels.GetPixel(36,48).R==204 && queue.Dropped==119,"frozen texture survives 119 superseded frames and source resize");
        using (var resized = Take())
        using (var pixels = Draw(resized))
            check(pixels.GetPixel(36,48).R==102 && resized.Width==next.Description.Width,"only the latest resized GPU frame is shown");
        for (int i=0;i<80;i++)
        {
            Send(next,(i%2)==0 ? .2f : .6f);
            using var frame = Take();
            renderer.RenderCaptured(frame,size,PreviewRenderSettings.From(settings));
        }
        using (var pixels = NativeDlssTests.ReadBack(renderer))
            check(pixels.GetPixel(12,36).R==153,"recycled slots retire in presentation order");
        check(source.GetValue(renderer)==null,"direct preview retires all startup upload textures after the last GPU read");
        Staged();
        settings.Picture.View=ComparisonView.Split;
        settings.Color.Saturation=0;
        using (var pixels = Draw(held))
            check(pixels.GetPixel(12,36).R==204 && pixels.GetPixel(530,36).R==pixels.GetPixel(530,36).G,"live comparison samples the original shared texture");
        settings.Chain.Enabled=true;
        var color = new EffectLayer { Kind=EffectKind.Color };
        color.Color.Saturation=0;
        settings.Chain.Layers.Add(new() { Kind=EffectKind.Scale });
        settings.Chain.Layers.Add(color);
        using (var pixels = Draw(held))
            check(pixels.GetPixel(12,36).R==204 && pixels.GetPixel(530,36).R==pixels.GetPixel(530,36).G &&
                renderer.BackendName.Contains("Chain: 2"),"shared original survives multi-pass scaling");
        settings.Chain.Enabled=false;
        if (args.Contains("--rtx-transfer"))
        {
            settings.Scaling.Filter=ScalingFilter.Dlss5;
            using var pixels=Draw(held);
            check(pixels.GetPixel(12,36).R==204 && renderer.BackendName.Contains("native DLSS"),
                "native neural processing accepts shared BGRA and preserves split");
            settings.Scaling.Filter=ScalingFilter.Bilinear;
        }
        using var hdr = Image(320,180,true);
        Send(hdr,3);
        using var fp = Take();
        settings.Output.HdrToneMapToSdr=true;
        settings.Output.HdrEffects=true;
        renderer.RenderCaptured(fp,size,PreviewRenderSettings.From(settings));
        check(renderer.ApplyingHdrEffects && fp.Stride==2560,"shared FP16 feeds the live HDR reconstruction path");
        settings.Output.HdrEffects=false;
        renderer.RenderCaptured(fp,size,PreviewRenderSettings.From(settings));
        using (var pixels=Draw(held)) check(pixels.GetPixel(12,36).R==204,"return from HDR preserves the frozen SDR source");
    }
}
