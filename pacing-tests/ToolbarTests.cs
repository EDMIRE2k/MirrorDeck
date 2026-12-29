using System.Reflection;
using MirrorDeck.Core.Models;
using MirrorDeck.PreviewHost;

internal static class ToolbarTests
{
    public static void Run(Action<bool,string> check)
    {
        var folder = Directory.CreateDirectory(Path.GetFullPath("artifacts/toolbar-check")).FullName;
        using var panel = new Panel { Size = new Size(780, 360) };
        using var toolbar = new CinemaControls();
        panel.Controls.Add(toolbar);
        panel.CreateControl();
        var settings = PreviewRenderSettings.From(new());
        var area = new PictureTools { Zoom=2, PanX=.5, PanY=-.5, Mirror=true };
        long packed = area.PackRegion(.75,.75,.25,.25);
        check(area.ApplyRegion(packed) && area.Protection==ProtectionRegion.Custom &&
            area.Left==.25 && area.Top==.25 && area.Width==.25 && area.Height==.25,
            "reverse region selection maps through pan, zoom and horizontal mirroring");
        check(!area.ApplyRegion(0) && !area.ApplyRegion(-1) && area.Width==.25, "invalid region preserves current mask");
        var original = new PictureTools();
        check(original.ApplyRegion(original.PackRegion(1.2,-1,-1,1)) && original is { Left:0,Top:0,Width:1,Height:1 },
            "drag into bars stays on the image");
        settings.Motion = DeckMotion.Off;
        var status = new PreviewStatus { Duration=120, Position=40 };
        PreviewCommand? sent = null;
        double seek = -1;
        toolbar.Command += value => sent = value;
        toolbar.Seek += value => seek=value;

        void Mouse(string method, int x, int y)
        {
            var e = new MouseEventArgs(MouseButtons.Left,1,x,y,0);
            typeof(CinemaControls).GetMethod(method, BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(toolbar, [e]);
        }

        foreach (int dpi in new[] { 96,120,144,192,240 })
        {
            for (int max = 132; max<950; ++max)
            {
                int unit = CinemaControls.ButtonSize(max,dpi);
                if (unit<34 || 3*unit+16>max) throw new Exception($"Toolbar size {max} at {dpi} DPI.");
            }
        }
        check(true,"three core buttons fit from 100 to 250 percent scale");
        foreach (int width in new[] { 158, 240, 310, 348, 420, 600, 900 })
        {
            panel.Width = width;
            toolbar.Reveal(settings,status,true,false,false);
            toolbar.Sync(settings,status,true,false,false);
            check(toolbar.Visible && panel.ClientRectangle.Contains(toolbar.Bounds), $"toolbar inside {width}px preview");
            using var image = new Bitmap(toolbar.Width,toolbar.Height);
            toolbar.DrawToBitmap(image,toolbar.ClientRectangle);
            image.Save(Path.Combine(folder,$"controls-{width}.png"));
            int unit = CinemaControls.ButtonSize(width-24,toolbar.DeviceDpi);
            var seen = new List<PreviewCommand>();
            for (int x=0; x<toolbar.Width; ++x)
            {
                sent=null;
                Mouse("OnMouseDown",x,toolbar.Height-18);
                if (sent is { } command) seen.Add(command);
            }
            check(seen.First()!=PreviewCommand.Fullscreen && seen.Last()==PreviewCommand.Fullscreen &&
                seen.Contains(PreviewCommand.Freeze) && seen.Contains(PreviewCommand.Mute) &&
                seen.Distinct().All(action=>seen.Count(c=>c==action)==unit),
                $"visible commands have full hit targets at {width}px");
        }
        Mouse("OnMouseDown",18,13);
        Mouse("OnMouseMove",toolbar.Width/2,13);
        Mouse("OnMouseUp",toolbar.Width/2,13);
        check(Math.Abs(seek-60)<1, "seek commits once at pointer release");
        toolbar.SetLock(true);
        toolbar.Reveal(settings,status,true,false,false);
        check(!toolbar.Visible,"control lock blocks reveal");
        toolbar.SetLock(false);
        toolbar.Reveal(settings,status,false,false,false);
        check(toolbar.Visible && toolbar.Height<70,"live inputs have no scrub track");
        settings.Window.ShowControls=false;
        toolbar.Sync(settings,status,false,false,true);
        check(!toolbar.Visible, "hiding controls is live");
        using var output = new OutputIndicator();
        panel.Controls.Add(output);
        output.Command += command => sent=command;
        var running = new PreviewStatus { Recording = new(RecorderState.Recording,3821), SharingCamera=true };
        output.Sync(running,true,false,Rectangle.Empty);
        check(output.Visible && output.AccessibleName!.Contains("01:03:41") && output.AccessibleName.Contains("Cam"),
            "record timer includes camera activity and hours");
        using var notice = new PreviewNotice();
        panel.Controls.Add(notice);
        notice.Announce("Look: "+new string('A',110),output.Bounds,Rectangle.Empty,Rectangle.Empty);
        check(notice.Visible && panel.ClientRectangle.Contains(notice.Bounds) && !notice.Bounds.IntersectsWith(output.Bounds),
            "profile feedback fits without covering the recording timer");
        notice.Announce("Preview frozen",Rectangle.Empty,Rectangle.Empty,Rectangle.Empty);
        check(notice.Visible && notice.Text=="Preview frozen" && !notice.CanSelect,"new feedback replaces old text without stealing focus");
        notice.Clear();
        check(!notice.Visible,"confirmation is dismissible with no permanent overlay");
        void PressIndicator(int index)
        {
            int x = output.Width - 4 - (int)((index+.5)*(output.Height-6));
            var e = new MouseEventArgs(MouseButtons.Left,1,x,output.Height/2,0);
            sent = null;
            foreach (string method in new[] { "OnMouseDown", "OnMouseUp" })
                typeof(OutputIndicator).GetMethod(method, BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(output,[e]);
        }
        using (var icon = new Bitmap(output.Width,output.Height))
        {
            output.DrawToBitmap(icon,output.ClientRectangle);
            icon.Save(Path.Combine(folder,"record.png"));
        }
        PressIndicator(0); check(sent==PreviewCommand.StopCamera,"stop camera target");
        PressIndicator(1); check(sent==PreviewCommand.StopRecording,"stop recording target");
        PressIndicator(2); check(sent==PreviewCommand.PauseRecording,"pause recording target");
        output.Sync(running with { Recording=new(RecorderState.Buffering,34) }, true,false,Rectangle.Empty);
        PressIndicator(2); check(sent==PreviewCommand.SaveReplay,"buffer timer saves replay");
        output.Sync(running,true,true,Rectangle.Empty);
        PressIndicator(0); check(sent==null,"locked indicator cannot trigger commands");
        panel.Width=255;
        var fps = new Rectangle(6,6,80,34);
        output.Sync(running,false,false,fps);
        check(output.Visible && output.AccessibleName=="Camera live" && !output.Bounds.IntersectsWith(fps) &&
            panel.ClientRectangle.Contains(output.Bounds),"camera indicator remains visible with hidden timer and avoids FPS");
        output.Sync(new(),true,false,Rectangle.Empty);
        check(!output.Visible,"inactive indicator is hidden");
        CheckQuickPicture(panel,folder,check);
        settings.Picture.ZoomAt(2,.25,.75);
        check(settings.Picture.PanX == -.5 && settings.Picture.PanY == .5, "zoom anchors the point under the cursor");
        settings.Picture.PanFrom(-.5,.5,.1,-.02);
        settings.Picture.Divider=.27;
        var next=settings.WithFraming(settings.Picture.PackFraming());
        settings.Picture.ZoomAt(1,.25,.75);
        check(next.Picture.PanX == -.7 && next.Picture.PanY == .54 && next.Picture.Zoom==2 &&
            next.Picture.Divider==.27, "one preview ticket round-trips divider, zoom and pan independently of previous frame");
        check(settings.Picture.PanX==0 && settings.Picture.PanY==0, "returning to 100% recenters the image");
        next.Picture.ApplyFraming(-1);
        check(next.Picture.Divider==.98 && next.Picture.Zoom==4 && next.Picture.PanX==1 && next.Picture.PanY==1, "framing inputs stay within slider bounds");
    }

    private static void CheckQuickPicture(Panel parent,string directory,Action<bool,string> check)
    {
        using var quick = new QuickPicturePanel();
        parent.Controls.Add(quick);
        var settings = PreviewRenderSettings.From(new());
        settings.HasLooks = true;
        settings.LookName = "Night sky";
        settings.Scaling.Filter = ScalingFilter.Dlss5;
        settings.DisableProcessing = false;
        settings.Color.Saturation=.6;
        check(settings.AvailableStages()==(PictureStages.Cleanup|PictureStages.Neural|PictureStages.Color),
            "only active stage groups are shown for comparison");
        var compare=settings.WithStageBypass(PictureStages.Neural|PictureStages.Color);
        check(compare.Scaling.Neural.Intensity==0 && settings.Scaling.Neural.Intensity>0 &&
            !settings.Color.Bypass && compare.Color.Bypass && compare.Scaling.Sharpness==settings.Scaling.Sharpness,
            "independent comparison does not unload NR or touch unrelated settings");
        check(settings.WithStageBypass(0)==settings && !System.Text.Json.JsonSerializer.Serialize(compare).Contains("Bypassed"),
            "the default comparison path does not allocate a snapshot or serialize the temporary flags");
        var avoid = new Rectangle(30,10,210,34);
        parent.Size = new(190,140);
        check(!quick.ShowPicture(settings,false,avoid) && !quick.Visible,
            "tiny previews use the settings window instead of overlapping buttons");
        foreach (int width in new[] { 320, 500, 950, 1920 })
        {
            parent.Size = new(width,Math.Max(300,width*9/16));
            check(quick.ShowPicture(settings,false,avoid) && parent.ClientRectangle.Contains(quick.Bounds) &&
                !quick.Bounds.IntersectsWith(avoid), $"picture panel avoids the recording timer at {width}px");
            void Save(string label)
            {
                using var image = new Bitmap(quick.Width,quick.Height);
                quick.DrawToBitmap(image,quick.ClientRectangle);
                image.Save(Path.Combine(directory,label+".png"));
            }
            Save("quick-"+width);
        }
        long applied = -1;
        PreviewCommand? action = null;
        int commits = 0;
        quick.Command += (cmd,value) => { action = cmd; applied = value; };
        quick.Adjust += (cmd,value,commit) =>
        {
            action = cmd;
            applied = value;
            if (commit) ++commits;
        };
        void Mouse(string method,int x,int y)
        {
            var e = new MouseEventArgs(MouseButtons.Left,1,x,y,0);
            typeof(QuickPicturePanel).GetMethod(method, BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(quick,[e]);
        }
        int row=quick.Width/10;
        int bottom=quick.Height-row;
        Mouse("OnMouseDown",quick.Width-20,bottom);
        Mouse("OnMouseMove",quick.Width/2,bottom);
        var live = settings.WithPictureEdit(action!.Value,applied);
        check(action==PreviewCommand.Intensity && commits==0 && live.Scaling.Neural.Intensity==1 &&
            settings.Scaling.Neural.Intensity==2, "drag edits a live snapshot without mutating the original settings");
        Mouse("OnMouseUp",-20,bottom);
        check(commits==1 && settings.WithPictureEdit(action.Value,applied).Scaling.Neural.Intensity==0,
            "releasing beyond the track clamps and sends one adjustment");
        settings.Scaling.Filter=ScalingFilter.XeSS;
        check(ReferenceEquals(settings,settings.WithPictureEdit(action.Value,applied)),
            "a late NR drag cannot affect another scaler");
        quick.ShowPicture(settings,false,avoid);
        Mouse("OnMouseDown",quick.Width-26,bottom);
        Mouse("OnMouseUp",quick.Width+10,bottom);
        var next = settings.WithPictureEdit(action.Value,applied);
        check(commits==2 && action==PreviewCommand.Sharpness && next.Scaling.XeSharpness==1 &&
            next.Scaling.DlssSharpness==0 && next.Scaling.Sharpness==settings.Scaling.Sharpness,
            "adjusting XeSS sharpness leaves spatial and DLSS settings alone");
        quick.ShowPicture(settings,false,avoid,PictureStages.Scale);
        check(quick.StagesVisible, "stage comparison is available in large previews");
        quick.ShowPicture(settings,false,avoid,0,false);
        check(!quick.StagesVisible,"recording suppresses temporary comparisons");
        quick.ShowPicture(settings,true,avoid);
        check(!quick.StagesVisible,"HDR never offers SDR processing controls");
        quick.HandleKey(Keys.Up);
        quick.HandleKey(Keys.Right);
        check(action==PreviewCommand.PaperWhite && settings.WithPictureEdit(action.Value,applied).Output.HdrPaperWhiteNits==204,
            "HDR panel edits paper white with the keyboard");
        quick.HandleKey(Keys.Escape);
        check(!quick.Visible && !quick.HandleKey(Keys.Space), "Escape dismisses quick picture and releases transport keys");
    }
}
