using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using MirrorDeck.App.Interop;
using MirrorDeck.App.Services;
using MirrorDeck.App.ViewModels;
using MirrorDeck.Audio.Wasapi;
using MirrorDeck.Capture.Desktop;
using MirrorDeck.Capture.DirectShow;
using MirrorDeck.Core.Models;
using MirrorDeck.Core.Services;
using MirrorDeck.Rendering.Layout;
using MirrorDeck.Settings.Persistence;

namespace MirrorDeck.App;

public partial class MainWindow : Window, IComponentConnector, IStyleConnector
{
	private readonly MainViewModel _viewModel;

	private readonly IAppLogger _logger;

	private readonly DispatcherTimer _fullscreenChromeTimer;

	private readonly DispatcherTimer _videoRestartTimer;

	private readonly DispatcherTimer _audioRestartTimer;

	private readonly DispatcherTimer _previewSettingsPublishTimer;
    private readonly DispatcherTimer _autoSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(650) };
    private readonly DispatcherTimer _previewStateTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool _previewWasOpened, _startingPreview, _pendingPreviewStart, _stoppingPreview;
    private bool _scheduledExplicitOpen;

    private static readonly JsonSerializerOptions PreviewJson = new(JsonSerializerDefaults.Web);
    private byte[]? _lastPreviewUpdate;
    private byte[]? _pendingPreviewSave;

	private CancellationTokenSource? _formatLoadCts;

	private bool _loaded;

	private bool _isFullscreen;

	private bool _comboDiagnosticsSubscribed;

	private WindowStyle _previousWindowStyle;

	private ResizeMode _previousResizeMode;

	private WindowState _previousWindowState;

	private bool _previousTopmost;

	private Rect _previousBounds;

	private bool _closingAfterShutdown;

	private bool _runtimeMaintenance;

	public MainWindow()
	{
		InitializeComponent();
        GradeCurve.Attach(GradeBlacks,GradeShadows,GradeMidtones,GradeHighlights,GradeWhites);
        LayerColorCurve.Attach(LayerColorBlacks,LayerColorShadows,LayerColorMidtones,LayerColorHighlights,LayerColorWhites);
        StartPagePicker.ItemsSource = Navigation.Items.OfType<TabItem>().Select(tab => tab.Header.ToString())
            .Append(PreviousPage).ToArray();
        void RevealSelection()
        {
            if (Navigation.SelectedItem is TabItem selected)
                Dispatcher.InvokeAsync(() =>
                {
                    if (selected.IsSelected && selected.IsVisible) selected.BringIntoView();
                }, System.Windows.Threading.DispatcherPriority.Loaded);
        }
        Navigation.SelectionChanged += (_,e) =>
        {
            if (e.OriginalSource == Navigation) RevealSelection();
            if (e.OriginalSource == Navigation && _hideCue.IsEnabled) HideFocusCue(null,EventArgs.Empty);
            if (e.OriginalSource == Navigation && ChainPage.IsSelected) LayerSummary();
            if (e.OriginalSource == Navigation && ExportPage.IsSelected) RefreshJobs();
        };
        Navigation.SizeChanged += (_, _) =>
        {
            double row = Math.Clamp(Math.Floor((Navigation.ActualHeight - 10) / Navigation.Items.Count) - 3, 31, 38);
            foreach (TabItem tab in Navigation.Items)
                if (tab.MinHeight != row) tab.MinHeight = row;
            RevealSelection();
        };
		FileAppLogger fileAppLogger = (FileAppLogger)(_logger = FileAppLogger.CreateDefault());
		_viewModel = new MainViewModel(new CompositeVideoDeviceEnumerator(new DirectShowVideoDeviceEnumerator(), new DesktopCaptureDeviceEnumerator()), new ExternalPreviewSession(fileAppLogger), new WasapiAudioDeviceEnumerator(), new WasapiAudioPassthroughSession(fileAppLogger), JsonSettingsStore.CreateDefault(), fileAppLogger);
		DataContext = _viewModel;
        Activated += async (_,_) =>
        {
            if (_loaded && DeviceSelector.IsVisible && !DeviceSelector.IsDropDownOpen &&
                _viewModel.Settings.CaptureSourceType is CaptureSourceType.Remote or CaptureSourceType.Window)
                await RescanWindowsAsync();
        };
        PreviewKeyDown += FinderShortcut;
        PreviewMouseWheel += (_,_) => { if (_hideCue.IsEnabled) HideFocusCue(null,EventArgs.Empty); };
        PreviewMouseDown += (_,_) => { if (_hideCue.IsEnabled) HideFocusCue(null,EventArgs.Empty); };
        SizeChanged += (_,_) =>
        {
            if (_hideCue.IsEnabled) HideFocusCue(null,EventArgs.Empty);
            FitInterface();
        };
        DpiChanged += (_,_) => Dispatcher.InvokeAsync(() =>
        {
            if (_loaded && !_closingAfterShutdown) Win11WindowStyler.FitMinimum(this);
            FitInterface();
        });
        RefreshRecording(null);
        Playlist.CollectionChanged += (_,_) => UpdateQueue();
        _viewModel.SavedConfigs.CollectionChanged += (_,_) =>
        {
            if (_loaded && !_closingAfterShutdown) SchedulePreviewSettingsPublish();
        };
        Navigation.SelectionChanged += (_, e) =>
        {
            if (e.OriginalSource != Navigation) return;
            UpdateQueue();
            UpdatePictureContext();
        };
        UpdateQueue();
        SetUpExport();
        _autoSaveTimer.Tick += async (_, _) =>
        {
            _autoSaveTimer.Stop();
            try { await _viewModel.SaveAsync(); FlushPreviewFile(); }
            catch (Exception ex) { _logger.Error("Autosaving settings failed.", ex); _viewModel.StatusText = "Settings could not be saved: " + ex.Message; }
        };
        _previewStateTimer.Tick += (_, _) => { _viewModel.RefreshPreviewState(); _viewModel.RefreshAudioStatus(); PollPreview(); };
        AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler(DeckMotionBehavior.SelectionChanged), true);
        AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler(DeckMotionBehavior.SwitchChanged), true);
        AddHandler(ToggleButton.UncheckedEvent, new RoutedEventHandler(DeckMotionBehavior.SwitchChanged), true);
        AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((s, e) =>
        {
            if (e.OriginalSource is ToggleButton toggle && toggle.GetBindingExpression(ToggleButton.IsCheckedProperty) != null)
                SettingsEdited(s, e);
        }), true);
        AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler((s, e) => { if (e.OriginalSource is ComboBox or ListBox) SettingsEdited(s, e); }), true);
        AddHandler(RangeBase.ValueChangedEvent, new RoutedPropertyChangedEventHandler<double>((s, e) =>
        {
            if (e.OriginalSource is Slider slider && slider != MediaPosition && slider.GetBindingExpression(Slider.ValueProperty) != null)
                SettingsEdited(s, e);
        }), true);
        AddHandler(LostFocusEvent, new RoutedEventHandler((s, e) => { if (e.OriginalSource is TextBox) SettingsEdited(s, e); }), true);
		fileAppLogger.MessageLogged += (object? _, AppLogEntryEventArgs args) =>
		{
			Dispatcher.BeginInvoke((Action)(() =>
			{
				_viewModel.AppendDiagnosticLine(args.Line);
			}), DispatcherPriority.Background);
		};
		_fullscreenChromeTimer = new DispatcherTimer
		{
			Interval = TimeSpan.FromSeconds(2.2)
		};
		_fullscreenChromeTimer.Tick += (object? _, EventArgs _) =>
		{
			HideFullscreenChrome();
		};
		_videoRestartTimer = new DispatcherTimer
		{
			Interval = TimeSpan.FromMilliseconds(350.0)
		};
		_videoRestartTimer.Tick += async (object? _, EventArgs _) =>
		{
            // Keep one pending start through the debounce and the driver's
            // format query. Don't open the previous format in the meantime.
            if (_formatLoadCts != null || _viewModel.IsLoadingFormats || _viewModel.IsRefreshingDevices) return;
			_videoRestartTimer.Stop();
            bool explicitOpen = _scheduledExplicitOpen;
            _scheduledExplicitOpen = false;
            if (_viewModel.SelectedVideoDevice == null) return;
            if (OutputInUse() || !explicitOpen && (_viewModel.PlayingMedia || _previewWasOpened && !_viewModel.IsVideoRunning && !_startingPreview)) return;
			await StartPreviewFromUiAsync();
		};
		_audioRestartTimer = new DispatcherTimer
		{
			Interval = TimeSpan.FromMilliseconds(300.0)
		};
		_audioRestartTimer.Tick += async (object? _, EventArgs _) =>
		{
			_audioRestartTimer.Stop();
			if (!_stoppingPreview && _viewModel.IsVideoRunning && !_viewModel.PlayingMedia) await StartAudioFromUiAsync();
		};
		_previewSettingsPublishTimer = new DispatcherTimer
		{
			Interval = TimeSpan.FromMilliseconds(32.0)
		};
		_previewSettingsPublishTimer.Tick += (object? _, EventArgs _) =>
		{
			_previewSettingsPublishTimer.Stop();
            PublishPreviewRenderSettings(live: true);
		};
		Loaded += MainWindow_Loaded;
	}

    private bool _openedInitialMedia;

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
	{
		await _viewModel.InitializeAsync();
        if (_closingAfterShutdown) return;
		ApplyWindowSettings();
        SelectStartPage();
		_loaded = true;
        if (_viewModel.Settings.CheckForUpdatesOnStartup) _ = Updates.CheckAsync();
        _previewStateTimer.Start();
		SubscribeComboDiagnostics(this);
		UpdatePreviewLayout();
		PublishPreviewRenderSettings();
        RefreshRecording(null);
        if (App.MediaRequested)
        {
            Navigation.SelectedItem = MediaPage;
            if (App.InitialMedia.Length > 0) AddMedia(App.InitialMedia);
            else MediaOpenFailed("File unavailable. Choose a supported local video, image or playlist.");
            _openedInitialMedia = Playlist.Count > 0;
            return;
        }
        if (_viewModel.Settings.RestoreQueueOnStartup)
        {
            await RestoreQueueAsync();
            return;
        }
		Dispatcher.InvokeAsync((Func<Task>)(async () =>
		{
			await Task.Delay(250);
            if (_closingAfterShutdown || _previewWasOpened || _startingPreview || _mediaOpening || _viewModel.PlayingMedia) return;
			if (!_mediaOpening && !_viewModel.PlayingMedia && (object)_viewModel.SelectedVideoDevice != null && _viewModel.Settings.OpenLastDeviceOnStartup)
			{
				SchedulePreviewRestart();
			}
			else
			{
                _viewModel.StatusText = _viewModel.SelectedVideoDevice == null ? "Select a capture device to open the preview." : "Device ready. Preview stopped.";
			}
		}), DispatcherPriority.Background);
	}

    private void Minimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

	private void Window_SourceInitialized(object sender, EventArgs e)
	{
		Win11WindowStyler.Apply(this, !App.UseLightTheme);
        if (System.Windows.PresentationSource.FromVisual(this) is System.Windows.Interop.HwndSource source)
        {
            _viewModel.SetSettingsWindow(source.Handle);
            source.AddHook(PreviewAction);
        }
	}

	private async void Window_Closing(object sender, CancelEventArgs e)
	{
		if (_runtimeMaintenance && !_closingAfterShutdown)
		{
			e.Cancel = true;
			return;
		}
		if (!_closingAfterShutdown)
		{
            if (!_loaded)
            {
                // No capture has been started yet. Never overwrite the saved
                // settings with temporary defaults while loading them.
                _closingAfterShutdown = true;
                return;
            }
			e.Cancel = true;
            if (_queueStop != null && MessageBox.Show(this, "Cancel the active export and close MirrorDeck?",
                "Export in progress", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            if (!ConfirmQueueExit()) return;
            _logger.Info("Settings window closing.");
			_closingAfterShutdown = true;
			IsEnabled = false;
			Cursor = Cursors.Wait;
			await ShutdownFromWindowAsync();
			Close();
		}
		else
		{
			CaptureWindowSettings();
		}
	}

	private async Task ShutdownFromWindowAsync()
	{
        Updates.Cancel();
        _queueStop?.Cancel();
        _inspection?.Cancel();
        if (_exportTask != null) await _exportTask;
        if (!_runtimeMaintenance)
        {
            RememberMedia();
            await StoreStartupAsync();
        }
		CaptureWindowSettings();
		_formatLoadCts?.Cancel();
		_videoRestartTimer.Stop();
		_audioRestartTimer.Stop();
		_previewSettingsPublishTimer.Stop();

        _autoSaveTimer.Stop();
        _previewStateTimer.Stop();
        PublishPreviewRenderSettings();
		await _viewModel.ShutdownAsync();
	}

	private void RefreshDevices_Click(object sender, RoutedEventArgs e)
	{
		RefreshDevicesFromUiAsync();
	}

    private bool _scanningWindows;
    private async Task RescanWindowsAsync()
    {
        if (_scanningWindows || _closingAfterShutdown || _runtimeMaintenance || OutputInUse()) return;
        _scanningWindows=true;
        try
        {
            var windows=await new DesktopCaptureDeviceEnumerator().GetVideoDevicesAsync();
            if (!_closingAfterShutdown && !_runtimeMaintenance && !OutputInUse() && !DeviceSelector.IsDropDownOpen)
                _viewModel.UpdateWindowChoices(windows);
        }
        catch (Exception ex) { _logger.Error("Window list refresh failed.",ex); }
        finally { _scanningWindows=false; }
    }

    private void ShowClient_Click(object sender,RoutedEventArgs e)
    {
        if (_viewModel.SelectedVideoDevice is { RemoteClient:not null } client && !DesktopCaptureDeviceEnumerator.ShowClient(client))
            _viewModel.StatusText="Switch to the client window or rescan available sources.";
    }

	private async void RescanDevices_Click(object sender, RoutedEventArgs e)
	{
        if (_viewModel.Settings.CaptureSourceType is CaptureSourceType.Remote or CaptureSourceType.Window)
        {
            await RescanWindowsAsync();
            return;
        }
		_formatLoadCts?.Cancel();
        _scheduledExplicitOpen = false;
		_videoRestartTimer.Stop();
		await _viewModel.RefreshDevicesAsync();
		await _viewModel.SaveAsync();
	}

	private void ClientLink_Click(object sender,RoutedEventArgs e)
    {
        string url=((Button)sender).Tag as string switch
        {
            "PC" => "https://moonlight-stream.org/",
            "PS" => "https://www.playstation.com/en-us/support/games/playstation-remote-play-on-pc-and-mac/",
            _ => "https://www.xbox.com/en-US/consoles/remote-play"
        };
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { _viewModel.StatusText = ex.Message; }
    }

    private async void SourceTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_loaded)
		{
			_logger.Info($"Capture source type changed: {_viewModel.Settings.CaptureSourceType}.");
            _viewModel.ApplyCaptureSourceType();
            if (!_viewModel.MonitorInput)
            {
                _audioRestartTimer.Stop();
                if (_viewModel.IsAudioRunning) await _viewModel.StopAudioAsync();
            }
            if (_viewModel.Settings.CaptureSourceType is CaptureSourceType.Remote or CaptureSourceType.Window)
            {
                _formatLoadCts?.Cancel();
                _scheduledExplicitOpen = false;
                _videoRestartTimer.Stop();
                await RescanWindowsAsync();
                await _viewModel.LoadFormatsForSelectionAsync();
                await _viewModel.SaveAsync();
            }
            else await LoadFormatsAndRestartPreviewAsync();
		}
	}

	private void VideoDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_loaded && !_viewModel.IsRefreshingDevices)
		{
			_logger.Info("Video device selection changed: " + (_viewModel.SelectedVideoDevice?.Name ?? "none"));
			LoadFormatsAndRestartPreviewAsync();
		}
	}

	private void VideoFormatCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_loaded && !_viewModel.IsLoadingFormats && !_viewModel.IsRefreshingDevices && (object)_viewModel.SelectedVideoFormat != null)
		{
            if (_viewModel.Settings.CaptureSourceType == CaptureSourceType.VideoDevices &&
                _viewModel.Settings.Output.HdrCaptureEnabled && !_viewModel.SelectedVideoFormat.IsP010)
            {
                _viewModel.Settings.Output.HdrCaptureEnabled = false;
                _viewModel.RestoreBeforeHdr();
                HdrSwitch.GetBindingExpression(CheckBox.IsCheckedProperty)?.UpdateTarget();
                _viewModel.StatusText = "HDR off: the selected format is not P010.";
            }
			_logger.Info("Video format selection changed: " + (_viewModel.SelectedVideoFormat?.DisplayName ?? "auto"));
			_viewModel.SaveAsync();
			UpdatePreviewLayout();
			SchedulePreviewRestart();
		}
	}

	private async void AutoFormat_Click(object sender, RoutedEventArgs e)
	{
		_viewModel.SelectAutoLowLatencyFormat();
		UpdatePreviewLayout();
		if (_viewModel.IsVideoRunning)
		{
			SchedulePreviewRestart();
		}
	}

    private void SwitchToCapture_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedVideoDevice != null && !OutputInUse()) SchedulePreviewRestart(true);
    }

    private async Task StartPreviewFromUiAsync()
	{
		if (_runtimeMaintenance || _closingAfterShutdown || _stoppingPreview || _mediaOpening) return;
        if (_startingPreview) { _pendingPreviewStart = true; return; }
		if (_loaded)
		{
            _startingPreview = true;
            try
            {
            do
            {
            _pendingPreviewStart = false;
            RememberMedia();
            _currentMedia = null;
            _lastStatus = null;
            if (!_viewModel.MonitorInput && _viewModel.IsAudioRunning) await _viewModel.StopAudioAsync();
			_logger.Info("Preview start requested for " + (_viewModel.SelectedVideoDevice?.Name ?? "no device") + ".");
			PublishPreviewRenderSettings();
			UpdatePreviewLayout();
			await _viewModel.StartVideoAsync(IntPtr.Zero, (int)Math.Round(GetPreviewWindowSize().Width), (int)Math.Round(GetPreviewWindowSize().Height));
            _previewWasOpened |= _viewModel.IsVideoRunning;
			if (_viewModel.IsVideoRunning && _viewModel.MonitorInput && (object)_viewModel.SelectedAudioInputDevice != null)
			{
				await StartAudioWithRetryAsync();
			}
            } while (_pendingPreviewStart && !_runtimeMaintenance && !_closingAfterShutdown);
            }
            finally { _startingPreview = false; }
		}
	}

    private void SettingsEdited(object sender, RoutedEventArgs e)
    {
        if (!_loaded || _runtimeMaintenance || _closingAfterShutdown) return;
        if (_pollingMedia || e.OriginalSource == MediaList || e.OriginalSource == MediaPosition) return;
        _autoSaveTimer.Stop();
        _autoSaveTimer.Start();
    }

    private async void TogglePreview_Click(object sender, RoutedEventArgs e)
    {
        if (_startingPreview || _mediaOpening || _stoppingPreview) return;
        if (_viewModel.IsVideoRunning)
        {
            _videoRestartTimer.Stop();
            _audioRestartTimer.Stop();
            _scheduledExplicitOpen = false;
            _previewWasOpened = true;
            _stoppingPreview = true;
            StartPreviewButton.IsEnabled = false;
            try
            {
                await _viewModel.StopVideoAsync();
                await _viewModel.StopAudioAsync();
            }
            finally
            {
                _stoppingPreview = false;
                StartPreviewButton.ClearValue(IsEnabledProperty);
            }
        }
        else if (MediaPage.IsSelected)
        {
            if (MediaList.SelectedItem is MediaEntry entry) await PlayMediaAsync(entry);
            else BrowseMedia_Click(sender, e);
        }
        else SchedulePreviewRestart(true);
    }

	private void LayoutSettingChanged(object sender, RoutedEventArgs e)
	{
		if (_loaded)
		{
			UpdatePreviewLayout();
			SchedulePreviewSettingsPublish();
		}
	}

	private void PreviewProcessingSettingChanged(object sender, RoutedEventArgs e)
	{
		if (_loaded)
		{
			_viewModel.SyncLatencyProcessingFlag();
			SchedulePreviewSettingsPublish();
		}
	}

	private void ImageEnhancementSettingChanged(object sender, RoutedEventArgs e)
	{
		if (_loaded)
		{
			_viewModel.SyncLatencyProcessingFlag();
			_viewModel.RefreshSettingsBindings();
			SchedulePreviewSettingsPublish();
		}
	}

    public sealed record SmoothingChoice(int Factor, string Name);
    public SmoothingChoice[] MotionChoices { get; } = [new(1,"Off"),new(2,"2x"),new(3,"3x"),new(4,"4x")];
    public sealed record RateChoice(int Rate, string Name);
    public RateChoice[] CaptureRates { get; } = [new(30,"30"),new(60,"60"),new(120,"120"),new(0,"Native")];

	private void PreviewProcessingComboChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_loaded)
		{
			SchedulePreviewSettingsPublish();
		}
	}

	private void PreviewProcessingSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		if (_loaded)
		{
			SchedulePreviewSettingsPublish();
		}
	}

	private void PreviewLatencyTextBox_LostFocus(object sender, RoutedEventArgs e)
	{
		if (_loaded)
		{
			_viewModel.SyncLatencyProcessingFlag();
			SchedulePreviewSettingsPublish();
		}
	}

	private void ApplyOutputResolution_Click(object sender, RoutedEventArgs e)
	{
		ApplyRequestedOutputResolution();
	}

    public sealed record TransferChoice(CardTransfer Value, string Name);
    public TransferChoice[] CardSignals { get; } = [
        new(CardTransfer.Pq, "HDR10 (PQ) / BT.2020"),
        new(CardTransfer.Hlg, "HLG / BT.2020"),
        new(CardTransfer.Bt709, "SDR / BT.709")
    ];

    private void HdrCaptureChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (!_viewModel.MatchCaptureSignal()) return;
        _viewModel.RestoreBeforeHdr();
        SchedulePreviewRestart();
    }
	private async void ApplyChanges_Click(object sender, RoutedEventArgs e)
	{
		await ApplyChangesFromUiAsync();
	}

	private void WindowSettingChanged(object sender, RoutedEventArgs e)
	{
		if (_loaded)
		{
			SchedulePreviewSettingsPublish();
		}
	}

	private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		if (_loaded)
		{
			SchedulePreviewSettingsPublish();
		}
	}

	private void AudioSettingChanged(object sender, RoutedEventArgs e)
	{
		if (_loaded)
		{
            SchedulePreviewSettingsPublish();
			_viewModel.UpdateAudioSettings();
			_viewModel.RefreshSettingsBindings();
			if (_viewModel.MonitorInput && !_viewModel.IsAudioRunning)
			{
				ScheduleAudioRestart();
			}
			else if (!_viewModel.MonitorInput)
			{
				StopAudioFromUiAsync();
			}
		}
	}

	private void AudioSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		if (_loaded)
		{
            SchedulePreviewSettingsPublish();
			_viewModel.UpdateAudioSettings();
		}
	}

	private void AudioComboChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_loaded)
		{
			_viewModel.UpdateAudioSettings();
			if (_viewModel.MonitorInput)
			{
				ScheduleAudioRestart();
			}
		}
	}

	private void AudioEndpointComboChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_loaded && !_viewModel.IsRefreshingDevices && _viewModel.MonitorInput)
		{
			_logger.Info($"Audio endpoint selection changed: {_viewModel.SelectedAudioInputDevice?.Name ?? "no input"} -> {_viewModel.SelectedAudioOutputDevice?.Name ?? "default output"}.");
			ScheduleAudioRestart();
		}
	}

	private void ToggleMute_Click(object sender, RoutedEventArgs e)
	{
		ToggleMute();
	}

	private void ToggleMute()
	{
        if (_viewModel.PlayingMedia)
        {
            _viewModel.Settings.Media.Muted = !_viewModel.Settings.Media.Muted;
            RefreshPictureSettings();
            return;
        }
        if (!_viewModel.MonitorInput || _viewModel.SelectedAudioInputDevice == null) return;
		_viewModel.Settings.Audio.Muted = !_viewModel.Settings.Audio.Muted;
        SchedulePreviewSettingsPublish();
		_viewModel.UpdateAudioSettings();
		_viewModel.RefreshSettingsBindings();
		if (!_viewModel.IsAudioRunning && (object)_viewModel.SelectedAudioInputDevice != null)
		{
			ScheduleAudioRestart();
		}
	}

	private void ToggleSettings_Click(object sender, RoutedEventArgs e)
	{
		UpdatePreviewLayout();
		SchedulePreviewSettingsPublish();
	}

	private void ToggleFullscreen_Click(object sender, RoutedEventArgs e)
	{
		ToggleFullscreen();
	}

	private void ToggleFullscreen()
	{
        _viewModel.SendPreviewCommand(PreviewCommand.Fullscreen);
	}

	private void Window_MouseMove(object sender, MouseEventArgs e)
	{
		if (_isFullscreen)
		{
			ShowFullscreenChromeTemporarily();
		}
	}

	private void ShowFullscreenChromeTemporarily()
	{
		if (_isFullscreen)
		{
			TopRow.Height = new GridLength(56.0);
			StatusRow.Height = new GridLength(30.0);
			TopBar.Visibility = Visibility.Visible;
			StatusBar.Visibility = Visibility.Visible;
			_fullscreenChromeTimer.Stop();
			_fullscreenChromeTimer.Start();
		}
	}

	private void HideFullscreenChrome()
	{
		if (_isFullscreen)
		{
			_fullscreenChromeTimer.Stop();
			TopRow.Height = new GridLength(0.0);
			StatusRow.Height = new GridLength(0.0);
			TopBar.Visibility = Visibility.Collapsed;
			StatusBar.Visibility = Visibility.Collapsed;
			UpdatePreviewLayout();
		}
	}

	private void PresetButton_Click(object sender, RoutedEventArgs e)
	{
		if ((sender as FrameworkElement)?.DataContext is PresetDefinition preset)
		{
			_viewModel.ApplyPreset(preset);
            _lookPath=null;
            KeepPreviousLook(null);
            _viewModel.UpdateAudioSettings();
			UpdatePreviewLayout();
			SchedulePreviewSettingsPublish();
		}
	}

	private async void SaveConfig_Click(object sender, RoutedEventArgs e)
	{
		CaptureWindowSettings();
		try
        {
            if (File.Exists(_viewModel.ConfigTarget) && MessageBox.Show(this,
                $"Replace the saved profile '{_viewModel.ConfigName}'?", "Save profile",
                MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No) != MessageBoxResult.Yes) return;
            await _viewModel.SaveCurrentConfigAsync();
            _lookPath = _viewModel.ConfigTarget;
        }
        catch (Exception ex) { ProfileError(ex); }
	}

	private async void RefreshConfigs_Click(object sender, RoutedEventArgs e)
	{
        try
        {
            await _viewModel.RefreshSavedConfigsAsync();
            _viewModel.StatusText = "Profiles refreshed";
        }
        catch (Exception ex) { ProfileError(ex); }
	}

	private async void LoadConfig_Click(object sender, RoutedEventArgs e)
	{
        if (OutputInUse()) return;
		if ((sender as FrameworkElement)?.DataContext is SavedConfigInfo config)
		{
			try { await _viewModel.LoadConfigAsync(config); }
            catch (Exception ex) { ProfileError(ex); return; }
            KeepPreviousLook(null);
            _lookPath = config.Path;
            App.UseAppearance(_viewModel.Settings.Appearance);
			ApplyWindowSettings();
			UpdatePreviewLayout();
			SchedulePreviewRestart();
			if (_viewModel.MonitorInput && (object)_viewModel.SelectedAudioInputDevice != null)
			{
				ScheduleAudioRestart();
			}
		}
	}

	private async void DeleteConfig_Click(object sender, RoutedEventArgs e)
	{
		if ((sender as FrameworkElement)?.DataContext is SavedConfigInfo config)
		{
			if (MessageBox.Show(this,$"Delete '{config.Name}'? The current picture will not change.",
                "Delete profile", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            try { await _viewModel.DeleteConfigAsync(config); }
            catch (Exception ex) { ProfileError(ex); }
		}
	}

	private async void SaveSettings_Click(object sender, RoutedEventArgs e)
	{
		CaptureWindowSettings();
		await _viewModel.SaveAsync();
		_viewModel.StatusText = "Settings saved";
	}

	private void BeginRuntimeOperation()
	{
		_runtimeMaintenance = true;
		IsEnabled = false;
		Cursor = Cursors.Wait;
		_formatLoadCts?.Cancel();
		_videoRestartTimer.Stop();
		_audioRestartTimer.Stop();
		_previewSettingsPublishTimer.Stop();
	}

	private void EndRuntimeOperation()
	{
		_viewModel.EndRuntimeMaintenance();
		_runtimeMaintenance = false;
		IsEnabled = true;
		Cursor = null;
	}

	private void Screenshot_Click(object sender, RoutedEventArgs e)
	{
		SaveScreenshot();
	}

	private async void Window_KeyDown(object sender, KeyEventArgs e)
	{
		if (!e.IsRepeat && !e.Handled && Keyboard.FocusedElement is not TextBoxBase && !_listening)
		{
			if (MatchesHotkey(e, _viewModel.Settings.Hotkeys.Fullscreen))
			{
				ToggleFullscreen();
				e.Handled = true;
			}
			else if (MatchesHotkey(e, _viewModel.Settings.Hotkeys.Mute))
			{
				ToggleMute();
				e.Handled = true;
			}
			else if (MatchesHotkey(e, _viewModel.Settings.Hotkeys.StatsOverlay))
			{
                _viewModel.Settings.CaptureOverlay.ShowFramerate = !_viewModel.Settings.CaptureOverlay.ShowFramerate;
                _viewModel.RefreshSettingsBindings();
                SchedulePreviewSettingsPublish();
				e.Handled = true;
			}
			else if (MatchesHotkey(e, _viewModel.Settings.Hotkeys.AlwaysOnTop))
			{
				_viewModel.Settings.PreviewWindow.AlwaysOnTop = !_viewModel.Settings.PreviewWindow.AlwaysOnTop;
                SchedulePreviewSettingsPublish();
				_viewModel.RefreshSettingsBindings();
				e.Handled = true;
			}
			else if (MatchesHotkey(e, _viewModel.Settings.Hotkeys.Screenshot))
			{
				SaveScreenshot();
				e.Handled = true;
			}
            else if (MatchesHotkey(e, _viewModel.Settings.Hotkeys.Compare))
            {
                CycleCompare();
                e.Handled = true;
            }
            else if (MatchesHotkey(e, _viewModel.Settings.Hotkeys.Freeze))
            {
                Freeze_Click(sender, e);
                e.Handled = true;
            }
            else if (MatchesHotkey(e, _viewModel.Settings.Hotkeys.Controls))
            {
                _viewModel.SendPreviewCommand(PreviewCommand.LockControls);
                e.Handled = true;
            }
            else if (MatchesHotkey(e, _viewModel.Settings.Hotkeys.QuickPicture) && _viewModel.IsVideoRunning && Keyboard.FocusedElement is not (Slider or ListBoxItem or ComboBox))
            {
                _viewModel.SendPreviewCommand(PreviewCommand.QuickPicture);
                e.Handled = true;
            }
            else if (MatchesHotkey(e, _viewModel.Settings.Hotkeys.ToggleEffects) ||
                MatchesHotkey(e, _viewModel.Settings.Hotkeys.ToggleChain))
            {
                ToggleProcessing(MatchesHotkey(e, _viewModel.Settings.Hotkeys.ToggleChain));
                e.Handled = true;
            }
            else if (MatchesHotkey(e, _viewModel.Settings.Hotkeys.PreviousLook) ||
                MatchesHotkey(e, _viewModel.Settings.Hotkeys.NextLook))
            {
                CycleLook(MatchesHotkey(e, _viewModel.Settings.Hotkeys.PreviousLook) ? -1 : 1);
                e.Handled = true;
            }
            else if (MatchesHotkey(e, _viewModel.Settings.Hotkeys.Record))
            {
                if (!e.IsRepeat) RecordingAction("Record");
                e.Handled = true;
            }
            else if (MatchesHotkey(e, _viewModel.Settings.Hotkeys.Replay))
            {
                if (!e.IsRepeat) RecordingAction("Save");
                e.Handled = true;
            }
			else if (MatchesHotkey(e, _viewModel.Settings.Hotkeys.RelaunchPreview))
			{
                await RefreshDevicesFromUiAsync();
				e.Handled = true;
			}
		}
	}

	private async Task RefreshDevicesFromUiAsync()
	{
        if (_stoppingPreview || _startingPreview || _mediaOpening || _closingAfterShutdown || OutputInUse()) return;
        if (_viewModel.PlayingMedia && _currentMedia != null)
        {
            await PlayMediaAsync(_currentMedia, _lastStatus?.Position);
            return;
        }
        if (!_viewModel.IsVideoRunning && MediaPage.IsSelected)
        {
            if (MediaList.SelectedItem is MediaEntry media) await PlayMediaAsync(media);
            else _viewModel.StatusText = "Select a media file to play.";
            return;
        }
		_logger.Info("Preview relaunch requested.");
		await _viewModel.SaveAsync();
		if ((object)_viewModel.SelectedVideoDevice == null)
		{
			await _viewModel.RefreshDevicesAsync();
		}
		UpdatePreviewLayout();
		SchedulePreviewRestart(true);
	}

	private static bool MatchesHotkey(KeyEventArgs e, string? hotkey)
	{
		if (string.IsNullOrWhiteSpace(hotkey))
		{
			return false;
		}
		string[] array = hotkey.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		if (array.Length == 0)
		{
			return false;
		}
		ModifierKeys modifierKeys = ModifierKeys.None;
		for (int i = 0; i < array.Length - 1; i++)
		{
			ModifierKeys modifierKeys2 = modifierKeys;
			ModifierKeys modifierKeys3;
			switch (array[i].ToUpperInvariant())
			{
			case "CTRL":
			case "CONTROL":
				modifierKeys3 = ModifierKeys.Control;
				break;
			case "ALT":
				modifierKeys3 = ModifierKeys.Alt;
				break;
			case "SHIFT":
				modifierKeys3 = ModifierKeys.Shift;
				break;
			case "WIN":
			case "WINDOWS":
				modifierKeys3 = ModifierKeys.Windows;
				break;
			default:
				modifierKeys3 = ModifierKeys.None;
				break;
			}
			modifierKeys = modifierKeys2 | modifierKeys3;
		}
		if (!Enum.TryParse<Key>(array[^1], ignoreCase: true, out var result))
		{
			return false;
		}
		if (((e.Key == Key.System) ? e.SystemKey : e.Key) == result)
		{
			return (Keyboard.Modifiers & (ModifierKeys.Alt | ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Windows)) == modifierKeys;
		}
		return false;
	}

	private async Task StartAudioFromUiAsync()
	{
		_logger.Info($"Audio start requested: {_viewModel.SelectedAudioInputDevice?.Name ?? "no input"} -> {_viewModel.SelectedAudioOutputDevice?.Name ?? "default output"}.");
		await _viewModel.StartAudioAsync();
	}

	private async Task StartAudioWithRetryAsync()
	{
		await StartAudioFromUiAsync();
		if (!_viewModel.IsAudioRunning)
		{
			await Task.Delay(650);
			if (_loaded && !_closingAfterShutdown && !_stoppingPreview && _viewModel.IsVideoRunning &&
                _viewModel.MonitorInput && (object)_viewModel.SelectedAudioInputDevice != null && !_viewModel.IsAudioRunning)
			{
				_logger.Info("Audio did not report running after preview launch; retrying once.");
				await StartAudioFromUiAsync();
			}
		}
	}

	private async Task StopAudioFromUiAsync()
	{
		_logger.Info("Audio stop requested.");
		await _viewModel.StopAudioAsync();
	}

	private async Task LoadFormatsAndRestartPreviewAsync()
	{
		_formatLoadCts?.Cancel();
		CancellationTokenSource cts = (_formatLoadCts = new CancellationTokenSource());
		try
		{
			await Task.Delay(200, cts.Token);
			await _viewModel.LoadFormatsForSelectionAsync(cts.Token);
			if (!cts.IsCancellationRequested)
			{
				await _viewModel.SaveAsync();
				UpdatePreviewLayout();
				SchedulePreviewRestart();
			}
		}
		catch (OperationCanceledException)
		{
			_logger.Info("Format load canceled because a newer selection arrived.");
		}
        finally
        {
            if (ReferenceEquals(_formatLoadCts, cts)) _formatLoadCts = null;
            cts.Dispose();
        }
	}

	private async Task ApplyChangesFromUiAsync()
	{
		if (!_loaded)
		{
			return;
		}
		if ((object)_viewModel.SelectedVideoDevice == null)
		{
			_viewModel.StatusText = "Select a video device before applying changes.";
			return;
		}
		_logger.Info("Apply Changes requested for " + _viewModel.SelectedVideoDevice.Name + ".");
		_videoRestartTimer.Stop();
		_audioRestartTimer.Stop();
		_previewSettingsPublishTimer.Stop();
		CaptureWindowSettings();
		UpdatePreviewLayout();
		PublishPreviewRenderSettings();
		await _viewModel.SaveAsync();
		if (_viewModel.IsAudioRunning)
		{
			await _viewModel.StopAudioAsync();
		}
		await _viewModel.StopVideoAsync();
		await StartPreviewFromUiAsync();
		if (_viewModel.IsVideoRunning)
		{
			_viewModel.StatusText = "Changes applied to " + _viewModel.SelectedVideoDevice.Name;
		}
	}

	private void SchedulePreviewRestart(bool explicitOpen = false)
	{
		if (_runtimeMaintenance || _mediaOpening) return;
        SchedulePreviewSettingsPublish();
        if (!explicitOpen && _viewModel.PlayingMedia) return;
        if (!explicitOpen && _previewWasOpened && !_viewModel.IsVideoRunning && !_startingPreview) return;
		if ((object)_viewModel.SelectedVideoDevice == null)
		{
			_logger.Info("Preview restart skipped: no selected video device.");
			return;
		}
		_logger.Info("Preview restart scheduled.");
        _scheduledExplicitOpen |= explicitOpen;
		_videoRestartTimer.Stop();
		_videoRestartTimer.Start();
	}

	private void SchedulePreviewSettingsPublish()
	{
        // Throttle, not debounce: dragging a slider must update the live image.
        if (!_previewSettingsPublishTimer.IsEnabled) _previewSettingsPublishTimer.Start();
        SettingsEdited(this, new RoutedEventArgs());
	}

	private void PublishPreviewRenderSettings(bool live = false)
	{
		try
		{
			_viewModel.SyncLatencyProcessingFlag();
			PreviewRenderSettings value = PreviewRenderSettings.From(_viewModel.Settings);
            value.HasLooks = _viewModel.SavedConfigs.Count > 0;
            UpdatePictureContext();
            value.LookName = _viewModel.SavedConfigs.FirstOrDefault(p => p.Path == _lookPath)?.Name;
            var size = GetPreviewWindowSize();
            value.WindowWidth = (int)Math.Clamp(size.Width, 320, 16384);
            value.WindowHeight = (int)Math.Clamp(size.Height, 240, 16384);
            byte[] update = JsonSerializer.SerializeToUtf8Bytes(value,PreviewJson);
            if (live && update.AsSpan().SequenceEqual(_lastPreviewUpdate)) return;
            _pendingPreviewSave = _lastPreviewUpdate = update;
            bool delivered = _viewModel.PublishRenderSettings(update);
            if (!live || !delivered && _viewModel.IsVideoRunning) FlushPreviewFile();
		}
		catch (Exception exception)
		{
			_logger.Error("Publishing live preview render settings failed.", exception);
		}
	}

    private void FlushPreviewFile()
    {
        if (_pendingPreviewSave is not { } bytes) return;
        string path = ExternalPreviewSession.RenderSettingsPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string stage = $"{path}.{Environment.ProcessId}.tmp";
        try
        {
            File.WriteAllBytes(stage,bytes);
            File.Move(stage,path,overwrite:true);
            _pendingPreviewSave = null;
        }
        finally { if (File.Exists(stage)) File.Delete(stage); }
    }

	private void ScheduleAudioRestart()
	{
        if (_mediaOpening || _viewModel.PlayingMedia) return;
		if (_runtimeMaintenance) return;
		if ((object)_viewModel.SelectedAudioInputDevice == null)
		{
			_logger.Info("Audio restart skipped: no selected audio input device.");
			return;
		}
		if (!_viewModel.MonitorInput) return;
		_logger.Info("Audio restart scheduled.");
		_audioRestartTimer.Stop();
		_audioRestartTimer.Start();
	}

	private void OpenLog_Click(object sender, RoutedEventArgs e)
	{
		try
		{
			Process.Start(new ProcessStartInfo
			{
				FileName = _viewModel.LogPath,
				UseShellExecute = true
			});
		}
		catch (Exception exception)
		{
			_logger.Error("Opening log file failed.", exception);
		}
	}

	private void UpdatePreviewLayout()
	{
		DisplaySize previewWindowSize = GetPreviewWindowSize();
		_viewModel.ResizeVideo((int)Math.Round(previewWindowSize.Width), (int)Math.Round(previewWindowSize.Height));
	}

	private DisplaySize GetPreviewWindowSize()
	{
		VideoFormatInfo currentInputFormat = _viewModel.GetCurrentInputFormat();
		DisplaySize displaySize = ViewportCalculator.ResolveOutputSize(((object)currentInputFormat == null) ? new DisplaySize(1920.0, 1080.0) : new DisplaySize(currentInputFormat.Width, currentInputFormat.Height), _viewModel.Settings.Output);
		return new DisplaySize(double.IsFinite(displaySize.Width) ? Math.Clamp(displaySize.Width, 320, 7680) : 1280,
            double.IsFinite(displaySize.Height) ? Math.Clamp(displaySize.Height, 240, 4320) : 720);
	}

	private void ApplyWindowSettings()
	{
        App.UseAppearance(_viewModel.Settings.Appearance);
		if (!double.IsNaN(_viewModel.Settings.Window.Width) && _viewModel.Settings.Window.Width > 0.0)
		{
			Width = _viewModel.Settings.Window.Width;
		}
		if (!double.IsNaN(_viewModel.Settings.Window.Height) && _viewModel.Settings.Window.Height > 0.0)
		{
			Height = _viewModel.Settings.Window.Height;
		}
		double? left = _viewModel.Settings.Window.Left;
		if (left.HasValue)
		{
			double valueOrDefault = left.GetValueOrDefault();
			Left = valueOrDefault;
		}
		left = _viewModel.Settings.Window.Top;
		if (left.HasValue)
		{
			double valueOrDefault2 = left.GetValueOrDefault();
			Top = valueOrDefault2;
		}
		Topmost = _viewModel.Settings.Window.AlwaysOnTop;
		Opacity = Math.Clamp(_viewModel.Settings.Window.Opacity, 0.35, 1.0);
		WindowStyle = ((!_viewModel.Settings.Window.Borderless) ? WindowStyle.SingleBorderWindow : WindowStyle.None);
        Win11WindowStyler.RestoreToWorkArea(this);
        FitInterface();
	}

	private void ApplyRequestedOutputResolution()
	{
		if (!_isFullscreen)
		{
			VideoFormatInfo currentInputFormat = _viewModel.GetCurrentInputFormat();
			DisplaySize displaySize = ViewportCalculator.ResolveOutputSize(((object)currentInputFormat == null) ? new DisplaySize(1920.0, 1080.0) : new DisplaySize(currentInputFormat.Width, currentInputFormat.Height), _viewModel.Settings.Output);
			UpdatePreviewLayout();
			SchedulePreviewSettingsPublish();
			_viewModel.StatusText = $"Preview window size applied for {displaySize.Width:0}x{displaySize.Height:0}";
		}
	}

	private void CaptureWindowSettings()
	{
		if (_isFullscreen)
		{
			_viewModel.Settings.Window.Left = _previousBounds.Left;
			_viewModel.Settings.Window.Top = _previousBounds.Top;
			_viewModel.Settings.Window.Width = _previousBounds.Width;
			_viewModel.Settings.Window.Height = _previousBounds.Height;
		}
		else
		{
			Rect rect = ((WindowState == WindowState.Normal) ? new Rect(Left, Top, Width, Height) : RestoreBounds);
			_viewModel.Settings.Window.Left = rect.Left;
			_viewModel.Settings.Window.Top = rect.Top;
			_viewModel.Settings.Window.Width = rect.Width;
			_viewModel.Settings.Window.Height = rect.Height;
		}
		_viewModel.Settings.Window.AlwaysOnTop = Topmost && !_isFullscreen;
		_viewModel.Settings.Window.Opacity = Opacity;
		_viewModel.Settings.Window.Borderless = WindowStyle == WindowStyle.None && !_isFullscreen;
		_viewModel.Settings.Window.SettingsPanelOpen = true;
	}

	private void SubscribeComboDiagnostics(DependencyObject root)
	{
		if (!_comboDiagnosticsSubscribed)
		{
			_comboDiagnosticsSubscribed = true;
			SubscribeComboDiagnosticsRecursive(root);
		}
	}

	private void SubscribeComboDiagnosticsRecursive(DependencyObject parent)
	{
		int childrenCount = VisualTreeHelper.GetChildrenCount(parent);
		for (int i = 0; i < childrenCount; i++)
		{
			DependencyObject child = VisualTreeHelper.GetChild(parent, i);
			if (child is ComboBox comboBox)
			{
				comboBox.DropDownOpened += ComboBox_DropDownOpened;
				comboBox.DropDownClosed += ComboBox_DropDownClosed;
			}
			SubscribeComboDiagnosticsRecursive(child);
		}
	}

	private void ComboBox_DropDownOpened(object? sender, EventArgs e)
	{
		if (sender is ComboBox combo)
		{
			_logger.Info("Dropdown opened: " + DescribeCombo(combo) + ".");
		}
	}

	private void ComboBox_DropDownClosed(object? sender, EventArgs e)
	{
		if (sender is ComboBox combo)
		{
			_logger.Info("Dropdown closed: " + DescribeCombo(combo) + ".");
		}
	}

	private static string DescribeCombo(ComboBox combo)
	{
		if (!string.IsNullOrWhiteSpace(combo.Name))
		{
			return combo.Name;
		}
		return combo.ToolTip?.ToString() ?? combo.SelectedItem?.ToString() ?? "unnamed combo";
	}

	private void SaveScreenshot()
	{
        _viewModel.SendPreviewCommand(PreviewCommand.Screenshot);
	}
}
