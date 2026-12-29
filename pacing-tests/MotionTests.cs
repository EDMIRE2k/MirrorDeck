using System.Buffers;
using System.Diagnostics;
using MirrorDeck.Core.Models;
using MirrorDeck.PreviewHost;

internal static class MotionTests
{
    private sealed class Reader : IOutputSink
    {
        public bool WantsFrame(long ticks) => true;
        public void Fail(string message) => throw new Exception(message);
        public byte[] Pixels = [];
        public int Count;
        public void Submit(OutputFrame frame)
        {
            Count++;
            using(frame) Pixels = frame.Data.AsSpan(0,frame.Length).ToArray();
        }
    }

    internal static void Run(Action<bool,string> check)
    {
        const int w=320,h=192;
        var time = new MotionClock();
        long stamp=Stopwatch.Frequency;
        time.Observe(stamp,60);
        check(time.Limit(4,60,0)==1,"regular monitor never generates surplus frames");
        check(time.Limit(4,120,0)==2,"120 Hz display limits a 60 Hz source to 2x");
        check(time.Limit(4,240,180)==3,"FPS cap respected");
        for(int i=0;i<25;i++)
            time.Observe(stamp+=Stopwatch.Frequency/24,60);
        check(time.Limit(4,100,0)==4,"24 fps film cadence detected");
        int hz = MotionClock.Refresh(Screen.PrimaryScreen!);
        Console.WriteLine("Primary monitor: " + hz + " Hz");
        check(hz>=20,"monitor frequency returned");
        var size=new Size(w,h);
        var reader=new Reader();
        using var gpu = new D3D12PreviewRenderer(0,size,Console.WriteLine) { Output = reader };
        var settings=PreviewRenderSettings.From(new MirrorDeckSettings());
        check(settings.MotionMultiplier==1,"interpolation off by default");
        settings.Scaling.Sharpness=0;
        byte Sample(int x,int y) => (byte)(50+((x*7+y*3)%121));
        CapturedFrame Make(int offset, bool cut=false)
        {
            long now=stamp+=Stopwatch.Frequency/60;
            var data=ArrayPool<byte>.Shared.Rent(w*h*4);
            for(int y=0;y<h;++y)
            for(int x=0;x<w;++x)
            {
                int i=(y*w+x)*4;
                byte level=cut ? (byte)250 : y<24 ? (byte)120 : Sample(x-offset+w,y);
                data[i]=data[i+1]=data[i+2]=level;
                data[i+3]=255;
            }
            return new(data,w,h,w*4,false,now,now);
        }
        using var first = Make(0);
        using var second = Make(8);
        using var third = Make(8);
        using var fourth = Make(0,true);
        check(gpu.PrepareMotion(first,size,settings,2,false)==1,"no fabricated history on start");
        gpu.DrawMotion(1,false);
        check(gpu.PrepareMotion(second,size,settings,2,false)==2,"motion estimated between distinct frames");
        var screenshot = new Reader();
        gpu.Snapshot = screenshot;
        gpu.DrawMotion(.5f,false);
        gpu.DrainOutput();
        check(screenshot.Pixels.AsSpan().SequenceEqual(reader.Pixels) && gpu.Snapshot==null,"screenshot and simultaneous video receive the same pixels");
        int count=0, good=0;
        for (int y=32;y<h-16;y++)
        for (int x=24;x<w-24;x++)
        {
            count++;
            int pixel=reader.Pixels[4*(y*w+x)];
            if (Math.Abs(pixel-Sample(x-4+w,y))<=2) good++;
        }
        Console.WriteLine($"Moving texture midpoint accuracy {good/(double)count:P2}");
        Console.WriteLine($"Midpoint example: {Sample(80+w,120)} -> {reader.Pixels[4*(w*120+80)]} -> {Sample(72+w,120)} expected {Sample(76+w,120)}.");
        check(good>count*.75,"motion vectors follow the moving texture rather than blending endpoints");
        check(reader.Pixels[4*(12*w+80)]==120,"stationary overlay preserved");
        gpu.DrawMotion(1,false);
        gpu.DrainOutput();
        check(reader.Pixels.AsSpan().SequenceEqual(second.Pixels.AsSpan(0,w*h*4)),"real frame unmodified after interpolation");
        check(screenshot.Count == 1 && reader.Count == 3,"one screenshot per request with smoothing and recording");
        check(gpu.PrepareMotion(third,size,settings,4,false)==1,"no unnecessary interpolation on static scenes");
        gpu.DrawMotion(1,false);
        check(gpu.PrepareMotion(fourth,size,settings,4,false)==1,"guard on hard cut");
        gpu.DrawMotion(1,false);
        check(gpu.PrepareMotion(second,new(w*2,h*2),settings,3,false)==1,"resize starts fresh history");
        gpu.DrawMotion(1,false);
        gpu.DrainOutput();
        check(reader.Pixels.Length == 4*w*h*4,"readback reflects new size");
        settings.Picture.View=ComparisonView.Split;
        check(gpu.PrepareMotion(second,size,settings,2,false)==0 && !gpu.Smoothing,"comparison returns to the direct path");
        gpu.RenderCaptured(second,size,settings);
        gpu.DrainOutput();
        check(reader.Pixels.Length==w*h*4,"direct rendering resumes after interpolation");
    }
}
