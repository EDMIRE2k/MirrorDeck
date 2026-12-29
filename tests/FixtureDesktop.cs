using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

// Keep the UI smoke test out of the user's foreground desktop. Only the
// test runner and its disposable child processes inherit this desktop.
internal static class FixtureDesktop
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Size;
        public nint Descriptor;
        public int Inheritable;
    }

    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved,Desktop,Title;
        public int X,Y,Width,Height,CharsX,CharsY,Fill,Flags;
        public short Show,ByteCount;
        public nint Bytes,Input,Output,Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Child
    {
        public nint Process,Thread;
        public int Pid,Tid;
    }

    [DllImport("user32.dll",SetLastError=true,CharSet=CharSet.Unicode)]
    private static extern nint CreateDesktop(string name,nint device,nint mode,uint flags,uint access,ref SecurityAttributes security);
    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(nint handle);
    [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode)]
    private static extern bool CreateProcess(string exe,StringBuilder command,nint processAttrs,nint threadAttrs,
        bool inherit,uint flags,nint environment,string workingDirectory,ref StartupInfo startup,out Child child);
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(nint handle,uint milliseconds);
    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(nint handle,out int code);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    public static int Run(string package,string sample)
        => Run(["--portable", Path.GetFullPath(package),Path.GetFullPath(sample)]);

    public static StreamWriter Log(string trace)
    {
        var output = new StreamWriter(new FileStream(trace,FileMode.CreateNew,FileAccess.Write,FileShare.Read))
            { AutoFlush = true };
        Console.SetOut(output);
        Console.SetError(output);
        return output;
    }

    public static int Run(string[] options)
    {
        string exe = Environment.ProcessPath!;
        string id = "MirrorDeck.Tests."+Guid.NewGuid().ToString("N");
        string log=Path.GetFullPath(Path.Combine("artifacts",id+".log"));
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        var sa = new SecurityAttributes { Size=Marshal.SizeOf<SecurityAttributes>(),Inheritable=1 };
        nint desktop = CreateDesktop(id,0,0,0,0x02 | 0x01 | 0x40 | 0x80 | 0x04,ref sa);
        if (desktop==0) throw new Win32Exception();
        try
        {
            var si = new StartupInfo {Size=Marshal.SizeOf<StartupInfo>(),Desktop=id};
            string Quote(string arg)
            {
                if (arg.Contains('"')) throw new ArgumentException("Invalid path");
                return "\""+arg.TrimEnd('\\')+"\"";
            }
            var args = new StringBuilder($"{Quote(exe)} --fixture-ui {Quote(log)} " + string.Join(" ",options.Select(Quote)));
            if (!CreateProcess(exe,args,0,0,true,0x08000000,0,Environment.CurrentDirectory,ref si,out var child))
                throw new Win32Exception();
            try
            {
                if (WaitForSingleObject(child.Process,uint.MaxValue)!=0 || !GetExitCodeProcess(child.Process,out int code))
                    throw new Win32Exception();
                if (File.Exists(log)) Console.Write(File.ReadAllText(log));
                return code;
            }
            finally { CloseHandle(child.Thread); CloseHandle(child.Process); }
        }
        finally { CloseDesktop(desktop); }
    }
}
