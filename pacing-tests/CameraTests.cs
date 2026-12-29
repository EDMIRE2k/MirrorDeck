using System.Diagnostics;
using System.Runtime.InteropServices;
using DirectShowLib;
using MirrorDeck.PreviewHost;
using System.Globalization;

internal static class CameraTests
{
    [ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFactory
    {
        void CreateInstance(nint outer, ref Guid iid,[MarshalAs(UnmanagedType.Interface)] out IBaseFilter filter);
        void LockServer([MarshalAs(UnmanagedType.Bool)]bool value);
    }
    private delegate int GetFactory(ref Guid clsid,ref Guid iid,[MarshalAs(UnmanagedType.Interface)] out IFactory factory);
    private delegate int Metadata(out nint p,out int length);
    internal static void Run(string file,Action<bool,string> check)
    {
        Application.OleRequired();
        var lib = NativeLibrary.Load(Path.GetFullPath(file));
        var metadata=Marshal.GetDelegateForFunctionPointer<Metadata>(NativeLibrary.GetExport(lib,"MdCameraMetadata"));
        Marshal.ThrowExceptionForHR(metadata(out var data,out int length));
        check(length>32,"system filter metadata created without registry changes");
        Marshal.FreeCoTaskMem(data);
        var factoryMethod=Marshal.GetDelegateForFunctionPointer<GetFactory>(NativeLibrary.GetExport(lib,"DllGetClassObject"));
        var id=new Guid("e144f0bf-29b3-46b7-a7d7-58386dff2830");
        var iid=typeof(IFactory).GUID;
        Marshal.ThrowExceptionForHR(factoryMethod(ref id,ref iid,out var factory));
        var filterId=typeof(IBaseFilter).GUID;
        foreach(int index in new[]{0,3})
        {
            factory.CreateInstance(0,ref filterId,out var camera);
            var graph=(IGraphBuilder)new FilterGraph();
            var builder=(ICaptureGraphBuilder2)new CaptureGraphBuilder2();
            var grabber=(IBaseFilter)new SampleGrabber();
            var sink=(IBaseFilter)new NullRenderer();
            var grab=(ISampleGrabber)grabber;
            var control=(IMediaControl)graph;
            int count=0, color=0,black=0;
            double last=-1;
            try
            {
                DsError.ThrowExceptionForHR(builder.SetFiltergraph(graph));
                DsError.ThrowExceptionForHR(graph.AddFilter(camera,"Test Camera"));
                var pin=DsFindPin.ByDirection(camera,PinDirection.Output,0);
                var config=(IAMStreamConfig)pin;
                DsError.ThrowExceptionForHR(config.GetNumberOfCapabilities(out int modes,out int size));
                check(modes==4,"four camera modes available");
                var caps=Marshal.AllocCoTaskMem(size);
                DsError.ThrowExceptionForHR(config.GetStreamCaps(index,out var mt,caps));
                DsError.ThrowExceptionForHR(config.SetFormat(mt));
                var header=Marshal.PtrToStructure<VideoInfoHeader>(mt.formatPtr)!;
                int width=header.BmiHeader.Width,height=header.BmiHeader.Height;
                check(width==(index==0?1920:1280) && height==(index==0?1080:720),"selected output dimensions");
                Marshal.FreeCoTaskMem(caps);
                DsUtils.FreeAMMediaType(mt);
                Marshal.ReleaseComObject(pin);
                DsError.ThrowExceptionForHR(graph.AddFilter(grabber,"Grabber"));
                DsError.ThrowExceptionForHR(graph.AddFilter(sink,"Sink"));
                var cb = new SampleGrabberFrameCallback((p,len,time) =>
                {
                    if(len!=width*height*4 || time<=last)return;
                    last=time;
                    int red=Marshal.ReadByte(p,((height-32)*width+50)*4+2);
                    int blue=Marshal.ReadByte(p,(31*width+50)*4);
                    if(red>200 && blue>200)Interlocked.Increment(ref color);
                    if(red==0 && blue==0)Interlocked.Increment(ref black);
                    Interlocked.Increment(ref count);
                });
                DsError.ThrowExceptionForHR(grab.SetCallback(cb,1));
                DsError.ThrowExceptionForHR(builder.RenderStream(PinCategory.Capture,MediaType.Video,camera,grabber,sink));
                DsError.ThrowExceptionForHR(control.Run());
                using (var sender=new CameraPublisher())
                {
                    var frame=new OutputFrame(640,360,Stopwatch.GetTimestamp());
                    frame.Data.AsSpan(0,frame.Length).Clear();
                    for(int i=0;i<640*360;i++)frame.Data[i*4+(i<640*180?2:0)]=255;
                    sender.Submit(frame);
                    Thread.Sleep(1450);
                    Console.WriteLine($"Camera {width}: {count} frames. Pixel hits: {color}. {sender.Error}");
                    check(sender.Live && color>(index==0?58:28),"camera delivers oriented live frames at negotiated rate");
                }
                int start=black;
                Thread.Sleep(300);
                check(black-start>=4,"camera turns black when sharing stops");
                GC.KeepAlive(cb);
            }
            finally
            {
                control.Stop();
                grab.SetCallback(null,1);
                foreach(var obj in new object[]{builder,sink,grabber,camera,graph})Marshal.FinalReleaseComObject(obj);
            }
        }
    }
}
