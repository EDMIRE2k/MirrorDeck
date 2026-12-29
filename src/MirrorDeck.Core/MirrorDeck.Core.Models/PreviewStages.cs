using System;
using System.Text.Json.Serialization;

namespace MirrorDeck.Core.Models;

[Flags]
public enum PictureStages { None = 0, Neural = 1, Scale = 2, Cleanup = 4, Color = 8 }

public sealed partial class PreviewRenderSettings
{
    [JsonIgnore] public PictureStages Bypassed { get; private set; }

    // Transient preview-only state. Never sent to the parent, persisted in a
    // profile, or included in a newly queued export.
    public PictureStages AvailableStages()
    {
        if (DisableProcessing || Picture.View == ComparisonView.Original) return 0;
        PictureStages stages = 0;
        if (Chain.Enabled && Chain.Layers.Count != 0)
        {
            foreach (var layer in Chain.Layers)
                if (layer.Enabled)
                    stages |= layer.Kind switch
                    {
                        EffectKind.Neural => PictureStages.Neural,
                        EffectKind.Scale => PictureStages.Scale,
                        EffectKind.Clean => PictureStages.Cleanup,
                        EffectKind.Color when !layer.Color.Bypass => PictureStages.Color,
                        _ => 0
                    };
            return stages;
        }
        if (Scaling.Filter == ScalingFilter.Dlss5) stages |= PictureStages.Neural;
        else if (Scaling.Filter != ScalingFilter.Bilinear) stages |= PictureStages.Scale;
        if (Enhancement.CleanUpscalingEnabled || Scaling.Debanding || QuickPictureEdit.Sharpness(Scaling) > 0)
            stages |= PictureStages.Cleanup;
        var c = Color;
        if (!c.Bypass && (c.Temperature != 0 || c.Tint != 0 || c.Vibrance != 0 || c.Shadows != 0 ||
            c.Highlights != 0 || c.Blacks != 0 || c.Whites != 0 || c.Midtones != 0 ||
            c.Red != 1 || c.Green != 1 || c.Blue != 1 || c.ShadowBias != default ||
            c.MidtoneBias != default || c.HighlightBias != default || c.Brightness != 0 ||
            c.Contrast != 1 || c.Saturation != 1 || c.Gamma != 1 || c.Hue != 0 ||
            c.RgbRange == RgbRangeMode.Limited || !string.IsNullOrEmpty(c.Lut) && c.LutMix > 0))
            stages |= PictureStages.Color;
        return stages;
    }

    public PreviewRenderSettings WithStageBypass(PictureStages bypass)
    {
        if (bypass == 0) return this;
        var next = (PreviewRenderSettings)MemberwiseClone();
        next.Bypassed = bypass;
        if (Chain.Enabled && Chain.Layers.Count > 0) return next;
        if ((bypass & PictureStages.Color) != 0)
        {
            next.Color = Color.Copy();
            next.Color.Bypass = true;
        }
        if ((bypass & ~PictureStages.Color) == 0) return next;
        var scale = next.Scaling = Scaling.Copy();
        if ((bypass & PictureStages.Neural) != 0 && scale.Filter == ScalingFilter.Dlss5)
            scale.Neural.Intensity = 0;
        if ((bypass & PictureStages.Scale) != 0 && scale.Filter != ScalingFilter.Dlss5)
        {
            scale.Sharpness = QuickPictureEdit.Sharpness(scale);
            scale.Filter = ScalingFilter.Bilinear;
        }
        if ((bypass & PictureStages.Cleanup) != 0)
        {
            next.Enhancement = Enhancement.Copy();
            next.Enhancement.CleanUpscalingEnabled = false;
            scale.Debanding = false;
            scale.Sharpness = scale.XeSharpness = scale.DlssSharpness = scale.FsrSharpness = 0;
        }
        return next;
    }
}
