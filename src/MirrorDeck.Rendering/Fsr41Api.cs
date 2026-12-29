using System;
using System.IO;
using System.Runtime.InteropServices;

namespace MirrorDeck.Rendering;

public static class Fsr41Api
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ProbeDelegate(nint device, [MarshalAs(UnmanagedType.LPWStr)] string runtime);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint CreateDelegate(nint device, [MarshalAs(UnmanagedType.LPWStr)] string runtime, [MarshalAs(UnmanagedType.LPWStr)] string shader, uint w, uint h, uint ow, uint oh);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void DestroyDelegate(nint context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint DispatchDelegate(nint context, nint list, nint input, uint slot, int bottom, float sharpness);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint ErrorDelegate();
    private static readonly Lazy<nint> Module = new(() => NativeLibrary.Load(Path.Combine(HostDirectory, "MirrorDeck.NativeFsr.dll")));
    private static T Function<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(Module.Value, name));
    private static string HostDirectory => File.Exists(Path.Combine(AppContext.BaseDirectory, "MirrorDeck.NativeFsr.dll")) ? AppContext.BaseDirectory : Path.Combine(AppContext.BaseDirectory, "PreviewHost");
    public static string RuntimePath => Path.Combine(HostDirectory, "Fsr41", "amd_fidelityfx_upscaler_dx12.dll");
    private static string XeRuntime => Path.Combine(HostDirectory, "libxess.dll");
    public static bool IsSupported(nint device, bool intel=false)
    {
        try
        {
            string runtime=intel ? XeRuntime : RuntimePath;
            return File.Exists(runtime) && File.Exists(Path.Combine(HostDirectory,"CaptureMotion.hlsl")) &&
                Function<ProbeDelegate>("MdFsrProbe")(device,runtime) != 0;
        }
        catch { return false; }
    }
    private static string Error => Marshal.PtrToStringAnsi(Function<ErrorDelegate>("MdFsrError")()) ?? "FSR 4.1 failed";
    public static nint Create(nint device, int w, int h, int ow, int oh, bool intel=false)
    {
        nint context = Function<CreateDelegate>("MdFsrCreate")(device, intel ? XeRuntime : RuntimePath, Path.Combine(HostDirectory,"CaptureMotion.hlsl"), (uint)w,(uint)h,(uint)ow,(uint)oh);
        if (context == 0) throw new InvalidOperationException(Error);
        return context;
    }
    public static void Destroy(nint context) { if (context != 0) Function<DestroyDelegate>("MdFsrDestroy")(context); }
    private static readonly Lazy<DestroyDelegate> ResetFunction = new(() => Function<DestroyDelegate>("MdFsrResetHistory"));
    public static void InvalidateHistory(nint context) => ResetFunction.Value(context);
    private static readonly Lazy<DispatchDelegate> DispatchFunction = new(() => Function<DispatchDelegate>("MdFsrDispatch"));
    public static nint Dispatch(nint context, nint list, nint input, uint slot, bool bottom, float sharpness)
    {
        nint result = DispatchFunction.Value(context,list,input,slot,bottom?1:0,sharpness);
        if (result == 0) throw new InvalidOperationException(Error);
        return result;
    }
}
