using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using MirrorDeck.App.Services;
using MirrorDeck.Core.Models;

namespace MirrorDeck.App;

public partial class MainWindow
{
    public ObservableCollection<ExportJob> ExportJobs { get; } = new();
    private CancellationTokenSource? _queueStop;
    private Task? _exportTask;
    private ExportJob? _runningJob;

    private CancellationTokenSource? _inspection;
    private bool _showingOptions;
    private CheckBox? _sidecar;

    private void SetUpExport()
    {
        foreach (var combo in new[] { ExportSize, ExportRate, ExportAudio, ExportContainer })
            combo.SelectionChanged += OptionsEdited;
        ExportCaptions.Click += OptionsEdited;
        TrimIn.TextChanged += OptionsEdited;
        TrimOut.TextChanged += OptionsEdited;
        RefreshJobs();
    }

    private static int[] DesiredTracks(StackPanel container) => container.Children.OfType<CheckBox>()
        .Where(c => c.IsChecked == true && c.Tag is int).Select(c => (int)c.Tag).ToArray();

    private void UpdateTrackVisibility()
    {
        AudioTracks.Visibility = ExportAudio.SelectedItem == SpecificAudio && AudioTracks.Children.Count > 0 ?
            Visibility.Visible : Visibility.Collapsed;
        TextTracks.Visibility = ExportCaptions.IsChecked == true && TextTracks.Children.Count > 0 ?
            Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowWarning(string message)
    {
        ExportWarning.Text = message;
        ExportWarning.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OptionsEdited(object sender, RoutedEventArgs e)
    {
        if (_showingOptions) return;
        UpdateTrackVisibility();
        ShowWarning("");
        if (ExportList.SelectedItem is not ExportJob job || job == _runningJob) return;
        try
        {
            job.Edit(ReadJob(new(job.Request.Input,job.Request.Sidecar), job.Request));
            _queueChanged = true;
            if (job.Request.AudioTracks is { Length: 0 }) ShowWarning("Select at least one audio track, or choose None.");
        }
        catch (Exception ex) { ShowWarning(ex.Message); }
        RefreshJobs();
    }

    private ExportRequest ReadJob(MediaEntry media, ExportRequest? previous = null, bool newLook = false)
    {
        if (media.Kind == "Stream" || !File.Exists(media.Path)) throw new InvalidDataException("Select a local video or image to export.");
        int height = int.Parse((string)((ComboBoxItem)ExportSize.SelectedItem).Tag);
        var settings = newLook || previous == null ? PreviewRenderSettings.From(_viewModel.Settings) : previous.Settings;
        if (newLook && previous != null) settings.Recording.Folder = previous.Settings.Recording.Folder;
        if (media.Kind == "Image") return new(media.Path,settings,height,Sound:ExportSound.None,Subtitles:false);
        double start = TrimSeconds(TrimIn.Text);
        string last = TrimOut.Text.Trim();
        bool toEnd = last.Length == 0 || last.Equals("End",StringComparison.OrdinalIgnoreCase);
        double end = toEnd ? 0 : TrimSeconds(last);
        if (!toEnd && end <= start) throw new FormatException("Trim end must be after the start.");
        settings.Recording.Container = ExportContainer.SelectedValue is MovieContainer container ? container : MovieContainer.Mp4;
        int rate = int.Parse((string)((ComboBoxItem)ExportRate.SelectedItem).Tag);
        if (rate > 0) settings.Recording.FrameRate = rate;
        var mode = (ExportSound)ExportAudio.SelectedIndex;
        if (mode == ExportSound.Selected && previous == null) mode = ExportSound.All;
        int[]? chosen = mode != ExportSound.Selected ? null : AudioTracks.Children.Count == 0 ?
            previous?.AudioTracks : DesiredTracks(AudioTracks);
        var captions = previous == null ? null : TextTracks.Children.Count == 0 ?
            previous.SubtitleTracks : DesiredTracks(TextTracks);
        return new(media.Path,settings,height,start,end,mode,ExportCaptions.IsChecked == true,media.Subtitle,
            rate == 0,chosen,captions,previous == null || (_sidecar?.IsChecked ?? previous.IncludeSidecar));
    }

    private void QueueExport(MediaEntry[] items)
    {
        if (ExportJobs.Count + items.Length > 100) throw new InvalidOperationException("Queue up to 100 files at a time.");
        AddJobs(items.Select(m => new ExportJob(ReadJob(m))).ToArray());
    }

    private void RefreshJobs()
    {
        ExportEmpty.Visibility = ExportJobs.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        RunQueue.Content = _queueStop != null ? "Cancel queue" : "Start queue";
        var selected = ExportList.SelectedItem as ExportJob;
        bool editable = selected != null && selected != _runningJob;
        SaveJobs.IsEnabled = HasUnfinished && ExportWarning.Visibility!=Visibility.Visible;
        LoadJobs.IsEnabled = _queueStop==null;
        Markers.Visibility = CanMarkNow ? Visibility.Visible : Visibility.Collapsed;
        int index = ExportList.SelectedIndex;
        RunQueue.IsEnabled = _queueStop != null ? !_queueStop.IsCancellationRequested :
            ExportJobs.Any(j => j.Pending) && !ExportJobs.Any(j => j.Pending && j.Request.AudioTracks is { Length: 0 }) &&
            ExportWarning.Visibility != Visibility.Visible;
        PauseJob.Visibility = _runningJob != null ? Visibility.Visible : Visibility.Collapsed;
        PauseJob.Content = _runningJob?.Paused == true ? "Resume" : "Pause";
        PauseJob.IsEnabled = _queueStop?.IsCancellationRequested == false;
        RetryJob.Visibility = editable && selected!.Progress.Failed ? Visibility.Visible : Visibility.Collapsed;
        UpdateJob.Visibility = selected != null ? Visibility.Visible : Visibility.Collapsed;
        UpdateJob.IsEnabled = editable;
        MoveJobUp.IsEnabled = editable && index > 0;
        MoveJobDown.IsEnabled = editable && index < ExportJobs.Count-1;
        RemoveJob.IsEnabled = editable;
        ExportOptions.IsEnabled = selected == null || editable;
        bool still = selected?.IsImage == true;
        VideoOptions.Visibility = EncodingOptions.Visibility = still ? Visibility.Collapsed : Visibility.Visible;
        ExportFolder.Text = (selected?.Request.Settings.Recording ?? _viewModel.Settings.Recording).OutputFolder();
        ExportFolder.ToolTip = ExportFolder.Text;
        ExportLook.Text = still ? "Lossless PNG   /   SDR   /   First frame" : selected == null ? "Current image settings   /   SDR" :
            $"{selected.Request.Settings.Recording.Encoder}   /   {selected.Request.Settings.Recording.BitRate} Mbps   /   SDR";
    }

    private async void ExportSelected(object sender,SelectionChangedEventArgs e)
    {
        if (RunQueue == null || e.OriginalSource != ExportList) return;
        _inspection?.Cancel();
        ExportMetadata.Visibility = Visibility.Collapsed;
        ShowWarning("");
        _showingOptions = true;
        _sidecar = null;
        TextTracks.Children.Clear();
        AudioTracks.Children.Clear();
        SpecificAudio.IsEnabled = false;
        var job = ExportList.SelectedItem as ExportJob;
        try
        {
            ExportTitle.Text = job?.Name ?? "New job";
            ExportTitle.ToolTip = job?.Request.Input;
            if (job == null)
            {
                if (ExportAudio.SelectedItem == SpecificAudio) ExportAudio.SelectedIndex = 0;
                return;
            }
            var r = job.Request;
            ExportSize.SelectedItem = ExportSize.Items.Cast<ComboBoxItem>().First(c => (string)c.Tag == r.Height.ToString());
            if (!job.IsImage)
            {
                TrimIn.Text = r.Start.ToString("0.###");
                TrimOut.Text = r.End > 0 ? r.End.ToString("0.###") : "End";
                ExportRate.SelectedItem = ExportRate.Items.Cast<ComboBoxItem>().First(c => (string)c.Tag == (r.OriginalRate ? 0 : r.Settings.Recording.FrameRate).ToString());
                ExportAudio.SelectedIndex = (int)r.Sound;
                ExportCaptions.IsChecked = r.Subtitles;
                ExportContainer.SelectedValue = r.Settings.Recording.Container;
            }
        }
        finally
        {
            _showingOptions = false;
            RefreshJobs();
            UpdateTrackVisibility();
        }

        using var stop = new CancellationTokenSource();
        _inspection = stop;
        ExportMetadata.Text = job.IsImage ? "Reading image..." : "Reading tracks...";
        ExportMetadata.Visibility = Visibility.Visible;
        ExportInfo? info = null;
        string? error = null;
        try
        {
            if (job.Source == null) await Task.Delay(160,stop.Token).ConfigureAwait(false);
            info = await job.InspectAsync(stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) { error = ex.Message; }
        if (Dispatcher.HasShutdownStarted) return;
        await Dispatcher.InvokeAsync(() =>
        {
            if (_inspection != stop) return;
            _inspection = null;
            if (stop.IsCancellationRequested || _closingAfterShutdown || ExportList.SelectedItem != job) return;
            if (info == null)
            {
                ExportMetadata.Text = error ?? "Could not read this file.";
                return;
            }
            ExportMetadata.Text = job.IsImage ? $"{info.Width} x {info.Height}   /   Still image" :
                $"{info.Width} x {info.Height}   /   {info.Rate:0.##} fps   /   {FormatTime(info.Seconds)}" +
                (info.Hdr ? "   /   HDR to SDR" : "") + (info.UnsupportedCaptions > 0 ? "   /   Non-text subtitles excluded" : "");
            var request = job.Request;
            foreach (var track in info.Tracks)
            {
                var target = track.Sound ? AudioTracks : TextTracks;
                int[]? chosen = track.Sound ? request.AudioTracks : request.SubtitleTracks;
                var choice = new CheckBox { Content = track.Name, Tag = track.Index, IsChecked = chosen == null || chosen.Contains(track.Index) };
                choice.Click += OptionsEdited;
                target.Children.Add(choice);
            }
            SpecificAudio.IsEnabled = AudioTracks.Children.Count > 0;
            if (request.Sidecar != null)
            {
                _sidecar = new CheckBox { Content = "External   /   " + Path.GetFileName(request.Sidecar), IsChecked = request.IncludeSidecar };
                _sidecar.Click += OptionsEdited;
                TextTracks.Children.Add(_sidecar);
            }
            UpdateTrackVisibility();
        });
    }

    private async void ExportAction_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            var job = ExportList.SelectedItem as ExportJob;
            int index = ExportList.SelectedIndex;
            string action = (string)((Button)sender).Tag;
            if (action == "Start")
            {
                if (_queueStop != null) { _queueStop.Cancel(); RefreshJobs(); return; }
                _exportTask = RunJobsAsync();
                await _exportTask;
            }
            else if (action == "Pause") _runningJob?.TogglePause();
            else if (action == "OpenQueue") OpenExportQueue();
            else if (action == "SaveQueue") SaveExportQueue();
            else if (action == "Duplicate" && job != null)
            {
                var copy = System.Text.Json.JsonSerializer.Deserialize<ExportRequest>(
                    System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(job.Request))!;
                AddJobs([new ExportJob(copy)]);
            }
            else if (action == "Selected")
            {
                if (MediaList.SelectedItem is MediaEntry entry) QueueExport([entry]);
                else _viewModel.StatusText = "Select a local video or image to export.";
            }
            else if (action == "Add")
            {
                var picker = new OpenFileDialog { Multiselect=true, Title="Queue videos and images for export",
                    Filter="Videos and images|"+MediaQueue.ExportPattern };
                if (picker.ShowDialog(this)==true) QueueExport(picker.FileNames.SelectMany(MediaQueue.Expand).ToArray());
            }
            else if (action == "Destination")
            {
                var settings = job?.Request.Settings.Recording ?? _viewModel.Settings.Recording;
                var dialog = new OpenFolderDialog { Title = job == null ? "Default recording and export folder" : "Folder for " + job.Name,
                    InitialDirectory = settings.OutputFolder() };
                if (dialog.ShowDialog(this)!=true || job!=null && job==_runningJob) return;
                settings.Folder = dialog.FolderName;
                if (job != null) { job.Reset(); _queueChanged = true; }
                else { RefreshRecording(_lastStatus); SchedulePreviewSettingsPublish(); }
            }
            else if (action == "Folder")
            {
                string path = (job?.Request.Settings.Recording ?? _viewModel.Settings.Recording).OutputFolder();
                Process.Start(new ProcessStartInfo(Directory.CreateDirectory(path).FullName) { UseShellExecute = true, Verb = "open" });
            }
            else if (job != null && job != _runningJob)
            {
                _queueChanged=true;
                if (action == "Update")
                {
                    job.Edit(ReadJob(new(job.Request.Input,job.Request.Sidecar),job.Request,true));
                    ShowWarning("");
                }
                else if (action == "Retry") job.Reset();
                else if (action == "Remove")
                {
                    ExportJobs.Remove(job);
                    ExportList.SelectedIndex = Math.Min(index,ExportJobs.Count-1);
                }
                else if (action == "Up" && index>0) ExportJobs.Move(index,index-1);
                else if (action == "Down" && index<ExportJobs.Count-1) ExportJobs.Move(index,index+1);
            }
            RefreshJobs();
        }
        catch (Exception ex) { _viewModel.StatusText = ex.Message; }
    }

    private async Task RunJobsAsync()
    {
        using var stop = new CancellationTokenSource();
        _queueStop = stop;
        try
        {
            while (!stop.IsCancellationRequested && ExportJobs.FirstOrDefault(job => job.Pending) is { } job)
            {
                if (job.Request.AudioTracks is { Length: 0 })
                {
                    job.Fail("Choose one or more audio tracks, or select None.");
                    continue;
                }
                _runningJob = job;
                ExportList.ScrollIntoView(job);
                RefreshJobs();
                try { await job.RunAsync(stop.Token); }
                catch (Exception ex) { job.Fail(ex.Message); }
                if (!HasUnfinished) _queueChanged = false;
            }
        }
        finally
        {
            _queueStop = null;
            _runningJob = null;
            RefreshJobs();
        }
    }
}
