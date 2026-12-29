using System.Diagnostics;
using System.Text.Json;
using MirrorDeck.Core.Models;
using MirrorDeck.PreviewHost;

internal static class RecorderTests
{
    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint="PlaySoundW")]
    private static extern bool PlaySound(byte[] data, nint module, int flags);

    private static bool PlayTestBuffer()
    {
        // Quiet, short test signal generated only in this process.
        using var wave = new MemoryStream();
        using var writer = new BinaryWriter(wave);
        const int count = 9600;
        writer.Write("RIFF"u8); writer.Write(36+count*2); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(48000);
        writer.Write(96000); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(count*2);
        for (int i=0;i<count;++i)
            writer.Write((short)(38*Math.Sin(i*Math.PI/40)*Math.Sin(i*Math.PI/count)));
        return PlaySound(wave.ToArray(), 0, 6);
    }

    internal static void Run(string[] args, Action<bool,string> check)
    {
        bool replay = args.Contains("--replay"), silent = args.Contains("--silent");
        bool app = args.Contains("--app-audio");
        Task<bool>? signal = null;
        var folder = Path.GetFullPath(Path.Combine("artifacts", "record-test-" + Guid.NewGuid().ToString("N")));
        var options = new RecordingSettings { Folder = folder, ReplaySeconds = 5, FrameRate = args.Contains("--30") ? 30 : 60,
            Encoder = args.Contains("--mf") ? MovieEncoder.Windows : MovieEncoder.Automatic,
            Container = args.Contains("--mkv") ? MovieContainer.Mkv : MovieContainer.Mp4 };
        var name = @"Local\MirrorDeck.Test." + Guid.NewGuid().ToString("N");
        using var input = silent || app ? null : new RecordingAudio(name, true);
        using var window = new Form { ClientSize = new Size(640,360), ShowInTaskbar=false };
        using var gpu = new D3D12PreviewRenderer(window.Handle,window.ClientSize,Console.WriteLine);
        var settings = PreviewRenderSettings.From(new MirrorDeckSettings());
        settings.VSyncEnabled = false;
        settings.Color.Saturation = 0;
        var data = new byte[640*360*4];
        var sound = new float[1600];
        var recorder = new PreviewRecorder(options,gpu.AdapterName,replay,input==null?null:name,()=>{},app ? () => Environment.ProcessId : null);
        gpu.Output = recorder;
        var start = Stopwatch.StartNew();
        bool paused = false, resumed = false, saved = false;
        int count=0;
        var label = "";
        try
        {
            while (start.Elapsed.TotalSeconds < (replay ? 12 : 6) && !recorder.Completion.IsCompleted)
            {
                var status = recorder.Status;
                if (app && signal == null && status.Seconds > .9) signal = Task.Run(PlayTestBuffer);
                if (label != status.Detail) { label = status.Detail; Console.WriteLine(label); }
                if (!replay && !paused && status.Seconds > 0.6) { recorder.Pause(); paused = true; }
                if (paused && !resumed && status.State == RecorderState.Paused)
                {
                    Thread.Sleep(250);
                    check(Math.Abs(status.Seconds - recorder.Status.Seconds)<.06, "pause excludes elapsed time");
                    recorder.Pause(); resumed = true;
                }
                if (replay && status.Seconds >= 5 && !saved) { recorder.SaveReplay(); saved=true; }
                if (replay ? status.LastFile != null : status.Seconds > 2) break;
                if (status.Detail.Contains("Error",StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException(status.Detail);
                var size = status.Seconds > 1.2 ? new Size(800,480) : window.ClientSize;
                for(int i=0;i<data.Length;i+=4) { data[i]=20; data[i+1]=48; data[i+2]=(byte)(i/4%640 < (count*6)%640?240:90); data[i+3]=255; }
                for(int i=0;i<sound.Length;i++) sound[i]=(float)Math.Sin((count*800+i/2)*.0576)*.1f;
                input?.Push(sound,0,sound.Length,48000,2);
                gpu.Render(data,640,360,640*4,false,size,settings);
                count++;
                Thread.Sleep(15);
            }
            gpu.DrainOutput();
            recorder.Stop();
            check(recorder.Completion.Wait(12000),"recorder shuts down cleanly");
            var done = recorder.Status;
            Console.WriteLine(done);
            check(done.LastFile != null && File.Exists(done.LastFile), "movie exists");
            if (app)
            {
                check(done.AppAudio && signal?.Result==true,"played the current-process-only fixture");
                string test = Path.Combine(folder, "samples.pcm");
                MovieTools.RunAsync(["-i",done.LastFile!,"-map","0:a","-f","s16le",test],default).GetAwaiter().GetResult();
                var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte,short>(File.ReadAllBytes(test));
                int detected = 0;
                for (int t=0; t+2400<=samples.Length/2; t+=2400)
                {
                    double energy=0, sine=0, cosine=0;
                    for (int i=t; i<t+2400; i++)
                    {
                        double x=samples[i*2];
                        energy += x*x;
                        sine += x*Math.Sin(i*Math.PI/40);
                        cosine += x*Math.Cos(i*Math.PI/40);
                    }
                    if (energy < 2400*4) continue;
                    if (t<48000*.75 || t>48000*1.6) throw new Exception("Unexpected signal outside test interval");
                    if ((sine*sine+cosine*cosine)/(1200*energy)>.75) detected++;
                }
                check(detected>=2 && detected<=5,"decoded own process sound in the expected time and frequency range");
            }
            using var json = JsonDocument.Parse(MovieTools.RunAsync(["-v","error","-show_streams","-show_format","-of","json",done.LastFile!],default,probe:true).Result);
            var streams = json.RootElement.GetProperty("streams").EnumerateArray().ToArray();
            check(streams.Length == (silent ? 1 : 2) && streams[0].GetProperty("codec_name").GetString()=="h264" && (silent || streams[1].GetProperty("codec_name").GetString()=="aac"), "H.264 and selected audio tracks");
            check(streams[0].GetProperty("width").GetInt32()==640 && streams[0].GetProperty("height").GetInt32()==360,"recorded dimensions stay fixed across preview resize");
            double duration = double.Parse(json.RootElement.GetProperty("format").GetProperty("duration").GetString()!,System.Globalization.CultureInfo.InvariantCulture);
            check(Math.Abs(duration-(replay?5:2))<.22,$"recorded time {duration:0.000}s");
            if (!silent && options.Container==MovieContainer.Mp4)
                check(Math.Abs(double.Parse(streams[0].GetProperty("duration").GetString()!) - double.Parse(streams[1].GetProperty("duration").GetString()!))<.1,"audio and video end together");
            string still = Path.Combine(folder,"test.png");
            MovieTools.RunAsync(["-i",done.LastFile!,"-frames:v","1",still],default).GetAwaiter().GetResult();
            using var image = new Bitmap(still);
            var c=image.GetPixel(90,90);
            check(Math.Abs(c.R-c.G)<5 && Math.Abs(c.R-c.B)<5 && c.R>20, "decoded clip contains the actual post-shader output");
            check(Directory.GetDirectories(folder).Length==0, "temporary segments are cleaned up");
        }
        finally { recorder.Cancel(); }
    }
}
