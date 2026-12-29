using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace MirrorDeck.App.Services;

// Do not register the executable's current path: a portable folder can be moved
// or upgraded while an external DirectShow consumer still holds the camera DLL.
internal static class CameraRegistration
{
    private const string ClassId = "{E144F0BF-29B3-46B7-A7D7-58386DFF2830}";
    private const string ClassKey = @"Software\Classes\CLSID\" + ClassId;
    private const string DeviceKey = @"Software\Classes\CLSID\{860BB310-5D01-11D0-BD3B-00A0C911CE86}\Instance\" + ClassId;
    private const string FriendlyName = "MirrorDeck Camera";
    private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MirrorDeck","Camera");
    private static string Current => Path.Combine(Folder,"MirrorDeck.Camera.dll");
    private static string Source => Path.Combine(AppContext.BaseDirectory,"MirrorDeck.Camera.dll");

    public static bool Installed
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(ClassKey+@"\InprocServer32");
            using var device = Registry.CurrentUser.OpenSubKey(DeviceKey);
            return string.Equals(key?.GetValue(null) as string,Current,StringComparison.OrdinalIgnoreCase) &&
                device?.GetValue("CLSID") as string == ClassId && File.Exists(Current);
        }
    }

    private delegate int BuildData(out nint bytes,out int length);

    internal static byte[] ReadMetadata(string file)
    {
        nint library = NativeLibrary.Load(file);
        nint data = 0;
        try
        {
            var metadata = Marshal.GetDelegateForFunctionPointer<BuildData>(NativeLibrary.GetExport(library,"MdCameraMetadata"));
            Marshal.ThrowExceptionForHR(metadata(out data, out int length));
            if (length is <= 0 or > 65536 || data == 0) throw new InvalidDataException("Invalid camera registration data.");
            var result = new byte[length];
            Marshal.Copy(data,result,0,length);
            return result;
        }
        finally
        {
            if (data != 0) Marshal.FreeCoTaskMem(data);
            NativeLibrary.Free(library);
        }
    }

    private static void CheckOwnership()
    {
        using var key = Registry.CurrentUser.OpenSubKey(ClassKey+@"\InprocServer32");
        using var device = Registry.CurrentUser.OpenSubKey(DeviceKey);
        if (key?.GetValue(null) is string existing && !string.Equals(existing,Current,StringComparison.OrdinalIgnoreCase) ||
            device?.GetValue("CLSID") is string existingId && !existingId.Equals(ClassId,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("A different camera registration already uses this identifier.");
    }

    public static void Install()
    {
        CheckOwnership();
        if (Installed) return;
        var metadata = ReadMetadata(Source);
        Directory.CreateDirectory(Folder);
        var stage = Path.Combine(Folder,Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.Copy(Source,stage);
            File.Move(stage,Current,true);
            using var cls = Registry.CurrentUser.CreateSubKey(ClassKey);
            cls.SetValue(null,FriendlyName);
            using var server = cls.CreateSubKey("InprocServer32");
            server.SetValue(null,Current);
            server.SetValue("ThreadingModel","Both");
            using var entry = Registry.CurrentUser.CreateSubKey(DeviceKey);
            entry.SetValue("CLSID",ClassId);
            entry.SetValue("FriendlyName",FriendlyName);
            entry.SetValue("FilterData",metadata,RegistryValueKind.Binary);
        }
        catch
        {
            if (File.Exists(stage)) File.Delete(stage);
            if (!Installed) Remove();
            throw;
        }
    }

    public static void Remove()
    {
        CheckOwnership();
        if (File.Exists(Current)) File.Delete(Current);
        Registry.CurrentUser.DeleteSubKey(DeviceKey,false);
        Registry.CurrentUser.DeleteSubKey(ClassKey+@"\InprocServer32",false);
        Registry.CurrentUser.DeleteSubKey(ClassKey,false);
        if (Directory.Exists(Folder) && Directory.GetFileSystemEntries(Folder).Length==0)
            Directory.Delete(Folder,false);
    }
}
