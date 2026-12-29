using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MirrorDeck.App.Interop;

namespace MirrorDeck.App;

public partial class MainWindow
{
    private sealed record FindEntry(TabItem Page, FrameworkElement Target, string Label, Expander? Group = null)
    {
        public string Icon => Page.Tag?.ToString() ?? "";
        public string Section => Target == Page ? "" : Page.Header.ToString()!;
        public override string ToString() => Label;
    }

    private readonly List<FindEntry> _finderEntries = new();
    private readonly DispatcherTimer _hideCue = new() { Interval = TimeSpan.FromMilliseconds(950) };

    private void FinderShortcut(object sender, KeyEventArgs e)
    {
        if (_listening || e.Key != Key.K || Keyboard.Modifiers!=ModifierKeys.Control) return;
        e.Handled = true;
        if (Finder.IsVisible) EndSearch();
        else OpenFinder_Click(sender,e);
    }

    private void OpenFinder_Click(object sender,RoutedEventArgs e)
    {
        EndShortcut();
        HideFocusCue(null,EventArgs.Empty);
        _finderEntries.Clear();
        foreach (TabItem page in Navigation.Items)
        {
            if (page.Visibility!=Visibility.Visible) continue;
            _finderEntries.Add(new(page,page,(string)page.Header));
            IndexControl(page,(FrameworkElement)page.Content,null);
        }
        FindText.Clear();
        Finder.Visibility = Visibility.Visible;
        FilterEntries();
        FindText.Focus();
        if (DeckMotionBehavior.Speed > 0)
            Finder.BeginAnimation(OpacityProperty,new DoubleAnimation(0,1,
                TimeSpan.FromMilliseconds(125*DeckMotionBehavior.Speed)) { FillBehavior=FillBehavior.Stop });
    }

    private void IndexControl(TabItem page,FrameworkElement item, Expander? parent)
    {
        if (item.Visibility != Visibility.Visible || item is ItemsControl or TextBox) return;
        string? label = item switch
        {
            HeaderedContentControl { Header: string header } => header,
            CheckBox { Content: string title } => title,
            TextBlock block when block.Style==TryFindResource("SectionTitleStyle") => block.Text,
            _ => null
        };
        if (label?.Length>1 && !_finderEntries.Any(x=>x.Page==page && x.Label==label))
            _finderEntries.Add(new(page,item,label,parent));
        if (item is HeaderedContentControl and not Expander) return;
        if (item is Expander expander) parent=expander;
        foreach (var child in LogicalTreeHelper.GetChildren(item).OfType<FrameworkElement>())
            IndexControl(page,child,parent);
    }

    private static string Terms(string label) => label switch
    {
        "Scaling filter" => "upscale upscaling scaler quality",
        "Size" => "interface text zoom font scaling density",
        "Source type" => "device desktop screen window game capture card",
        "Frame interpolation" => "smoothing fps generation motion",
        "Frame counter" or "Show framerate overlay" => "stats fps overlay",
        "Audio" => "sound speakers volume microphone",
        "Color" => "grading lut brightness",
        "Chain" => "effects filter layers nodes",
        "Profiles" => "presets config save load",
        "Share a look" => "import export picture mdlook open",
        "OBS compatibility" => "game capture software settings renderer",
        "Appearance" => "theme glass acrylic animation",
        "Record" => "recording clips replay",
        "Shortcuts" => "keyboard hotkeys bindings",
        "Media" => "playlist movie file playback",
        "Export" => "render queue video",
        "Input format" => "resolution hertz refresh hz",
        "Color look" => "library lut cube import",
        "Opening page" => "startup settings tab restore",
        "Start automatically" => "startup restore launch device media queue",
        "Processing GPU" => "graphics display card adapter",
        "Compare" => "before after split",
        _ => ""
    };

