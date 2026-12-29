using System;
using System.Windows;
using System.Windows.Controls;
using MirrorDeck.Audio.Wasapi;

namespace MirrorDeck.App;

public partial class MainWindow
{
    private void CopySetup_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText($"MirrorDeck {System.Diagnostics.FileVersionInfo.GetVersionInfo(typeof(MainWindow).Assembly.Location).FileVersion}\n" +
                $"GPU: {_viewModel.Gpu.Name}\nSource: {_viewModel.CaptureSummary}\nFormat: {_viewModel.CaptureFormatSummary}\n" +
                $"Audio input: {_viewModel.SelectedAudioInputDevice?.ToString() ?? "None"}\n" +
                $"Audio output: {_viewModel.SelectedAudioOutputDevice?.Name ?? "Unavailable"}\n" +
                $"Audio state: {_viewModel.AudioSignalStatus}\nFilter: {_viewModel.Settings.Scaling.Filter}\n" +
                $"Enhancements: {_viewModel.Settings.Enhancement.Enabled}\nV-sync: {_viewModel.Settings.Latency.VSyncEnabled}\n" +
                $"Frame buffering: {_viewModel.Settings.Latency.FrameBufferCount}\nRequested output: {(_viewModel.Settings.Output.HdrCaptureEnabled ? (_viewModel.Settings.Output.HdrToneMapToSdr ? "HDR to SDR" : "HDR automatic") : "SDR")}" +
                (_lastStatus is not { } status ? "" : $"\nRenderer: {status.Renderer}\n" +
                    $"In: {SourceSize.Text} {SourceRate.Text} / submitted: {OutputSize.Text} {OutputRate.Text}\n" +
                    $"{LiveMetrics.Text}\nQueue drops: {status.Dropped}"));
            _viewModel.StatusText = "Setup summary copied";
        }
        catch (Exception ex) { _viewModel.StatusText = "Clipboard unavailable: " + ex.Message; }
    }
    private async void MatchAudio_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.StopAudioAsync();
        _viewModel.MatchAudioToVideo();
        if (_viewModel.Settings.Audio.Enabled && _viewModel.SelectedAudioInputDevice != null) ScheduleAudioRestart();
    }

    private async void RestartAudio_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.StopAudioAsync();
        if (_viewModel.Settings.Audio.Enabled) await StartAudioFromUiAsync();
        _viewModel.RefreshAudioStatus();
    }

    private async void TestAudio_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedAudioOutputDevice == null && !string.IsNullOrWhiteSpace(_viewModel.Settings.SelectedAudioOutputDeviceId))
        {
            _viewModel.StatusText = "Saved audio output unavailable";
            return;
        }
        TestAudioButton.IsEnabled = false;
        try
        {
            await AudioOutputTest.PlayAsync(_viewModel.SelectedAudioOutputDevice);
            _viewModel.StatusText = "Output test completed";
        }
        catch (Exception ex) { _logger.Error("Audio output test failed.", ex); _viewModel.StatusText = "Output test failed: " + ex.Message; }
        finally { TestAudioButton.IsEnabled = true; }
    }

    private void AudioDelayChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loaded && _viewModel.Settings.Audio.Enabled && _viewModel.IsAudioRunning) ScheduleAudioRestart();
    }
}
