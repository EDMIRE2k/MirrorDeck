using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using MirrorDeck.App.Services;
using MirrorDeck.Core.Models;

namespace MirrorDeck.App;

public partial class MainWindow
{
    public ObservableCollection<MediaEntry> Playlist { get; } = new();
    public double[] MediaRates { get; } = [.5,.75,1,1.25,1.5,2,3];
    private MediaEntry? _currentMedia;
    private PreviewStatus? _lastStatus;
    private bool _pollingMedia, _mediaOpening, _seekDirty;
    private int? _lastStatusPid;
    private int _lastProgressBucket;

    private void MediaSelected(object sender, SelectionChangedEventArgs e) => UpdateQueue();
    private void StreamKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OpenStream_Click(sender, e);
    }

    private int CurrentIndex => _currentMedia == null ? -1 :
        Enumerable.Range(0,Playlist.Count).FirstOrDefault(i => ReferenceEquals(Playlist[i], _currentMedia), -1);

    private void UpdateQueue()
    {
        if (AttachCaption == null) return;
        int i = MediaList.SelectedIndex;
        var selected = MediaList.SelectedItem as MediaEntry;
        bool present = selected != null;
        EmptyMedia.Visibility = Playlist.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        MediaQueueActions.Visibility = Playlist.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PlaySelected.IsEnabled = MediaRemove.IsEnabled = present;
        MediaExport.IsEnabled = selected?.Kind is "Video" or "Image";
        MediaUp.IsEnabled = i > 0;
        MediaDown.IsEnabled = i >= 0 && i+1 < Playlist.Count;
        AttachCaption.IsEnabled = present && selected?.Kind != "Image";
        int playing = CurrentIndex;
        MediaPrevious.IsEnabled = playing > 0;
        MediaNext.IsEnabled = playing >= 0 && playing+1 < Playlist.Count;
    }

    private void BrowseMedia_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Multiselect = true, Filter = MediaQueue.Filter, Title = "Add videos, images or playlists" };
        if (picker.ShowDialog(this) == true) AddMedia(picker.FileNames);
    }

    private void OpenStream_Click(object sender, RoutedEventArgs e)
    {
        var url = StreamAddress.Text.Trim();
        if (!MediaSettings.IsNetwork(url))
        {
            _viewModel.StatusText = "Enter an HTTP or HTTPS media URL without a username or password.";
            StreamAddress.Focus();
            return;
        }
        StreamAddress.Clear();
        AddMedia([url]);
    }

    private void AddMedia(string[] paths)
    {
        try
        {
            int start = Playlist.Count;
            var entries = paths.SelectMany(MediaQueue.Expand).Take(Math.Max(0, 1000-start)).ToArray();
            var hosts = MediaQueue.NetworkHosts(entries);
            if (hosts.Length != 0)
            {
                var destinations = string.Join("\n", hosts.Take(8)) + (hosts.Length > 8 ? $"\nAnd {hosts.Length-8} more" : "");
                if (MessageBox.Show(this,
                    "This playlist includes internet streams. Allow playback from these hosts?\n\n" + destinations +
                    "\n\nChoose No to add only local files.", "Playlist connections", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                    entries = entries.Where(m => !m.FromPlaylist || !MediaSettings.IsNetwork(m.Path)).ToArray();
            }
            foreach (var entry in entries) Playlist.Add(entry);
            if (Playlist.Count == start) { MediaOpenFailed("No media added. Check the path or queue size."); return; }
            MediaOpenError.Visibility=Visibility.Collapsed;
            Navigation.SelectedItem = MediaPage;
            MediaList.SelectedIndex = start;
            if (!_viewModel.IsVideoRunning) _ = PlayMediaAsync(Playlist[start]);
        }
        catch (Exception ex) { MediaOpenFailed("Playlist could not be opened: " + ex.Message); }
    }

    private void MediaOpenFailed(string reason)
    {
        _viewModel.StatusText=MediaOpenError.Text=reason;
        MediaOpenError.Visibility=Visibility.Visible;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        e.Handled = true;
        try
        {
            if (ExportPage.IsSelected) QueueExport(files.SelectMany(MediaQueue.Expand).ToArray());
            else AddMedia(files);
        }
        catch (Exception ex) { _viewModel.StatusText = ex.Message; }
    }

    private async Task PlayMediaAsync(MediaEntry entry, double? seek = null)
    {
        if (!_loaded || _runtimeMaintenance || _startingPreview || _mediaOpening || _stoppingPreview || _closingAfterShutdown) return;
        if (OutputInUse()) return;
        MediaOpenError.Visibility=Visibility.Collapsed;
        _mediaOpening = true;
        try
        {
            RememberMedia();
            _videoRestartTimer.Stop();
            _audioRestartTimer.Stop();
            _scheduledExplicitOpen = false;
            if (_viewModel.IsAudioRunning) await _viewModel.StopAudioAsync();
            if (_closingAfterShutdown) return;
            _currentMedia = entry;
            UpdateQueue();
            _lastStatus = null;
            RefreshRecording(null);
            _lastProgressBucket = -1;
            MediaList.SelectedItem = entry;
            MediaList.ScrollIntoView(entry);
            string name = MediaSettings.DisplayName(entry.Path);
            NowPlaying.Text = "Opening " + name;
            PublishPreviewRenderSettings();
            double start = seek ?? (_viewModel.Settings.Media.Resume ? MediaQueue.Restore(entry.Path) : 0);
            await _viewModel.StartVideoAsync(0, 960, 540, media: new MediaRequest(entry.Path, entry.Subtitle,start));
            _previewWasOpened |= _viewModel.IsVideoRunning;
            NowPlaying.Text = _viewModel.PlayingMedia ? name : "Playback could not start";
        }
        catch (Exception ex) { _viewModel.StatusText = "Playback failed: " + ex.Message; }
        finally { _mediaOpening = false; }
    }

    private void RememberMedia()
    {
        if (_skipHistory || _currentMedia == null || _lastStatus == null || !_viewModel.Settings.Media.Resume) return;
        try { MediaQueue.Remember(_currentMedia.Path,_lastStatus.Position,_lastStatus.Duration); }
        catch (Exception ex) { _logger.Error("Could not remember media position.", ex); }
    }

    private void PollPreview()
    {
        if (_startingPreview || _mediaOpening || _runtimeMaintenance) return;
        var pid = _viewModel.PreviewProcessId;
        if (pid != _lastStatusPid)
        {
            if (pid == null || !_viewModel.PlayingMedia)
            {
                RememberMedia();
                _currentMedia = null;
                NowPlaying.Text = "No media playing";
                if (pid == null)
                {
                    _audioRestartTimer.Stop();
                    if (_viewModel.IsAudioRunning) _ = StopAudioFromUiAsync();
                    _viewModel.StatusText = "Preview stopped";
                }
            }
            _lastStatusPid = pid;
            _timingPid = null;
            _lastStatus = null;
            UpdatePictureContext();
            RefreshRecording(null);
            LiveRenderer.Text = pid == null ? "Preview stopped" : "Starting preview";
            LiveMetrics.Text = "";
            ClearPerformance();
            PreviewError.Visibility = Visibility.Collapsed;
            MediaTransport.IsEnabled = MediaAudio.IsEnabled = MediaSubtitles.IsEnabled = false;
            MediaTransport.Visibility = Visibility.Collapsed;
            _pollingMedia = true;
            _seekDirty = false;
            MediaAudio.ItemsSource = MediaSubtitles.ItemsSource = null;
            MediaPosition.Value = 0;
            _pollingMedia = false;
            UpdateQueue();
            MediaElapsed.Text = "0:00";
            MediaRemaining.Text = "0:00";
            PreviewPlayIcon.Text = "\uE769";
        }
        var status = _viewModel.ReadStatus();
        if (ExportPage.IsSelected) Markers.Visibility = CanMarkNow ? Visibility.Visible : Visibility.Collapsed;
        if (CaptureRateRow.Visibility == Visibility.Visible)
        {
            var dimensions = !_viewModel.PlayingMedia && status is { Width: >0, Height: >0 }
                ? $"{status.Width} x {status.Height}"
                : _viewModel.SelectedVideoFormat is { Width: >0, Height: >0 } format
                    ? $"{format.Width} x {format.Height}" : null;
            if (!Equals(CaptureRateRow.Tag, dimensions)) CaptureRateRow.Tag = dimensions;
        }
        MutePreview.IsEnabled = _viewModel.PlayingMedia || _viewModel.MonitorInput && _viewModel.SelectedAudioInputDevice != null;
        if (status == null) return;
        bool timing = AdvancedPage.IsSelected && WindowState!=WindowState.Minimized && IsVisible;
        if (_timingPid!=pid || _timingActive!=timing)
        {
            if (timing || _timingActive) _viewModel.SendValue(PreviewCommand.GpuTiming,timing ? 1 : 0);
            _timingActive = timing;
            _timingPid = pid;
        }
        bool hdrChanged = status.HdrInput != (_lastStatus?.HdrInput == true) ||
            status.HdrEffects != (_lastStatus?.HdrEffects == true);
        _lastStatus = status;
        if (hdrChanged) UpdatePictureContext();
        RefreshRecording(status);
        UpdatePerformance(status);
        PreviewPlayIcon.Text = status.Frozen || status.Paused || status.Ended ? "\uE768" : "\uE769";
        PreviewError.Text = status.Error ?? "";
        PreviewError.Visibility = string.IsNullOrWhiteSpace(status.Error) ? Visibility.Collapsed : Visibility.Visible;
        if (status.Error != null) _viewModel.StatusText = status.Error;
        if (!_viewModel.PlayingMedia || _currentMedia == null) return;
        MediaTransport.Visibility = Visibility.Visible;
        MediaTransport.IsEnabled = true;
        MediaPause.IsEnabled = _currentMedia.Kind != "Image";
        MediaAudio.IsEnabled = status.AudioTracks.Length > 0;
        MediaSubtitles.IsEnabled = status.Subtitles.Length > 0;
        _pollingMedia = true;
        try
        {
            NowPlaying.Text = status.Error ?? _currentMedia.Title;
            MediaPlayIcon.Text = PreviewPlayIcon.Text;
            MediaPosition.IsEnabled = status.Duration > 0;
            if (!MediaPosition.IsMouseCaptureWithin && !_seekDirty)
            {
                MediaPosition.Maximum = Math.Max(1,status.Duration);
                MediaPosition.Value = status.Position;
                MediaElapsed.Text = FormatTime(status.Position);
            }
            MediaRemaining.Text = status.Duration > 0 ? FormatTime(status.Duration) : _currentMedia.Kind == "Image" ? "Image" : "Live";
            if (!status.AudioTracks.SequenceEqual(MediaAudio.Items.Cast<string>()))
                MediaAudio.ItemsSource = status.AudioTracks;
            MediaAudio.SelectedIndex = status.AudioTrack;
            var tracks = new[] { "Off" }.Concat(status.Subtitles).ToArray();
            if (!tracks.SequenceEqual(MediaSubtitles.Items.Cast<string>())) MediaSubtitles.ItemsSource = tracks;
            MediaSubtitles.SelectedIndex = status.Subtitle + 1;
            int bucket = (int)status.Position / 10;
            if (bucket != _lastProgressBucket || status.Ended)
            {
                if (bucket != _lastProgressBucket) RememberMedia();
                _lastProgressBucket = bucket;
            }
        }
        finally { _pollingMedia = false; }
    }

    private static string FormatTime(double seconds) => TimeSpan.FromSeconds(Math.Clamp(seconds,0,359999)).ToString(seconds >= 3600 ? @"hh\:mm\:ss" : @"m\:ss");

    private void PlaySelected_Click(object sender, RoutedEventArgs e)
    {
        if (MediaList.SelectedItem is MediaEntry entry) _ = PlayMediaAsync(entry);
    }

    private void MediaList_DoubleClick(object sender, MouseButtonEventArgs e) => PlaySelected_Click(sender,e);
    private void MediaList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { PlaySelected_Click(sender,e); e.Handled = true; }
    }

    private void ShiftMedia(int offset)
    {
        int index = CurrentIndex;
        if (index == -1) return;
        if (index + offset >= 0 && index + offset < Playlist.Count) _ = PlayMediaAsync(Playlist[index + offset]);
    }

    private void MediaAction_Click(object sender, RoutedEventArgs e)
    {
        int i = MediaList.SelectedIndex;
        switch (((Button)sender).Tag)
        {
            case "Previous": ShiftMedia(-1); break;
            case "Next": ShiftMedia(1); break;
            case "Pause": _viewModel.SendPreviewCommand(PreviewCommand.PlayPause); break;
            case "Up" when i > 0: Playlist.Move(i,i-1); break;
            case "Down" when i >= 0 && i+1 < Playlist.Count: Playlist.Move(i,i+1); break;
            case "Remove" when i >= 0:
                Playlist.RemoveAt(i);
                MediaList.SelectedIndex = Math.Min(i,Playlist.Count-1);
                break;
            case "Clear": Playlist.Clear(); break;
        }
    }

    private void MediaSeekChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_loaded || _pollingMedia || !_viewModel.PlayingMedia || !MediaPosition.IsEnabled) return;
        MediaElapsed.Text = FormatTime(e.NewValue);
        _seekDirty = true;
        if (!MediaPosition.IsMouseCaptureWithin) CommitSeek();
    }
    private void CommitSeek()
    {
        if (_seekDirty) _viewModel.SendValue(PreviewCommand.SeekMilliseconds,(int)Math.Clamp(MediaPosition.Value*1000,0,int.MaxValue));
        _seekDirty = false;
    }
    private void MediaSeekReleased(object sender, MouseEventArgs e) => CommitSeek();

    private void TrackChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || _pollingMedia || !_viewModel.PlayingMedia || sender is not ComboBox { SelectedIndex: >= 0 } box) return;
        if (box == MediaAudio) _viewModel.SendValue(PreviewCommand.AudioTrack,box.SelectedIndex);
        else _viewModel.SendValue(PreviewCommand.SubtitleTrack,box.SelectedIndex-1);
    }

    private void AddSubtitles_Click(object sender, RoutedEventArgs e)
    {
        if (MediaList.SelectedItem is not MediaEntry entry) return;
        var picker = new OpenFileDialog { Filter = "Subtitle files|*.srt;*.vtt;*.ass;*.ssa", Title = "Select subtitle track" };
        if (picker.ShowDialog(this) != true) return;
        var next = entry with { Subtitle = picker.FileName };
        Playlist[MediaList.SelectedIndex] = next;
        MediaList.SelectedItem = next;
        if (ReferenceEquals(entry, _currentMedia) && _viewModel.PlayingMedia)
        {
            _currentMedia = next;
            UpdateQueue();
            try { _viewModel.AttachCaption(picker.FileName); }
            catch (Exception ex) { _viewModel.StatusText = ex.Message; }
        }
    }
}
