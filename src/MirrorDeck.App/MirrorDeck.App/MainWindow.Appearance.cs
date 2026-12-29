using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shell;
using MirrorDeck.App.Interop;
using MirrorDeck.Core.Models;

namespace MirrorDeck.App;

public partial class MainWindow
{
    public Array Themes { get; } = Enum.GetValues<DeckTheme>();
    public Array UiSizes { get; } = Enum.GetValues<InterfaceSize>();
    public Array Backdrops { get; } = Enum.GetValues<DeckBackdrop>();
    public Array MotionModes { get; } = Enum.GetValues<DeckMotion>();
    public object Accents { get; } = Enum.GetValues<DeckAccent>().Select(accent =>
        new { Name = accent, Hex = App.AccentHex(accent, false) }).ToArray();

    private void AppearanceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || e.AddedItems.Count == 0) return;
        App.UseAppearance(_viewModel.Settings.Appearance);
        SchedulePreviewSettingsPublish();
    }

    private void TintChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loaded) App.Retint();
    }

    private void SoftwareUi_Click(object sender,RoutedEventArgs e)
    {
        App.ApplyUiRenderer();
        SettingsEdited(sender,e);
    }

    private double PreferredSize => _viewModel.Settings.Appearance.Size switch
    {
        InterfaceSize.Small => .9, InterfaceSize.Large => 1.12, InterfaceSize.Larger => 1.24, _ => 1
    };

    private void InterfaceSizeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || e.AddedItems.Count == 0) return;
        if (_loaded && WindowState == WindowState.Normal && InterfaceSizes.IsVisible && !_closingAfterShutdown)
        {
            Width = Math.Max(Width, Math.Ceiling(800 * PreferredSize));
            Height = Math.Max(Height, Math.Ceiling(540 * PreferredSize));
            Win11WindowStyler.RestoreToWorkArea(this);
        }
        FitInterface();
    }

    private void FitInterface()
    {
        if (_viewModel == null || ActualWidth <= 0 || ActualHeight <= 0 || WindowState == WindowState.Minimized) return;
        double available = Math.Min(ActualWidth / 800, ActualHeight / 540);
        double scale = Math.Max(.5, Math.Min(PreferredSize,available));
        if (Math.Abs(SettingsSurface.LayoutTransform.Value.M11 - scale) < .0001) return;
        SettingsSurface.LayoutTransform = scale == 1 ? Transform.Identity : new ScaleTransform(scale,scale);
        if (WindowChrome.GetWindowChrome(this) is { } chrome)
        {
            if (chrome.IsFrozen) WindowChrome.SetWindowChrome(this,chrome = (WindowChrome)chrome.Clone());
            chrome.CaptionHeight = 64 * scale;
        }
    }
}
