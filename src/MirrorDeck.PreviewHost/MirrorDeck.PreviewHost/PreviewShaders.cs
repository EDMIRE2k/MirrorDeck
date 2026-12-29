using System;
using System.IO;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.D3DCompiler;

namespace MirrorDeck.PreviewHost;

internal static class PreviewShaders
{
    private static readonly Lazy<string> SharedSource = new(() =>
        Read("Preview.hlsl").Replace("#include \"PictureTools.hlsl\"", Read("PictureTools.hlsl"))
        .Replace("#include \"Upscalers.hlsl\"", Read("Upscalers.hlsl")
            .Replace("#include \"Vendor/ffx_a.h\"", Read("Vendor.ffx_a.h"))
            .Replace("#include \"Vendor/ffx_fsr1.h\"", Read("Vendor.ffx_fsr1.h"))));

    internal static string Source => SharedSource.Value;

    internal static bool Precompiled => typeof(PreviewShaders).Assembly.GetManifestResourceInfo("Shaders.Preview.PSMain.cso") != null;

    public static byte[] Load(string name, string entry)
    {
        using var stream = typeof(PreviewShaders).Assembly.GetManifestResourceStream($"Shaders.{name}.{entry}.cso");
        if (stream != null)
        {
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            return bytes;
        }
        string source = name == "Preview" ? Source : Read(name + ".hlsl");
        string profile = entry == "VSMain" ? "vs_5_0" : "ps_5_0";
        var result = Compiler.Compile(source, Array.Empty<ShaderMacro>(), null, entry, name + ".hlsl", profile,
            ShaderFlags.OptimizationLevel3, EffectFlags.None, out Blob blob, out Blob error);
        using (blob)
        using (error)
        {
            if (result.Failure)
                throw new InvalidOperationException($"Cannot compile {name}.{entry}: " +
                    (error == null ? result.Code.ToString() : Marshal.PtrToStringAnsi(error.BufferPointer)));
            var bytes = new byte[checked((int)(uint)blob.BufferSize)];
            Marshal.Copy(blob.BufferPointer,bytes,0,bytes.Length);
            return bytes;
        }
    }

    internal static string Read(string name)
    {
        using var stream = typeof(PreviewShaders).Assembly.GetManifestResourceStream("Shaders." + name)
            ?? throw new InvalidOperationException("Missing embedded preview shader: " + name);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
