using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MirrorDeck.Core.Models;

namespace MirrorDeck.App.Interop;

// All transitions run on the settings window. No composition or timer callbacks run when idle.
internal static class DeckMotionBehavior
{
    public static double Speed => !SystemParameters.ClientAreaAnimation || SystemParameters.HighContrast ? 0 :
        App.Appearance.Motion switch
        {
            DeckMotion.Off => 0, DeckMotion.Quick => .68, DeckMotion.Relaxed => 1.38, _ => 1
        };

    private static DoubleAnimation Ease(double start, double end, double milliseconds) => new(start, end,
        TimeSpan.FromMilliseconds(milliseconds * Speed))
    {
        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop
    };

    public static void SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (args.OriginalSource is not Selector owner || !owner.IsLoaded || !owner.IsVisible ||
            args.RemovedItems.Count == 0 || args.AddedItems.Count == 0 || Speed == 0) return;
        bool page = owner is TabControl;
        if (!page && (owner is not ListBox box || !Equals(box.Style, owner.TryFindResource("Segments")))) return;
        if (owner.ItemContainerGenerator.ContainerFromItem(args.RemovedItems[0]) is not Control before ||
            owner.ItemContainerGenerator.ContainerFromItem(args.AddedItems[0]) is not Control after ||
            before.ActualHeight < 1 || after.ActualHeight < 1) return;

        var previous = before.Template?.FindName("Marker", before) as Border;
        if (after.Template?.FindName("Marker", after) is not Border marker) return;
        var shift = before.TranslatePoint(new Point(), after);
        var oldOffset = previous?.RenderTransform as TranslateTransform;
        var slide = new TranslateTransform();
        marker.RenderTransform = slide;
        if (page)
            slide.BeginAnimation(TranslateTransform.YProperty, Ease(shift.Y + (oldOffset?.Y ?? 0), 0, 235));
        else
            slide.BeginAnimation(TranslateTransform.XProperty, Ease(shift.X + (oldOffset?.X ?? 0), 0, 175));

        if (!page || owner.Template.FindName("PART_SelectedContentHost", owner) is not ContentPresenter incoming ||
            owner.Template.FindName("Outgoing", owner) is not Border outgoing) return;
        // Keep the last page as a short-lived brush, never duplicate/reparent controls or read pixels back.
        if (args.RemovedItems[0] is TabItem { Content: FrameworkElement last } && last.ActualHeight > 0)
        {
            var brush = new VisualBrush(last) { AutoLayoutContent = false, Stretch = Stretch.Fill };
            outgoing.Background = brush;
            var fade = Ease(.8, 0, 126);
            fade.Completed += (_, _) => { if (outgoing.Background == brush) outgoing.Background = null; };
            outgoing.BeginAnimation(UIElement.OpacityProperty, fade);
        }
        incoming.BeginAnimation(UIElement.OpacityProperty, Ease(.14, 1, 166));
        var drift = new TranslateTransform();
        incoming.RenderTransform = drift;
        drift.BeginAnimation(TranslateTransform.YProperty, Ease(shift.Y < 0 ? 7 : -7, 0, 182));
    }

    public static void SwitchChanged(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not CheckBox check || !check.IsLoaded || !check.IsVisible || Speed == 0 ||
            check.Template?.FindName("Knob", check) is not FrameworkElement knob) return;
        var thumb = new TranslateTransform();
        var offset = (knob.RenderTransform as TranslateTransform)?.X ?? 0;
        knob.RenderTransform = thumb;
        thumb.BeginAnimation(TranslateTransform.XProperty, Ease(offset + (check.IsChecked == true ? -17 : 17), 0, 156));
    }
}
