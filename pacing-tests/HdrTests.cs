using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using MirrorDeck.Core.Models;
using MirrorDeck.PreviewHost;
using MirrorDeck.Rendering;
using Vortice.Direct3D12;
using Vortice.DXGI;

internal static class HdrTests
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void FrameCallback(nint buffer,int length,double timestamp);
    [DllImport("MirrorDeck.HdrCapture.dll",CallingConvention=CallingConvention.StdCall)]
    private static extern int MdCreateHdrSink(FrameCallback callback,[MarshalAs(UnmanagedType.Interface)] out DirectShowLib.IBaseFilter sink);
    private sealed class CopyProbe : IOutputSink
    {
        public bool Request=true;
        public List<int[]> Rows = new();
        public bool WantsFrame(long ticks) => Request;
        public void Fail(string message) => throw new Exception(message);
        public void Submit(OutputFrame frame)
        {
            using (frame)
            {
                int[] row = new int[4];
                for (int i=0;i<4;i++)
                {
                    int p = (frame.Width*(frame.Height/2)+frame.Width*(2*i+1)/8)*4;
                    if (frame.Data[p+3] != 255) throw new Exception("Unexpected alpha");
                    row[i]=frame.Data[p+2];
                }
                Rows.Add(row);
            }
        }
    }
    private static int passed;
    private static void Check(bool ok, string label) { if (!ok) throw new Exception(label); passed++; Console.WriteLine("PASS: " + label); }
    private static T Field<T>(object instance,string name) => (T)instance.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(instance)!;
    private static void Set(object instance,string name,object value) => instance.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(instance,value);
    internal static void Run(string[] args)
    {
        Check(new OutputSettings() is { HdrCaptureEnabled:false, HdrEffects:false, FullRangeP010:false, InputTransfer:CardTransfer.Pq },
            "HDR defaults off, raw P010 defaults to video range PQ");
        var saved = new MirrorDeckSettings { Output = new() { HdrCaptureEnabled=true,HdrToneMapToSdr=true,HdrPaperWhiteNits=240 }, Scaling=new() { Filter=ScalingFilter.Fsr41,FsrOutputResolution=DlssOutputResolution.P4K,FsrSharpness=.4 } };
        var ipc = PreviewRenderSettings.From(JsonSerializer.Deserialize<MirrorDeckSettings>(JsonSerializer.Serialize(saved))!);
        Check(ipc.Output.HdrCaptureEnabled && ipc.Output.HdrToneMapToSdr && ipc.Output.HdrPaperWhiteNits==240,"HDR settings survive profile and preview IPC");
        saved.Output.FullRangeP010 = true;
        saved.Output.InputTransfer = CardTransfer.Hlg;
        var transfer = PreviewRenderSettings.From(JsonSerializer.Deserialize<MirrorDeckSettings>(JsonSerializer.Serialize(saved))!);
        Check(transfer.Output is { InputTransfer: CardTransfer.Hlg, FullRangeP010:true } && !ipc.Output.FullRangeP010,
            "P010 transfer and range use independent saved snapshots");
        Check(ipc.Scaling.Filter==ScalingFilter.Fsr41 && ipc.Scaling.FsrOutputResolution==DlssOutputResolution.P4K && ipc.Scaling.FsrSharpness==.4,"FSR settings survive profile and preview IPC");
        Check(!PreviewGpu.Filters(false,false).Contains(ScalingFilter.Fsr41) && PreviewGpu.Filters(false,true).Contains(ScalingFilter.Fsr41),"FSR option requires runtime capability, not just an AMD label");
        Check(!PreviewGpu.Filters(false,true).Any(PreviewGpu.IsDlss),"AMD FSR capability never enables NVIDIA-only DLSS options");
        SinkFormats();
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var form = new Form { ClientSize=new Size(640,360),Text="MirrorDeck HDR verification" };
        Exception? failure=null;
        Task? task=null;
        form.Shown+=(_,_) => {
            var handle=form.Handle;
            task=Task.Run(() => {
                try
                {
                    using var renderer=new D3D12PreviewRenderer(handle,new Size(640,360),Console.WriteLine);
                    var settings=new PreviewRenderSettings { DisableProcessing=true,VSyncEnabled=false,Output=new() { HdrCaptureEnabled=true } };
                    Size size=new(640,360);
                    void Draw(CapturedFrame frame) {
                        using var timeout=new CancellationTokenSource(10000);
                        while (!renderer.WaitForPresentation(timeout.Token)) {}
                        renderer.RenderCaptured(frame,size,settings);
                    }
                    using var pq=P010(640,360);
                    Draw(pq);
                    Check(Field<Format>(renderer,"_surfaceFormat")==Format.R16G16B16A16_Float,"HDR uses an FP16 swapchain, never an 8-bit intermediate");
                    Console.WriteLine("Actual output negotiation: " + renderer.BackendName);
                    // Force only the test renderer's output transform to inspect absolute HDR
                    // values on SDR hardware; this does not change Windows display settings.
                    Set(renderer,"_hdrDisplay",true); Set(renderer,"_nextHdrProbe",long.MaxValue);
                    Draw(pq);
                    var pixel=Read(renderer);
                    Check(Math.Abs(pixel[0])<.001,"P010 limited-range black decodes to zero");
                    Check(Math.Abs(pixel[1]*80-203)<4,"P010 PQ diffuse white decodes to 203 nits");
                    Check(Math.Abs(pixel[2]*80-1000)<16,"P010 preserves 1000-nit highlights above SDR white");
                    Check(Math.Abs(pixel[3]*80-4000)<70,"P010 preserves 4000-nit highlights without clipping");
                    var recording = new CopyProbe { Request=false };
                    var snapshot = new CopyProbe();
                    renderer.Output = recording;
                    Draw(pq);
                    Check(Field<object?>(renderer,"_hdrSdrCopy")==null,"no SDR texture or second target when a recorder is not requesting");
                    recording.Request=true;
                    renderer.Snapshot=snapshot;
                    Draw(pq);
                    renderer.DrainOutput();
                    Check(snapshot.Rows.Count==1 && recording.Rows.Count==1 && snapshot.Rows[0].SequenceEqual(recording.Rows[0]),
                        "a simultaneous HDR screenshot and recording share a single tone-mapped output");
                    int[] displayCapture=snapshot.Rows.Single();
                    Check(displayCapture[0]==0 && displayCapture[1] is >=242 and <=247 && displayCapture[2]==255 && displayCapture[3]==255,
                        $"SDR copy maps P010 PQ to full range sRGB: {string.Join(",",displayCapture)}");
                    Check(Read(renderer).SequenceEqual(pixel),"recording leaves the original FP16 HDR preview unchanged");
                    renderer.Output=null;
                    foreach (bool full in new[] { false, true })
                    {
                        using var chart = P010(640,360,full);
                        settings.Output.FullRangeP010 = full;
                        settings.Output.InputTransfer = CardTransfer.Pq;
                        Draw(chart);
                        var pqLevel = Read(renderer);
                        Check(Math.Abs(pqLevel[0])<.001 && Math.Abs(pqLevel[2]*80-1000)<16, $"PQ correct range, full={full}");
                        double[] code = [0,.5,.75,1];
                        SetLuma(chart,code,full);
                        settings.Output.InputTransfer = CardTransfer.Hlg;
                        Draw(chart);
                        var hlg = Read(renderer);
                        Check(Math.Abs(hlg[0])<.001 && Math.Abs(hlg[1]*80-50.7)<1 && Math.Abs(hlg[2]*80-203)<2 &&
                            Math.Abs(hlg[3]*80-1000)<2, $"HLG reference black, midtone, diffuse white and peak, full={full}");
                        settings.Output.InputTransfer = CardTransfer.Bt709;
                        Draw(chart);
                        var sdr709 = Read(renderer);
                        Check(Math.Abs(sdr709[0])<.001 && Math.Abs(sdr709[1]*80-38.46)<.5 && Math.Abs(sdr709[3]*80-203)<1,
                            $"BT.709 scales to paper white on HDR, full={full}");
                        settings.Output.HdrToneMapToSdr = true;
                        Draw(chart);
                        sdr709 = Read(renderer);
                        Check(Math.Abs(sdr709[1]-.1895)<.002 && Math.Abs(sdr709[3]-1)<.001,
                            $"BT.709 to SDR retains white without a second tone map, full={full}");
                        settings.Output.HdrToneMapToSdr = false;
                    }
                    using var linear=ScRgb(640,360);
                    Draw(linear);
                    pixel=Read(renderer);
                    Check(Math.Abs(pixel[2]-12.5)<.01,"FP16 desktop capture preserves linear 1000-nit values");
                    settings.Output.InputTransfer = CardTransfer.Pq;
                    settings.Output.FullRangeP010 = false;
                    var hdrStill = new CopyProbe();
                    renderer.Snapshot=hdrStill;
                    Draw(linear);
                    renderer.DrainOutput();
                    settings.Output.HdrToneMapToSdr=true;
                    renderer.Snapshot=snapshot;
                    Draw(linear);
                    renderer.DrainOutput();
                    Check(snapshot.Rows.Count==2 && snapshot.Rows[1].SequenceEqual(hdrStill.Rows.Single()) &&
                        snapshot.Rows[1].Zip(displayCapture,(a,b)=>Math.Abs(a-b)).Max()<=1,
                        $"tone-mapped monitor is not tone-mapped again in stills: {string.Join(",",snapshot.Rows.Last())} / {string.Join(",",hdrStill.Rows.Single())}");
                    pixel=Read(renderer);
                    Check(pixel.All(v=>float.IsFinite(v)&&v>=0&&v<=1) && pixel[1]<pixel[2] && pixel[2]<=pixel[3],"SDR fallback compresses highlights monotonically into display range");
                    settings.Scaling.Filter=ScalingFilter.Dlss5; settings.DisableProcessing=false;
                    Draw(linear);
                    Check(renderer.BackendName.Contains("HDR preservation"),"SDR-only neural path cannot silently corrupt HDR input");
                    settings=new PreviewRenderSettings { VSyncEnabled=false,Output=new() { HdrCaptureEnabled=true,HdrEffects=true },
                        Scaling=new() { Sharpness=0 } };
                    Draw(linear);
                    Check(renderer.ApplyingHdrEffects && renderer.BackendName.Contains("HDR effects"),"GPU working path is opt-in and reports active");
                    var passthrough=Read(renderer);
                    Check(Math.Abs(passthrough[0])<.001 && Math.Abs(passthrough[1]*80-203)<.5 &&
                        passthrough[2]==12.5f && passthrough[3]==50,"neutral HDR effects preserve FP16 luminance and 4000 nit peak");
                    Draw(pq);
                    var guidePq=Read(renderer);
                    Check(Math.Abs(guidePq[1]*80-203)<4 && Math.Abs(guidePq[2]*80-1000)<16 && Math.Abs(guidePq[3]*80-4000)<70,
                        "GPU texture guide also works with raw P010 PQ");
                    void Snap() => settings=JsonSerializer.Deserialize<PreviewRenderSettings>(JsonSerializer.Serialize(settings))!;
                    settings.Color.Brightness = -.35;
                    Snap();
                    Draw(linear);
                    var colored=Read(renderer);
                    renderer.Output=recording;
                    Draw(linear);
                    renderer.DrainOutput();
                    Check(recording.Rows.Count==2 && recording.Rows[1][1]<220 && recording.Rows[1][2]==255 &&
                        Read(renderer).SequenceEqual(colored),"graded HDR copy includes effects without changing display highlights");
                    renderer.Output=null;
                    Check(colored[1]<1.65 && colored[1]>.2 && colored[2]==12.5f && colored[3]==50f,
                        "live grade changes diffuse white without flattening highlights");
                    settings.Picture.Mix=0;
                    Snap();
                    Draw(linear);
                    Check(Read(renderer).SequenceEqual(passthrough), "zero mix in HDR restores the exact FP16 input");
                    settings.Picture.Mix=1;
                    settings.Picture.View=ComparisonView.Split;
                    Snap();
                    Draw(linear);
                    Check(Read(renderer).SequenceEqual(passthrough),"original side of HDR split retains absolute luminance");
                    settings.Picture.Divider=.25;
                    Snap();
                    Draw(linear);
                    Check(Read(renderer).SequenceEqual(colored),"HDR split divider changes the processed area");
                    settings.Picture=new() { Protection=ProtectionRegion.Custom,Left=.25,Top=.2,Width=.25,Height=.6 };
                    Snap();
                    Draw(linear);
                    Check(Read(renderer).SequenceEqual(passthrough),"protected area restores uncompressed highlights and midtones");
                    settings.Picture=new();
                    settings.Chain=EffectChain.Snapshot(new() { Scaling=new() { Filter=ScalingFilter.FsrEasu,Sharpness=0 },Color=settings.Color });
                    settings.Chain.Enabled=true;
                    Snap();
                    size=new(1280,720);
                    renderer.Snapshot=snapshot;
                    Draw(linear);
                    renderer.DrainOutput();
                    Check(snapshot.Rows.Count==3 && snapshot.Rows[2].SequenceEqual(recording.Rows[1]),
                        "resized HDR chain output uses the same graded tone map");
                    Check(renderer.BackendName.Contains("Chain") && Read(renderer).SequenceEqual(colored),
                        "HDR chain uses GPU input and preserves scRGB across a change of resolution");
                    if (args.Contains("--rtx-hdr"))
                    {
                        settings.Chain.Layers.Insert(0,new EffectLayer { Kind=EffectKind.Neural });
                        Snap();
                        Draw(linear);
                        Draw(linear);
                        var nr=Read(renderer);
                        Check(renderer.BackendName.Contains("Chain: 3 active") && !renderer.BackendName.Contains("bypass") &&
                            nr.All(float.IsFinite) && nr[3]==50f && nr[2]==12.5f,"neural stage and grade return to full HDR on an RTX GPU");
                        settings.Chain=new();
                        settings.Scaling.Filter=ScalingFilter.Dlss45;
                        Snap();
                        Draw(pq);
                        Check(renderer.BackendName.Contains("native") && !renderer.BackendName.Contains("bypass") &&
                            Math.Abs(Read(renderer)[3]*80-4000)<70,"native SR uses HDR working texture at 2x resolution");
                    }
                    settings=new PreviewRenderSettings { VSyncEnabled=false,Output=new() { HdrCaptureEnabled=true } };
                    Draw(linear);
                    Check(!renderer.ApplyingHdrEffects && Read(renderer).SequenceEqual(passthrough), "return to unprocessed HDR without a device restart");
                    foreach (var target in new[]{new Size(1920,1080),new Size(2560,1440),new Size(3840,2160)})
                    {
                        size=target;
                        using var hd=P010(1920,1080);
                        var samples=new List<double>();
                        for(int i=0;i<90;i++)
                        {
                            long start=Stopwatch.GetTimestamp();
                            Draw(hd);
                            typeof(D3D12PreviewRenderer).GetMethod("WaitForGpu",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(renderer,null);
                            if(i>=30) samples.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                        }
                        samples.Sort();
                        Console.WriteLine($"HDR GPU-completion benchmark {target}: median={samples[30]:F3}ms p95={samples[57]:F3}ms max={samples[^1]:F3}ms");
                        Check(Field<int>(renderer,"_targetWidth")==target.Width,"HDR fullscreen resize updates surface to " + target);
                    }
                    var sdr=new byte[640*360*4];
                    renderer.Render(sdr,640,360,2560,false,size,settings);
                    Check(Field<Format>(renderer,"_surfaceFormat")==Format.B8G8R8A8_UNorm,"return to SDR restores the original 8-bit swapchain");
                    if(args.Contains("--debug-gpu"))
                    {
                        using var info=Field<ID3D12Device2>(renderer,"_device").QueryInterface<Vortice.Direct3D12.Debug.ID3D12InfoQueue>();
                        var errors=new List<string>();
                        for(ulong i=0;i<info.NumStoredMessages;i++) {
                            var message=info.GetMessage(i);
                            if(message.Severity is Vortice.Direct3D12.Debug.MessageSeverity.Error or Vortice.Direct3D12.Debug.MessageSeverity.Corruption) errors.Add(message.Description);
                        }
                        foreach(var error in errors) Console.WriteLine(error);
                        Check(errors.Count==0,"HDR transitions/resizes are clean under the D3D12 debug layer");
                    }
                }
                catch(Exception ex) { failure=ex; }
                finally { form.BeginInvoke(()=>form.Close()); }
            });
        };
        Application.Run(form);task!.GetAwaiter().GetResult();
        if(failure!=null) throw failure;
        Console.WriteLine($"PASS: {passed} HDR/FSR integration checks");
    }
    internal static CapturedFrame P010(int w,int h,bool full=false)
    {
        byte[] data=ArrayPool<byte>.Shared.Rent(w*h*3);
        var chart = new CapturedFrame(data,w,h,w*2,false,0,0,CapturePixelFormat.P010Hdr10);
        var pq=new double[]{0,203,1000,4000}.Select(n=>{
            double p=Math.Pow(n/10000,.1593017578125);
            return Math.Pow((.8359375+18.8515625*p)/(1+18.6875*p),78.84375);
        }).ToArray();
        SetLuma(chart,pq,full);
        return chart;
    }
    private static void SetLuma(CapturedFrame chart, double[] values,bool full)
    {
        int w=chart.Width,h=chart.Height;
        var levels=values.Select(v=>(ushort)(Math.Round(full ? 1023*v : 64+876*v)*64)).ToArray();
        var words=MemoryMarshal.Cast<byte,ushort>(chart.Pixels.AsSpan(0,w*h*3));
        for(int y=0;y<h;y++) for(int x=0;x<w;x++) words[y*w+x]=levels[Math.Min(3,x*4/w)];
        words.Slice(w*h).Fill(32768);
    }
    private static void SinkFormats()
    {
        FrameCallback callback=(_,_,_)=>{};
        DirectShowLib.DsError.ThrowExceptionForHR(MdCreateHdrSink(callback,out var sink));
        var pin=DirectShowLib.DsFindPin.ByDirection(sink,DirectShowLib.PinDirection.Input,0);
        var mt=new DirectShowLib.AMMediaType {
            majorType=DirectShowLib.MediaType.Video,subType=new Guid("30313050-0000-0010-8000-00aa00389b71"),formatType=DirectShowLib.FormatType.VideoInfo2,
            formatSize=Marshal.SizeOf<DirectShowLib.VideoInfoHeader2>()
        };
        mt.formatPtr=Marshal.AllocCoTaskMem(mt.formatSize);
        try {
            Marshal.StructureToPtr(new DirectShowLib.VideoInfoHeader2 { BmiHeader=new DirectShowLib.BitmapInfoHeader { Size=40,Width=1920,Height=-1080,BitCount=24,Compression=0x30313050,ImageSize=1920*1080*3 } },mt.formatPtr,false);
            Check(pin.QueryAccept(mt)==0,"native HDR sink accepts top-down P010 VideoInfo2, unlike the legacy Sample Grabber");
            mt.subType=DirectShowLib.MediaSubType.RGB32;
            Check(pin.QueryAccept(mt)!=0,"native HDR sink rejects an SDR RGB32 conversion");
        }
        finally {
            DirectShowLib.DsUtils.FreeAMMediaType(mt);Marshal.ReleaseComObject(pin);Marshal.ReleaseComObject(sink);GC.KeepAlive(callback);
        }
    }
    private static CapturedFrame ScRgb(int w,int h)
    {
        byte[] data=ArrayPool<byte>.Shared.Rent(w*h*8);
        var values=MemoryMarshal.Cast<byte,Half>(data.AsSpan(0,w*h*8));
        float[] levels={0,203f/80,12.5f,50};
        for(int y=0;y<h;y++) for(int x=0;x<w;x++) {
            int offset=(y*w+x)*4;values[offset]=values[offset+1]=values[offset+2]=(Half)levels[Math.Min(3,x*4/w)];values[offset+3]=(Half)1;
        }
        return new(data,w,h,w*8,false,0,0,CapturePixelFormat.ScRgbFloat16);
    }
    private static unsafe float[] Read(D3D12PreviewRenderer renderer)
    {
        var device=Field<ID3D12Device2>(renderer,"_device");var queue=Field<ID3D12CommandQueue>(renderer,"_commandQueue");
        var swap=Field<IDXGISwapChain3>(renderer,"_swapChain");
        using var tex=swap.GetBuffer<ID3D12Resource>(renderer.PresentedBuffer);
        uint w=(uint)tex.Description.Width,h=tex.Description.Height,pitch=(w*8+255)&~255u;
        using var buffer=device.CreateCommittedResource(HeapType.Readback,ResourceDescription.Buffer((ulong)pitch*h),ResourceStates.CopyDest);
        using var allocator=device.CreateCommandAllocator(CommandListType.Direct);
        using var list=device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct,allocator);
        var footprint=new PlacedSubresourceFootPrint{Footprint=new SubresourceFootPrint{Format=Format.R16G16B16A16_Float,Width=w,Height=h,Depth=1,RowPitch=pitch}};
        list.ResourceBarrierTransition(tex,ResourceStates.Common,ResourceStates.CopySource);
        list.CopyTextureRegion(new TextureCopyLocation(buffer,footprint),0,0,0,new TextureCopyLocation(tex,0));
        list.ResourceBarrierTransition(tex,ResourceStates.CopySource,ResourceStates.Common);list.Close();queue.ExecuteCommandList(list);
        using var fence=device.CreateFence(0);using var done=new AutoResetEvent(false);
        queue.Signal(fence,1).CheckError();fence.SetEventOnCompletion(1,done).CheckError();
        if(!done.WaitOne(10000)) throw new TimeoutException();
        void* ptr=null;buffer.Map(0,null,&ptr).CheckError();
        try {
            float[] result=new float[4];
            for(int i=0;i<4;i++) result[i]=(float)*(Half*)((byte*)ptr+(h/2)*pitch+(w*(uint)(2*i+1)/8)*8);
            return result;
        }
        finally {buffer.Unmap(0);}
    }
}
