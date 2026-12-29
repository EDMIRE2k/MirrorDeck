using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Microsoft.Win32;
using MirrorDeck.Core.Models;
using MirrorDeck.Settings.Persistence;

namespace MirrorDeck.App;

public partial class MainWindow
{
    public Array ComparisonViews { get; } = Enum.GetValues<ComparisonView>();
    public Array ProtectedAreas { get; } = Enum.GetValues<ProtectionRegion>();
    public Array Ranges { get; } = Enum.GetValues<RgbRangeMode>();
    public Array GuardOptions { get; } = Enum.GetValues<PictureGuard>();

    private void UpdatePictureContext()
    {
        if (PictureContext == null || Navigation.SelectedItem is not TabItem page || _viewModel == null) return;
        var s = _viewModel.Settings;
        bool standard = page == ImagePage || page == ColorPage;
        bool chain = s.Chain.Enabled && (s.Chain.Layout == ChainLayout.Graph ? s.Chain.Route.Count : s.Chain.Layers.Count) > 0;
        if (page == ComparePage && NeuralMask != null)
        {
            bool available = chain && s.Enhancement.Enabled && _viewModel.Gpu.SupportsDlss &&
                s.Picture.Protection != ProtectionRegion.Off && s.Chain.Editable.Any(n => n.Enabled &&
                n.Kind == EffectKind.Neural && (s.Chain.Layout != ChainLayout.Graph || s.Chain.Route.Contains(n.Id)));
            NeuralMask.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        }
        (string, TabItem?, FrameworkElement?) context = (standard || page == ChainPage || page == ComparePage) switch
        {
            true when _lastStatus is { HdrInput:true, HdrEffects:false } && !s.Output.HdrEffects =>
                ("HDR original", DisplayPage, HdrEffects),
            true when page != ComparePage && s.Picture.View == ComparisonView.Original => ("Viewing original",ComparePage,ComparisonModes),
            true when page != ComparePage && s.Picture.Mix <= 0 => ("Mix at 0%",ComparePage,EffectMix),
            true when !s.Enhancement.Enabled && page != ImagePage => ("Enhancements off",ImagePage,ImageMaster),
            true when s.Enhancement.Enabled && standard && chain => ("Chain active",ChainPage,ChainActive),
            true when page == ColorPage && s.Color.Bypass => ("Grade bypassed",ColorPage,ColorBypass),
            _ => ("",null,null)
        };
        var (label, destination, control) = context;
        if ((string?)PictureContext.Content == label) return;
        PictureContext.Content = label;
        PictureContext.Visibility = destination == null ? Visibility.Collapsed : Visibility.Visible;
        PictureContext.Tag = destination == null ? null : new FindEntry(destination,control!,label);
        PictureContext.ToolTip = destination == null ? null : "Open " + destination.Header + (control == HdrEffects
            ? ". HDR effects are off." : "");
    }

    private void PictureContext_Click(object sender,RoutedEventArgs e)
    {
        if (PictureContext.Tag is FindEntry entry) RevealSetting(entry);
    }

    private void PickRegion_Click(object sender,RoutedEventArgs e)
    {
        if (_lastStatus?.CanCompare!=true || !_viewModel.IsVideoRunning) return;
        _viewModel.SendPreviewCommand(PreviewCommand.PickRegion);
    }

    private void WheelEdited(object sender,EventArgs e)
    {
        if (_loaded) SchedulePreviewSettingsPublish();
    }

    private void ResetCurve_Click(object sender,RoutedEventArgs e)
    {
        if (sender is Button { Tag: ToneCurve curve }) curve.Reset();
    }

    private void ResetWheel_Click(object sender,RoutedEventArgs e)
    {
        if (sender is Button { Tag: ColorWheel wheel }) wheel.SetBias(default);
    }

    private void GuardDefaults_Click(object sender,RoutedEventArgs e)
    {
        if (((Button)sender).Tag as string == "Layer" && LayerList.SelectedItem is EffectLayer layer)
        {
            layer.Scaling.Neural.UseStyleValues();
            RefreshLayer();
            return;
        }
        _viewModel.Settings.Scaling.Neural.UseStyleValues();
        RefreshPictureSettings();
    }

