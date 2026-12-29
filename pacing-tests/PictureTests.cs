using MirrorDeck.Core.Models;
using MirrorDeck.PreviewHost;
using MirrorDeck.Rendering.Layout;
using MirrorDeck.Settings.Persistence;

internal static class PictureTests
{
    internal static void Run(Action<bool, string> check)
    {
        const int w=640, h=360;
        var layout = new OutputSettings { PreserveAspectRatio=true, AspectMode=AspectMode.Fit, ResolutionMode=OutputResolutionMode.Custom,
            CustomWidth=640, CustomHeight=360 };
        var scaling = new ScalingSettings { BlackBars=false };
        var cover = ViewportCalculator.CalculateViewport(new(320,240),new(w,h),layout,scaling);
        check(cover.Height==240 && cover.Width>426 && cover.X<0 && layout.AspectMode==AspectMode.Fit,
            "removing bars uses fill without changing the saved fit choice");
        scaling.BlackBars=true;
        var beforeLayout = GC.GetAllocatedBytesForCurrentThread();
        DisplayRect fit=default;
        for (int i=0;i<1000;i++) fit=ViewportCalculator.CalculateViewport(new(320,240),new(w,h),layout,scaling);
        check(GC.GetAllocatedBytesForCurrentThread()==beforeLayout && fit.Width==320 && fit.Height==180 && fit.Y==30,
            "fit and bar placement do not allocate per frame");
        using var window = new Form { ClientSize = new Size(w,h), ShowInTaskbar = false };
        var path = CubeLut.StoragePath(MirrorDeckStorage.GetStorageDirectory(), $"test-{Guid.NewGuid():N}.cube");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "LUT_3D_SIZE 2\n0 0 1\n0 0 1\n0 0 1\n0 0 1\n0 0 1\n0 0 1\n0 0 1\n0 0 1\n");
        try
        {
            CheckLiveLut(check, Path.GetFileName(path));
            using var gpu = new D3D12PreviewRenderer(window.Handle, new Size(w,h), Console.WriteLine);
            var settings = PreviewRenderSettings.From(new MirrorDeckSettings());
            settings.VSyncEnabled = false;
            settings.Scaling.Sharpness = 0;
            var data = new byte[w*h*4];
            for (int i = 0; i < w*h; i++)
            {
                data[4*i] = 20; data[4*i+1] = (byte)(i/w < h/2 ? 30 : 120);
                data[4*i+2] = (byte)(i%w < w/2 ? 200 : 80); data[4*i+3] = 255;
            }
            Bitmap Draw(bool flip = false)
            {
                gpu.Render(data, w,h,w*4,flip,new Size(w,h),settings);
                return NativeDlssTests.ReadBack(gpu);
            }
            using (var result = Draw())
                check(result.GetPixel(12,24) == Color.FromArgb(255,200,30,20), "neutral color profile is byte accurate");
            settings.Color.Saturation = 0;
            settings.Picture.View = ComparisonView.Split;
            using (var result = Draw(true))
            {
                var a=result.GetPixel(100,40); var b=result.GetPixel(500,40);
                check(a.G==120 && a.R==200 && b.R==b.G && b.G==b.B,"split screen preserves exact original orientation and grades the other side");
            }
            settings.Picture.View = ComparisonView.Enhanced;
            settings.Picture.Protection = ProtectionRegion.Subtitles;
            using (var result = Draw())
                check(result.GetPixel(120,340).R==200 && result.GetPixel(120,40).R!=200, "subtitle mask protects only bottom center");
            settings.Picture.Protection = ProtectionRegion.Off;
            settings.Picture.Mirror = true;
            settings.Color = new ColorSettings();
            using (var result = Draw()) check(result.GetPixel(10,10).R==80, "mirror changes the horizontal sampling axis");
            settings.Color.Lut = Path.GetFileName(path);
            using (var result = Draw()) check(result.GetPixel(120,40).B == 255 && result.GetPixel(120,40).R==0, "3D LUT is applied to preview pixels");
            settings.Color.Bypass = true;
            using (var result = Draw()) check(result.GetPixel(120,40).B==20, "bypass preserves the source and skips the LUT");
            settings.Color.Bypass = false;
            settings.Picture.Mix = .5;
            using (var result = Draw()) check(result.GetPixel(120,40).B is 137 or 138, "global blend uses the actual raw frame");
            settings.Picture = new();
            settings.Color = new();
            for (int i = 0; i < w*h; i++)
            {
                byte level = (byte)(i%w < 200 ? 32 : i%w < 440 ? 128 : 225);
                data[4*i]=data[4*i+1]=data[4*i+2]=level;
            }
            settings.Color.MidtoneBias = new ColorBias(1,0);
            using (var result = Draw())
            {
                var c = result.GetPixel(w/2,120);
                double luma = .2126*c.R+.7152*c.G+.0722*c.B;
                check(c.R>175 && c.G<125 && c.B<125 && Math.Abs(luma-128)<1, "midtone wheel shifts chroma without a luma jump");
                check(result.GetPixel(60,120).R < 43 && result.GetPixel(565,120).R < 238,
                    "midtone wheel preserves dark and light regions");
            }
            settings.Color = new() { ShadowBias=new(0,1), HighlightBias=new(-1,0) };
            using (var result = Draw())
            {
                var low = result.GetPixel(60,120);
                var high = result.GetPixel(565,120);
                check(low.G>low.B && high.R<high.B && result.GetPixel(w/2,120)==Color.FromArgb(255,128,128,128),
                    "shadow and highlight wheels stay independent");
            }
            settings.Color.Bypass = true;
            using (var result = Draw()) check(result.GetPixel(60,120)==Color.FromArgb(255,32,32,32),
                "grade bypass also disables wheels");
        }
        finally { File.Delete(path); }
    }

    private static void CheckLiveLut(Action<bool, string> check, string name)
    {
        using var ready = new AutoResetEvent(false);
        using var lut = new PreviewLut(() => ready.Set());
        var settings = PreviewRenderSettings.From(new());
        int errors = 0;
        Action<string> log = _ => errors++;
        settings.Color.Lut = "not-a-file/invalid.cube";
        lut.LoadIfChanged(settings, log);
        check(ready.WaitOne(2500) && lut.LoadIfChanged(settings, log) == null && lut.Missing && errors == 1,
            "a missing look redraws with a single non-blocking diagnostic");
        settings.Color.Lut = name;
        lut.LoadIfChanged(settings, log);
        settings.Color.Lut = null;
        lut.LoadIfChanged(settings, log);
        settings.Color.Lut = name;
        var table = lut.LoadIfChanged(settings, log);
        var until = Environment.TickCount64 + 2500;
        while (table == null && Environment.TickCount64 < until && ready.WaitOne(2500))
            table = lut.LoadIfChanged(settings, log);
        check(table?.Size == 2 && !lut.Missing && errors == 1, "rapid LUT replacement publishes only the last live selection");
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i=0; i<1024; i++) lut.LoadIfChanged(settings, log);
        check(GC.GetAllocatedBytesForCurrentThread() == before, "steady render loop checks LUT changes without allocating");
        using var export = new PreviewLut();
        settings.Color.Lut = "../outside.cube";
        settings.Color.Bypass = true;
        export.LoadIfChanged(settings, log);
        settings.Color.Bypass = false;
        settings.Color.LutMix = 0;
        export.LoadIfChanged(settings, log);
        settings.Color.LutMix = 1;
        bool rejected = false;
        try { export.LoadIfChanged(settings, log); } catch (InvalidDataException) { rejected = true; }
        check(rejected, "export ignores bypassed LUTs and rejects invalid active look paths");
    }
}
