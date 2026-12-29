using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using MirrorDeck.App.ViewModels;
using MirrorDeck.Core.Updates;

namespace MirrorDeck.App;

public partial class MainWindow
{
    public UpdateViewModel Updates { get; } = new();
    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await Updates.CheckAsync();
    private async void DownloadUpdate_Click(object sender, RoutedEventArgs e) => await Updates.DownloadAsync();
    private void CancelUpdate_Click(object sender, RoutedEventArgs e) => Updates.Cancel();
    private void OpenReleasePage_Click(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo(GitHubUpdates.Repository + "/releases") { UseShellExecute = true });

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (!Updates.CanInstall || !ReadyToInstall()) return;
        if (MessageBox.Show(this, "Extract and install the verified update here?\n\n" + Updates.InstallationDirectory + "\n\nMirrorDeck and the preview will close, the application will be replaced in this folder, then MirrorDeck will restart. Settings, presets and add-ons will be kept. A backup will be saved beside this folder.",
            "Update MirrorDeck", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (!Updates.CanInstall || !ReadyToInstall() || !ConfirmQueueExit()) return;
        BeginRuntimeOperation();
        try
        {
            UpdatePackage.CheckInstallAccess(Updates.InstallationDirectory);
            string helper = Path.Combine(Path.GetDirectoryName(Updates.PackagePath)!, "MirrorDeck.Updater.exe");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "MirrorDeck.Updater.exe"), helper, true);
            RememberMedia();
            await StoreStartupAsync();
            await _viewModel.BeginRuntimeMaintenanceAsync();
            CaptureWindowSettings();
            await _viewModel.SaveAsync();
            using var parent = Process.GetCurrentProcess();
            var start = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(helper)! };
            foreach (string argument in new[] { AppContext.BaseDirectory, Updates.PackagePath, Updates.Release.Sha256,
                Updates.Release.Version.ToString(3), parent.Id.ToString(), parent.StartTime.ToUniversalTime().Ticks.ToString() }) start.ArgumentList.Add(argument);
            using var worker = Process.Start(start) ?? throw new IOException("The updater could not be started.");
            _closingAfterShutdown = true;
            await ShutdownFromWindowAsync();
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            _logger.Error("Starting update failed.", ex);
            MessageBox.Show(this, ex.Message, "Update could not start", MessageBoxButton.OK, MessageBoxImage.Warning);
            _closingAfterShutdown = false;
            EndRuntimeOperation();
        }
    }

    private bool ReadyToInstall()
    {
        if (!_loaded || _runtimeMaintenance || _closingAfterShutdown) return false;
        if (_queueStop != null) _viewModel.StatusText = "Finish or cancel the export queue before installing an update.";
        else if (_startingPreview || _mediaOpening || _stoppingPreview)
            _viewModel.StatusText = "Wait for the preview to finish switching, then install the update.";
        else if (OutputInUse()) _viewModel.StatusText = "Stop recording, replay or camera sharing before installing an update.";
        else return true;
        return false;
    }
}
