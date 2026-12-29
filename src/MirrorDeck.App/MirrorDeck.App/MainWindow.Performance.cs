using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MirrorDeck.Core.Models;

namespace MirrorDeck.App;

public partial class MainWindow
{
    private const int Samples = 30;
    private readonly Queue<PreviewStatus> _rates = new(Samples);
    private long _telemetryTick;
    private int? _timingPid;
    private bool _timingActive;

    private void PreviewDetails_Click(object sender, RoutedEventArgs e)
    {
        Navigation.SelectedItem = AdvancedPage;
        ((ScrollViewer)AdvancedPage.Content).ScrollToTop();
    }

    private void ClearPerformance()
    {
        _rates.Clear();
        _telemetryTick = 0;
        MetricsPanel.Visibility = PreviewDetails.Visibility = Visibility.Collapsed;
        InputTrace.Points = OutputTrace.Points = null;
        PreviewDetails.ToolTip = null;
    }

    private static string Dimensions(int w,int h) => w > 0 && h > 0 ? $"{w} x {h}" : "Waiting";

    private void UpdatePerformance(PreviewStatus s)
    {
        bool paused = s.Frozen || s.Paused || s.Ended;
        bool still = _currentMedia?.Kind == "Image";
        bool warning = s.Error != null || s.Fallback;
        string label = s.Error != null ? "Preview issue" : s.Ended ? "Finished" :
            s.Frozen ? "Frozen" : s.Paused ? "Paused" : s.LoadingModel ? "Loading DLSS" :
            s.Fallback ? "Filter bypassed" : still ? "Image" :
            _viewModel.Settings.Picture.View is ComparisonView.Original or ComparisonView.Split
                ? _viewModel.Settings.Picture.View.ToString() :
            _viewModel.PlayingMedia ? "Playing" : "Mirroring";
        ActivityText.Text = label;
        ActivityText.SetResourceReference(TextBlock.ForegroundProperty,warning ? "WarningBrush" : "TextBrush");
        var rates = s.TelemetryTick == _telemetryTick ? _rates.LastOrDefault() ?? s : s;
        ActivityRate.Text = s.Error != null ? "View details" : paused || still || s.TelemetryTick == 0
            ? Dimensions(s.Width,s.Height) : $"{rates.InputFps:0.#} in  /  {rates.OutputFps:0.#} fps";
        PreviewDetails.ToolTip = s.Error ?? (s.LoadingModel ? "Using spatial scaling until the model is ready" : s.Renderer);
        LiveRenderer.Text = s.Renderer;
        if (s.TelemetryTick == 0 || _telemetryTick == s.TelemetryTick) return;
        _telemetryTick = s.TelemetryTick;
        if (_rates.Count == Samples) _rates.Dequeue();
        long delta = s.Dropped - (_rates.LastOrDefault()?.Dropped ?? s.Dropped);
        _rates.Enqueue(s);
        MetricsPanel.Visibility = Visibility.Visible;
        SourceRate.Text = $"{s.InputFps:0.0} fps";
        OutputRate.Text = $"{s.OutputFps:0.0} fps";
        SourceSize.Text = Dimensions(s.Width,s.Height);
        OutputSize.Text = Dimensions(s.SurfaceWidth,s.SurfaceHeight);
        Drops.Text = s.Dropped.ToString("N0");
        DropPeriod.Text = delta > 0 ? $"+{delta} in {s.SampleSeconds:0.#} s" : "Since start";
        LiveMetrics.Text = $"Frame age {s.AgeMs:0.0} ms     CPU submit {s.SubmitMs:0.0} ms     Interval p95 {s.IntervalP95:0.0} ms"
            + $"\nDisplay {s.DisplayHz} Hz     Present wait {s.PresentWaitMs:0.00} ms";
        if (s.QueueMs > 0) LiveMetrics.Text += $"     GPU queue {s.QueueMs:0.00} ms";
        if (s.RecoveringPace) LiveMetrics.Text += "     Adaptive buffering";
        DrawRates();
    }

    private void PlotSizeChanged(object sender, SizeChangedEventArgs e) => DrawRates();

    private void DrawRates()
    {
        double width = RatePlot.ActualWidth, height = RatePlot.ActualHeight;
        if (_rates.Count == 0 || width <= 10 || height <= 10) return;
        // Ignore small clock deviations when selecting the vertical scale.
        double max = Math.Max(30, Math.Ceiling((_rates.Max(s => Math.Max(s.InputFps,s.OutputFps)) - 1)/30)*30);
        var input = new PointCollection();
        var output = new PointCollection();
        double Y(double rate) => height - 6 - (height-12)*Math.Clamp(rate/max,0,1);
        int i = 0;
        foreach (var s in _rates)
        {
            double x = 4 + (width-8) * i++ / (Samples-1);
            input.Add(new Point(x,Y(s.InputFps)));
            output.Add(new Point(x,Y(s.OutputFps)));
        }
        InputTrace.Points = input;
        OutputTrace.Points = output;
        PlotScale.Text = $"0 - {max:0} fps   /   {_rates.Sum(s=>s.SampleSeconds):0} s";
    }
}
