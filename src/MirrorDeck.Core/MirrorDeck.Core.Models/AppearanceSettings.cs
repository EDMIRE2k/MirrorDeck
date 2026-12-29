namespace MirrorDeck.Core.Models;

public enum DeckTheme { System, Dark, Light }
public enum DeckBackdrop { Glass, Wallpaper, Solid }
public enum DeckMotion { Normal, Relaxed, Quick, Off }
public enum InterfaceSize { Small, Normal, Large, Larger }
public enum DeckAccent { Tangerine, Coral, Lemon, Mint, Sky, Lilac, Rose }

public sealed class AppearanceSettings
{
    public bool SoftwareSettingsWindow { get; set; }
    public DeckTheme Theme { get; set; } = DeckTheme.System;
    public DeckBackdrop Backdrop { get; set; }
    public DeckMotion Motion { get; set; }
    public InterfaceSize Size { get; set; } = InterfaceSize.Normal;
    public DeckAccent Accent { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int AccentRgb => Accent switch
    {
        DeckAccent.Coral => 0xff796d, DeckAccent.Lemon => 0xffd755,
        DeckAccent.Mint => 0x5edead, DeckAccent.Sky => 0x75c4ff,
        DeckAccent.Lilac => 0xc7a4ff, DeckAccent.Rose => 0xff8fbd,
        _ => 0xff9a4b
    };
    public double Tint { get; set; } = 0.30;
}
