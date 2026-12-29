using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using MirrorDeck.App.Services;
using MirrorDeck.Core.Models;

namespace MirrorDeck.App;

public partial class MainWindow
{
    private bool _queueChanged;
    private const string QueueFilter = "MirrorDeck export queue (local file paths)|*.mdqueue";

    private bool HasUnfinished => ExportJobs.Any(j=>j.Progress.Output==null);

    private bool ConfirmQueueExit()
    {
        if (!_queueChanged || !HasUnfinished) return true;
        switch (MessageBox.Show(this, "Save unfinished jobs before closing? Saved queues include local input paths, trims and picture settings. Running jobs will start from the beginning next time.",
            "Export queue", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes))
        {
            case MessageBoxResult.Yes: return SaveExportQueue();
            case MessageBoxResult.No: return true;
            default: return false;
        }
    }

    private bool SaveExportQueue()
    {
        if (ExportWarning.Visibility==Visibility.Visible)
        {
            Navigation.SelectedItem=ExportPage;
            _viewModel.StatusText="Correct the selected job before saving.";
            return false;
        }
        var dialog=new SaveFileDialog { Title="Save unfinished jobs with local file paths", Filter=QueueFilter,
            DefaultExt=".mdqueue", FileName="MirrorDeck "+DateTime.Now.ToString("yyyy-MM-dd")+".mdqueue" };
        if (dialog.ShowDialog(this)!=true) return false;
        try
        {
            if (!string.Equals(Path.GetExtension(dialog.FileName),".mdqueue",StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Use the .mdqueue extension.");
            var items=ExportJobs.Where(j=>j.Progress.Output==null).Select(j=>j.Request).ToArray();
            if (items.Length==0) return true;
            ExportQueueFile.Save(dialog.FileName,items);
            _queueChanged=false;
            _viewModel.StatusText="Saved "+Path.GetFileName(dialog.FileName);
            return true;
        }
        catch(Exception ex)
        {
            MessageBox.Show(this,ex.Message,"Could not save queue",MessageBoxButton.OK,MessageBoxImage.Warning);
            return false;
        }
    }

    private void OpenExportQueue()
    {
        if (_queueStop!=null) return;
        var dialog=new OpenFileDialog { Title="Add a saved export queue",Filter=QueueFilter };
        if (dialog.ShowDialog(this)!=true) return;
        var items=ExportQueueFile.Load(dialog.FileName,_viewModel.Settings.Recording.Folder,_viewModel.GraphicsAdapter);
        bool merging=HasUnfinished;
        AddJobs(items.Select(r=>new ExportJob(r)).ToArray());
        _queueChanged=merging;
        _viewModel.StatusText="Queue opened. Review the output folder.";
    }

    private void AddJobs(ExportJob[] jobs)
    {
        if (jobs.Length==0) throw new InvalidDataException("No local videos or images selected.");
        if (ExportJobs.Count+jobs.Length>100) throw new InvalidOperationException("Queue up to 100 files at a time.");
        foreach(var job in jobs) ExportJobs.Add(job);
        _queueChanged=true;
        Navigation.SelectedItem=ExportPage;
        ExportList.SelectedItem=jobs[0];
        ExportList.ScrollIntoView(jobs[0]);
        RefreshJobs();
    }

    public static double TrimSeconds(string text)
    {
        var parts=text.Trim().Split(':');
        if (parts.Length>3 || parts.Length==0) throw new FormatException("Use seconds or h:mm:ss.");
        double value=0;
        for (int i=0;i<parts.Length;i++)
        {
            var style=i==parts.Length-1 ? NumberStyles.AllowDecimalPoint : NumberStyles.None;
            if ((!double.TryParse(parts[i],style,CultureInfo.CurrentCulture,out double n) &&
                 !double.TryParse(parts[i],style,CultureInfo.InvariantCulture,out n)) ||
                !double.IsFinite(n) || n<0 || (i>0 && n>=60))
                throw new FormatException("Use seconds or a timestamp, for example 1:23.5.");
            value=value*60+n;
            if (value>TimeSpan.MaxValue.TotalSeconds) throw new FormatException("Trim point is out of range.");
        }
        return value;
    }

    private bool CanMarkNow => ExportList.SelectedItem is ExportJob { IsImage:false } job &&
        job!=_runningJob && _currentMedia?.Path.Equals(job.Request.Input,StringComparison.OrdinalIgnoreCase)==true &&
        _lastStatus is { Duration:>0, Error:null } && _viewModel.PlayingMedia;

    private void MarkTrim(object sender,RoutedEventArgs e)
    {
        if (!CanMarkNow) return;
        double position=Math.Clamp(_lastStatus!.Position,0,_lastStatus.Duration);
        if (sender==MarkEnd && position<.001) { ShowWarning("Move past the start of the video first."); RefreshJobs(); return; }
        (sender==MarkStart ? TrimIn : TrimOut).Text=position.ToString("0.###",CultureInfo.CurrentCulture);
    }
}