    private void ApplyColor_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.Settings.Color = ((Button)sender).Tag as string switch
        {
            "Warm" => new() { Temperature = .32, Contrast = 1.05, Saturation = .97, Blacks = .05, Shadows = .06 },
            "Cool" => new() { Temperature = -.24, Contrast = 1.07, Saturation = .94, Highlights = -.06 },
            "Vivid" => new() { Contrast = 1.06, Saturation = 1.08, Vibrance = .22 },
            "Mono" => new() { Saturation = 0, Contrast = 1.12, Gamma = 1.04 },
            _ => new()
        };
        RefreshPictureSettings();
    }

    public sealed record LutChoice(string Id, string Name);
    private bool _fillingLooks;

    public static LutChoice[] GetLooks(string root, string? current)
    {
        string directory = Path.Combine(root,"luts");
        var entries = new System.Collections.Generic.List<LutChoice> { new("", "None") };
        if (Directory.Exists(directory))
        {
            var files = Directory.EnumerateFiles(directory,"*.cube").Take(2048).Select(Path.GetFileName)
                .Where(f => f is { Length: <=164 }).OrderBy(f => f,StringComparer.CurrentCultureIgnoreCase);
            foreach (var file in files)
            {
                string stem = Path.GetFileNameWithoutExtension(file!);
                string name = System.Text.RegularExpressions.Regex.Replace(stem,"-[0-9A-F]{10}$","");
                if (name.Length == 0 || entries.Any(e => e.Name.Equals(name,StringComparison.OrdinalIgnoreCase))) name = stem;
                entries.Add(new(file!.Equals(current, StringComparison.OrdinalIgnoreCase) ? current! : file, name));
            }
        }
        if (!string.IsNullOrWhiteSpace(current) && !entries.Any(e => e.Id==current))
            entries.Add(new(current,"Missing: " + Path.GetFileNameWithoutExtension(current)));
        return entries.ToArray();
    }

    private void FillLooks(object sender,EventArgs e)
    {
        if (sender is not ComboBox { DataContext:ColorSettings color } box) return;
        _fillingLooks = true;
        try
        {
            box.ItemsSource = GetLooks(MirrorDeckStorage.GetStorageDirectory(),color.Lut);
            box.SelectedValue = color.Lut ?? "";
        }
        catch (Exception error) { _viewModel.StatusText = "Cannot read LUT library: " + error.Message; }
        finally { _fillingLooks = false; }
    }

    private void LookTargetChanged(object sender,DependencyPropertyChangedEventArgs e) => FillLooks(sender,EventArgs.Empty);

    private void ChooseLook(object sender,SelectionChangedEventArgs e)
    {
        if (_fillingLooks || !_loaded || sender is not ComboBox { DataContext:ColorSettings color, SelectedItem:LutChoice choice }) return;
        if ((color.Lut ?? "")==choice.Id) return;
        color.Lut = choice.Id.Length>0 ? choice.Id : null;
        if (color.Lut != null) color.Bypass = false;
        if (sender == ChainLutPicker) RefreshLayer();
        else RefreshPictureSettings();
    }

    private async void ImportLut_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "3D color lookup table|*.cube", Title = "Import a color look" };
        if (dialog.ShowDialog(this) != true) return;
        var settings = _viewModel.Settings;
        var target = (sender as Button)?.Tag as string == "Layer" ? LayerList.SelectedItem as EffectLayer : null;
        try
        {
            string name = await Task.Run(() =>
            {
                var folder = MirrorDeckStorage.GetStorageDirectory();
                var incoming = CubeLut.StoragePath(folder, Guid.NewGuid().ToString("N") + ".cube");
                Directory.CreateDirectory(Path.GetDirectoryName(incoming)!);
                if (new FileInfo(dialog.FileName).Length > 32 * 1024 * 1024)
                    throw new InvalidDataException("LUT must be smaller than 32 MB.");
                File.Copy(dialog.FileName, incoming);
                try
                {
                    CubeLut.Read(incoming);
                    using var stream = File.OpenRead(incoming);
                    var id = Convert.ToHexString(SHA256.HashData(stream))[..10];
                    stream.Close();
                    string prefix = Path.GetFileNameWithoutExtension(dialog.FileName);
                    string file = prefix[..Math.Min(90, prefix.Length)] + "-" + id + ".cube";
                    File.Move(incoming, CubeLut.StoragePath(folder, file), true);
                    return file;
                }
                finally { if (File.Exists(incoming)) File.Delete(incoming); }
            });
            if (settings != _viewModel.Settings || _closingAfterShutdown) return;
            var color = target?.Color ?? settings.Color;
            color.Lut = name;
            color.Bypass = false;
            FillLooks(target == null ? LutPicker : ChainLutPicker,EventArgs.Empty);
            if (target != null) { RefreshLayer(); return; }
            RefreshPictureSettings();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Cannot import LUT", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void ResetPicture_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.Settings.Picture = new();
        RefreshPictureSettings();
    }

    private void RefreshPictureSettings()
    {
        _viewModel.RefreshSettingsBindings();
        SchedulePreviewSettingsPublish();
    }

    private void CycleCompare()
    {
        var picture = _viewModel.Settings.Picture;
        picture.View = picture.View switch
        {
            ComparisonView.Enhanced => ComparisonView.Split,
            ComparisonView.Split => ComparisonView.Original,
            _ => ComparisonView.Enhanced
        };
        RefreshPictureSettings();
        _viewModel.StatusText = "View: " + picture.View;
        _viewModel.NotifyPreview(_viewModel.StatusText);
    }

    private void Compare_Click(object sender, RoutedEventArgs e) => CycleCompare();
    private void Freeze_Click(object sender, RoutedEventArgs e) => _viewModel.SendPreviewCommand(PreviewCommand.Freeze);

    private nint PreviewAction(nint hwnd, int message, nint wparam, nint lparam, ref bool handled)
    {
        if (message == 0x804e && !_closingAfterShutdown && _loaded && _viewModel.IsVideoRunning &&
            _viewModel.ReceiveAction((PreviewCommand)(int)wparam, (int)lparam, out long value))
        {
            handled = true;
            switch ((PreviewCommand)(int)wparam)
            {
                case PreviewCommand.Compare: CycleCompare(); break;
                case PreviewCommand.CompareMode when value is >= 0 and <= 2:
                    _viewModel.Settings.Picture.View = (ComparisonView)value;
                    RefreshPictureSettings();
                    break;
                case PreviewCommand.Framing:
                    _viewModel.Settings.Picture.ApplyFraming(value);
                    RefreshPictureSettings();
                    break;
                case PreviewCommand.PickRegion:
                    _viewModel.StatusText = "Unlock preview controls before drawing an area.";
                    break;
                case PreviewCommand.Region:
                    if (_viewModel.Settings.Picture.ApplyRegion(value))
                    {
                        RefreshPictureSettings();
                        _viewModel.StatusText = "Protected area set";
                    }
                    break;
                case PreviewCommand.ToggleEffects: ToggleProcessing(false); break;
                case PreviewCommand.Mix:
                case PreviewCommand.Sharpness:
                case PreviewCommand.Intensity:
                case PreviewCommand.PaperWhite:
                    var prefs = _viewModel.Settings;
                    QuickPictureEdit.Set((PreviewCommand)(int)wparam, value, prefs.Scaling, prefs.Picture, prefs.Output);
                    RefreshPictureSettings();
                    break;
                case PreviewCommand.ToggleChain: ToggleProcessing(true); break;
                case PreviewCommand.PrevProfile: CycleLook(-1); break;
                case PreviewCommand.NextProfile: CycleLook(1); break;
                case PreviewCommand.Record: RecordingAction("Record"); break;
                case PreviewCommand.SaveReplay: RecordingAction("Save"); break;
                case PreviewCommand.Mute: ToggleMute(); break;
                case PreviewCommand.Overlay:
                    _viewModel.Settings.CaptureOverlay.ShowFramerate = !_viewModel.Settings.CaptureOverlay.ShowFramerate;
                    RefreshPictureSettings(); break;
                case PreviewCommand.Topmost:
                    _viewModel.Settings.PreviewWindow.AlwaysOnTop = !_viewModel.Settings.PreviewWindow.AlwaysOnTop;
                    RefreshPictureSettings(); break;
                case PreviewCommand.Relaunch: _ = RefreshDevicesFromUiAsync(); break;
                case PreviewCommand.Next: if (_currentMedia != null && Playlist.Contains(_currentMedia)) ShiftMedia(1); break;
                case PreviewCommand.Previous: ShiftMedia(-1); break;
                case PreviewCommand.OpenSettings:
                    if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                    Show(); Activate(); break;
                case PreviewCommand.CycleSpeed:
                    var media = _viewModel.Settings.Media;
                    media.Speed = MediaRates[(Array.IndexOf(MediaRates,media.Speed)+1) % MediaRates.Length];
                    RefreshPictureSettings();
                    break;
                case PreviewCommand.VolumeUp:
                case PreviewCommand.VolumeDown:
                    double amount = (PreviewCommand)(int)wparam == PreviewCommand.VolumeUp ? .05 : -.05;
                    if (_viewModel.PlayingMedia)
                    {
                        var player = _viewModel.Settings.Media;
                        player.Muted = false;
                        player.Volume = Math.Clamp(player.Volume + amount,0,1);
                    }
                    else
                    {
                        var monitor = _viewModel.Settings.Audio;
                        monitor.Muted = false;
                        monitor.Volume = Math.Clamp(monitor.Volume + amount,0,2);
                        _viewModel.UpdateAudioSettings();
                    }
                    RefreshPictureSettings();
                    break;
            }
        }
        return 0;
    }
}
