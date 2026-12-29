using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MirrorDeck.App;
using MirrorDeck.App.Services;
using MirrorDeck.App.ViewModels;
using MirrorDeck.Core.Models;
using MirrorDeck.Core.Services;
using MirrorDeck.Rendering;

internal static class Program
{
    private static int passed;
    private static string root = "";
    private static string runtime = "";

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args is ["--isolated-portable", var clean, var movie])
                return FixtureDesktop.Run(clean,movie);
            if (args is ["--fixture-ui", var trace,"--portable", var build, var fileName])
            {
                FixtureDesktop.Log(trace);
                PortableSmoke.Run(build,fileName,Assert);
                return 0;
            }
            if (args is ["--portable", var package, var fixture])
            {
                PortableSmoke.Run(package,fixture,Assert);
                return 0;
            }
            if (args is ["--export-worker", var exe, var source])
            {
                var output = Path.GetFullPath("artifacts/worker-test-" + Guid.NewGuid().ToString("N"));
                var settings = PreviewRenderSettings.From(new());
                settings.Recording.Folder = output;
                var job = new ExportJob(new(Path.GetFullPath(source), settings, 720, 1, 2));
                var host = Path.GetFullPath(exe);
                using var guard = new CancellationTokenSource(30000);
                var info = job.InspectAsync(guard.Token,host).GetAwaiter().GetResult();
                Assert(info.Seconds>2 && info.Tracks.Any(t=>t.Sound),"inspector reports audio and duration");
                bool hold = false, paused = false;
                job.PropertyChanged += (_,_) =>
                {
                    Console.WriteLine(job.Progress);
                    if (job.Progress.Message=="Starting encoder" && !hold)
                    {
                        hold = true;
                        job.TogglePause();
                    }
                    else if (job.Progress.Message=="Paused")
                    {
                        paused = true;
                        job.TogglePause();
                    }
                };
                job.RunAsync(guard.Token,host).GetAwaiter().GetResult();
                Assert(paused && !job.Paused,"encoder acknowledges pause and resumes");
                Assert(job.Progress.Fraction == 1 && File.Exists(job.Progress.Output), "export worker completes over inherited pipes");
                var canceled = new ExportJob(new(Path.GetFullPath(source),settings,720));
                canceled.PropertyChanged += (_,_) =>
                {
                    if (canceled.Progress.Message=="Starting encoder") canceled.TogglePause();
                    if (canceled.Progress.Message=="Paused") guard.Cancel();
                };
                canceled.RunAsync(guard.Token,Path.GetFullPath(exe)).GetAwaiter().GetResult();
                Assert(canceled.Progress.Failed && Directory.GetFiles(output).Length == 1, "export cancellation reaps the child and cleans partial output");
                canceled.Reset();
                Assert(canceled.Pending && !canceled.Paused && !canceled.Progress.Failed, "retry resets the selected job");
                string png=Path.Combine(output,"image.png");
                var frame=BitmapSource.Create(96,64,96,96,PixelFormats.Bgr32,null,
                    Enumerable.Repeat((byte)106,96*64*4).ToArray(),96*4);
                var encoder=new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(frame));
                using (var file=File.Create(png)) encoder.Save(file);
                var still = new ExportJob(new(png,settings,720));
                using var limit = new CancellationTokenSource(16000);
                var image = still.InspectAsync(limit.Token,host).GetAwaiter().GetResult();
                Assert(image.Width==96 && still.Description.Contains("PNG"),"export worker recognizes stills");
                still.RunAsync(limit.Token,host).GetAwaiter().GetResult();
                Assert(still.Progress.Output!=null && new BitmapImage(new Uri(still.Progress.Output)).PixelWidth==1080,
                    "packaged processor exports PNG at requested aspect ratio");
                return 0;
            }
            runtime = Path.GetFullPath(args[0]);
            root = Path.GetFullPath(args[1]);
            Directory.CreateDirectory(root);
            CheckUninstall();
            CheckLockedFiles();
            CheckUnrelatedDll();
            CheckReinstall();
            CheckOptionalInstall();
            CheckGpuPolicy();
            CheckMediaQueue();
            AudioRefinementTests.Run(Assert);
            CheckAtomicSettingsAsync().GetAwaiter().GetResult();
            CheckMaintenanceAsync().GetAwaiter().GetResult();
            CheckLookSharing();
            CheckStartupFormatsAsync().GetAwaiter().GetResult();
            CheckWindow();
            Console.WriteLine($"PASS: {passed} regression checks. Evidence: {root}");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static string Fixture(string name)
    {
        string folder = Path.Combine(root, name + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS: " + message);
        passed++;
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static async Task CheckStartupFormatsAsync()
    {
        var formats = new[] { new VideoFormatInfo(1, 1280, 720, 30, "YUY2", "YUV"), new VideoFormatInfo(2, 1920, 1080, 60, "YUY2", "YUV"), new VideoFormatInfo(3, 1920, 1080, 60, "P010", "YUV") };
        foreach (bool automatic in new[] { false, true })
        {
            var store = new MirrorDeck.Settings.Persistence.JsonSettingsStore(Path.Combine(Fixture("startup-format"), "settings.json"));
            await store.SaveAsync(new MirrorDeckSettings { OpenLastDeviceOnStartup = automatic });
            var video = new TestVideo();
            var enumerator = new TestDevices(formats);
            var vm = new MainViewModel(enumerator, video, enumerator, new TestAudio(), store, new TestLogger());
            await vm.InitializeAsync();
            Assert(vm.SelectedVideoDevice?.Id == "fixture" && vm.SelectedVideoFormat == formats[1], "default source has an auto-selected format with auto-start " + automatic);
            Assert(video.Starts == 0 && enumerator.Queries == 1, "format discovery does not start capture or query twice");
            Assert(vm.Settings.Launch == (automatic ? StartupAction.LastCapture : StartupAction.Nothing), "legacy startup preference maps to the launch menu");
            vm.Settings.Launch = StartupAction.LocalQueue;
            vm.Settings.StartPage = "Media";
            vm.Settings.StartMuted = true;
            vm.Settings.Color.Temperature=.42;
            vm.ConfigName="Look";
            await vm.SaveCurrentConfigAsync();
            vm.Settings.Color.Temperature=.05;
            vm.Settings.Audio.Volume=.28;
            vm.Settings.Hotkeys.Mute="F6";
            await vm.ApplyLookAsync(vm.SavedConfigs.Single());
            Assert(vm.Settings.Color.Temperature==.42 && vm.Settings.Audio.Volume==.28 && vm.Settings.Hotkeys.Mute=="F6" &&
                vm.SelectedVideoFormat == formats[1] && video.Starts==0 && enumerator.Queries==1,"apply saved picture without modifying source, shortcuts or sound");
            vm.Settings.Output.HdrCaptureEnabled = true;
            vm.VideoFormats.Add(new VideoFormatInfo(4,3840,2160,30,"P010","YUV"));
            Assert(vm.MatchCaptureSignal() && vm.SelectedVideoFormat == formats[2],
                "HDR setup finds 10-bit mode without sacrificing 1080p60 for 4K30");
            vm.SelectAutoLowLatencyFormat();
            Assert(vm.SelectedVideoFormat == formats[2], "Auto format respects 10-bit capture");
            await vm.SaveAsync();
            var hdrRestore = new MainViewModel(enumerator,new TestVideo(),enumerator,new TestAudio(),store,new TestLogger());
            await hdrRestore.InitializeAsync();
            Assert(hdrRestore.SelectedVideoFormat == formats[2] && hdrRestore.Settings.Output.HdrCaptureEnabled, "HDR format persists after restart");
            hdrRestore.Settings.Output.HdrCaptureEnabled = false;
            hdrRestore.RestoreBeforeHdr();
            Assert(hdrRestore.SelectedVideoFormat == formats[1] && hdrRestore.Settings.BeforeHdr.Count == 0,
                "leaving HDR after restart restores previous source mode");
            vm.Settings.Output.HdrCaptureEnabled = false;
            vm.RestoreBeforeHdr();
            vm.SelectedVideoFormat = formats[2];
            await vm.SaveAsync();
            var restored = new MainViewModel(enumerator, new TestVideo(), enumerator, new TestAudio(), store, new TestLogger());
            await restored.InitializeAsync();
            Assert(restored.SelectedVideoFormat == formats[2], "saved pixel format takes precedence over auto format");
            Assert(restored.Settings is { RestoreQueueOnStartup:true, OpenLastDeviceOnStartup:false, StartPage:"Media" } &&
                restored.Settings.Media.Muted && restored.Settings.Audio.Muted, "queue startup excludes capture and respects muted startup");
        }
        foreach (bool missingDevice in new[] { false, true })
        {
            var store = new MirrorDeck.Settings.Persistence.JsonSettingsStore(Path.Combine(Fixture("unavailable-format"), "settings.json"));
            await store.SaveAsync(new MirrorDeckSettings { SelectedVideoDeviceId = missingDevice ? "disconnected" : "fixture", OpenLastDeviceOnStartup = false });
            var enumerator = new TestDevices(Array.Empty<VideoFormatInfo>());
            var vm = new MainViewModel(enumerator, new TestVideo(), enumerator, new TestAudio(), store, new TestLogger());
            await vm.InitializeAsync();
            Assert(vm.SelectedVideoFormat == null && vm.FormatPlaceholder == (missingDevice ? "Select a source" : "Automatic (device default)"), "unavailable modes have an honest nonblank placeholder");
            if (missingDevice) Assert(vm.SelectedVideoDevice == null && enumerator.Queries == 0, "disconnected saved device does not silently switch to another");
            else
            {
                vm.Settings.Output.HdrCaptureEnabled = true;
                vm.Settings.CaptureSourceType = CaptureSourceType.Desktop;
                Assert(vm.MatchCaptureSignal() && vm.Settings.Output.HdrCaptureEnabled,"desktop HDR does not need P010 from the card");
                vm.Settings.CaptureSourceType = CaptureSourceType.VideoDevices;
                vm.SelectedVideoFormat = formats[0];
                vm.VideoFormats.Add(formats[0]);
                Assert(!vm.MatchCaptureSignal() && !vm.Settings.Output.HdrCaptureEnabled && vm.SelectedVideoFormat == formats[0],
                    "missing 10-bit mode retains SDR capture instead of restarting with invalid format");
                vm.Settings.CaptureSourceType=CaptureSourceType.Remote;
                var client=new VideoDeviceInfo("mirrordeck:window:7","Moonlight / Test")
                    { RemoteClient="Moonlight", WindowIdentity="session",WindowProcess=27 };
                vm.UpdateWindowChoices([client,new("mirrordeck:window:8","Notes")]);
                Assert(vm.VideoDevices.Count==1 && vm.SelectedVideoDevice==null,"remote refresh lists only clients and never auto-selects a new window");
                vm.SelectedVideoDevice=client;
                vm.UpdateWindowChoices([client with { Name="Changed" }]);
                Assert(vm.SelectedVideoDevice?.Name=="Changed","a changed title retains the same client");
                vm.UpdateWindowChoices([client with { WindowIdentity="new session" }]);
                Assert(vm.SelectedVideoDevice==null && vm.VideoFormats.Count==0,"a reused window handle cannot replace the selected client");
                vm.SelectedVideoDevice=vm.VideoDevices.Single();
                vm.UpdateWindowChoices([]);
                Assert(vm.SelectedVideoDevice==null && vm.VideoDevices.Count==0,"closed remote clients leave no stale selection");
            }
        }
    }

    private sealed class TestDevices(IReadOnlyList<VideoFormatInfo> formats) : IVideoDeviceEnumerator, IAudioDeviceEnumerator
    {
        public int Queries { get; private set; }
        public Task<IReadOnlyList<VideoDeviceInfo>> GetVideoDevicesAsync(CancellationToken token = default) => Task.FromResult<IReadOnlyList<VideoDeviceInfo>>(new[] { new VideoDeviceInfo("fixture", "Capture card") });
        public Task<IReadOnlyList<VideoFormatInfo>> GetFormatsAsync(VideoDeviceInfo device, CancellationToken token = default) { Queries++; return Task.FromResult(formats); }
        public Task<IReadOnlyList<AudioDeviceInfo>> GetInputDevicesAsync(CancellationToken token = default) => Task.FromResult<IReadOnlyList<AudioDeviceInfo>>(Array.Empty<AudioDeviceInfo>());
        public Task<IReadOnlyList<AudioDeviceInfo>> GetOutputDevicesAsync(CancellationToken token = default) => Task.FromResult<IReadOnlyList<AudioDeviceInfo>>(Array.Empty<AudioDeviceInfo>());
    }

    private static void CheckLookSharing()
    {
        string folder = Fixture("look-sharing");
        string destination = Fixture("look-reader");
        var settings = new MirrorDeckSettings
        {
            SelectedVideoDeviceId="Private-adapter", LastWindowIdentity="Private-window",
            Recording=new() {Folder="Private-folder"},
            Hotkeys=new() {Mute="F10"}, SelectedAudioInputDeviceId="Private-sound",
            Picture=new() {Mix=.36,View=ComparisonView.Split,Protection=ProtectionRegion.Custom},
            Color=new() {Lut="Private-look.cube",Temperature=.6},
            Scaling=new() {Filter=ScalingFilter.Dlss45},
            Chain=new() { Enabled=true,Layout=ChainLayout.Graph }
        };
        var node=new EffectLayer {Kind=EffectKind.Color,Color=settings.Color.Copy(),X=120,Y=270};
        settings.Chain.Nodes.Add(node);
        settings.Chain.Connect(node.Id,0);
        settings.Chain.Layers.Add(new() {Kind=EffectKind.Neural});
        string file=Path.Combine(folder,"shared.mdlook");
        var snapshot=PictureLook.Capture(settings);
        Directory.CreateDirectory(Path.Combine(folder,"luts"));
        var lut=CubeLut.StoragePath(folder,settings.Color.Lut);
        File.WriteAllText(lut,"TITLE Private-data\n# Private-path\nLUT_3D_SIZE 2\n0 0 0\n1 0 0\n0 1 0\n1 1 0\n0 0 1\n1 0 1\n0 1 1\n.3456 .2 1\n");
        LookFile.Save(file,folder,snapshot,true);
        using (var archive = System.IO.Compression.ZipFile.OpenRead(file))
        {
            Assert(archive.Entries.Count==2,"one table shared by graph and standard look");
            foreach (var entry in archive.Entries)
            {
                using var reader=new StreamReader(entry.Open());
                var data = entry.FullName+reader.ReadToEnd();
                Assert(!data.Contains("Private") && !data.Contains("F10") && !data.Contains("Audio") &&
                    !data.Contains("Recording") && !data.Contains("Device"),"no identifiers, metadata or unrelated settings in "+entry.Name);
            }
        }
        var look=LookFile.Read(file,destination);
        Assert(look.Picture.View==ComparisonView.Enhanced && look.Picture.Mix==.36 && look.Chain.Route.Single()==node.Id &&
            look.Chain.Nodes.Single().Color.Lut==look.Color.Lut && look.Chain.Nodes.Single().X==120,"look retains color and graph route, not temporary split view");
        var table=CubeLut.StoragePath(destination,look.Color.Lut!);
        Assert(CubeLut.Read(lut).Rgba.SequenceEqual(CubeLut.Read(table).Rgba),"color samples round-trip at shader precision");
        _=LookFile.Read(file,destination);
        Assert(Directory.GetFiles(Path.GetDirectoryName(table)!).Length==1,"reopening a look reuses its table");
        var vm = new MainViewModel(null!,new TestVideo(),null!,new TestAudio(),null!,new TestLogger(),new PreviewGpuInfo("Integrated",false,false));
        vm.Settings.Audio.Volume=.63;
        vm.Settings.Picture.View=ComparisonView.Original;
        var previous=PictureLook.Capture(vm.Settings);
        vm.ApplyPictureLook(look,"demo");
        Assert(vm.Settings.Scaling.Filter==ScalingFilter.FsrEasu && !vm.Settings.Chain.Layers.Single().Enabled &&
            vm.StatusText.Contains("fallback") && vm.Settings.Audio.Volume==.63 && vm.Settings.Color.Temperature==.6,
            "look applies with explicit adapter fallback and original audio");
        vm.ApplyPictureLook(previous,"undo",true);
        Assert(vm.Settings.Picture.View==ComparisonView.Original && vm.Settings.Color.Temperature==0 && vm.Settings.Chain.Nodes.Count==0,
            "undo restores previous picture and original comparison mode");
        File.WriteAllText(table,"untouched");
        bool Rejected()
        {
            try { LookFile.Read(file,destination); return false; }
            catch (InvalidDataException) { return true; }
        }
        Assert(Rejected() && File.ReadAllText(table)=="untouched","no replacement of conflicting local table");
        LookFile.Save(file,folder,snapshot,false);
        Assert(LookFile.Read(file,destination).Colors().All(c=>c.Lut==null) &&
            snapshot.Color.Lut=="Private-look.cube" && settings.Picture.View==ComparisonView.Split,
            "look export can omit every table without affecting edits");
        using (var zip=System.IO.Compression.ZipFile.Open(file,System.IO.Compression.ZipArchiveMode.Update))
            zip.CreateEntry("../Unexpected.cube");
        Assert(Rejected() && !File.Exists(Path.Combine(destination,"Unexpected.cube")),"unrecognized ZIP entries rejected without extraction");
        using (var zip=System.IO.Compression.ZipFile.Open(file,System.IO.Compression.ZipArchiveMode.Update))
        {
            zip.GetEntry("../Unexpected.cube")!.Delete();
            zip.GetEntry("look.json")!.Delete();
            using var writer=new StreamWriter(zip.CreateEntry("look.json").Open());
            writer.Write("{\"Format\":\"MirrorDeck.Picture/1\",\"Look\":{\"Audio\":{}}}");
        }
        Assert(Rejected(),"full profiles cannot be loaded as shared looks");
    }

    private static void CheckMediaQueue()
    {
        string folder = Fixture("playlists");
        Directory.CreateDirectory(Path.Combine(folder, "luts"));
        File.WriteAllText(CubeLut.StoragePath(folder, "Warm-AD9FBE62C3.cube"), "");
        File.WriteAllText(CubeLut.StoragePath(folder, "Paper.cube"), "");
        var looks = MainWindow.GetLooks(folder, "Snow.cube");
        Assert(looks.Select(x => x.Name).SequenceEqual(["None", "Paper", "Warm", "Missing: Snow"]) &&
            looks[2].Id == "Warm-AD9FBE62C3.cube" && looks[3].Id == "Snow.cube",
            "LUT picker shows readable names while retaining stable and missing file IDs");
        Assert(MainWindow.GetLooks(folder,"PAPER.cube")[1].Id=="PAPER.cube",
            "LUT picker preserves saved ID across case-only file changes");
        string path = Path.Combine(folder,"clip.mp4"), list = Path.Combine(folder,"test.m3u");
        File.WriteAllText(path, "");
        Assert(!MediaQueue.Expand(@"\\host.invalid\share\movie.mp4").Any() && !MediaQueue.Expand(@"\\?\C:\movie.mp4").Any() &&
            !MediaQueue.Expand(Path.Combine(folder, "not-video.exe")).Any(),
            "startup and drops ignore unsupported, device and remote paths");
        File.WriteAllText(Path.ChangeExtension(path,".vtt"), "WEBVTT");
        File.WriteAllLines(list, ["#EXTM3U","clip.mp4","clip.mp4","test.m3u","//server.invalid/share/a.mp4",
            @"\\server.invalid\stream\b.mp4","https://user:pass@host.invalid/file","file://host.invalid/link",
            "https://video.invalid/a?token=hidden","https://video.invalid/b"]);
        var items = MediaQueue.Expand(list).ToArray();
        Assert(items.Length == 4 && items[0].Path == path && items[1].Subtitle!.EndsWith(".vtt"),
            "M3U resolves local paths and captions, skips nested lists, UNC and credentials");
        Assert(items[0] != items[1],"duplicate queue entries have independent identity");
        Assert(MediaQueue.NetworkHosts(items).SequenceEqual(["video.invalid"]) &&
            MediaQueue.NetworkHosts(MediaQueue.Expand("https://direct.invalid/stream")).Length == 0,
            "playlist consent lists unique hosts without tokens; explicit URLs are direct");
        File.WriteAllText(list,"#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=5000\nhttps://video.invalid/variant.m3u8");
        bool blocked = false;
        try { _ = MediaQueue.Expand(list).ToArray(); } catch (InvalidDataException) { blocked = true; }
        Assert(blocked, "a local HLS manifest cannot silently connect to another source");
        MediaQueue.SaveQueue(folder,items,items[1]);
        string history = Path.Combine(folder,"media-queue.json");
        var local = MediaQueue.RestoreQueue(folder);
        Assert(local.Selected==1 && local.Entries.Length==2 && local.Entries[1].Subtitle!.EndsWith(".vtt") &&
            !File.ReadAllText(history).Contains("video.invalid"), "local queue restores the playing duplicate and omits stream URLs");
        MediaQueue.SaveQueue(folder,items,null);
        Assert(MediaQueue.RestoreQueue(folder).Selected == -1,"a closed preview stays stopped on queue restore");
        string jobs=Path.Combine(folder,"draft.mdqueue");
        var visual=PreviewRenderSettings.From(new() { GraphicsAdapter="old-adapter",Recording=new(){Folder="old-folder",BitRate=51} });
        visual.Picture.View=ComparisonView.Split;
        visual.Color.Temperature=.25;
        var item=new ExportRequest(path,visual,1080,1,8,ExportSound.Selected,true,items[0].Subtitle,true,[1,2]);
        ExportQueueFile.Save(jobs,[item,item with { Height=2160,End=9 }]);
        var reopened=ExportQueueFile.Load(jobs,folder,"new-adapter");
        Assert(reopened.Length==2 && reopened[0].Height==1080 && reopened[1].Height==2160 &&
            reopened[0].Settings.Color.Temperature==.25 && reopened[1].Settings.Picture.View==ComparisonView.Split &&
            reopened[0].AudioTracks!.SequenceEqual([1,2]) && reopened[0].Sidecar==items[0].Subtitle &&
            reopened[0].Settings.Recording.BitRate==51 && reopened[1].End==9,"save and reopen unfinished exports with per-job trims, tracks and pictures");
        Assert(reopened[0].Settings.GraphicsAdapter=="new-adapter" && reopened[0].Settings.Recording.Folder==folder &&
            !File.ReadAllText(jobs).Contains("old-folder") && !File.ReadAllText(jobs).Contains("old-adapter"),
            "export queues use this PC's adapter and output folder");
        reopened[0].Settings.Color.Temperature=.8;
        Assert(reopened[1].Settings.Color.Temperature==.25,"each loaded job has independent picture settings");
        foreach (var bad in new[]{item with {End=.5},item with {Input="https://example.invalid/test.mp4"},
            item with {Sidecar=path},item with {Height=32000}, item with {AudioTracks=[-1]}})
        {
            bool rejected=false;
            try { ExportQueueFile.Save(jobs,[bad]); } catch(InvalidDataException) { rejected=true; }
            Assert(rejected && ExportQueueFile.Load(jobs,folder,"").Length==2,"invalid job does not replace the existing queue");
        }
        Assert(MainWindow.TrimSeconds("1:02:03.25")==3723.25 && MainWindow.TrimSeconds("1:05.5")==65.5 &&
            MainWindow.TrimSeconds("8.1")==8.1,"export trims accept timestamps and decimal seconds");
        foreach(string invalid in new[]{"1:60","::3","-2","1:30:98","NaN","1.5:20"})
        {
            bool rejected=false;
            try { MainWindow.TrimSeconds(invalid); } catch(FormatException) { rejected=true; }
            Assert(rejected,"reject invalid trim: "+invalid);
        }
        File.Delete(path);
        bool missing=false;
        try { ExportQueueFile.Load(jobs,folder,""); } catch(InvalidDataException) { missing=true; }
        Assert(missing,"reopening a queue verifies each source is local and available");
        Assert(MediaQueue.RestoreQueue(folder).Entries.Length==0,"missing files are not silently replaced");
        MediaQueue.ForgetHistory(folder);
        Assert(!File.Exists(history),"clear playback history removes the saved queue");
    }

    private static void CheckGpuPolicy()
    {
        var dual = new MainViewModel(null!, new TestVideo(), null!, new TestAudio(), null!, new TestLogger(),
            new("RTX test",true,false,true,"nvidia"), new PreviewGpuInfo("Radeon test",false,true,true,"amd"));
        dual.Settings.Scaling.Filter = ScalingFilter.Dlss45;
        dual.GraphicsAdapter = "amd";
        Assert(dual.Gpu.Name=="Radeon test" && dual.ScalingFilters.Contains(ScalingFilter.Fsr41) &&
            !dual.ScalingFilters.Any(PreviewGpu.IsDlss) && !dual.LayerKinds.Contains(EffectKind.Neural) &&
            dual.Settings.Scaling.Filter==ScalingFilter.FsrEasu && PreviewRenderSettings.From(dual.Settings).GraphicsAdapter=="amd",
            "changing adapter updates the filter list, chain and preview together");
        dual.Settings = new MirrorDeckSettings { GraphicsAdapter="unplugged" };
        Assert(dual.GraphicsAdapter=="" && dual.Gpu.Id=="nvidia" && dual.ScalingFilters.Contains(ScalingFilter.Dlss5),
            "missing GPU safely falls back to high performance adapter");
        foreach (var gpu in new[] { new MirrorDeck.Rendering.PreviewGpuInfo("AMD Radeon", false), new("Intel Arc", false), new("NVIDIA GTX 1080", false), new("NVIDIA RTX 2060", true) })
        {
            var vm = new MainViewModel(null!, new TestVideo(), null!, new TestAudio(), null!, new TestLogger(), gpu);
            Assert(vm.ScalingFilters.Contains(ScalingFilter.Dlss45) == gpu.SupportsDlss && vm.ScalingFilters.Contains(ScalingFilter.Dlss5) == gpu.SupportsDlss, gpu.Name + " has the correct DLSS filter list");
            foreach (var filter in new[] { ScalingFilter.Dlss45, ScalingFilter.Dlss5 })
            {
                vm.Settings = new() { Scaling = new() { Filter = filter } };
                Assert(vm.Settings.Scaling.Filter == (gpu.SupportsDlss ? filter : ScalingFilter.FsrEasu), gpu.Name + " profile loading validates " + filter);
            }
        }
    }

    private static async Task CheckAtomicSettingsAsync()
    {
        string path = Path.Combine(Fixture("autosave"), "MirrorDeck.settings.json");
        var store = new MirrorDeck.Settings.Persistence.JsonSettingsStore(path);
        var settings = new MirrorDeckSettings();
        var saves = new List<Task>();
        for (int i = 0; i < 12; i++)
        {
            settings.Scaling.Neural.Intensity = i / 10.0;
            saves.Add(store.SaveAsync(settings));
        }
        await Task.WhenAll(saves);
        var restored = await store.LoadAsync();
        Assert(restored.Scaling.Neural.Intensity == 1.1, "overlapping autosaves persist the latest complete snapshot");
        string before = Hash(path);
        settings.Scaling.Sharpness = double.NaN;
        try { await store.SaveAsync(settings); throw new Exception("Invalid JSON value unexpectedly saved"); }
        catch (ArgumentException) { }
        Assert(Hash(path) == before, "invalid settings cannot truncate the last good save");
    }

    private static void CheckOptionalInstall()
    {
        string path = Fixture("optional-reshade");
        foreach (string name in new[] { "dlss5-feed.addon64", "renodx-dlss5.addon64", "nvngx_dlss.dll", "nvngx_dlssnr.dll", "ReShade.ini", "ReShadePreset.ini", "reshade-shaders/Shaders/DLSS5_Feed.fx" })
        {
            string file = Path.Combine(path, name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "fixture");
        }
        var service = new DlssInstallerService(path);
        Assert(!service.CheckStatus().IsPresent && service.CheckStatus().Message.Contains("optional"), "no ReShade runtime is a normal optional-install state");
        File.Copy(runtime, Path.Combine(path, "dxgi.dll"));
        Assert(service.CheckStatus().IsPresent, "installing ReShade reuses the preserved components");
    }

    private static void CheckUninstall()
    {
        string path = Fixture("preservation");
        var preserved = new Dictionary<string, string>();
        foreach (string name in new[] { "dlss5-feed.addon64", "renodx-dlss5.addon64", "nvngx_dlss.dll", "nvngx_dlssnr.dll",
            "ReShade.ini", "ReShadePreset.ini", "MirrorDeck.settings.json", "preview-render-settings.json",
            "reshade-shaders/Shaders/DLSS5_Feed.fx", "reshade-shaders/Textures/test.png", "presets/custom.ini", "d3dcompiler_47.dll" })
        {
            string file = Path.Combine(path, name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "preserved payload " + name);
            preserved.Add(file, Hash(file));
        }
        foreach (string name in new[] { "dxgi.dll", "d3d11.dll", "d3d10.dll" })
            File.Copy(runtime, Path.Combine(path, name));
        Assert(ReShadeUninstaller.Uninstall(path) == 3, "all three recognized ReShade proxy names removed");
        Assert(new[] { "dxgi.dll", "d3d11.dll", "d3d10.dll" }.All(name => !File.Exists(Path.Combine(path, name))), "no active ReShade proxy remains");
        Assert(preserved.All(pair => File.Exists(pair.Key) && Hash(pair.Key) == pair.Value), "every add-on, preset, shader, settings and model file preserved byte-for-byte");
        Assert(Directory.GetFiles(Path.Combine(path, "ReShade-runtime-backups"), "*.dll", SearchOption.AllDirectories)
            .All(file => Hash(file) == Hash(runtime)), "recoverable runtime backup preserved byte-for-byte");
        Assert(ReShadeUninstaller.Uninstall(path) == 0, "repeated uninstall is harmless");
        Assert(!new DlssInstallerService(path).CheckStatus().IsPresent, "status no longer reports ReShade installed");
    }

    private static void CheckLockedFiles()
    {
        string path = Fixture("locked");
        File.Copy(runtime, Path.Combine(path, "dxgi.dll"));
        File.Copy(runtime, Path.Combine(path, "d3d11.dll"));
        bool failed = false;
        using (var locked = new FileStream(Path.Combine(path, "d3d11.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try { ReShadeUninstaller.Uninstall(path); }
            catch (IOException) { failed = true; }
        }
        Assert(failed && File.Exists(Path.Combine(path, "dxgi.dll")) && File.Exists(Path.Combine(path, "d3d11.dll")),
            "locked runtime fails without removing any proxy");
    }

    private static void CheckUnrelatedDll()
    {
        string path = Fixture("unrelated");
        File.Copy(typeof(Program).Assembly.Location, Path.Combine(path, "dxgi.dll"));
        string hash = Hash(Path.Combine(path, "dxgi.dll"));
        bool failed = false;
        try { ReShadeUninstaller.Uninstall(path); }
        catch (InvalidOperationException) { failed = true; }
        Assert(failed && Hash(Path.Combine(path, "dxgi.dll")) == hash, "unrecognized dxgi.dll is never removed");
        File.Move(Path.Combine(path, "dxgi.dll"), Path.Combine(path, "d3d11.dll"));
        File.Copy(runtime, Path.Combine(path, "dxgi.dll"));
        Assert(ReShadeUninstaller.Uninstall(path) == 1 && Hash(Path.Combine(path, "d3d11.dll")) == hash,
            "unrelated Direct3D DLL is preserved while ReShade is removed");
    }

    private static void CheckReinstall()
    {
        string path = Fixture("reinstall");
        var files = new[] { "dlss5-feed.addon64", "renodx-dlss5.addon64", "nvngx_dlss.dll", "nvngx_dlssnr.dll",
            "ReShade.ini", "ReShadePreset.ini", "reshade-shaders/Shaders/DLSS5_Feed.fx" };
        foreach (string name in files)
        {
            string file = Path.Combine(path, name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "existing custom content");
        }
        File.Copy(runtime, Path.Combine(path, "dxgi.dll"));
        var installer = new DlssInstallerService(path);
        Assert(installer.CheckStatus().IsPresent, "complete installation recognized");
        ReShadeUninstaller.Uninstall(path);
        File.Copy(runtime, Path.Combine(path, "dxgi.dll"));
        Assert(installer.CheckStatus().IsPresent && files.All(name => File.ReadAllText(Path.Combine(path, name)) == "existing custom content"),
            "restoring runtime reuses all existing settings and add-ons");
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject node) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static async Task CheckMaintenanceAsync()
    {
        var video = new TestVideo();
        var audio = new TestAudio();
        var vm = new MainViewModel(null!, video, null!, audio, null!, new TestLogger());
        vm.SelectedVideoDevice = new VideoDeviceInfo("test", "Test capture");
        vm.SelectedAudioInputDevice = new AudioDeviceInfo("test-audio", "Test audio", AudioDeviceDirection.Input);
        Task starting = vm.StartVideoAsync(0, 1280, 720);
        Task maintaining = vm.BeginRuntimeMaintenanceAsync();
        Assert(!maintaining.IsCompleted, "runtime maintenance waits for an in-flight preview start");
        video.Ready.SetResult();
        await Task.WhenAll(starting, maintaining);
        Assert(!video.IsRunning, "preview is stopped after its in-flight start finishes");
        int starts = video.Starts;
        await vm.StartVideoAsync(0, 1280, 720);
        await vm.StartAudioAsync();
        Assert(video.Starts == starts && audio.Starts == 0, "preview and audio cannot restart during runtime maintenance");
        vm.EndRuntimeMaintenance();
        await vm.StartVideoAsync(0, 1280, 720);
        Assert(video.IsRunning && video.Starts == starts + 1, "explicit preview relaunch works after maintenance");
        await vm.StopVideoAsync();
    }

    private sealed class TestVideo : IVideoPreviewSession
    {
        public bool IsRunning { get; private set; }
        public int Starts { get; private set; }
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task StartAsync(VideoDeviceInfo device, VideoFormatInfo? format, nint handle, MirrorDeckSettings settings, CancellationToken token = default)
        { Starts++; await Ready.Task; IsRunning = true; }
        public Task StopAsync(CancellationToken token = default) { IsRunning = false; return Task.CompletedTask; }
        public void Resize(int width, int height) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TestAudio : IAudioPassthroughSession
    {
        public bool IsRunning { get; private set; }
        public int Starts { get; private set; }
        public Task StartAsync(AudioDeviceInfo input, AudioDeviceInfo? output, AudioSettings settings, CancellationToken token = default)
        { Starts++; IsRunning = true; return Task.CompletedTask; }
        public Task StopAsync(CancellationToken token = default) { IsRunning = false; return Task.CompletedTask; }
        public void UpdateSettings(AudioSettings settings) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TestLogger : IAppLogger
    {
        public string LogPath => "test.log";
        public event EventHandler<AppLogEntryEventArgs>? MessageLogged { add { } remove { } }
        public void Info(string message) { }
        public void Error(string message, Exception? exception = null) { }
    }

    private static void CheckWindow()
    {
        // Keep logging and storage inside the test output; do not connect to a capture device.
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "MirrorDeck.portable"), "");
        var app = new App();
        app.InitializeComponent();
        App.ApplySystemTheme();
        var window = new MainWindow();
        var loaded = typeof(MainWindow).GetMethod("MainWindow_Loaded", BindingFlags.Instance | BindingFlags.NonPublic)!;
        window.Loaded -= (RoutedEventHandler)Delegate.CreateDelegate(typeof(RoutedEventHandler), window, loaded);
        var content = (FrameworkElement)window.Content;
        foreach (var size in new[] { new Size(1120, 780), new Size(800, 540) })
        {
            content.Measure(size);
            content.Arrange(new Rect(size));
            content.UpdateLayout();
            foreach (var icon in Descendants<TextBlock>((Border)window.FindName("TopBar")).Where(text => text.FontFamily.Source.Contains("Segoe Fluent Icons")))
            {
                DependencyObject parent = icon;
                while (parent is not Button) parent = VisualTreeHelper.GetParent(parent);
                var button = (Button)parent;
                Rect bounds = icon.TransformToAncestor(button).TransformBounds(new Rect(icon.RenderSize));
                Assert(new Rect(button.RenderSize).Contains(bounds) && icon.ActualWidth >= 16,
                    $"toolbar icon has unclipped space: {button.ToolTip} at {size.Width}x{size.Height}");
            }
            var tabs = Descendants<TabControl>(content).First();
            var hint = (TextBlock)window.FindName("PreviewStartHint");
            var startButton = (Button)window.FindName("StartPreviewButton");
            var viewModel = (MainViewModel)window.DataContext;
            if (viewModel.VideoDevices.Count == 0) viewModel.VideoDevices.Add(new VideoDeviceInfo("fixture", "Capture card"));
            viewModel.SelectedVideoDevice = viewModel.VideoDevices[0];
            viewModel.VideoFormats.Clear();
            viewModel.SelectedVideoFormat = null;
            tabs.SelectedIndex = 0;
            content.UpdateLayout();
            Assert(hint.Text == "Ready to mirror" && startButton.Content as string == "Start preview", "idle preview has a clear start action and status");
            tabs.SelectedItem = window.FindName("MediaPage");
            content.UpdateLayout();
            Assert(startButton.IsEnabled && startButton.Content as string == "Open files",
                "empty media queue offers the file picker as the primary action");
            tabs.SelectedIndex = 0;
            content.UpdateLayout();
            var hintBounds = hint.TransformToAncestor(content).TransformBounds(new Rect(hint.RenderSize));
            var buttonBounds = startButton.TransformToAncestor(content).TransformBounds(new Rect(startButton.RenderSize));
            Assert(new Rect(size).Contains(hintBounds) && hintBounds.Right <= buttonBounds.Left, "start status and button do not overlap at " + size);
            var placeholder = (TextBlock)window.FindName("InputFormatPlaceholder");
            Assert(placeholder.Visibility == Visibility.Visible && placeholder.Text == "Automatic (device default)", "empty format list displays device-default mode");
            viewModel.VideoFormats.Add(new VideoFormatInfo(0, 1920, 1080, 60, "YUY2", "YUV"));
            viewModel.SelectedVideoFormat = viewModel.VideoFormats[0];
            content.UpdateLayout();
            var formatCombo = (ComboBox)window.FindName("InputFormatCombo");
            Assert(placeholder.Visibility == Visibility.Collapsed && Descendants<TextBlock>(formatCombo).Any(text => text.Text.Contains("1920x1080")), "selected format is visibly populated in the combo box");
            var capture = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            capture.Render(content);
            var capturePng = new PngBitmapEncoder(); capturePng.Frames.Add(BitmapFrame.Create(capture));
            using (var captureFile = File.Create(Path.Combine(root, $"capture-{size.Width}x{size.Height}.png"))) capturePng.Save(captureFile);
            var audioInput = (ComboBox)window.FindName("AudioInputCombo");
            var audioOutput = (ComboBox)window.FindName("AudioOutputCombo");
            viewModel.AudioInputDevices.Clear();
            viewModel.AudioInputDevices.Add(new AudioDeviceInfo(AudioDeviceInfo.DirectShowPrefix + "fixture", "AVerMedia Live Gamer 4K capture-card game audio", AudioDeviceDirection.Input));
            viewModel.SelectedAudioInputDevice = viewModel.AudioInputDevices[0];
            viewModel.AudioOutputDevices.Clear();
            viewModel.AudioOutputDevices.Add(new AudioDeviceInfo(AudioDeviceInfo.DefaultOutputId, "Windows default output", AudioDeviceDirection.Output));
            viewModel.SelectedAudioOutputDevice = viewModel.AudioOutputDevices[0];
            var volume = (Slider)window.FindName("AudioVolumeSlider"); volume.Value = .42;
            Assert(viewModel.Settings.Audio.Volume == .42, "audio monitor volume binds live");
            var timing = (Expander)window.FindName("AudioTimingExpander"); timing.IsExpanded = true;
            content.UpdateLayout();
            var delay = (Slider)window.FindName("AudioDelaySlider"); delay.Value = 120;
            Assert(viewModel.Settings.Audio.DelayMilliseconds == 120, "audio timing value binds live");
            var audioAction = (Button)window.FindName("TestAudioButton");
            audioAction.BringIntoView(); content.UpdateLayout();
            var audioBounds = audioAction.TransformToAncestor(content).TransformBounds(new Rect(audioAction.RenderSize));
            Assert(new Rect(size).Contains(audioBounds), "audio actions remain reachable at " + size);
            Assert(Descendants<TextBlock>(content).Any(t => t.Text == "42%"), "audio volume readout updates immediately");
            var audioPng = new PngBitmapEncoder();
            var audioImage = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            audioImage.Render(content); audioPng.Frames.Add(BitmapFrame.Create(audioImage));
            using (var audioFile = File.Create(Path.Combine(root, $"audio-{size.Width}x{size.Height}.png"))) audioPng.Save(audioFile);
            timing.IsExpanded = false;
            tabs.SelectedItem = tabs.Items.Cast<TabItem>().Single(tab => (string)tab.Header == "Advanced");
            content.UpdateLayout();
            Assert(window.FindName("UninstallReShadeButton") == null &&
                !Descendants<TextBlock>(content).Any(text => text.Text.Contains("Install ReShade") || text.Text.Contains("Optional ReShade") || text.Text.Contains("Checking ReShade")),
                $"ReShade installation controls are absent at {size.Width}x{size.Height}");
            Assert(typeof(MainWindow).GetMethod("CheckDlssInstallStatus", BindingFlags.Instance | BindingFlags.NonPublic) == null,
                "startup no longer prompts to install ReShade");
            var image = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            image.Render(content);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(root, $"advanced-{size.Width}x{size.Height}.png"));
            png.Save(file);
        }
        var navigation = Descendants<TabControl>(content).First();
        Assert(window.FindName("FrameGenerationCheckBox") == null, "frame-generation control is removed");
        navigation.SelectedIndex = 1;
        content.UpdateLayout();
        var filters = (ComboBox)window.FindName("ScalingFilterCombo");
        var strength = (Slider)window.FindName("UpscaleStrengthSlider");
        foreach (var filter in new[] { ScalingFilter.SharpBilinear, ScalingFilter.FsrEasu, ScalingFilter.AnimeLineArt })
        {
            filters.SelectedItem = filter;
            content.UpdateLayout();
            Assert(((StackPanel)window.FindName("SpatialControls")).Visibility == Visibility.Visible && strength.ActualHeight > 0,
                filter + " shows its strength control immediately");
            strength.Value = .65;
            Assert(((MainViewModel)window.DataContext).Settings.Scaling.UpscaleStrength == .65,
                filter + " strength binds to saved settings");
        }
        foreach (var size in new[] { new Size(1120, 780), new Size(800, 540) })
        {
            content.Measure(size);
            content.Arrange(new Rect(size));
            content.UpdateLayout();
            var bounds = filters.TransformToAncestor(content).TransformBounds(new Rect(filters.RenderSize));
            Assert(new Rect(size).Contains(bounds), $"scaling filter fits at {size.Width}x{size.Height}");
            var image = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            image.Render(content);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(root, $"scaling-{size.Width}x{size.Height}.png"));
            png.Save(file);
        }
        filters.SelectedItem = ScalingFilter.Bilinear;
        content.UpdateLayout();
        Assert(((StackPanel)window.FindName("SpatialControls")).Visibility == Visibility.Collapsed, "legacy filters hide the inapplicable upscale strength control");
        filters.SelectedItem = ScalingFilter.Dlss45;
        content.UpdateLayout();
        Assert(((MainViewModel)window.DataContext).Settings.Scaling.Filter == ScalingFilter.Dlss45 && ((StackPanel)window.FindName("SpatialControls")).Visibility == Visibility.Collapsed, "native DLSS selection persists and hides the inapplicable spatial strength slider");
        var label = new MirrorDeck.App.Interop.OptionLabelConverter().Convert(ScalingFilter.Dlss45, typeof(string), null!, System.Globalization.CultureInfo.InvariantCulture).ToString()!;
        Assert(label.Contains("DLSS 4.5") && label.Contains("experimental"), "native DLSS has an explicit experimental label");
        var target = (ComboBox)window.FindName("DlssOutputResolutionCombo");
        var dlssSharpness = (Slider)window.FindName("DlssSharpnessSlider");
        var modelCombo = (ComboBox)window.FindName("DlssModelCombo");
        var motionCombo = (ComboBox)window.FindName("DlssMotionQualityCombo");
        var protectionSlider = (Slider)window.FindName("DlssDetailProtectionSlider");
        modelCombo.SelectedItem = DlssModel.L;
        motionCombo.SelectedItem = DlssMotionQuality.High;
        protectionSlider.Value = .37;
        var scaling = ((MainViewModel)window.DataContext).Settings.Scaling;
        Assert(scaling.DlssModel == DlssModel.L && scaling.DlssMotionQuality == DlssMotionQuality.High && scaling.DlssDetailProtection == .37,
            "DLSS model, motion and protection controls bind to settings live");
        dlssSharpness.Value = .63;
        Assert(((MainViewModel)window.DataContext).Settings.Scaling.DlssSharpness == .63, "DLSS sharpness slider binds to saved settings live");
        target.SelectedItem = DlssOutputResolution.P4K;
        content.UpdateLayout();
        Assert(((StackPanel)window.FindName("SuperResolutionControls")).Visibility == Visibility.Visible && ((MainViewModel)window.DataContext).Settings.Scaling.DlssOutputResolution == DlssOutputResolution.P4K,
            "native output resolution is visible and binds to saved settings");
        foreach (var size in new[] { new Size(1120, 780), new Size(800, 540) })
        {
            content.Measure(size);
            content.Arrange(new Rect(size));
            content.UpdateLayout();
            Assert(new Rect(size).Contains(target.TransformToAncestor(content).TransformBounds(new Rect(target.RenderSize))), "native target selector fits at " + size);
            Assert(dlssSharpness.Visibility == Visibility.Visible && dlssSharpness.ActualHeight > 0 && new Rect(size).Contains(dlssSharpness.TransformToAncestor(content).TransformBounds(new Rect(dlssSharpness.RenderSize))), "DLSS sharpness slider fits at " + size);
            var image = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            image.Render(content);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(root, $"native-dlss-{size.Width}x{size.Height}.png"));
            png.Save(file);
            protectionSlider.BringIntoView();
            content.UpdateLayout();
            Assert(new Rect(size).Contains(protectionSlider.TransformToAncestor(content).TransformBounds(new Rect(protectionSlider.RenderSize))), "DLSS detail protection is reachable by scrolling at " + size);
            var controlsImage = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            controlsImage.Render(content);
            var controlsPng = new PngBitmapEncoder();
            controlsPng.Frames.Add(BitmapFrame.Create(controlsImage));
            using var controlsFile = File.Create(Path.Combine(root, $"dlss-controls-{size.Width}x{size.Height}.png"));
            controlsPng.Save(controlsFile);
            target.BringIntoView();
            content.UpdateLayout();
        }
        filters.SelectedItem = ScalingFilter.Dlss5;
        content.UpdateLayout();
        var intensity = (Slider)window.FindName("NrIntensity");
        intensity.Value = 1.25;
        Assert(((MainViewModel)window.DataContext).Settings.Scaling.Neural.Intensity == 1.25, "NR intensity binds live");
        var guard=(ListBox)window.FindName("NrSafetyMode");
        var gain=(Slider)window.FindName("NrSafetyGain");
        var guardHue=(Slider)window.FindName("NrSafetyHue");
        Assert((PictureGuard)guard.SelectedItem==PictureGuard.Off && gain.Value==1,"existing NR gain unchanged by default");
        guard.SelectedItem=PictureGuard.Manual; gain.Value=2.5; guardHue.Value=.75;
        var nr=PreviewRenderSettings.From(((MainViewModel)window.DataContext).Settings).Scaling.Neural;
        Assert(nr.ResolveGuard().Hue==.75 && nr.Gain==2.5,"manual picture guard reaches the renderer");
        guard.SelectedItem=PictureGuard.Auto;
        Assert(guardHue.Value==.75,"automatic mode remembers manual sliders");
        guard.SelectedItem=PictureGuard.Off; gain.Value=1;
        Assert(((StackPanel)window.FindName("NeuralControls")).Visibility == Visibility.Visible, "NR controls appear only for DLSS 5");
        foreach (var size in new[] { new Size(1120, 780), new Size(800, 540) })
        {
            content.Measure(size); content.Arrange(new Rect(size)); content.UpdateLayout();
            filters.BringIntoView(); content.UpdateLayout();
            var image = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            image.Render(content);
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(root, $"native-nr-{size.Width}x{size.Height}.png")); png.Save(file);
            var blend = (Slider)window.FindName("NrBlend");
            blend.BringIntoView(); content.UpdateLayout();
            Assert(new Rect(size).Contains(blend.TransformToAncestor(content).TransformBounds(new Rect(blend.RenderSize))), "NR controls reachable by scrolling at " + size);
        }
        var passesCombo = (ComboBox)window.FindName("NeuralPassesCombo");
        foreach (int passes in new[] { 2, 3, 4, 1 })
        {
            passesCombo.SelectedValue = passes;
            Assert(((MainViewModel)window.DataContext).Settings.Scaling.Neural.Passes == passes, "NR passes bind live: " + passes);
        }
        var originalModel = window.DataContext;
        var amdModel = new MainViewModel(null!, new TestVideo(), null!, new TestAudio(), null!, new TestLogger(), new PreviewGpuInfo("AMD test adapter", false, true));
        window.DataContext = amdModel;
        var fsrCombo = (ComboBox)window.FindName("ScalingFilterCombo");
        fsrCombo.SelectedItem = ScalingFilter.Fsr41;
        content.UpdateLayout();
        Assert(((StackPanel)window.FindName("FsrControls")).Visibility == Visibility.Visible && amdModel.Settings.Scaling.Filter == ScalingFilter.Fsr41, "FSR controls appear for a supported AMD runtime");
        Assert(!amdModel.ScalingFilters.Any(PreviewGpu.IsDlss), "AMD FSR UI keeps DLSS hidden");
        foreach (var size in new[] { new Size(1120,780), new Size(800,540) })
        {
            content.Measure(size); content.Arrange(new Rect(size)); content.UpdateLayout();
            var panel = (StackPanel)window.FindName("FsrControls");
            var sharp = Descendants<Slider>(panel).Single();
            sharp.Value = .42;
            Assert(amdModel.Settings.Scaling.FsrSharpness == .42, "FSR sharpness binds live at " + size);
            sharp.BringIntoView(); content.UpdateLayout();
            Assert(new Rect(size).Contains(sharp.TransformToAncestor(content).TransformBounds(new Rect(sharp.RenderSize))), "FSR controls remain reachable at " + size);
            var image = new RenderTargetBitmap((int)size.Width,(int)size.Height,96,96,PixelFormats.Pbgra32); image.Render(content);
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(root,$"fsr-{size.Width}x{size.Height}.png")); png.Save(file);
        }
        navigation.SelectedItem = navigation.Items.Cast<TabItem>().Single(tab => (string)tab.Header == "Display");
        content.UpdateLayout();
        var hdr = Descendants<CheckBox>(content).Single(box => box.Content as string == "HDR capture");
        var hdrEffects = (CheckBox)window.FindName("HdrEffects");
        Assert(hdrEffects.IsChecked==false && hdrEffects.Visibility==Visibility.Collapsed,"HDR effects start off and are hidden in SDR");
        var card = (StackPanel)window.FindName("CardSignalOptions");
        Assert(card.Visibility == Visibility.Collapsed,"10-bit controls are hidden in the SDR path");
        Assert(hdr.IsChecked == false, "HDR is opt-in in the settings UI");
        hdr.IsChecked = true;
        Assert(amdModel.Settings.Output.HdrCaptureEnabled, "HDR capture checkbox binds to saved settings");
        hdrEffects.IsChecked=true;
        Assert(hdrEffects.Visibility==Visibility.Visible && PreviewRenderSettings.From(amdModel.Settings).Output.HdrEffects,
            "HDR effects apply through render settings without a new device format");
        hdrEffects.IsChecked=false;
        content.UpdateLayout();
        var signal = (ComboBox)window.FindName("CardSignal");
        Assert(card.Visibility == Visibility.Visible && signal.SelectedIndex == 0,"raw P010 defaults to HDR10/PQ");
        signal.SelectedIndex = 1;
        ((CheckBox)window.FindName("FullP010")).IsChecked = true;
        Assert(amdModel.Settings.Output is { InputTransfer: CardTransfer.Hlg, FullRangeP010: true } &&
            PreviewRenderSettings.From(amdModel.Settings).Output.InputTransfer == CardTransfer.Hlg,"card range and HLG binding reach the preview");
        foreach (var size in new[] { new Size(1120,780),new Size(800,540) })
        {
            content.Measure(size); content.Arrange(new Rect(size)); content.UpdateLayout();
            hdr.BringIntoView(); content.UpdateLayout();
            Assert(new Rect(size).Contains(hdr.TransformToAncestor(content).TransformBounds(new Rect(hdr.RenderSize))), "HDR controls fit at " + size);
            var image = new RenderTargetBitmap((int)size.Width,(int)size.Height,96,96,PixelFormats.Pbgra32); image.Render(content);
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(root,$"hdr-{size.Width}x{size.Height}.png")); png.Save(file);
        }
        window.DataContext = originalModel;
        navigation.SelectedItem = navigation.Items.Cast<TabItem>().Single(tab => (string)tab.Header == "Updates");
        foreach (var size in new[] { new Size(1120, 780), new Size(800, 540) })
        {
            content.Measure(size); content.Arrange(new Rect(size)); content.UpdateLayout();
            var check = Descendants<Button>(content).Single(button => button.Content as string == "Check for updates");
            Assert(new Rect(size).Contains(check.TransformToAncestor(content).TransformBounds(new Rect(check.RenderSize))), "Updates controls fit at " + size);
            Assert(!window.Updates.CanInstall && !window.Updates.CanDownload, "cannot install before a verified update");
            var image = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            image.Render(content);
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(root, $"updates-{size.Width}x{size.Height}.png")); png.Save(file);
        }
        foreach (bool light in new[] { false, true })
        {
            app.Resources["TextBrush"] = new SolidColorBrush(light ? Colors.Black : Colors.White);
            app.Resources["PopupBrush"] = new SolidColorBrush(light ? Colors.White : Color.FromRgb(36, 36, 36));
            var tip = new ToolTip { Content = "Preview fullscreen", Style = (Style)app.FindResource(typeof(ToolTip)) };
            tip.Measure(new Size(400, 100)); tip.Arrange(new Rect(tip.DesiredSize)); tip.UpdateLayout();
            var text = Descendants<TextBlock>(tip).First();
            Assert(text.Text == "Preview fullscreen" && ((SolidColorBrush)text.Foreground).Color != ((SolidColorBrush)tip.Background).Color,
                "tooltip text has contrasting foreground in " + (light ? "light" : "dark") + " theme");
            var image = new RenderTargetBitmap((int)Math.Ceiling(tip.ActualWidth), (int)Math.Ceiling(tip.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            image.Render(tip);
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(root, "tooltip-" + light + ".png")); png.Save(file);
        }
        var vm = (MainViewModel)window.DataContext;
        vm.SelectedVideoDevice = new VideoDeviceInfo("fixture", "Fixture device");
        typeof(MainWindow).GetField("_previewWasOpened", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(window, true);
        var schedule = typeof(MainWindow).GetMethod("SchedulePreviewRestart", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var timer = (System.Windows.Threading.DispatcherTimer)typeof(MainWindow).GetField("_videoRestartTimer", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
        schedule.Invoke(window, new object[] { false });
        Assert(!timer.IsEnabled, "settings changes do not reopen a manually closed preview");
        schedule.Invoke(window, new object[] { true });
        Assert(timer.IsEnabled, "explicit open can relaunch a closed preview");
        timer.Stop();
        ((System.Windows.Threading.DispatcherTimer)typeof(MainWindow).GetField("_previewSettingsPublishTimer", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!).Stop();
        CheckStudioUi(window, vm, content, navigation);
    }

    private static void CheckStudioUi(MainWindow window, MainViewModel vm, FrameworkElement content, TabControl tabs)
    {
        static void Pump(int ms)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            var tick = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
            tick.Tick += (_, _) => { tick.Stop(); frame.Continue = false; };
            tick.Start(); System.Windows.Threading.Dispatcher.PushFrame(frame);
        }
        void Snapshot(string name)
        {
            content.UpdateLayout();
            var drawing = new DrawingVisual();
            using (var dc = drawing.RenderOpen())
            {
                var bounds = new Rect(content.RenderSize);
                dc.DrawRectangle((Brush)window.FindResource("AppBackgroundBrush"), null, bounds);
                dc.DrawRectangle(new VisualBrush(content), null, bounds);
            }
            var image = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            image.Render(drawing);
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(root, name + ".png")); png.Save(file);
        }
        window.ShowInTaskbar = false; window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -20000; window.Top = -20000;
        window.Width = 900; window.Height = 660;
        vm.Settings.Appearance.Theme = DeckTheme.Dark;
        vm.RefreshSettingsBindings();
        App.UseAppearance(vm.Settings.Appearance);
        window.Show();
        Pump(120);
        tabs.SelectedIndex = 0;
        Pump(300);
        ((ScrollViewer)((TabItem)tabs.SelectedItem).Content).ScrollToTop();
        Pump(30);
        Snapshot("studio");
        var oldView = vm.Settings.Picture.View;
        vm.Settings.Picture.View = ComparisonView.Original;
        var pictureContext = (Button)window.FindName("PictureContext");
        tabs.SelectedItem = window.FindName("ImagePage");
        Pump(280);
        Assert(pictureContext.IsVisible && (string)pictureContext.Content == "Viewing original", "image page identifies an overridden look");
        Snapshot("picture-context");
        pictureContext.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump(280);
        Assert(tabs.SelectedItem == window.FindName("ComparePage") && !pictureContext.IsVisible,"picture context returns to the active control");
        vm.Settings.Picture.View = oldView;
        tabs.SelectedIndex = 0;
        Pump(260);
        var target = tabs.Items.Cast<TabItem>().Single(t => (string)t.Header == "Appearance");
        tabs.SelectedItem = target;
        Pump(62);
        var highlight = (Border)target.Template.FindName("Marker", target);
        var outgoing = (Border)tabs.Template.FindName("Outgoing", tabs);
        Snapshot("transition");
        if (SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast)
            Assert(highlight.RenderTransform is TranslateTransform, "selection indicator animates");
        tabs.SelectedIndex = 0; Pump(35); tabs.SelectedItem = target; Pump(420);
        Assert(outgoing.Background == null && Math.Abs(highlight.RenderTransform.Value.OffsetY) < .01, "interrupted navigation releases the old page and lands on its target");
        Snapshot("appearance");
        var motion = Descendants<ListBox>(content).Single(box => box.ItemsSource?.GetType() == typeof(DeckMotion[]));
        motion.SelectedItem = DeckMotion.Off;
        Assert(vm.Settings.Appearance.Motion == DeckMotion.Off, "reduced motion persists");
        foreach (TabItem item in tabs.Items)
        {
            tabs.SelectedItem = item; Pump(20);
            if (item.Content is ScrollViewer scroller) { scroller.ScrollToTop(); Pump(20); }
            if ((string)item.Header == "Shortcuts")
            {
                var assign = typeof(MainWindow).GetMethod("AssignShortcut",BindingFlags.NonPublic | BindingFlags.Instance)!;
                Assert(!(bool)assign.Invoke(window,new object?[]{"Mute","Shift+Control+R",null})!,"equivalent shortcut combination conflict rejected");
                Assert((bool)assign.Invoke(window,new object?[]{"Mute","Ctrl+F8",null})! && vm.Settings.Hotkeys.Mute=="Ctrl+F8","shortcut recorder updates settings");
                var button = Descendants<Button>(content).First(b=>b.Tag as string=="Mute" && b.Content is string);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert((string)button.Content=="Press keys...","shortcut button enters listening state");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert((string)button.Content=="Ctrl+F8","cancel retains prior shortcut");
                var reset = Descendants<Button>(content).First(b=>b.Tag as string=="Mute" && b.Content is TextBlock);
                reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert(vm.Settings.Hotkeys.Mute=="Ctrl+M","restore individual shortcut");
            }
            Assert(outgoing.Background == null, "reduced motion switches immediately: " + item.Header);
            foreach (var combo in Descendants<ComboBox>(content).Where(c => c.IsVisible && c.SelectedItem != null && c.DisplayMemberPath.Length > 0))
            {
                string? expected = combo.SelectedItem.GetType().GetProperty(combo.DisplayMemberPath)?.GetValue(combo.SelectedItem)?.ToString();
                Assert(expected == null || Descendants<TextBlock>(combo).Any(t => t.Text == expected),
                    "selected label matches " + combo.DisplayMemberPath + " in " + item.Header + "/" + combo.Name);
            }
            Snapshot("page-" + item.Header.ToString()!.Replace(" ", ""));
            if ((string)item.Header == "Capture + Audio")
            {
                var refresh = typeof(MainWindow).GetMethod("RefreshRecording",BindingFlags.Instance|BindingFlags.NonPublic)!;
                var selector = (ListBox)window.FindName("SourceType");
                var format = (ComboBox)window.FindName("InputFormatCombo");
                var captureLimit = (ListBox)window.FindName("CaptureRate");
                Assert(format.IsVisible && !captureLimit.IsVisible,"video devices show hardware formats only");
                vm.Settings.CaptureSourceType=CaptureSourceType.Desktop;
                vm.RefreshSettingsBindings(); Pump(45);
                Assert(!format.IsVisible && captureLimit.IsVisible && (int)captureLimit.SelectedValue==60,"desktop capture shows its real rate limit");
                captureLimit.SelectedIndex=2; Pump(10);
                Assert(vm.Settings.CaptureOverlay.DesktopFps==120,"desktop rate segments update the saved value");
                captureLimit.SelectedIndex=1;
                Snapshot("desktop-rate");
                foreach (var state in new[]{new PreviewStatus{SharingCamera=true},new PreviewStatus{Recording=new(RecorderState.Recording,120)}})
                {
                    refresh.Invoke(window,[state]); Pump(35);
                    Assert(!selector.IsEnabled && captureLimit.IsEnabled && ((Button)window.FindName("SourceBusy")).IsVisible &&
                            !((Button)window.FindName("RestartPreviewButton")).IsEnabled,
                            "active output locks source selection but not live frame rate");
                }
                Snapshot("capture-locked");
                refresh.Invoke(window,[null]); Pump(30);
                Assert(selector.IsEnabled && ((Button)window.FindName("RestartPreviewButton")).IsEnabled,"output stop unlocks controls");
                vm.Settings.CaptureSourceType=CaptureSourceType.Remote;
                vm.RefreshSettingsBindings(); Pump(45);
                var previous=vm.SelectedVideoDevice;
                vm.SelectedVideoDevice=null;
                var guides=(Expander)window.FindName("ClientGuides");
                guides.IsExpanded=true; Pump(50);
                Assert(guides.IsVisible && !((Button)window.FindName("ShowClient")).IsEnabled,"client setup links are separate from live remote actions");
                Snapshot("remote-setup");
                guides.IsExpanded=false; vm.SelectedVideoDevice=previous;
                vm.Settings.CaptureSourceType=CaptureSourceType.VideoDevices;
                vm.RefreshSettingsBindings(); Pump(45);
            }
            if ((string)item.Header=="Export")
            {
                var request = new ExportRequest(Path.GetFullPath("artifacts/studio-testsrc-60.mp4"),
                    PreviewRenderSettings.From(vm.Settings),1080,1,5);
                if (!File.Exists(request.Input))
                {
                    request=request with {Input=Path.Combine(root,"test.mp4")};
                    File.WriteAllBytes(request.Input,[]);
                }
                var original=new ExportJob(request);
                typeof(MainWindow).GetMethod("AddJobs",BindingFlags.NonPublic|BindingFlags.Instance)!
                    .Invoke(window,[new[]{original}]);
                Pump(20);
                var trim=(TextBox)window.FindName("TrimIn");
                var start=(Button)window.FindName("RunQueue");
                var list=(ListBox)window.FindName("ExportList");
                Assert(trim.Text=="1" && start.IsEnabled && list.SelectedItem==original,"job selection loads the saved trim");
                var copy=Descendants<Button>(content).Single(b=>b.Tag as string=="Duplicate");
                copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump(15);
                trim.Text="0:03.25"; Pump(20);
                Assert(window.ExportJobs.Count==2 && window.ExportJobs[0]==original &&
                    window.ExportJobs[1].Request.Start==3.25 && original.Request.Start==1 &&
                    window.ExportJobs[1].Request.Settings!=original.Request.Settings,
                    "duplicating and trimming a job leaves the original and effect settings independent");
                trim.Text="1:15"; Pump(10);
                Assert(!start.IsEnabled && !((Button)window.FindName("SaveJobs")).IsEnabled,"cannot export invalid trim interval");
                trim.Text="2"; Pump(18);
                Assert(start.IsEnabled,"correcting trim restores exports");
                Snapshot("export-jobs");
                window.ExportJobs.Clear(); list.SelectedIndex=-1; Pump(40);
            }
            if ((string)item.Header=="Updates")
            {
                var model=window.Updates;
                void Busy(bool b) => model.GetType().GetProperty("Busy")!.SetValue(model,b);
                var icon=Descendants<TextBlock>(item).Single(t=>t.Name=="NavUpdate");
                var download=Descendants<Button>(content).Single(b=>b.Content as string=="Download update");
                Assert(!icon.IsVisible && !download.IsVisible,"updater idle state hides unavailable actions");
                var release=typeof(UpdateViewModel).GetField("_release",BindingFlags.NonPublic|BindingFlags.Instance)!;
                Busy(true);
                release.SetValue(model,new MirrorDeck.Core.Updates.UpdateRelease(new(1,1,1,0),"Test version",
                    "Fixture",new Uri("https://example.invalid/fixture.zip"),new string('0',64),1000));
                model.GetType().GetProperty("Status")!.SetValue(model,"Version 1.1.1 available (643 MB)");
                Busy(false); Pump(50);
                window.Width=800; window.Height=580; Pump(80); Snapshot("update-available");
                Assert(icon.IsVisible && download.IsVisible && !model.CanInstall,
                    $"available update displayed without enabling install (available {model.UpdateAvailable}, check {model.CanCheck}, install {model.CanInstall}, badge {icon.Visibility}, download {download.Visibility})");
                window.Width=900; window.Height=660;
                Busy(true); release.SetValue(model,null); Busy(false); Pump(40);
            }
            if ((string)item.Header == "Color")
            {
                var expander = (Expander)window.FindName("GradeWheels");
                var low = (ColorWheel)window.FindName("GradeShadowWheel");
                var high = (ColorWheel)window.FindName("GradeHighlightWheel");
                expander.IsExpanded=true;
                low.SetBias(new(-.57,-.74));
                high.SetBias(new(.8,.26));
                Pump(25);
                low.BringIntoView();
                ((ScrollViewer)item.Content).ScrollToEnd();
                Pump(45);
                Assert(vm.Settings.Color.ShadowBias == low.Bias && PreviewRenderSettings.From(vm.Settings).Color.HighlightBias == high.Bias,
                    "color wheels bind and reach the preview");
                Snapshot("wheels");
                var reset = Descendants<Button>(content).Single(b=>b.Tag==low);
                reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert(vm.Settings.Color.ShadowBias == default && high.Bias != default, "one color wheel resets independently");
                expander.IsExpanded=false;
                var tones = (Expander)window.FindName("GradeTones");
                var curve = (ToneCurve)window.FindName("GradeCurve");
                var mid = (Slider)window.FindName("GradeMidtones");
                tones.IsExpanded=true; Pump(45);
                mid.SetCurrentValue(Slider.ValueProperty,.50);
                Pump(35);
                Assert(vm.Settings.Color.Midtones==.5 && Math.Abs(curve.Evaluate(.5)-.55625)<1e-6,"curve displays the exact midtone contribution used by the shader");
                ((Slider)window.FindName("GradeShadows")).SetCurrentValue(Slider.ValueProperty,-.6);
                ((Slider)window.FindName("GradeHighlights")).SetCurrentValue(Slider.ValueProperty,.48);
                ((ScrollViewer)item.Content).ScrollToEnd(); Pump(50); Snapshot("tone-curve");
                window.Width=800; window.Height=580; Pump(50);
                tones.BringIntoView(); Pump(50);
                Snapshot("tone-compact");
                var curveReset = Descendants<Button>(content).Single(b=>b.Tag==curve);
                curveReset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump(45);
                Assert(vm.Settings.Color.Shadows==0 && vm.Settings.Color.Midtones==0 && vm.Settings.Color.Highlights==0 &&
                    high.Bias!=default && curve.Evaluate(.4)==.4,"reset clears curve weights but preserves other grading");
                window.Width=900; window.Height=660; Pump(40);
                tones.IsExpanded=false;
                high.SetBias(default);
            }
            if ((string)item.Header == "Advanced")
            {
                var ui = (CheckBox)window.FindName("SoftwareUi");
                string unchanged = System.Text.Json.JsonSerializer.Serialize(PreviewRenderSettings.From(vm.Settings));
                ui.IsChecked=true;
                ui.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(60);
                Assert(vm.Settings.Appearance.SoftwareSettingsWindow && RenderOptions.ProcessRenderMode==System.Windows.Interop.RenderMode.SoftwareOnly &&
                    unchanged==System.Text.Json.JsonSerializer.Serialize(PreviewRenderSettings.From(vm.Settings)),
                    "OBS mode switches WPF only and leaves the GPU preview settings untouched");
                ui.IsChecked=false;
                ui.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(60);
                Assert(RenderOptions.ProcessRenderMode==System.Windows.Interop.RenderMode.Default,"OBS mode can be disabled live");
                void Call(string method,params object[] args) => typeof(MainWindow).GetMethod(method,
                    BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(window,args);
                var sample = new PreviewStatus { Width=1920, Height=1080, SurfaceWidth=2560, SurfaceHeight=1440,
                    Renderer="D3D12 / native DLSS 5 NR + NVIDIA Optical Flow", InputFps=59.94, OutputFps=59.94, SampleSeconds=2,
                    SubmitMs=1.36, AgeMs=.72, IntervalP95=17.25, QueueMs=4.38, PresentWaitMs=1.23, DisplayHz=120 };
                Call("RefreshRecording",sample);
                Call("UpdatePerformance",sample with { LoadingModel=true });
                Assert(((TextBlock)window.FindName("ActivityText")).Text=="Loading DLSS", "footer shows model preparation");
                Call("UpdatePerformance",sample with { Fallback=true });
                Assert(((TextBlock)window.FindName("ActivityText")).Text=="Filter bypassed", "footer shows unavailable effects");
                for (int i=1;i<=35;i++) Call("UpdatePerformance",sample with { TelemetryTick=i,OutputFps=i%7==1?57:59.94 });
                Call("UpdatePerformance",sample with { TelemetryTick=35,OutputFps=0 });
                Pump(45);
                var line=(System.Windows.Shapes.Polyline)window.FindName("OutputTrace");
                Assert(line.Points.Count==30 && line.Points[^1].Y < 10 &&
                    ((TextBlock)window.FindName("ActivityRate")).Text.EndsWith("59.9 fps"), "chart and footer keep only distinct samples");
                Snapshot("performance");
                Call("ClearPerformance");
                Call("RefreshRecording",new object[] { null! });
                Assert(line.Points == null || line.Points.Count==0,"no old samples on preview stop");
            }
            if ((string)item.Header == "Chain")
            {
                var list = (ListBox)window.FindName("LayerList");
                void Edit(string action)
                {
                    var button=Descendants<Button>(content).First(b => (string?)b.Tag == action && b.IsVisible);
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Pump(40);
                }
                Edit("Snapshot");
                Assert(list.Items.Count>=3 && list.SelectedItem!=null, "create a draft from current settings");
                Snapshot("chain-filled");
                list.SelectedIndex=list.Items.Count-1; Pump(40);
                var layer=(EffectLayer)list.SelectedItem;
                int before=list.Items.Count;
                Edit("Copy");
                Assert(list.Items.Count==before+1 && !ReferenceEquals(layer,list.SelectedItem), "duplicated layer is a separate selection");
                var gain=(Slider)window.FindName("LayerColorBrightness");
                gain.Value=.23; Pump(20);
                Assert(Math.Abs(((EffectLayer)list.SelectedItem).Color.Brightness-.23)<.001 && layer.Color.Brightness!=.23,"layer slider edits only the selected layer");
                Edit("Earlier"); Edit("Remove"); Edit("Undo");
                Assert(list.Items.Count==before+1,"undo restores the edited path");
                Snapshot("chain-color");
                var layout=(ListBox)window.FindName("LayoutChoice");
                layout.SelectedItem=ChainLayout.Graph; Pump(70);
                var graph=vm.Settings.Chain;
                Assert(graph.Layout==ChainLayout.Graph && graph.Nodes.Count==graph.Layers.Count && graph.Route.Count==graph.Nodes.Count,
                    "graph starts as a separate copy of the list");
                Assert(graph.Nodes[0].Id!=graph.Layers[0].Id && list.ItemsSource==graph.Nodes,"graph editing owns independent settings");
                Snapshot("graph-live");
                var first=graph.Route[0];
                Edit("Detach");
                var serial=System.Text.Json.JsonSerializer.Serialize(vm.Settings);
                var copy=System.Text.Json.JsonSerializer.Deserialize<MirrorDeckSettings>(serial)!;
                Assert(!copy.Chain.Route.Contains(first) && copy.Chain.Nodes.Any(n=>n.Id==first),"detached nodes survive profile save");
                var live=PreviewRenderSettings.From(copy).Chain;
                Assert(live.Layers.Count==before && live.Layers.All(n=>n.Id!=first) && live.Nodes.Count==0,"detached nodes never reach renderer");
                Edit("Connect");
                Assert(graph.Route[^1]==first && graph.Layers[0].Kind==graph.Nodes[0].Kind,"reconnect at end keeps list untouched");
                Edit("Copy");
                Assert(!graph.Route.Contains(((EffectLayer)list.SelectedItem).Id),"duplicate stays disconnected");
                Edit("Earlier"); Edit("Arrange"); Edit("Fit");
                Snapshot("graph-spare");
                Edit("Undo");
                layout.SelectedItem=ChainLayout.List; Pump(40);
                Assert(list.Items.Count==before+1 && list.IsVisible,"return to list without overwriting it");
            }
        }
        tabs.SelectedItem = target; Pump(30);
        var theme = Descendants<ListBox>(content).Single(box => box.ItemsSource?.GetType() == typeof(DeckTheme[]));
        theme.SelectedItem = DeckTheme.Light; Pump(30);
        Assert(App.UseLightTheme && vm.Settings.Appearance.Theme == DeckTheme.Light, "switching to light mode updates the live theme");
        Snapshot("appearance-light");
        var sizes = (ListBox)window.FindName("InterfaceSizes");
        var initialOutput = System.Text.Json.JsonSerializer.Serialize(vm.Settings.Output);
        window.Width=1120; window.Height=780;
        sizes.SelectedItem=InterfaceSize.Larger; Pump(80);
        Assert(Math.Abs(content.LayoutTransform.Value.M11-1.24)<.001 &&
            vm.Settings.Appearance.Size==InterfaceSize.Larger && System.Text.Json.JsonSerializer.Serialize(vm.Settings.Output)==initialOutput,
            "interface size changes settings independently of video");
        Snapshot("large-interface");
        window.Width=800; window.Height=580; Pump(60);
        Assert(Math.Abs(content.LayoutTransform.Value.M11-1)<.001 && sizes.IsVisible,
            "larger settings adapt to compact width");
        sizes.SelectedItem=InterfaceSize.Small; Pump(40);
        Assert(Math.Abs(content.LayoutTransform.Value.M11-.9)<.001,"small interface size");
        sizes.SelectedItem=InterfaceSize.Normal; Pump(30);
        var constrain=typeof(MainWindow).Assembly.GetType("MirrorDeck.App.Interop.Win11WindowStyler")!
            .GetMethod("Constrain",BindingFlags.NonPublic|BindingFlags.Static)!;
        Rect Place(Rect rect,Rect area)=>(Rect)constrain.Invoke(null,[rect,area])!;
        var leftArea = new Rect(-1920,48,1920,1032);
        Assert(Place(new(-990,-50,1024,740),leftArea)==new Rect(-1024,48,1024,740),
            "restore on a negative-origin monitor respects the top taskbar");
        Assert(Place(new(8000,1600,900,720),leftArea)==new Rect(-1410,204,900,720),
            "an unplugged monitor returns to a real work area");
        Assert(Place(new(-2200,200,2800,1450),leftArea)==leftArea,
            "oversize saved bounds remain accessible on smaller displays");
        var search = (Button)window.FindName("FinderButton");
        var query = (TextBox)window.FindName("FindText");
        var hits = (ListBox)window.FindName("FoundSettings");
        window.Width=800; window.Height=580;
        search.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump(50);
        Assert(hits.Items.Count==tabs.Items.Count,"empty search lists the visible sections");
        query.Text="nonsense widget"; Pump(20);
        Assert(hits.Items.Count==0,"empty results on unmatched phrase");
        query.Text="fps"; Pump(50);
        Assert(hits.Items.Count>=2,"find by FPS synonym");
        Snapshot("find-fps");
        query.Text="frame interpolation"; Pump(30);
        Assert(hits.Items.Count==1,"specific setting found");
        typeof(MainWindow).GetMethod("GoToResult",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(window,null);
        Pump(100);
        var factor=(ListBox)window.FindName("MotionFactor");
        var marker=(Border)window.FindName("FoundOutline");
        Assert(((TabItem)tabs.SelectedItem).Header.ToString()=="Display" && factor.IsVisible && marker.IsVisible &&
            new Rect(content.RenderSize).Contains(factor.TransformToAncestor(content).TransformBounds(new Rect(factor.RenderSize))),"finder reveals selected row at compact size");
        Assert((int)factor.SelectedValue==1,"search does not activate motion");
        Snapshot("find-result");
        window.Hide();
    }
}
