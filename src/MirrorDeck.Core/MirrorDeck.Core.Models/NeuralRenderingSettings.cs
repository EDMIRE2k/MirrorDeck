namespace MirrorDeck.Core.Models;

public enum NeuralStyle { Default, Natural, Cinematic }
public enum NeuralPreset { Default, A, B, C }
public enum PictureGuard { Off, Auto, Manual }

public readonly record struct NeuralGuard(double Hue, double Chroma, double Grays, double Color,
    double Luma, double Shadows, double Highlights, double Compression, double Stability);

public sealed class NeuralRenderingSettings
{
    public int Passes { get; set; } = 1;
    public NeuralPreset Preset { get; set; }
    public NeuralStyle Style { get; set; }
    public int WorkHeight { get; set; } = 720;
    public double Intensity { get; set; } = 2;
    public double LocalTone { get; set; } = 2;
    public double LocalStructure { get; set; } = 2;
    public double SkinStructure { get; set; } = -1;
    public bool AutomaticMask { get; set; }
    public bool UiCorrection { get; set; }
    public double ColorStrength { get; set; } = 1;
    public double Blend { get; set; } = 1;
    public double Gain { get; set; } = 1;
    public PictureGuard Guard { get; set; }
    public double Protection { get; set; } = 1;
    public double Hue { get; set; } = .5;
    public double Chroma { get; set; } = .35;
    public double Grays { get; set; } = .65;
    public double Color { get; set; } = .1;
    public double Luma { get; set; } = .1;
    public double Shadows { get; set; } = .4;
    public double Highlights { get; set; } = .65;
    public double Compression { get; set; } = .5;
    public double Stability { get; set; } = .25;

    private NeuralGuard Automatic() => Style switch
    {
        NeuralStyle.Cinematic => new(.32,.28,.65,.12,.08,.50,.76,.6,.38),
        NeuralStyle.Natural => new(.62,.45,.78,.20,.16,.40,.58,.45,.22),
        _ => new(.5,.35,.65,.1,.1,.4,.65,.5,.25)
    };

    public NeuralGuard ResolveGuard() => Guard switch
    {
        PictureGuard.Manual => new(Hue,Chroma,Grays,Color,Luma,Shadows,Highlights,Compression,Stability),
        PictureGuard.Auto => Automatic(),
        _ => default
    };

    public void UseStyleValues()
    {
        (Hue,Chroma,Grays,Color,Luma,Shadows,Highlights,Compression,Stability)=Automatic();
        Guard = PictureGuard.Manual;
    }

    public NeuralRenderingSettings Copy() => (NeuralRenderingSettings)MemberwiseClone();
}
