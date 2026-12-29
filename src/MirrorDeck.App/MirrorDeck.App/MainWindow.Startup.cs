using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using MirrorDeck.App.Services;
using MirrorDeck.Core.Models;

namespace MirrorDeck.App;

public partial class MainWindow
{
    private const string PreviousPage = "Last open page";
    public object[] LaunchOptions { get; } =
    [
        new { Label = "Nothing", Value = StartupAction.Nothing },
        new { Label = "Last capture", Value = StartupAction.LastCapture },
        new { Label = "Local media queue", Value = StartupAction.LocalQueue }
    ];
    private string HistoryFolder => Path.GetDirectoryName(_viewModel.SettingsPath)!;
    private bool _restoringQueue;
    private bool _skipHistory;

    private void SelectStartPage()
    {
        var settings = _viewModel.Settings;
        if (!StartPagePicker.Items.Contains(settings.StartPage))
        {
            settings.StartPage = "Capture + Audio";
            StartPagePicker.GetBindingExpression(ComboBox.SelectedItemProperty)?.UpdateTarget();
        }
        string? label = settings.StartPage == PreviousPage ? settings.LastPage : settings.StartPage;
        var tab = Navigation.Items.OfType<TabItem>().FirstOrDefault(item => Equals(item.Header,label));
        if (tab != null && !App.MediaRequested) Navigation.SelectedItem = tab;
    }

    private async Task RestoreQueueAsync()
    {
        _restoringQueue = true;
        try
        {
            string dir = HistoryFolder;
            var restored = await Task.Run(() => MediaQueue.RestoreQueue(dir));
            if (_closingAfterShutdown || _mediaOpening || _startingPreview || _previewWasOpened ||
                Playlist.Count != 0 || !_viewModel.Settings.RestoreQueueOnStartup) return;
            foreach (var entry in restored.Entries) Playlist.Add(entry);
            if (Playlist.Count == 0)
            {
                _viewModel.StatusText = "No local media to restore";
                return;
            }
            MediaList.SelectedIndex = Math.Max(0,restored.Selected);
            if (restored.Selected >= 0) await PlayMediaAsync(Playlist[restored.Selected]);
            else _viewModel.StatusText = "Local queue restored";
        }
        catch (Exception error)
        {
            _viewModel.StatusText = "Could not restore media queue: " + error.Message;
        }
        finally { _restoringQueue = false; }
    }

    private void LaunchChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || _closingAfterShutdown) return;
        if (LaunchPicker.SelectedValue is StartupAction.LocalQueue) _skipHistory = false;
        else if (LaunchPicker.SelectedValue is StartupAction)
        {
            try { File.Delete(Path.Combine(HistoryFolder,"media-queue.json")); }
            catch (Exception error) { _viewModel.StatusText = "Could not forget media queue: " + error.Message; }
        }
    }

    private async Task StoreStartupAsync()
    {
        var settings = _viewModel.Settings;
        settings.LastPage = settings.StartPage == PreviousPage ? (Navigation.SelectedItem as TabItem)?.Header as string : null;
        if (_restoringQueue || _skipHistory || !settings.RestoreQueueOnStartup ||
            (App.MediaRequested && !_openedInitialMedia && Playlist.Count == 0)) return;
        string folder = HistoryFolder;
        var snapshot = Playlist.ToArray();
        var active = _viewModel.PlayingMedia && _viewModel.IsVideoRunning && _lastStatus is { Ended:false, Error:null } ?
            _currentMedia : null;
        try { await Task.Run(() => MediaQueue.SaveQueue(folder,snapshot,active)); }
        catch (Exception error) { _logger.Error("Could not remember the media queue.",error); }
    }

    private void ForgetPlayback_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this,"Clear saved positions and the startup queue? Your files and current playback will not change.",
            "Clear playback history",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            MediaQueue.ForgetHistory(HistoryFolder);
            _skipHistory = true;
            _viewModel.StatusText = "Playback history cleared";
        }
        catch (Exception error) { _viewModel.StatusText = "Could not clear playback history: " + error.Message; }
    }
}
