using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using MirrorDeck.App.Services;
using MirrorDeck.Core.Models;

namespace MirrorDeck.App;

public partial class MainWindow
{
    public object[] Encoders { get; } =
    [
        new { Id = MovieEncoder.Automatic, Name = "Automatic" },
        new { Id = MovieEncoder.Nvidia, Name = "NVIDIA NVENC" },
        new { Id = MovieEncoder.Radeon, Name = "AMD AMF" },
        new { Id = MovieEncoder.Intel, Name = "Intel Quick Sync" },
        new { Id = MovieEncoder.Windows, Name = "Windows H.264" }
    ];
    public object[] Containers { get; } =
    [
        new { Id = MovieContainer.Mp4, Name = "MP4" },
        new { Id = MovieContainer.Mkv, Name = "MKV" }
    ];
    public int[] RecordingRates { get; } = [60,30];

    private bool _cameraInstalled = CameraRegistration.Installed;

    private bool OutputInUse()
    {
        if (!_viewModel.IsVideoRunning || _lastStatus == null ||
            !_lastStatus.SharingCamera && _lastStatus.Recording.State == RecorderState.Idle) return false;
        _viewModel.StatusText = "Stop recording, replay or sharing before switching source.";
        return true;
    }

    private void CameraInstall_Click(object sender,RoutedEventArgs e)
    {
        if (_lastStatus?.SharingCamera == true) return;
        string message = _cameraInstalled ?
            "Remove MirrorDeck Camera for this Windows account? Close any apps using it first." :
            "Install MirrorDeck Camera for this Windows account? Compatible 64-bit DirectShow apps can see the preview only while sharing is on. No sound is shared.";
        if (MessageBox.Show(this,message,"MirrorDeck Camera",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
        try
        {
            if (_cameraInstalled) CameraRegistration.Remove();
            else CameraRegistration.Install();
        }
        catch (Exception error)
        {
            MessageBox.Show(this,error.Message,"Camera setup",MessageBoxButton.OK,MessageBoxImage.Warning);
        }
        _cameraInstalled = CameraRegistration.Installed;
        RefreshRecording(_lastStatus);
    }

    private void CameraToggle_Click(object sender,RoutedEventArgs e)
    {
        if (!_cameraInstalled) return;
        _viewModel.SendPreviewCommand(_lastStatus?.SharingCamera == true ? PreviewCommand.StopCamera : PreviewCommand.StartCamera);
    }

    private bool AppSoundSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348) &&
        (_viewModel.PlayingMedia || _viewModel.ActiveSource?.WindowIdentity != null);

    private void RecordAudio_Click(object sender, RoutedEventArgs e)
    {
        if (AppSoundSupported && sender is CheckBox { IsChecked: true })
        {
            var other = sender == AppSound ? RecordAudio : AppSound;
            other.SetCurrentValue(CheckBox.IsCheckedProperty, false);
        }
        RefreshRecording(_lastStatus);
    }

    private void RefreshRecording(PreviewStatus? status)
    {
        DrawRegion.IsEnabled = status?.CanCompare==true;
        var record = status?.Recording ?? new();
        var state = record.State;
        bool idle = state == RecorderState.Idle;
        bool ready = status?.CanRecord == true;
        bool buffering = state == RecorderState.Buffering;
        bool active = state is RecorderState.Recording or RecorderState.Paused;
        var settings = _viewModel.Settings.Recording;
        string elapsed = FormatTime(record.Seconds);
        RecorderStateText.Text = state switch
        {
            RecorderState.Starting => "Starting",
            RecorderState.Recording => "Recording",
            RecorderState.Paused => "Recording paused",
            RecorderState.Buffering => "Replay buffer",
            RecorderState.Saving => "Finishing video",
            _ => status == null ? "Preview stopped" : ready ? "Ready to record" : "Recording unavailable"
        };
        RecorderClock.Text = elapsed;
        bool appSound = AppSoundSupported && settings.IncludeApp;
        string audio = idle ? appSound ? "App audio" : _viewModel.PlayingMedia || !settings.IncludeInput ? "Video only" :
            !_viewModel.IsAudioRunning ? "Input unavailable" : _viewModel.Settings.Audio.Muted ? "Input muted" : "Input audio" :
            record.AppAudio ? "App audio" : record.Audio ? "Input audio" : "Video only";
        if (ready && status?.HdrInput == true) audio += "   /   HDR to SDR";
        RecorderInfo.Text = idle ? !ready ? status == null ? "Start a preview to record or save a replay." : "Requires DirectX 12 and media tools" :
            $"{status!.SurfaceWidth} x {status.SurfaceHeight}   /   {audio}" :
            record.Detail + "   /   " + audio + (record.Dropped > 0 ? $"   /   {record.Dropped} skipped" : "");
        string result = idle ? record.Detail : buffering && !record.SavingReplay && record.LastFile != null ?
            "Saved " + Path.GetFileName(record.LastFile) : "";
        RecordingResult.Text = result;
        RecordingResult.Visibility = result.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RecordButton.Content = !idle && !buffering ? "Stop recording" : "Start recording";
        RecordButton.IsEnabled = ready && idle || active || state == RecorderState.Starting;
        PauseRecord.IsEnabled = active;
        PauseRecord.Content = state == RecorderState.Paused ? "Resume" : "Pause";
        ReplayButton.Content = buffering ? "Stop replay buffer" : "Start replay buffer";
        ReplayButton.IsEnabled = buffering || ready && idle;
        SaveReplay.Visibility = buffering ? Visibility.Visible : Visibility.Collapsed;
        SaveReplay.Content = record.SavingReplay ? "Saving..." : "Save replay";
        SaveReplay.IsEnabled = !record.SavingReplay && record.Seconds >= 1;
        MovieOptions.IsEnabled = ChooseRecordingFolder.IsEnabled = idle;
        AppSound.Visibility = AppSoundSupported ? Visibility.Visible : Visibility.Collapsed;
        AppSound.Content = _viewModel.PlayingMedia ? "Record player audio" : "Record app audio";
        RecordAudio.Visibility = _viewModel.PlayingMedia || appSound ? Visibility.Collapsed : Visibility.Visible;
        RecordingLocation.Text = settings.OutputFolder();
        RecordingLocation.ToolTip = RecordingLocation.Text;
        bool sharing = status?.SharingCamera == true;
        bool canSwitch = idle && !sharing;
        if (SourceSelectors.IsEnabled != canSwitch)
        {
            SourceSelectors.IsEnabled = canSwitch;
            SourceBusy.Visibility = canSwitch ? Visibility.Collapsed : Visibility.Visible;
        }
        if (!canSwitch) SourceBusy.Content = sharing && !idle ? "Recording and sharing in progress"
            : sharing ? "Camera sharing in progress" : buffering ? "Replay buffer running"
            : state == RecorderState.Saving ? "Saving recording" : "Recording in progress";
        CameraInstall.IsEnabled = !sharing;
        CameraInstall.Content = _cameraInstalled ? "Remove camera" : "Install camera";
        CameraToggle.IsEnabled = _cameraInstalled && (ready || sharing);
        CameraToggle.Content = sharing ? "Stop sharing" : "Start sharing";
        CameraState.Text = status?.CameraError ?? (sharing ? "Sharing video   /   MirrorDeck Camera" :
            _cameraInstalled ? "MirrorDeck Camera installed   /   Not sharing" : "Not installed   /   64-bit DirectShow   /   Video only");
        PreviewStartHint.Visibility = idle && !sharing && status == null ? Visibility.Visible : Visibility.Collapsed;
        PreviewDetails.Visibility = idle && !sharing && status != null ? Visibility.Visible : Visibility.Collapsed;
        RecorderIndicator.Visibility = !idle || sharing ? Visibility.Visible : Visibility.Collapsed;
        RecorderIndicator.Content = (sharing ? idle ? "Camera live" : "Cam + " : "") +
            (idle ? "" : (buffering ? "Replay" : state == RecorderState.Paused ? "Paused" : "Rec") + "  " + elapsed);
    }

    private void RecordIndicator_Click(object sender, RoutedEventArgs e) => Navigation.SelectedItem = RecordPage;

    private void Record_Click(object sender, RoutedEventArgs e) => RecordingAction((string)((Button)sender).Tag);

    private void RecordingAction(string action)
    {
        var status = _lastStatus;
        if (status?.CanRecord != true && status?.Recording.State is null or RecorderState.Idle)
        {
            Navigation.SelectedItem = RecordPage;
            RefreshRecording(status);
            return;
        }
        var state = status.Recording.State;
        try
        {
            if (action == "Pause") _viewModel.SendPreviewCommand(PreviewCommand.PauseRecording);
            else if (action == "Save")
            {
                if (state == RecorderState.Buffering) _viewModel.SendPreviewCommand(PreviewCommand.SaveReplay);
                else Navigation.SelectedItem = RecordPage;
            }
            else if (state == RecorderState.Idle)
            {
                var source = _viewModel.ActiveSource;
                bool app = AppSoundSupported && _viewModel.Settings.Recording.IncludeApp;
                if (app && !_viewModel.PlayingMedia && source != null)
                {
                    string message = $"Include audio from {source.Name}?\n\nThis can include other tabs and windows in the same app.";
                    if (MessageBox.Show(this, message, "Record app audio", MessageBoxButton.YesNo,
                        MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                }
                if (!app && !_viewModel.PlayingMedia && _viewModel.Settings.Recording.IncludeInput &&
                    (!_viewModel.IsAudioRunning || _viewModel.Settings.Audio.Muted || !_viewModel.Settings.Audio.Enabled))
                {
                    _viewModel.StatusText = "Enable and unmute the monitored input, or record video only.";
                    Navigation.SelectedItem = RecordPage;
                    return;
                }
                PublishPreviewRenderSettings();
                _viewModel.StartRecording(action == "Arm", app, source);
            }
            else if (state != RecorderState.Saving)
                _viewModel.SendPreviewCommand(PreviewCommand.StopRecording);
        }
        catch (Exception ex) { _viewModel.StatusText = ex.Message; }
    }

    private void Location_Click(object sender, RoutedEventArgs e)
    {
        var settings = _viewModel.Settings.Recording;
        try
        {
            if ((string)((Button)sender).Tag == "Pick")
            {
                var dialog = new OpenFolderDialog { Title = "Recordings and exports", InitialDirectory = settings.OutputFolder() };
                if (dialog.ShowDialog(this) != true) return;
                settings.Folder = dialog.FolderName;
                RefreshRecording(_lastStatus);
                SchedulePreviewSettingsPublish();
            }
            else
            {
                string folder = Directory.CreateDirectory((sender as Button)?.Tag as string == "Profiles"
                    ? _viewModel.ConfigsPath : settings.OutputFolder()).FullName;
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true, Verb = "open" });
            }
        }
        catch (Exception ex) { _viewModel.StatusText = ex.Message; }
    }
}
