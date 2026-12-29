using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MirrorDeck.Core.Models;

namespace MirrorDeck.App.Services;

// Deliberately not a MirrorDeckSettings file. Device, output, application,
// playback, access and local file settings never enter this format.
public sealed record PictureLook(ScalingSettings Scaling, EnhancementSettings Enhancement,
    ColorSettings Color, PictureTools Picture, EffectChain Chain)
{
    public static PictureLook Capture(MirrorDeckSettings source) => new(source.Scaling.Copy(),
        source.Enhancement.Copy(),source.Color.Copy(),source.Picture.Copy(),source.Chain.Copy());

    public IEnumerable<ColorSettings> Colors()
    {
        yield return Color;
        foreach (var layer in Chain.Layers.Concat(Chain.Nodes))
            yield return layer.Color;
    }
}

public static class LookFile
{
    private const int ManifestLimit = 256 * 1024;
    private const int PackageLimit = 64 * 1024 * 1024;
    private const string Name = "look.json";
    private const string Schema = "MirrorDeck.Picture/1";
    private sealed record Document(string Format, PictureLook Look);
    private static readonly JsonSerializerOptions Options = new()
    {
        IgnoreReadOnlyProperties = true,
        MaxDepth = 16,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues:false) }
    };

    // Canonicalize both on export and import. Original file names and even
    // unused comment lines in someone else's .cube never cross the boundary.
    private static byte[] Samples(CubeLut lut)
    {
        using var data = new MemoryStream();
        lut.Write(data);
        return data.ToArray();
    }

    private static string TableName(byte[] data) =>
        "Look-" + Convert.ToHexString(SHA256.HashData(data))[..16] + ".cube";

    public static void Save(string file,string storage,PictureLook snapshot,bool includeTables)
    {
        var copy = snapshot with { Color=snapshot.Color.Copy(),Chain=snapshot.Chain.Copy(),Picture=snapshot.Picture.Copy() };
        copy.Picture.View = ComparisonView.Enhanced;
        Validate(copy);
        string stage = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!,Guid.NewGuid().ToString("N")+".tmp");
        try
        {
            using (var stream = new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            using (var archive = new ZipArchive(stream,ZipArchiveMode.Create))
            {
                var aliases = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                var included = new HashSet<string>();
                long total = ManifestLimit;
                foreach (var color in copy.Colors())
                {
                    if (!includeTables || string.IsNullOrWhiteSpace(color.Lut)) { color.Lut=null; continue; }
                    if (!aliases.TryGetValue(color.Lut,out var name))
                    {
                        var bytes = Samples(CubeLut.Read(CubeLut.StoragePath(storage,color.Lut)));
                        name = TableName(bytes);
                        aliases.Add(color.Lut,name);
                        if (included.Add(name))
                        {
                            total += bytes.Length;
                            if (total>PackageLimit) throw new InvalidDataException("Too many large color tables. Export without tables.");
                            using var table = archive.CreateEntry(name,CompressionLevel.Fastest).Open();
                            table.Write(bytes);
                        }
                    }
                    color.Lut=name;
                }
                using var manifest = archive.CreateEntry(Name).Open();
                JsonSerializer.Serialize(manifest,new Document(Schema,copy),Options);
            }
            File.Move(stage,file,true);
        }
        finally { if (File.Exists(stage)) File.Delete(stage); }
    }

    private static MemoryStream ReadEntry(ZipArchiveEntry entry,int max)
    {
        if (entry.Length <= 0 || entry.Length > max) throw new InvalidDataException("Look exceeds the size limit.");
        using var source = entry.Open();
        var bytes = new byte[(int)entry.Length];
        source.ReadExactly(bytes);
        if (source.ReadByte()!=-1) throw new InvalidDataException("Invalid entry length.");
        return new MemoryStream(bytes,false);
    }

    public static PictureLook Read(string file,string storage)
    {
        using var stream = File.OpenRead(file);
        if (stream.Length > PackageLimit) throw new InvalidDataException("The look is larger than 64 MB.");
        using var archive = new ZipArchive(stream,ZipArchiveMode.Read);
        if (archive.Entries.Count > EffectChain.MaxLayers*2+2 || archive.GetEntry(Name) is not { } manifest)
            throw new InvalidDataException("Choose a MirrorDeck .mdlook file.");
        using var data = ReadEntry(manifest,ManifestLimit);
        Document? doc;
        try { doc=JsonSerializer.Deserialize<Document>(data,Options); }
        catch (JsonException ex) { throw new InvalidDataException("Unsupported picture data in this look.",ex); }
        if (doc is not { Format:Schema, Look:{ } look }) throw new InvalidDataException("Unsupported MirrorDeck look version.");
        Validate(look);
        var tables = new Dictionary<string,byte[]>();
        long total = data.Length;
        foreach (var color in look.Colors())
        {
            if (color.Lut is not string name || tables.ContainsKey(name)) continue;
            if (name.Length!=26 || !name.StartsWith("Look-",StringComparison.Ordinal) ||
                !name.EndsWith(".cube",StringComparison.Ordinal) || archive.GetEntry(name) is not { } entry)
                throw new InvalidDataException("A color table is missing from the look.");
            using var incoming = ReadEntry(entry,(int)Math.Min(PackageLimit-total,32*1024*1024));
            total += incoming.Length;
            var canonical = Samples(CubeLut.Read(incoming));
            if (TableName(canonical)!=name) throw new InvalidDataException("A color table does not match its contents.");
            tables.Add(name,canonical);
        }
        if (archive.Entries.Count!=tables.Count+1) throw new InvalidDataException("Unexpected files in the look.");
        if (tables.Count>0) InstallTables(storage,tables);
        return look;
    }

    private static void InstallTables(string storage,Dictionary<string,byte[]> tables)
    {
        Directory.CreateDirectory(Path.Combine(storage,"luts"));
        var created = new List<string>();
        try
        {
            foreach (var (name,bytes) in tables)
            {
                // Name is computed from parsed table data; never extract a ZIP path.
                string file = CubeLut.StoragePath(storage,name);
                if (File.Exists(file))
                {
                    using var existing = File.OpenRead(file);
                    if (existing.Length!=bytes.Length || !SHA256.HashData(existing).AsSpan().SequenceEqual(SHA256.HashData(bytes)))
                        throw new InvalidDataException($"An unrelated table named {name} already exists.");
                    continue;
                }
                using var output = new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                created.Add(file);
                output.Write(bytes);
            }
        }
        catch
        {
            foreach (var file in created) File.Delete(file);
            throw;
        }
    }

    internal static void Validate(PictureLook look,bool allowComparison=false)
    {
        static void Require(bool valid)
        {
            if (!valid) throw new InvalidDataException("The look has invalid or unsupported picture settings.");
        }
        static bool Unit(double n) => n is >=0 and <=1;
        static bool Signed(double n) => n is >=-1 and <=1;
        static bool Double(double n) => n is >=0 and <=2;

        static void Layer(ScalingSettings s,EnhancementSettings e,ColorSettings c)
        {
            if (s?.Neural is not { } n || e==null || c==null) throw new InvalidDataException("Incomplete picture data.");
            Require(Enum.IsDefined(s.Filter) && Enum.IsDefined(s.DlssOutputResolution) && Enum.IsDefined(s.FsrOutputResolution)
                && Enum.IsDefined(s.XeOutputResolution) && Enum.IsDefined(s.DlssMotionQuality) && Enum.IsDefined(s.DlssModel));
            Require(Unit(s.Sharpness) && Unit(s.UpscaleStrength) && Unit(s.FsrSharpness) && Unit(s.XeSharpness)
                && Unit(s.DlssSharpness) && Unit(s.DlssDetailProtection));
            Require(n.Passes is >=1 and <=4 && n.WorkHeight is 360 or 540 or 720 or 1080 or 1440 or 2160 &&
                Enum.IsDefined(n.Style) && Enum.IsDefined(n.Preset) && Enum.IsDefined(n.Guard));
            Require(Double(n.Intensity) && Double(n.LocalTone) && Double(n.LocalStructure) && Signed(n.SkinStructure)
                && Unit(n.ColorStrength) && Unit(n.Blend) && n.Gain is >=0 and <=5 && Unit(n.Protection));
            Require(Unit(n.Hue) && Unit(n.Chroma) && Unit(n.Grays) && Unit(n.Color) && Unit(n.Luma)
                && Unit(n.Shadows) && Unit(n.Highlights) && Unit(n.Compression) && Unit(n.Stability));
            Require(Unit(e.CleanUpscalingStrength) && Unit(e.Denoise) && Unit(e.EdgeRestore));
            Require(Signed(c.Temperature) && Signed(c.Tint) && Signed(c.Vibrance) && Signed(c.Shadows) &&
                Signed(c.Highlights) && Signed(c.Blacks) && Signed(c.Whites) && Signed(c.Midtones));
            Require(Double(c.Red) && Double(c.Green) && Double(c.Blue) && Unit(c.LutMix) && c.Brightness is >=-.5 and <=.5
                && Double(c.Contrast) && Double(c.Saturation) && c.Gamma is >=.1 and <=3 && c.Hue is >=-180 and <=180
                && Enum.IsDefined(c.RgbRange));
            c.ShadowBias=c.ShadowBias.Clamped();
            c.MidtoneBias=c.MidtoneBias.Clamped();
            c.HighlightBias=c.HighlightBias.Clamped();
        }
        Layer(look.Scaling,look.Enhancement,look.Color);
        if (look.Picture is not { } p || look.Chain is not { Layers:not null, Nodes:not null, Route:not null } chain)
            throw new InvalidDataException("Missing picture or chain settings.");
        Require(Enum.IsDefined(p.Protection) && (allowComparison ? Enum.IsDefined(p.View) : p.View==ComparisonView.Enhanced) && Unit(p.Mix) && Unit(p.Divider) &&
            Unit(p.Left) && Unit(p.Top) && Unit(p.Width) && Unit(p.Height) && Unit(p.Feather) &&
            p.Zoom is >=1 and <=4 && Signed(p.PanX) && Signed(p.PanY));
        Require(Enum.IsDefined(chain.Layout) && chain.Layers.Count<=EffectChain.MaxLayers &&
            chain.Nodes.Count<=EffectChain.MaxLayers && chain.Route.Count<=EffectChain.MaxLayers);
        foreach (var node in chain.Layers.Concat(chain.Nodes))
        {
            if (node==null) throw new InvalidDataException("An effect is missing from the look.");
            Require(Enum.IsDefined(node.Kind) && Math.Abs(node.X)<=5000 && Math.Abs(node.Y)<=5000);
            Layer(node.Scaling,node.Clean,node.Color);
        }
        var valid = chain.Copy();
        Require(valid.Layers.Select(x=>x.Id).SequenceEqual(chain.Layers.Select(x=>x.Id)) &&
            valid.Nodes.Select(x=>x.Id).SequenceEqual(chain.Nodes.Select(x=>x.Id)) && valid.Route.SequenceEqual(chain.Route));
    }
}
