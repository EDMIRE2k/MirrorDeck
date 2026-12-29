using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MirrorDeck.App.ViewModels;
using MirrorDeck.Core.Models;

namespace MirrorDeck.App;

public partial class MainWindow
{
    private bool _listening;
    private Button? _listeningButton;
    private string? _lookPath;
    private bool _loadingLook;

    private void ToggleProcessing(bool chain)
    {
        var settings = _viewModel.Settings;
        if (chain)
        {
            if (settings.Chain.Layout == ChainLayout.List && settings.Chain.Layers.Count==0)
                settings.Chain.Layers = EffectChain.Snapshot(settings).Layers;
            settings.Chain.Enabled = !settings.Chain.Enabled;
            settings.Enhancement.Enabled = true;
            _viewModel.StatusText = settings.Chain.Enabled ? "Effect chain on" : "Standard effects";
        }
        else
        {
            settings.Enhancement.Enabled = !settings.Enhancement.Enabled;
            _viewModel.StatusText = settings.Enhancement.Enabled ? "Effects on" : "Effects off";
        }
        _viewModel.SyncLatencyProcessingFlag();
        _viewModel.NotifyPreview(_viewModel.StatusText);
        RefreshPictureSettings();
        LayerSummary();
    }

    private void ProfileError(Exception ex)
    {
        _viewModel.StatusText = "Profile unavailable";
        _logger.Error("Profile operation failed.",ex);
        MessageBox.Show(this,ex.Message,"Profile unavailable",MessageBoxButton.OK,MessageBoxImage.Warning);
    }

    private void ApplyLook_Click(object sender,RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is SavedConfigInfo profile) _ = LoadLook(profile);
    }

    private void CycleLook(int direction)
    {
        var profiles = _viewModel.SavedConfigs;
        if (profiles.Count == 0)
        {
            _viewModel.StatusText = "No saved profiles";
            _viewModel.NotifyPreview(_viewModel.StatusText);
            return;
        }
        int index = profiles.IndexOf(profiles.FirstOrDefault(p=>p.Path==_lookPath)!);
        if (index<0) index = direction>0 ? -1 : 0;
        _ = LoadLook(profiles[(index + direction + profiles.Count)%profiles.Count]);
    }

    private async Task LoadLook(SavedConfigInfo info)
    {
        if (_loadingLook) return;
        _loadingLook = true;
        try
        {
            var previous = SnapshotLook();
            await _viewModel.ApplyLookAsync(info);
            _viewModel.NotifyPreview(_viewModel.StatusText);
            KeepPreviousLook(previous);
            _lookPath = info.Path;
            SchedulePreviewSettingsPublish();
            LayerSummary();
        }
        catch (Exception ex) { ProfileError(ex); }
        finally { _loadingLook = false; }
    }

    private void ListenShortcut_Click(object sender,RoutedEventArgs e)
    {
        if (_listeningButton == sender) { EndShortcut(); return; }
        EndShortcut();
        _listeningButton = (Button)sender;
        _listeningButton.Focus();
        _listening = true;
        _listeningButton.SetCurrentValue(ContentControl.ContentProperty,"Press keys...");
        PreviewKeyDown += CaptureShortcut;
        _listeningButton.LostKeyboardFocus += ShortcutBlur;
    }

    private void ShortcutBlur(object sender,KeyboardFocusChangedEventArgs e) => EndShortcut();

    private void EndShortcut()
    {
        if (_listeningButton == null) return;
        PreviewKeyDown -= CaptureShortcut;
        _listeningButton.LostKeyboardFocus -= ShortcutBlur;
        _listeningButton.GetBindingExpression(ContentControl.ContentProperty)?.UpdateTarget();
        _listeningButton = null;
        _listening = false;
    }

    private void CaptureShortcut(object sender, KeyEventArgs e)
    {
        e.Handled = true;
        if (e.IsRepeat || _listeningButton == null) return;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.Escape or Key.Tab) { EndShortcut(); return; }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt) return;
        string? binding = FormatShortcut(key,Keyboard.Modifiers);
        if (_listeningButton.Tag as string == "QuickPicture" && key == Key.Home && Keyboard.Modifiers == ModifierKeys.None) binding = "Home";
        if (binding == null) { _listeningButton.SetCurrentValue(ContentControl.ContentProperty,"Reserved key"); return; }
        if (AssignShortcut((string)_listeningButton.Tag,binding,out var conflict)) EndShortcut();
        else _listeningButton.SetCurrentValue(ContentControl.ContentProperty,"Already in use");
        ShortcutNotice.Text = conflict;
    }

    internal static string? FormatShortcut(Key key, ModifierKeys modifiers)
    {
        if ((modifiers & ModifierKeys.Windows) != 0 || key == Key.F4 && modifiers.HasFlag(ModifierKeys.Alt)
            || modifiers == ModifierKeys.Control && key == Key.K) return null;
        if (modifiers==ModifierKeys.None && key is Key.Space or Key.Left or Key.Right or Key.Home) return null;
        // Only accept names understood by both WPF and WinForms.
        if (!(key is >= Key.A and <= Key.Z or >= Key.D0 and <= Key.D9 or >= Key.F1 and <= Key.F24
            or >= Key.NumPad0 and <= Key.NumPad9 or Key.Space or Key.Insert or Key.Delete or Key.Home or Key.End
            or Key.Up or Key.Down or Key.Left or Key.Right or Key.PageUp or Key.PageDown or Key.Pause)) return null;
        return (modifiers.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") +
            (modifiers.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") +
            (modifiers.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") + key;
    }

    private static string Canonical(string combo) =>
        string.Join("+",(combo ?? "").ToUpperInvariant().Replace("CONTROL","CTRL")
            .Split('+',StringSplitOptions.TrimEntries).OrderBy(k=>k,StringComparer.Ordinal));

    internal bool AssignShortcut(string action,string binding,out string notice)
    {
        var keys = _viewModel.Settings.Hotkeys;
        var property = typeof(HotkeySettings).GetProperty(action)!;
        var conflict = typeof(HotkeySettings).GetProperties().FirstOrDefault(p =>
            p.Name != action && p.PropertyType==typeof(string) && Canonical((string?)p.GetValue(keys) ?? "")==Canonical(binding));
        if (conflict != null)
        {
            notice = binding + " belongs to " + conflict.Name;
            return false;
        }
        property.SetValue(keys,binding);
        notice = "";
        RefreshPictureSettings();
        return true;
    }

    private void ResetShortcut_Click(object sender,RoutedEventArgs e)
    {
        var action=(string)((Button)sender).Tag;
        string original=(string)typeof(HotkeySettings).GetProperty(action)!.GetValue(new HotkeySettings())!;
        AssignShortcut(action,original,out var notice);
        ShortcutNotice.Text = notice;
    }

    private void ResetShortcuts_Click(object sender,RoutedEventArgs e)
    {
        if (MessageBox.Show(this,"Restore every shortcut to its default?", "Reset shortcuts",
            MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _viewModel.Settings.Hotkeys = new();
        ShortcutNotice.Text = "";
        RefreshPictureSettings();
    }
}
