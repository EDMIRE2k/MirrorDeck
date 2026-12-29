using System;

namespace MirrorDeck.Core.Models;

// Edits originate in the preview and are also applied by the settings window.
// Include the active filter so a stale drag cannot overwrite another scaler.
public static class QuickPictureEdit
{
    public static long Pack(ScalingFilter filter, double value) =>
        ((long)filter << 32) | (uint)Math.Round(Math.Clamp(value, 0, 400) * 1000);

    public static double Sharpness(ScalingSettings scaling) => scaling.Filter switch
    {
        ScalingFilter.Dlss45 => scaling.DlssSharpness,
        ScalingFilter.Fsr41 => scaling.FsrSharpness,
        ScalingFilter.XeSS => scaling.XeSharpness,
        _ => scaling.Sharpness
    };

    public static bool Set(PreviewCommand command, long payload, ScalingSettings scaling, PictureTools picture, OutputSettings output)
    {
        double value = (uint)payload / 1000d;
        switch (command)
        {
            case PreviewCommand.PaperWhite when value is >= 80 and <= 400:
                output.HdrPaperWhiteNits = value;
                return true;
            case PreviewCommand.Mix when value <= 1:
                picture.Mix = value;
                return true;
            case PreviewCommand.Intensity when value <= 2 && (payload >> 32) == (int)scaling.Filter && scaling.Filter == ScalingFilter.Dlss5:
                scaling.Neural.Intensity = value;
                return true;
            case PreviewCommand.Sharpness when value <= 1 && (payload >> 32) == (int)scaling.Filter:
                switch (scaling.Filter)
                {
                    case ScalingFilter.Dlss45: scaling.DlssSharpness = value; break;
                    case ScalingFilter.Fsr41: scaling.FsrSharpness = value; break;
                    case ScalingFilter.XeSS: scaling.XeSharpness = value; break;
                    case ScalingFilter.Dlss5: return false;
                    default: scaling.Sharpness = value; break;
                }
                return true;
            default: return false;
        }
    }
}
