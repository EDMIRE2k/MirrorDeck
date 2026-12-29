using System.Text.Json;
using System.Diagnostics;
using MirrorDeck.Core.Models;
using MirrorDeck.PreviewHost;

internal static class ChainTests
{
    public static void Run(string[] args,Action<bool,string> check)
    {
        using var form = new Form { ClientSize = new Size(1280,720), ShowInTaskbar = false };
        using var gpu = new D3D12PreviewRenderer(form.Handle,form.ClientSize,Console.WriteLine);
        var settings = new MirrorDeckSettings();
        settings.Latency.VSyncEnabled=false;
        var chain=settings.Chain;
        chain.Enabled=true;
        var color = new EffectLayer { Kind=EffectKind.Color };
        color.Color.Saturation=0;
        var tint = new EffectLayer { Kind=EffectKind.Color };
        tint.Color.Red=.2;
        var scale = new EffectLayer { Kind=EffectKind.Scale };
        scale.Scaling.Filter=ScalingFilter.Bilinear;
        chain.Layers.Add(color);
        chain.Layers.Add(scale);
        chain.Layers.Add(tint);
        const int w=640,h=360;
        var frame=new byte[w*h*4];
        for(int i=0;i<w*h;i++)
        {
            frame[4*i]=(byte)(i/w<180 ? 20:80);
            frame[4*i+1]=(byte)(60+i%80);
            frame[4*i+2]=180; frame[4*i+3]=255;
        }
        Bitmap Draw(int n=5,PictureStages bypass=0)
        {
            var s=PreviewRenderSettings.From(settings).WithStageBypass(bypass);
            for (int i=0;i<n;i++) gpu.Render(frame,w,h,w*4,true,form.ClientSize,s);
            Console.WriteLine(gpu.BackendName);
            return NativeDlssTests.ReadBack(gpu);
        }
        var serialized=JsonSerializer.Deserialize<MirrorDeckSettings>(JsonSerializer.Serialize(settings))!;
        check(serialized.Chain.Layers[2].Color.Red == .2 && serialized.Chain.Layers[1].Id==scale.Id,"layer identity and settings survive profiles");
        var clone=tint.Copy(true);
        clone.Color.Blue=.6;
        check(tint.Color.Blue==1 && clone.Id!=tint.Id && !chain.CanAdd(EffectKind.Scale),"duplicate layers are independent and SR is single-instance");
        using(var b=Draw())
        {
            var p=b.GetPixel(150,120);
            check(p.R+50<p.G && p.B==p.G && gpu.BackendName.Contains("Chain: 3"),"active layer order changes pixels after SR");
        }
        using (var bare=Draw(3,PictureStages.Color))
            check(bare.GetPixel(150,120).R==180 && bare.GetPixel(150,120).B==80,
                "temporary color bypass covers all grades in a chain without changing its order");
        using (var again=Draw())
            check(again.GetPixel(150,120).R<50 && !color.Color.Bypass && !tint.Color.Bypass,
                "dismissing stage comparison restores grades without touching the profile");
        chain.Layers.Move(2,0);
        using(var b=Draw())
        {
            var p=b.GetPixel(150,120);
            check(p.R==p.G && p.B==p.G,"moving the grayscale stage changes the actual output");
        }
        settings.Picture.View=ComparisonView.Split;
        using(var b=Draw())
        {
            var p=b.GetPixel(120,24); var q=b.GetPixel(1000,200);
            check(p.R==180 && p.B==80 && q.R==q.G,"composite references untouched flipped input through resolution change");
        }
        settings.Picture.View=ComparisonView.Enhanced;
        chain.Layers.Clear();
        using(var b=Draw()) check(b.GetPixel(96,28).R==180,"empty path is passthrough");
        chain.Layers.Add(tint);
        chain.Layers.Add(scale);
        if (args.Contains("--rtx-chain"))
        {
            var neural = new EffectLayer { Kind=EffectKind.Neural };
            neural.Scaling.Neural.WorkHeight=360;
            var second=neural.Copy(true);
            second.Scaling.Neural.Style=NeuralStyle.Natural;
            chain.Layers.Insert(1,neural);
            chain.Layers.Add(second);
            scale.Scaling.Filter=ScalingFilter.Dlss45;
            using(var b=Draw(10))
            {
                var p=b.GetPixel(240,184);
                check(p.G>20 && gpu.BackendName.EndsWith("4 active"),"NR + native SR + independent NR uses GPU textures");
            }
            using (var b=Draw(4,PictureStages.Neural | PictureStages.Scale))
                check(b.GetPixel(240,184).G>20 && gpu.BackendName.EndsWith("4 active"),
                    "temporary NR and scaler comparison retains GPU textures");
            using (var b=Draw(4))
                check(b.GetPixel(240,184).G>20 && gpu.BackendName.EndsWith("4 active"),
                    "the NR chain resumes after a stage comparison");
            settings.Picture.Protection=ProtectionRegion.Custom;
            settings.Picture.Left=settings.Picture.Top=0;
            settings.Picture.Width=settings.Picture.Height=1;
            settings.Picture.Feather=0;
            using(var bare=Draw(3))
                check(bare.GetPixel(240,184).R==180,"normal protection restores raw pixels through NR and SR");
            settings.Picture.ProtectNeuralLayersOnly=true;
            using(var kept=Draw(4))
            {
                var p=kept.GetPixel(240,184);
                check(p.R<75 && p.B>20 && gpu.BackendName.EndsWith("4 active"),
                    "protecting only NR layers keeps the source tint through a resolution change");
            }
            settings.Picture.Protection=ProtectionRegion.Off;
            chain.Layers.Remove(neural);
            using(var b=Draw(8)) check(b.GetPixel(168,100).B>0 && gpu.BackendName.EndsWith("3 active"),"removing one neural context retains the others");
            second.Scaling.Neural.Intensity=0;
            using(var b=Draw(3)) check(gpu.BackendName.EndsWith("3 active"),"live neural sliders retain the graph");
        }
        chain.Enabled=false;
        using(var b=Draw()) check(b.GetPixel(15,90).R==180 && !gpu.BackendName.Contains("Chain"),"standard pipeline resumes without reopening preview");
    }
}
