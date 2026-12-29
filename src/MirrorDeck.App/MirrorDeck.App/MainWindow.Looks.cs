using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using MirrorDeck.App.Services;
using MirrorDeck.Settings.Persistence;

namespace MirrorDeck.App;

public partial class MainWindow
{
    private const string LookFilter = "MirrorDeck picture look|*.mdlook";
    private sealed record LastLook(PictureLook Picture,string? Path);
    private LastLook? _previousLook;
    private LastLook SnapshotLook() => new(PictureLook.Capture(_viewModel.Settings), _lookPath);
    private void KeepPreviousLook(LastLook? previous)
    {
        _previousLook = previous;
        UndoLook.Visibility = previous == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UndoLook_Click(object sender,RoutedEventArgs e)
    {
        if (_previousLook is not { } previous || _loadingLook) return;
        _viewModel.ApplyPictureLook(previous.Picture,"Previous picture",true);
        _lookPath = previous.Path;
        KeepPreviousLook(null);
        SchedulePreviewSettingsPublish();
        LayerSummary();
    }

    private async void OpenLook_Click(object sender,RoutedEventArgs e)
    {
        if (_loadingLook) return;
        var dialog = new OpenFileDialog { Title="Open a picture look", Filter=LookFilter };
        if (dialog.ShowDialog(this)!=true) return;
        var path = dialog.FileName;
        var settings = _viewModel.Settings;
        var root = MirrorDeckStorage.GetStorageDirectory();
        _loadingLook = true;
        LookActions.IsEnabled = false;
        try
        {
            _viewModel.StatusText = "Opening look...";
            var look = await Task.Run(()=>LookFile.Read(path,root));
            if (_closingAfterShutdown || _viewModel.Settings!=settings) return;
            var previous = SnapshotLook();
            _viewModel.ApplyPictureLook(look,Path.GetFileNameWithoutExtension(path));
            KeepPreviousLook(previous);
            _lookPath=null;
            SchedulePreviewSettingsPublish();
            LayerSummary();
        }
        catch (Exception ex) { if (!_closingAfterShutdown) ProfileError(ex); }
        finally { _loadingLook=false; LookActions.IsEnabled=true; }
    }

    private async void ExportLook_Click(object sender,RoutedEventArgs e)
    {
        if (_loadingLook) return;
        var dialog = new SaveFileDialog { Title="Export current picture", Filter=LookFilter,
            FileName="MirrorDeck look", DefaultExt=".mdlook", AddExtension=true, OverwritePrompt=true };
        if (dialog.ShowDialog(this)!=true) return;
        var path = dialog.FileName;
        if (!Path.GetExtension(path).Equals(".mdlook",StringComparison.OrdinalIgnoreCase))
        {
            _viewModel.StatusText = "Choose a file name ending in .mdlook";
            return;
        }
        var look = PictureLook.Capture(_viewModel.Settings);
        bool tables = false;
        if (look.Colors().Any(c=>!string.IsNullOrWhiteSpace(c.Lut)))
        {
            var answer = MessageBox.Show(this,"Include the color tables used in this look, including saved chain layers? " +
                "Choose No to omit all LUTs. Device and audio settings are never included.",
                "Export picture look", MessageBoxButton.YesNoCancel,MessageBoxImage.Question,MessageBoxResult.No);
            if (answer==MessageBoxResult.Cancel) return;
            tables = answer==MessageBoxResult.Yes;
        }
        var root=MirrorDeckStorage.GetStorageDirectory();
        LookActions.IsEnabled=false;
        try
        {
            _viewModel.StatusText="Exporting look...";
            await Task.Run(()=>LookFile.Save(path,root,look,tables));
            _viewModel.StatusText="Look exported: "+Path.GetFileName(path);
        }
        catch (Exception ex) { if (!_closingAfterShutdown) ProfileError(ex); }
        finally { LookActions.IsEnabled=true; }
    }
}
