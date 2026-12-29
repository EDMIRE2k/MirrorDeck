using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace MirrorDeck.Core.Models;

// A 3D cube is uploaded as a 2D strip of blue slices (red runs fastest in a .cube).
public sealed record CubeLut(int Size, Half[] Rgba)
{
    public static string StoragePath(string directory, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 164 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !name.EndsWith(".cube", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(name) != name)
            throw new InvalidDataException("Select a .cube file from the LUT library.");
        return Path.Combine(directory, "luts", name);
    }

    public static CubeLut Read(string path, System.Threading.CancellationToken cancel = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return Read(stream, cancel);
    }

    public static CubeLut Read(Stream stream, System.Threading.CancellationToken cancel = default)
    {
        if (stream.Length > 32 * 1024 * 1024) throw new InvalidDataException("LUT must be smaller than 32 MB.");
        using var input = new StreamReader(stream, Encoding.UTF8, true, leaveOpen:true);
        int size = 0, count = 0;
        Half[] data = Array.Empty<Half>();
        while (input.ReadLine() is { } line)
        {
            cancel.ThrowIfCancellationRequested();
            if (line.Length > 8192) throw new InvalidDataException("Invalid LUT row.");
            int comment = line.IndexOf('#');
            if (comment >= 0) line = line[..comment];
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || parts[0] == "TITLE") continue;
            if (parts[0] == "LUT_3D_SIZE")
            {
                if (size != 0 || parts.Length != 2 || !int.TryParse(parts[1], out size) || size < 2 || size > 65)
                    throw new InvalidDataException("Choose a 3D LUT with 2 to 65 points per channel.");
                data = new Half[size * size * size * 4];
                continue;
            }
            if (parts[0] is "DOMAIN_MIN" or "DOMAIN_MAX")
            {
                int limit = parts[0] == "DOMAIN_MIN" ? 0 : 1;
                if (parts.Length != 4 || Parse(parts[1]) != limit || Parse(parts[2]) != limit || Parse(parts[3]) != limit)
                    throw new InvalidDataException("Only 0 to 1 input domains are supported.");
                continue;
            }
            if (parts.Length != 3 || count >= size * size * size) throw new InvalidDataException("Invalid 3D LUT data.");
            int r = count % size, g = count / size % size, b = count / (size * size);
            int offset = (g * size * size + b * size + r) * 4;
            for (int i = 0; i < 3; i++) data[offset + i] = (Half)Parse(parts[i]);
            data[offset + 3] = (Half)1;
            ++count;
        }
        if (size == 0 || count != size * size * size) throw new InvalidDataException("Incomplete 3D LUT.");
        return new CubeLut(size, data);
    }

    // Write just the samples, in file order, at the renderer's precision.
    // Do not share arbitrary titles, comments or metadata from a user LUT.
    public void Write(Stream stream)
    {
        using var output = new StreamWriter(stream,new UTF8Encoding(false),leaveOpen:true) { NewLine = "\n" };
        output.WriteLine("LUT_3D_SIZE " + Size.ToString(CultureInfo.InvariantCulture));
        for (int b=0; b<Size; b++)
        for (int g=0; g<Size; g++)
        for (int r=0; r<Size; r++)
        {
            int start = (g * Size * Size + b * Size + r)*4;
            for (int channel=0; channel<3; channel++)
            {
                if (channel>0) output.Write(' ');
                output.Write(Rgba[start+channel].ToString("R",CultureInfo.InvariantCulture));
            }
            output.WriteLine();
        }
    }

    private static float Parse(string token) =>
        float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && float.IsFinite(n) && Math.Abs(n) <= 65504
            ? n : throw new InvalidDataException("Invalid LUT number.");
}
