using System.Diagnostics;
using System.IO;
using System.Windows.Automation;
using MirrorDeck.Core.Models;
using MirrorDeck.Settings.Persistence;

internal static class PortableSmoke
{
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint="PostMessageW")]
    private static extern bool PostKey(nint hwnd,uint message,nint key,nint flags);

    private static void Press(Process fixture,int key)
    {
        fixture.Refresh();
        nint handle = fixture.MainWindowHandle;
        if (handle == 0 || !PostKey(handle,0x100,key,1) || !PostKey(handle,0x101,key,unchecked((int)0xc0000001)))
            throw new InvalidOperationException("Could not send a key to the test preview");
    }

    // Only launch and interact with a disposable copy of the packaged app.
    internal static void Run(string source, string sample, Action<bool,string> check)
    {
        string root = Path.GetFullPath(source);
        if (!File.Exists(Path.Combine(root,"MirrorDeck.portable")) ||
            File.ReadAllText(Path.Combine(root,"MirrorDeck.settings.json")).Trim() != "{}")
            throw new InvalidDataException("Use a clean portable package for this fixture.");
        string clip = Path.GetFullPath(sample);
        if (!File.Exists(clip)) throw new FileNotFoundException(clip);
        string folder = Path.GetFullPath(Path.Combine("artifacts", "portable-smoke-" + Guid.NewGuid().ToString("N")));
        foreach (string file in Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories))
        {
            var dest = Path.Combine(folder,Path.GetRelativePath(root,file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file,dest);
        }
        Console.WriteLine("Fixture: " + folder);
        var settings = new MirrorDeckSettings { CaptureSourceType = CaptureSourceType.Remote,
            OpenLastDeviceOnStartup=false, CheckForUpdatesOnStartup=false };
        settings.Audio.Enabled = false;
        settings.Launch = StartupAction.LocalQueue;
        settings.StartPage = "Compare";
        settings.Media.Muted = true;
        settings.Media.Loop = true;
        settings.Recording.Folder = Path.Combine(folder,"Test output");
        var store = new JsonSettingsStore(Path.Combine(folder,"MirrorDeck.settings.json"));
        store.SaveAsync(settings).GetAwaiter().GetResult();

        static void Wait(Func<bool> predicate, string message, int timeout = 12000)
        {
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < timeout)
            {
                if (predicate()) return;
                Thread.Sleep(100);
            }
            throw new TimeoutException(message);
        }

        var info = new ProcessStartInfo(Path.Combine(folder,"MirrorDeck.App.exe"))
        {
            UseShellExecute=false, WorkingDirectory=folder, WindowStyle=ProcessWindowStyle.Normal
        };
        info.Environment["MIRRORDECK_TRACE_PLAYBACK"]="1";
        info.ArgumentList.Add(clip);
        string preview = Path.Combine(folder,"PreviewHost","MirrorDeck.PreviewHost.exe");
        Process? FindPreview()
        {
            foreach (var process in Process.GetProcessesByName("MirrorDeck.PreviewHost"))
            {
                try
                {
                    if (process.MainModule?.FileName == preview && process.MainWindowHandle != 0) return process;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                process.Dispose();
            }
            return null;
        }

        using var main = Process.Start(info)!;
        try
        {
            Wait(()=>{main.Refresh();return main.MainWindowHandle!=0;},"Settings window missing");
            var window = AutomationElement.FromHandle(main.MainWindowHandle);
            AutomationElement? Find(string name) => window.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty,name));
            string? Read(string name) => Find(name)?.Current.Name;
            bool LocateSettings(Process process)
            {
                foreach (AutomationElement h in AutomationElement.RootElement.FindAll(TreeScope.Children,
                    new PropertyCondition(AutomationElement.ProcessIdProperty,process.Id)))
                {
                    window = h;
                    if (Find("StartPreviewButton")!=null && Find("Navigation")!=null) return true;
                }
                return false;
            }
            void Page(string title)
            {
                var tab = window.FindFirst(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem),
                    new PropertyCondition(AutomationElement.NameProperty, title))) ?? throw new Exception("Missing page: " + title);
                ((SelectionItemPattern)tab.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            }
            bool LiveMix(double expected)
            {
                try
                {
                    using var stream = File.Open(Path.Combine(folder,"preview-render-settings.json"),FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                    using var json = System.Text.Json.JsonDocument.Parse(stream);
                    var root = json.RootElement;
                    if (!root.TryGetProperty("Picture", out var picture)) picture=root.GetProperty("picture");
                    if (!picture.TryGetProperty("Mix", out var mix)) mix=picture.GetProperty("mix");
                    return Math.Abs(mix.GetDouble()-expected)<.001;
                }
                catch (IOException) { return false; }
            }
            void Click(string name)
            {
                var el = Find(name) ?? throw new Exception("Missing control: " + name);
                ((InvokePattern)el.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            }
            void CloseSettings(Process process)
            {
                if (window.Current.ProcessId!=process.Id) throw new Exception("Wrong settings window.");
                var close = window.FindFirst(TreeScope.Descendants,new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Button),
                    new PropertyCondition(AutomationElement.NameProperty,"Close MirrorDeck"))) ??
                    throw new Exception("Missing settings close button");
                ((InvokePattern)close.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            }
            Wait(() => { using var app = FindPreview(); return app != null; },"Preview missing",25000);
            using var host = FindPreview()!;
            Wait(()=>{ host.Refresh(); return host.MainWindowTitle.Contains(Path.GetFileName(sample)); },"Media title missing");
            check(host.MainWindowTitle.Contains(Path.GetFileName(sample)), "packaged preview opens selected fixture instead of starting capture");
            Wait(()=>Read("MediaElapsed") is string position && position!="0:00","Media clock did not advance");
            check(Read("StartPreviewButton") == "Stop preview", "running state propagated to the main window");
            Click("MediaPause");
            Thread.Sleep(900);
            string? paused = Read("MediaElapsed");
            Thread.Sleep(1200);
            check(paused!=null && Read("MediaElapsed")==paused, "main controls pause packaged media");
            Click("MediaPause");
            Wait(()=>Read("MediaElapsed")!=paused,"Could not resume playback");
            Page("Compare");
            Wait(()=>Find("EffectMix")!=null, "Compare controls missing");
            var slider = (RangeValuePattern)Find("EffectMix")!.GetCurrentPattern(RangeValuePattern.Pattern);
            slider.SetValue(.36);
            Wait(()=>LiveMix(.36), "Changed effect mix did not reach preview settings");
            check(!host.HasExited,"live effect change keeps the preview process");
            AutomationElement? HostElement(string name)
            {
                host.Refresh();
                if (host.MainWindowHandle == 0) return null;
                try
                {
                    var el = AutomationElement.FromHandle(host.MainWindowHandle).FindFirst(TreeScope.Children,
                        new PropertyCondition(AutomationElement.NameProperty,name));
                    return el is { Current.IsOffscreen:false } && el.Current.ProcessId == host.Id ? el : null;
                }
                catch (ElementNotAvailableException) { return null; }
            }
            bool PanelVisible() => HostElement("Quick picture") != null;
            bool RegionReady() => HostElement("Cancel region selection") != null;
            Wait(()=>Find("DrawRegion")?.Current.IsEnabled==true,"Draw on preview unavailable");
            Click("DrawRegion");
            Wait(RegionReady,"Region selector missing");
            Press(host,0x1B);
            Wait(()=>!RegionReady(),"Region cancellation failed");
            check(!host.HasExited && Find("ProtectWidth")==null,"Escape cancels selection without changing the mask");
            Click("DrawRegion");
            Wait(RegionReady,"Second region selector missing");
            var panel = HostElement("Video viewport") ?? throw new Exception("Missing video viewport");
            var bounds = panel.Current.BoundingRectangle;
            nint hwnd = panel.Current.NativeWindowHandle;
            void Drag(uint message, double pos)
            {
                int point = (int)(pos*bounds.Height)<<16 | (int)(pos*bounds.Width);
                if (hwnd == 0 || panel.Current.ProcessId != host.Id || !PostKey(hwnd,message,message==0x202 ? 0 : 1,point))
                    throw new Exception("Could not send a pointer message to the preview fixture");
            }
            Drag(0x201,.75);
            Drag(0x200,.25);
            Drag(0x202,.25);
            Wait(()=>Find("ProtectWidth")!=null, "Drag did not select a custom area");
            double Value(string control) => ((RangeValuePattern)Find(control)!.GetCurrentPattern(RangeValuePattern.Pattern)).Current.Value;
            check(Math.Abs(Value("ProtectLeft")-.25)<.02 && Math.Abs(Value("ProtectWidth")-.5)<.02,
                "reverse drag updates precise mask coordinates in the main window");
            double Height()
            {
                host.Refresh();
                return AutomationElement.FromHandle(host.MainWindowHandle).Current.BoundingRectangle.Height;
            }
            var normal = Height();
            Thread.Sleep(350);
            Press(host,0x7A); // F11
            Wait(()=>Height()>normal+30,"Preview did not expand");
            Press(host,0x24); // Home
            Wait(PanelVisible,"Quick picture missing in fullscreen");
            Press(host,0x26);
            Press(host,0x26);
            Press(host,0x25); // Select the mix row and lower by one step
            Wait(()=>LiveMix(.35) && Math.Abs(slider.Current.Value-.35)<.001,"Quick picture did not reach main settings");
            if (!PanelVisible() && !host.HasExited)
            {
                Console.WriteLine("Preview after mix: "+host.MainWindowTitle+" ("+host.MainWindowHandle+")");
                var children = AutomationElement.FromHandle(host.MainWindowHandle).FindAll(TreeScope.Children,Condition.TrueCondition);
                foreach (AutomationElement control in children)
                    if (control.Current.ProcessId == host.Id)
                        Console.WriteLine($"Child: {control.Current.Name}, offscreen={control.Current.IsOffscreen}, bounds={control.Current.BoundingRectangle}");
                Wait(PanelVisible,"Quick picture dismissed after adjusting mix",2000);
            }
            check(!host.HasExited && PanelVisible(),"fullscreen mix adjusted without restarting the host");
            Press(host,0x1B);
            Wait(()=>!PanelVisible(),"Escape did not dismiss quick picture");
            check(Height()>normal+30,"first Escape leaves playback fullscreen");
            Press(host,0x1B);
            Wait(()=>Math.Abs(Height()-normal)<8,"second Escape did not restore preview size");
            Page("Media");
            Wait(()=>Read("MediaElapsed") is string clock && clock!="0:00","Playback did not survive page change");
            var oldClock = Read("MediaElapsed");
            Wait(()=>Read("MediaElapsed")!=oldClock,"Playback stalled after changing picture settings");
            check(!host.HasExited,"media keeps playing across page transitions");
            host.CloseMainWindow();
            check(host.WaitForExit(12000),"manual preview close succeeds");
            Wait(()=>Read("StartPreviewButton")=="Play selected","Media page lost its selected action");
            Thread.Sleep(1200);
            using var unexpected = FindPreview();
            check(unexpected==null && !main.HasExited,"closed preview stays closed");
            Click("RestartPreviewButton");
            Wait(() => { using var app = FindPreview(); return app != null; },"Relaunch failed");
            using var second = FindPreview()!;
            Wait(()=>{ second.Refresh(); return second.MainWindowTitle.Contains(Path.GetFileName(sample)); },"Relaunched player not ready");
            check(second.Id!=host.Id && second.MainWindowTitle.Contains(Path.GetFileName(sample)),"Restart in Media reopens the file instead of a camera");
            Wait(()=>Read("MediaElapsed") is string clock && clock!="0:00","Reopened media did not start");
            CloseSettings(main);
            check(main.WaitForExit(18000) && main.ExitCode==0,"settings window closes cleanly");
            check(second.WaitForExit(5000),"closing main app closes preview");
            string log = File.ReadAllText(Path.Combine(folder,"MirrorDeck.log"));
            check(!log.Contains("[ERROR]") && !log.Contains("host killed") &&
                log.Contains("D3D12 GPU preview renderer initialized"),"D3D12 preview works without errors or forced exits");
            check(log.Contains("live channel=True"),"the paired preview uses in-memory settings");
            var saved = store.LoadAsync().GetAwaiter().GetResult();
            check(saved.Picture.Protection == ProtectionRegion.Custom && Math.Abs(saved.Picture.Width-.5)<.02,
                "custom region survives a preview restart and app exit");
            check(Math.Abs(saved.Picture.Mix-.35)<.001 && LiveMix(.35), "fullscreen mix survives preview relaunch and app exit");
            check(!saved.OpenLastDeviceOnStartup && !saved.CheckForUpdatesOnStartup && saved.Media.Muted, "packaged app preserves opt-outs");
            check(saved.RestoreQueueOnStartup && File.Exists(Path.Combine(folder,"media-queue.json")),
                "opted-in local queue saved on exit");
            byte[] history = File.ReadAllBytes(Path.Combine(folder,"media-queue.json"));
            info.ArgumentList.Clear();
            info.ArgumentList.Add(Path.Combine(folder,"Missing file.mp4"));
            using var missing = Process.Start(info)!;
            try
            {
                Wait(()=>LocateSettings(missing),"Missing file did not open the settings window");
                Wait(()=>Read("MediaOpenError")?.StartsWith("File unavailable.") == true,
                    "Missing file did not present an actionable warning on Media");
                check(Read("SessionStatus")?.StartsWith("File unavailable.")==true,
                    "missing file action is visible both on Media and in status: "+Read("SessionStatus"));
                Thread.Sleep(600);
                using var fallback = FindPreview();
                check(fallback == null && Find("EmptyMedia") != null,"missing file opens Media and does not launch another source");
                CloseSettings(missing);
                check(missing.WaitForExit(12000) && missing.ExitCode == 0,"file error closes normally");
                check(history.SequenceEqual(File.ReadAllBytes(Path.Combine(folder,"media-queue.json"))),
                    "invalid media request leaves startup queue untouched");
            }
            finally
            {
                if (!missing.HasExited)
                {
                    missing.CloseMainWindow();
                    if (!missing.WaitForExit(8000)) missing.Kill(true);
                }
            }
            info.ArgumentList.Clear();
            using var next = Process.Start(info)!;
            try
            {
                Wait(()=>{ next.Refresh(); return next.MainWindowHandle!=0; },"Second launch missing");
                Wait(()=>{using var app = FindPreview(); return app!=null;},"Queue was not restored",25000);
                using var restored = FindPreview()!;
                Wait(()=>{restored.Refresh();return restored.MainWindowTitle.Contains(Path.GetFileName(sample));},"Restored player not ready");
                Wait(()=>LocateSettings(next),"Could not find the second settings window");
                string SelectedTab() => ((SelectionPattern)Find("Navigation")!.GetCurrentPattern(SelectionPattern.Pattern))
                    .Current.GetSelection().FirstOrDefault()?.Current.Name ?? "(unavailable)";
                Wait(()=>SelectedTab()!="(unavailable)","Startup did not expose a selected tab");
                check(SelectedTab()=="Compare", "chosen opening page restored (selected: "+SelectedTab()+")");
                Wait(()=>Find("EffectMix")!=null,"Selected comparison controls missing on restore");
                check(LiveMix(.35), "chosen opening page and local queue restore together");
                ((RangeValuePattern)Find("EffectMix")!.GetCurrentPattern(RangeValuePattern.Pattern)).SetValue(.64);
                Wait(()=>LiveMix(.64),"Could not update a restored session");
                Page("Media");
                Wait(()=>Read("MediaElapsed") is string clock && clock!="0:00","Restored playback stalled");
                Click("StartPreviewButton");
                check(restored.WaitForExit(12000),"Stop preview closes restored player");
                Wait(()=>Read("StartPreviewButton")=="Play selected","Media action was not restored after stop");
                Page("Compare");
                Wait(()=>Find("EffectMix")!=null,"Compare disappeared after stop");
                ((RangeValuePattern)Find("EffectMix")!.GetCurrentPattern(RangeValuePattern.Pattern)).SetValue(.47);
                CloseSettings(next);
                check(next.WaitForExit(18000) && next.ExitCode==0,"second session exits cleanly");
                check(LiveMix(.47) && Math.Abs(store.LoadAsync().GetAwaiter().GetResult().Picture.Mix-.47)<.001,
                    "closing before autosave keeps the last adjustment");
                check(MirrorDeck.App.Services.MediaQueue.RestoreQueue(folder).Selected==-1,"stopped media will not autoplay next launch");
            }
            finally
            {
                if (!next.HasExited)
                {
                    next.CloseMainWindow();
                    if (!next.WaitForExit(8000)) next.Kill(true);
                }
            }
        }
        finally
        {
            if (!main.HasExited)
            {
                main.CloseMainWindow();
                if (!main.WaitForExit(8000)) main.Kill(true);
            }
        }
    }
}
