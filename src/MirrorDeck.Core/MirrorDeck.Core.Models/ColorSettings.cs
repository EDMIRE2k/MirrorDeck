namespace MirrorDeck.Core.Models;

public readonly record struct ColorBias(double X, double Y)
{
    public ColorBias Clamped()
    {
        var length = System.Math.Sqrt(X * X + Y * Y);
        if (!double.IsFinite(length)) return default;
        return length > 1 ? new(X / length, Y / length) : this;
    }
}

public sealed class ColorSettings
{
    public ColorBias ShadowBias { get; set; }
    public ColorBias MidtoneBias { get; set; }
    public ColorBias HighlightBias { get; set; }
    public bool Bypass { get; set; }
    public double Temperature { get; set; }
    public double Tint { get; set; }
    public double Vibrance { get; set; }
    public double Shadows { get; set; }
    public double Highlights { get; set; }
    public double Blacks { get; set; }
    public double Whites { get; set; }
    public double Midtones { get; set; }
    public double Red { get; set; } = 1;
    public double Green { get; set; } = 1;
    public double Blue { get; set; } = 1;
    public double LutMix { get; set; } = 1;
    public string? Lut { get; set; }
    public ColorSettings Copy() => (ColorSettings)MemberwiseClone();

	public double Brightness { get; set; }

	public double Contrast { get; set; } = 1.0;

	public double Saturation { get; set; } = 1.0;

	public double Gamma { get; set; } = 1.0;

	public double Hue { get; set; }

	public RgbRangeMode RgbRange { get; set; }
}
