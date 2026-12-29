using System.Buffers;
using System.Diagnostics;
using MirrorDeck.Core.Models;
using MirrorDeck.PreviewHost;

internal static class MediaTests
{
    internal static void Run(string path, Action<bool,string> check)
    {
        using var channel = new PreviewStatusChannel();
        using var host = new PreviewStatusChannel(channel.Name);
        using var parentWindow = new Form();
        using var hostWindow = new Form();
        channel.LocalWindow = parentWindow.Handle;
        host.LocalWindow = hostWindow.Handle;
        check(host.RemoteWindow(Environment.ProcessId)==parentWindow.Handle &&
            channel.RemoteWindow(Environment.ProcessId)==hostWindow.Handle && host.RemoteWindow(-1)==0,
            "command routing uses the two explicit window handles and rejects an unrelated process");
        int record = channel.Issue(PreviewCommand.Record, 2);
        int oldNotice=channel.SetNotice("Old");
        int newNotice=channel.SetNotice("Look: Film & grain");
        check(host.ReadNotice(oldNotice)==null && host.ReadNotice(newNotice)=="Look: Film & grain",
            "shortcut feedback is bounded and stale text is not reused");
        check(!host.TryReceive(PreviewCommand.StartCamera, record, out _) &&
            !channel.TryReceive(PreviewCommand.Record, record, out _) &&
            host.TryReceive(PreviewCommand.Record, record, out long mode) && mode == 2 &&
            !host.TryReceive(PreviewCommand.Record, record, out _), "record request must match the channel, direction, action and unused ticket");
        int older = host.Issue(PreviewCommand.Record), newer = host.Issue(PreviewCommand.VolumeUp);
        check(channel.TryReceive(PreviewCommand.VolumeUp, newer, out _) &&
            !channel.TryReceive(PreviewCommand.Record, older, out _), "stale preview hotkeys are discarded");
        var precise = new PictureTools { Divider=.4002, Zoom=2.25, PanX=-.2432, PanY=.4171 };
        int framing = host.Issue(PreviewCommand.Framing,precise.PackFraming());
        var mirrored = new PictureTools();
        bool received = channel.TryReceive(PreviewCommand.Framing,framing,out var frame);
        mirrored.ApplyFraming(frame);
        check(received && mirrored.Divider==.4002 && mirrored.Zoom==2.25 && mirrored.PanX==-.2432 &&
            mirrored.PanY==.4171, "subpixel 4K gestures survive the cross-process mailbox");
        int camera = channel.Issue(PreviewCommand.StartCamera);
        for (int i = 0; i < 64; ++i) channel.Issue(PreviewCommand.SeekMilliseconds, i);
        check(!host.TryReceive(PreviewCommand.StartCamera, camera, out _), "camera cannot start from overwritten mailbox");
        host.Publish(new PreviewStatus { InputFps=60, Width=1920 });
        check(channel.Read() is { InputFps:60,Width:1920 } && channel.Read() == null, "live status is delivered once without disk writes");
        check(!host.HasRenderSettings && host.ReadRenderSettings()==null, "a standalone preview can use file settings");
        channel.PublishRenderSettings([1,2,3]);
        channel.PublishRenderSettings([2,3,4,5]);
        check(host.HasRenderSettings && host.ReadRenderSettings()!.SequenceEqual(new byte[] {2,3,4,5}) &&
            host.ReadRenderSettings()==null, "rapid changes coalesce and an unchanged snapshot is not delivered twice");
        var writer = Task.Run(() =>
        {
            for (int i=1; i<=400; ++i)
            {
                byte[] bytes = new byte[32768+i]; Array.Fill(bytes,(byte)i);
                channel.PublishRenderSettings(bytes);
            }
        });
        bool torn=false;
        int newest=0;
        do
        {
            if (host.ReadRenderSettings() is { } part)
            {
                newest = part.Length-32768;
                if (part.AsSpan().IndexOfAnyExcept((byte)newest)!=-1) torn=true;
            }
        } while (!writer.IsCompleted);
        writer.GetAwaiter().GetResult();
        if (host.ReadRenderSettings() is { } last) newest = last.Length-32768;
        check(newest==400 && !torn, "concurrent settings changes never expose partial data");
        int count=0;
        int samples=0;
        string? error = null;
        var settings = new MediaSettings { Muted=true };
        void OnFrame(byte[] data,int w,int h,int stride,double time)
        {
            try
            {
                if (w>0 && h>0 && data.Take(Math.Min(256,w*4)).Any(c=>c>0 && c<255)) Interlocked.Increment(ref samples);
                Interlocked.Increment(ref count);
            }
            finally { ArrayPool<byte>.Shared.Return(data); }
        }
        using var media = new MediaFrameSource(new MediaRequest(Path.GetFullPath(path)), OnFrame, msg=>error=msg, ()=>{});
        media.Start(settings,waitForDisplay:true);
        var clock = Stopwatch.StartNew();
        void Wait(int ms)
        {
            long until = clock.ElapsedMilliseconds + ms;
            do
            {
                Application.DoEvents();
                Thread.Sleep(8);
                if (error != null) throw new Exception(error);
            } while (clock.ElapsedMilliseconds < until);
        }
        Wait(500);
        if (!media.IsImage)
        {
            check(media.Report(new PreviewStatus(),settings,out _).Position<.05,"opening a video holds the playback clock until the renderer is ready");
            media.DisplayReady();
        }
        for (int i=0;i<250 && count<15;i++) Wait(40);
        check(samples > 0 && count>0, "Windows media decoder produces nonblank frames");
        if (media.IsImage) return;
        int start = count;
        Wait(1200);
        var status = media.Report(new PreviewStatus(),settings,out _);
        Console.WriteLine($"Received {count-start} frames in 1.2s at {status.Position:0.00} of {status.Duration:0.00}s, {status.AudioTracks.Length} audio tracks.");
        check(count-start>35 && status.Duration >= 5.9, "video frames advance with a valid clock");
        check(status.AudioTracks.Length>0, "embedded audio track discovered");
        media.Toggle(); Wait(250);
        status = media.Report(status,settings,out _);
        check(status.Paused, "media pauses without disconnecting the renderer");
        media.Seek(3.5); Wait(300);
        status = media.Report(status,settings,out _);
        check(Math.Abs(status.Position-3.5)<.3, "seek to an absolute time");
        if (MovieTools.Available)
        {
            var file = Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")+".srt");
            try
            {
                File.WriteAllText(file,"1\n00:00:03,000 --> 00:00:04,000\nHello\n\n2\n00:00:04,001 --> 00:00:05,000\nWorld\n");
                channel.SendCaption(file);
                check(host.TakeCaption()==file && host.TakeCaption()==null,"private live caption request is consumed once");
                media.AttachCaptionAsync(file).GetAwaiter().GetResult();
                status=media.Report(status,settings,out var line);
                check(status.Paused && line=="Hello","subtitle loading retains paused position");
                settings.SubtitleDelayMs=1000;
                status=media.Report(status,settings,out line);
                check(line=="","positive delay moves cues later");
                settings.SubtitleDelayMs=-1000;
                status=media.Report(status,settings,out line);
                check(line=="World","negative delay advances cues");
                media.SelectSubtitle(-1);
                status=media.Report(status,settings,out line);
                check(line=="" && status.Subtitle==-1,"captions switch off");
            }
            finally { File.Delete(file); }
        }
        media.Toggle(); Wait(400);
        status=media.Report(status,settings,out _);
        check(status.Position>3.65, "media resumes from seek");
        settings.Loop = true;
        media.Apply(settings);
        media.Seek(status.Duration-.5);
        int beforeLoop = count;
        Wait(1500);
        status=media.Report(status,settings,out _);
        check(status.Position<2 && count-beforeLoop>30 && !status.Ended && !status.Paused,
            "a media loop continues producing frames after the end boundary");
        using var renderer = new D3D12PreviewRenderer(hostWindow.Handle,new Size(640,360),Console.WriteLine);
        using var frames = new CaptureFrameQueue();
        var render = new PreviewRenderSettings { VSyncEnabled=false };
        int delivered=0;
        media.Transfer = renderer.Transfer((slot,t) =>
        {
            lock (frames)
            {
                frames.Enqueue(new CapturedFrame(Array.Empty<byte>(),slot.Width,slot.Height,slot.Stride,
                    false,0,0,CapturePixelFormat.Bgra8,slot),1);
                delivered++;
            }
        });
        try
        {
            Wait(350);
            media.Toggle(); Wait(230);
            int pausedAt = Volatile.Read(ref delivered);
            media.Seek(2); Wait(480);
            CapturedFrame? image;
            lock (frames) frames.TryTake(0,0,true,out image,out _);
            check(pausedAt>4 && delivered>pausedAt && image?.Gpu!=null,"paused video seek delivers a new shared frame");
            using (image) renderer.RenderCaptured(image!,new Size(640,360),render);
            using var pixels=NativeDlssTests.ReadBack(renderer);
            check(Enumerable.Range(1,30).Any(i=>pixels.GetPixel(i*20,60).GetBrightness()>.18f),
                "shared Windows decoder frame renders nonblank");
            media.Toggle();
            settings.Loop=true;
            media.Seek(status.Duration-.4);
            Wait(960);
            status=media.Report(status,settings,out _);
            check(status.Position<2 && delivered-pausedAt>18 && !status.Ended,"GPU delivery survives a loop boundary");
            media.Transfer=null;
            int old=count;
            Wait(480);
            check(count-old>6,"switching transfer off live restores media readback");
        }
        finally { media.Transfer=null; media.Dispose(); }
    }
}