    private void FilterEntries()
    {
        string query=FindText.Text.Trim();
        var parts=query.Split(' ',StringSplitOptions.RemoveEmptyEntries);
        string Aliases(FindEntry entry) => entry.Label == "Scaling filter"
            ? Terms(entry.Label)+(_viewModel.Gpu.SupportsDlss ? " dlss rtx" : "")+(_viewModel.Gpu.SupportsFsr41 ? " fsr" : "")+(_viewModel.Gpu.SupportsXeSS ? " xess intel" : "")
            : Terms(entry.Label);
        var hits = query.Length==0 ? _finderEntries.Where(x=>x.Target==x.Page).ToArray() :
            _finderEntries.Where(x=>parts.All(term=>(x.Label+" "+x.Section+" "+Aliases(x)).Contains(term,StringComparison.OrdinalIgnoreCase)))
            .OrderBy(x=>x.Label.Equals(query,StringComparison.OrdinalIgnoreCase) ? 0 :
                x.Label.StartsWith(query,StringComparison.OrdinalIgnoreCase) ? 1 :
                x.Label.Contains(query,StringComparison.OrdinalIgnoreCase) ? 2 : 3)
            .ToArray();
        FoundSettings.ItemsSource=hits;
        FindEmpty.Visibility=hits.Length==0 ? Visibility.Visible : Visibility.Collapsed;
        FoundSettings.SelectedIndex=hits.Length==0 ? -1 : 0;
        if (hits.Length!=0) FoundSettings.ScrollIntoView(hits[0]);
    }

    private void FindText_Changed(object sender,TextChangedEventArgs e)
    {
        if (Finder?.IsVisible==true) FilterEntries();
    }

    private void EndSearch()
    {
        Finder.Visibility=Visibility.Collapsed;
        FoundSettings.ItemsSource=null;
        _finderEntries.Clear();
        FinderButton.Focus();
    }

    private void CloseFinder_Click(object sender,RoutedEventArgs e) => EndSearch();

    private void FinderBackdrop(object sender,MouseButtonEventArgs e)
    {
        if (e.OriginalSource==Finder) { e.Handled=true; EndSearch(); }
    }

    private void FinderKeys(object sender,KeyEventArgs e)
    {
        if (e.Key == Key.Escape) EndSearch();
        else if (e.Key == Key.Enter) GoToResult();
        else if (e.Key is Key.Up or Key.Down && FoundSettings.Items.Count>0)
        {
            FoundSettings.SelectedIndex = Math.Clamp(FoundSettings.SelectedIndex+(e.Key==Key.Up ? -1 : 1),0,FoundSettings.Items.Count-1);
            FoundSettings.ScrollIntoView(FoundSettings.SelectedItem);
        }
        else return;
        e.Handled=true;
    }

    private void PickSetting(object sender,MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject target && ItemsControl.ContainerFromElement(FoundSettings,target) is ListBoxItem row)
        {
            FoundSettings.SelectedItem = row.DataContext;
            GoToResult();
            e.Handled=true;
        }
    }

    private void GoToResult()
    {
        if (FoundSettings.SelectedItem is not FindEntry hit) return;
        EndSearch();
        RevealSetting(hit);
    }

    private void RevealSetting(FindEntry hit)
    {
        Navigation.SelectedItem=hit.Page;
        hit.Page.BringIntoView();
        if (hit.Group!=null) hit.Group.IsExpanded=true;
        if (hit.Target==hit.Page)
        {
            if (hit.Page.Content is ScrollViewer page) page.ScrollToTop();
            return;
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!hit.Page.IsSelected || !hit.Target.IsVisible) return;
            hit.Target.BringIntoView();
            ScrollViewer? viewer=hit.Page.Content as ScrollViewer;
            viewer?.UpdateLayout();
            if (viewer!=null)
            {
                double offset=hit.Target.TranslatePoint(new Point(),viewer).Y;
                viewer.ScrollToVerticalOffset(Math.Max(0,viewer.VerticalOffset+offset-viewer.ViewportHeight*.32));
                viewer.UpdateLayout();
            }
            Point location = hit.Target.TranslatePoint(new Point(),FocusCue);
            Canvas.SetLeft(FoundOutline,location.X);
            Canvas.SetTop(FoundOutline,location.Y);
            FoundOutline.Width=hit.Target.ActualWidth;
            FoundOutline.Height=hit.Target.ActualHeight;
            FoundOutline.Visibility=Visibility.Visible;
            if (DeckMotionBehavior.Speed>0)
                FoundOutline.BeginAnimation(OpacityProperty,new DoubleAnimation(1,0,TimeSpan.FromMilliseconds(400))
                { BeginTime=TimeSpan.FromMilliseconds(550), FillBehavior=FillBehavior.HoldEnd });
            _hideCue.Tick += HideFocusCue;
            _hideCue.Start();
        });
    }

    private void HideFocusCue(object? sender,EventArgs e)
    {
        _hideCue.Stop();
        _hideCue.Tick -= HideFocusCue;
        FoundOutline.Visibility=Visibility.Collapsed;
        FoundOutline.BeginAnimation(OpacityProperty,null);
    }
}
