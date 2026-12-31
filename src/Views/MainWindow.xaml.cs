using Microsoft.Win32;
using CefSharp;
using CefSharp.OffScreen;
using System.IO;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Text.Json;
using System.Reflection;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PlayableRecorder;

public partial class MainWindow : Window
{
    private readonly DropboxLinkService _dropboxLinkService = new();
    private readonly Dictionary<HtmlChecklistItem, CancellationTokenSource> _dropboxLinkSyncs = [];
    private const string OpenReleasePageAction = "open-release-page";
    private const uint MapVirtualKeyToScanCode = 0;
    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct NativeMonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref NativeMonitorInfo info);

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW", ExactSpelling = true)]
    private static extern uint MapVirtualKey(uint virtualKey, uint mapType);

    private string? _sourcePath;
    private IReadOnlyList<RedirectLink> _redirectLinks = [];
    private Mp4Recorder? _recorder;
    private AudioOutputRouter? _audioOutputRouter;
    private AudioOutputDevice? _selectedAudioOutput;
    private string? _audioOutputRouterError;
    private readonly DispatcherTimer _audioOutputRefreshTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _automaticUpdateCheckTimer = new() { Interval = TimeSpan.FromMinutes(30) };
    private readonly DispatcherTimer _timestampCopyFeedbackTimer = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private Button? _timestampCopyFeedbackButton;
    private object? _timestampCopyFeedbackOriginalContent;
    private bool _loadingAudioOutputs;
    private bool _previewPointerCaptured;
    private bool _autoScrollEnabled;
    private MouseButtonType _previewCapturedButton;
    private CefHtmlSurface? _surface;
    private WriteableBitmap _previewBitmap = null!;
    private DispatcherTimer? _previewTimer;
    private DispatcherTimer? _toastTimer;
    private DispatcherTimer? _previewCtaBannerTimer;
    private readonly DispatcherTimer _recordingTimer;
    private int _previewCtaBannerGeneration;
    private int _redirectScanGeneration;
    private bool _cefStarted;
    private DateTime _recordingStartedAt;
    private int _recordingFps;
    private string? _recordingGameName;
    private readonly ObservableCollection<HtmlChecklistItem> _checklist = [];
    private HtmlChecklistItem? _recordingChecklistItem;
    private bool _loadingChecklistItem;
    private bool _previewUsesTouchInput;
    private bool _previewCapturedAsTouch;
    private bool _isApplyingSession;
    private bool _hasUnsavedSessionChanges;
    private bool _checkingForUpdates;
    private bool _useAbsoluteHtmlHandler;
    private bool _skipCloseConfirmation;
    private bool _browserShutdown;
    private string? _trimVideoPath;
    private double _trimVideoDuration;
    private double _trimStart;
    private double _trimEnd;
    private CancellationTokenSource? _updateDownloadCancellation;
    private TaskCompletionSource<bool>? _toastActionCompletion;
    private string? _sessionFilePath;
    private static readonly JsonSerializerOptions SessionJsonOptions = new() { WriteIndented = true };
    private static string RecoverySessionPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PlayableRecorder", "session-recovery.json");
    private static string AudioOutputPreferencePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PlayableRecorder", "audio-output-device.txt");
    private bool _hasRecoverySnapshot;
    private static string TutorialSeenPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PlayableRecorder", "tutorial-seen.flag");
    private static string DropboxWelcomeDismissedPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PlayableRecorder", "dropbox-welcome-dismissed.flag");

    public MainWindow()
    {
        InitializeComponent();
        _previewBitmap = new WriteableBitmap(CefHtmlSurface.DefaultPreviewWidth,
            CefHtmlSurface.DefaultPreviewHeight, 96, 96, PixelFormats.Bgra32, null);
        UpdateDropboxMenuItem();
        SourceInitialized += MainWindow_SourceInitialized;
        _timestampCopyFeedbackTimer.Tick += (_, _) => RestoreTimestampCopyFeedback();
        _automaticUpdateCheckTimer.Tick += async (_, _) => await CheckForUpdatesAsync(manual: false);
        _audioOutputRefreshTimer.Tick += (_, _) =>
        {
            try { _audioOutputRouter?.RefreshProcessRoutes(); }
            catch (Exception ex)
            {
                _audioOutputRefreshTimer.Stop();
                _audioOutputRouterError = ex.ToString();
                AudioOutputBox.ToolTip = $"Audio devices were scanned, but Windows could not apply app routing: {ex.Message}";
                ShowCopyableErrorToast($"Could not update the audio output route. {ex.Message}", ex.ToString());
            }
        };
        _useAbsoluteHtmlHandler = GetUseAbsoluteHtmlHandler();
        UpdateHtmlLoadingModeMenu();
        _recordingTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _recordingTimer.Tick += (_, _) => UpdateRecordingTimer();
        var iconPath = Path.Combine(AppContext.BaseDirectory, "icon.png");
        if (File.Exists(iconPath))
        {
            var appIcon = new BitmapImage(new Uri(iconPath, UriKind.Absolute));
            Icon = appIcon;
            AppIconImage.Source = appIcon;
        }
        var appVersion = typeof(Program).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?.Split('+', 2)[0];
        VersionLabel.Text = $"00784 JJGC - v{appVersion ?? "0.0.0"}";
        RecordingDatePicker.SelectedDate = DateTime.Today;
        GameNameBox.TextChanged += GameName_Changed;
        IterationBox.TextChanged += SessionMetadata_Changed;
        RecordingDatePicker.SelectedDateChanged += SessionMetadata_Changed;
        FrameRateBox.SelectionChanged += SessionMetadata_Changed;
        var checklistView = new ListCollectionView(_checklist)
        {
            Culture = System.Globalization.CultureInfo.CurrentCulture
        };
        checklistView.CustomSort = Comparer<HtmlChecklistItem>.Create((left, right) =>
            checklistView.Culture.CompareInfo.Compare(
                left.DisplayName,
                right.DisplayName,
                System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.NumericOrdering));
        ChecklistList.ItemsSource = checklistView;
        StateChanged += Window_StateChanged;
        Window_StateChanged(this, EventArgs.Empty);
        Closing += MainWindow_Closing;
        Loaded += async (_, _) =>
        {
            if (!File.Exists(TutorialSeenPath))
            {
                ShowTutorial();
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(TutorialSeenPath)!);
                    File.WriteAllText(TutorialSeenPath, DateTimeOffset.UtcNow.ToString("O"));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            SetBusy("Starting browser and checking audio devices...");
            await Dispatcher.Yield(DispatcherPriority.Render);
            var audioInitialization = InitializeAudioOutputsAsync();
            var surfaceInitialization = InitializeSurfaceAsync(showBusy: false);
            await Task.WhenAll(audioInitialization, surfaceInitialization);
            var initialized = await surfaceInitialization;
            SetBusy(null);
            var updatedVersion = initialized
                ? UpdateService.ConfirmUpdatedStartup(Environment.GetCommandLineArgs())
                : null;
            if (updatedVersion is not null)
                ShowToast($"Playable Showcase updated to v{updatedVersion}.");

            var updateError = UpdateService.ConsumeUpdateError();
            if (updateError is not null)
                ShowUpdateFailureToast($"The update failed and the previous version was restored. {updateError}");

            if (!_dropboxLinkService.IsConnected && !File.Exists(DropboxWelcomeDismissedPath))
            {
                var welcome = new DropboxWelcomeWindow { Owner = this };
                welcome.ShowDialog();
                if (welcome.DontShowAgain)
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(DropboxWelcomeDismissedPath)!);
                        File.WriteAllText(DropboxWelcomeDismissedPath, DateTimeOffset.UtcNow.ToString("O"));
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }

                if (welcome.ConnectRequested) await ConnectDropboxAsync();
            }

            _automaticUpdateCheckTimer.Start();
            if (updateError is null) _ = CheckForUpdatesAsync(manual: false);
        };
        Closed += (_, _) =>
        {
            _audioOutputRefreshTimer.Stop();
            _automaticUpdateCheckTimer.Stop();
            _audioOutputRouter?.Dispose();
            _recordingTimer.Stop();
            _toastTimer?.Stop();
            ShutdownBrowser();
        };
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        if (PresentationSource.FromVisual(this) is HwndSource source)
            source.AddHook(MainWindow_WindowMessageHook);
    }

    private static IntPtr MainWindow_WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmGetMinMaxInfo) return IntPtr.Zero;
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero) return IntPtr.Zero;
        var monitorInfo = new NativeMonitorInfo { Size = Marshal.SizeOf<NativeMonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo)) return IntPtr.Zero;

        var minMax = Marshal.PtrToStructure<NativeMinMaxInfo>(lParam);
        minMax.MaxPosition = new NativePoint
        {
            X = monitorInfo.Work.Left - monitorInfo.Monitor.Left,
            Y = monitorInfo.Work.Top - monitorInfo.Monitor.Top
        };
        minMax.MaxSize = new NativePoint
        {
            X = monitorInfo.Work.Right - monitorInfo.Work.Left,
            Y = monitorInfo.Work.Bottom - monitorInfo.Work.Top
        };
        Marshal.StructureToPtr(minMax, lParam, fDeleteOld: false);
        handled = true;
        return IntPtr.Zero;
    }

    private async Task<bool> InitializeSurfaceAsync(bool showBusy = true)
    {
        if (showBusy) SetBusy("Starting browser engine...");
        try
        {
            var cachePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PlayableRecorder", "CefCache");
            Directory.CreateDirectory(cachePath);
            var cefLogPath = Path.Combine(Path.GetDirectoryName(cachePath)!, "cef.log");
            CefSettings cefSettings;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    cefSettings = new CefSettings
                    {
                        CachePath = cachePath,
                        Locale = "en-US",
                        LogFile = cefLogPath,
                        LogSeverity = CefSharp.LogSeverity.Warning
                    };
                    break;
                }
                catch (FileLoadException ex) when (attempt < 10 && ex.Message.Contains("0x80070020", StringComparison.OrdinalIgnoreCase))
                {
                    FooterLabel.Text = "Waiting for Chromium files to become available...";
                    await Task.Delay(TimeSpan.FromSeconds(1));
                }
            }
#if CEF_SINGLE_FILE
            cefSettings.BrowserSubprocessPath = Environment.ProcessPath
                ?? throw new InvalidOperationException("Unable to locate the single-file application executable.");
#endif
            // Playables commonly start their looping BGM during page initialization,
            // before the first user interaction. Without this Chromium blocks that
            // autoplay while later interaction-triggered SFX still work.
            cefSettings.CefCommandLineArgs["autoplay-policy"] = "no-user-gesture-required";
            // Mobile browsers hide scrollbar chrome; CEF's desktop default makes
            // 100vw/100vh playables show artificial scrollbars in the phone preview.
            cefSettings.CefCommandLineArgs["hide-scrollbars"] = "1";
            // Let touch-driven playables register their touch handlers even when
            // the host machine does not have a physical touchscreen.
            cefSettings.CefCommandLineArgs["touch-events"] = "enabled";
            cefSettings.EnableAudio();
#if CEF_SINGLE_FILE
            if (!Cef.Initialize(cefSettings, performDependencyCheck: false))
#else
            if (!Cef.Initialize(cefSettings))
#endif
                throw new InvalidOperationException("The Chromium runtime could not be initialized.");
            _cefStarted = true;

            _surface = new CefHtmlSurface();
            RotatePreviewButton.IsEnabled = true;
            _surface.FramePainted += Surface_FramePainted;
            _surface.NavigationBlocked += ShowBlockedToast;
            BrowserPreview.Source = _previewBitmap;
            _previewTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(1000d / 30), DispatcherPriority.Render,
                (_, _) => _surface?.CopyLatestFrameTo(_previewBitmap), Dispatcher);

            await _surface.InitializeAsync();
            await _surface.LoadHtmlAsync(DemoHtml);
            var initialHtml = UpdateService.FindHtmlArgument(Environment.GetCommandLineArgs().Skip(1).ToArray());
            if (initialHtml is not null)
            {
                var item = new HtmlChecklistItem(Path.GetFullPath(initialHtml));
                _checklist.Add(item);
                UpdateChecklistProgress();
                _loadingChecklistItem = true;
                ChecklistList.SelectedItem = item;
                _loadingChecklistItem = false;
                UpdateTaskStartAvailability();
                await LoadChecklistItemAsync(item);
                FooterLabel.Text = "Ready";
            }
            else if (File.Exists(RecoverySessionPath))
            {
                await TryLoadRecoverySessionAsync();
            }
            else
            {
                AutoSaveSessionIfAvailable();
                FooterLabel.Text = "Ready";
            }
            if (showBusy) SetBusy(null);
            return true;
        }
        catch (Exception ex)
        {
            LogApplicationException("Chromium initialization", ex);
            if (showBusy) SetBusy(null);
            FooterLabel.Text = ex.Message;
            ShowErrorDialog(ex, "Unable to initialize Chromium");
            return false;
        }
    }

    private void Surface_FramePainted(SharedVideoFrame frame)
    {
        _recorder?.SubmitFrame(frame.AddReference());
    }

    private void AutoScroll_Click(object sender, RoutedEventArgs e)
    {
        if (_trimVideoPath is not null)
        {
            var showTrim = VideoTrimPanel.Visibility != Visibility.Visible;
            VideoTrimPanel.Visibility = showTrim ? Visibility.Visible : Visibility.Collapsed;
            AutoScrollButton.Content = showTrim ? "Hide trim" : "Trim Video";
            return;
        }
        _autoScrollEnabled = !_autoScrollEnabled;
        AutoScrollButton.Content = _autoScrollEnabled ? "Stop scrolling" : "Auto scroll";
        AutoScrollButton.Foreground = _autoScrollEnabled
            ? (Brush)FindResource("AccentBrush")
            : new SolidColorBrush(Color.FromRgb(242, 243, 247));
        _surface?.SetAutoScroll(_autoScrollEnabled, 70);
    }

    private async void RotatePreview_Click(object sender, RoutedEventArgs e)
    {
        if (_surface is null || _recorder is not null) return;
        var landscape = !_surface.IsLandscape;
        if (landscape && MessageBox.Show(this,
                "Use landscape only for HTMLs designed for landscape or that require it. Other playables may be cropped or laid out incorrectly. Switch to landscape?",
                "Switch to landscape", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        RotatePreviewButton.IsEnabled = false;
        _previewTimer?.Stop();
        ResetAutoScroll();
        try
        {
            await _surface.SetLandscapeAsync(landscape);
            _previewBitmap = new WriteableBitmap(_surface.PreviewWidth, _surface.PreviewHeight,
                96, 96, PixelFormats.Bgra32, null);
            BrowserPreview.Source = _previewBitmap;
            PreviewFrame.Width = landscape ? 680 : 382;
            PreviewFrame.Height = landscape ? 382 : 680;
            RotatePreviewButton.Content = landscape ? "Rotate to portrait" : "Rotate to landscape";
            FooterLabel.Text = landscape ? "Preview orientation · landscape" : "Preview orientation · portrait";
        }
        catch (Exception ex)
        {
            ShowErrorDialog(ex, "Unable to rotate the preview");
        }
        finally
        {
            _previewTimer?.Start();
            RotatePreviewButton.IsEnabled = _surface is not null && _recorder is null;
        }
    }

    private void ResetAutoScroll()
    {
        _autoScrollEnabled = false;
        AutoScrollButton.Content = _trimVideoPath is null ? "Auto scroll" : "Trim Video";
        AutoScrollButton.Foreground = new SolidColorBrush(Color.FromRgb(242, 243, 247));
        _surface?.SetAutoScroll(false, 70);
    }

    private void SetBusy(string? message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => SetBusy(message));
            return;
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
            BusyProgressBar.Visibility = Visibility.Collapsed;
            return;
        }

        BusyText.Text = message;
        BusyProgressBar.Visibility = Visibility.Collapsed;
        BusyOverlay.Visibility = Visibility.Visible;
    }

    private void SetBusyProgress(double? progress)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => SetBusyProgress(progress));
            return;
        }

        BusyProgressBar.Visibility = Visibility.Visible;
        BusyProgressBar.IsIndeterminate = progress is null;
        if (progress is double value) BusyProgressBar.Value = Math.Clamp(value * 100, 0, 100);
    }

    private void ShutdownBrowser()
    {
        if (_browserShutdown) return;
        _browserShutdown = true;
        _previewTimer?.Stop();
        try { _surface?.Dispose(); }
        catch { }
        _surface = null;
        if (_cefStarted)
        {
            try { Cef.Shutdown(); }
            catch { }
            _cefStarted = false;
        }
    }

    private static void LogApplicationException(string context, Exception exception)
    {
        try
        {
            var logDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PlayableRecorder");
            Directory.CreateDirectory(logDirectory);
            File.AppendAllText(
                Path.Combine(logDirectory, "app-errors.log"),
                $"{DateTimeOffset.Now:O} [{context}] {exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Error logging must not prevent the application from showing the original failure.
        }
    }

    private void ShowBlockedToast(string _, string url)
    {
        Dispatcher.BeginInvoke(() => ShowPreviewCtaBanner(url));
    }

    private void ShowPreviewCtaBanner(string url)
    {
        _previewCtaBannerTimer?.Stop();
        var generation = ++_previewCtaBannerGeneration;
        PreviewCtaBannerTransform.BeginAnimation(TranslateTransform.YProperty, null);
        PreviewCtaBanner.BeginAnimation(OpacityProperty, null);

        var destination = string.Empty;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            destination = uri.IsAbsoluteUri && !string.IsNullOrWhiteSpace(uri.Host) ? uri.Host : uri.Scheme;
        else if (!string.IsNullOrWhiteSpace(url))
            destination = url;
        PreviewCtaBannerDestination.Text = destination;
        PreviewCtaBannerDestination.Visibility = string.IsNullOrWhiteSpace(destination)
            ? Visibility.Collapsed
            : Visibility.Visible;

        PreviewCtaBanner.Visibility = Visibility.Visible;
        PreviewCtaBanner.Opacity = 0;
        PreviewCtaBannerTransform.Y = -64;
        PreviewCtaBannerTransform.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(-64, 0, TimeSpan.FromMilliseconds(280))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        PreviewCtaBanner.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));

        _previewCtaBannerTimer ??= new DispatcherTimer();
        _previewCtaBannerTimer.Interval = TimeSpan.FromSeconds(2.8);
        _previewCtaBannerTimer.Stop();
        _previewCtaBannerTimer.Tick -= PreviewCtaBannerTimer_Tick;
        _previewCtaBannerTimer.Tick += PreviewCtaBannerTimer_Tick;
        _previewCtaBannerTimer.Start();
    }

    private void PreviewCtaBannerTimer_Tick(object? sender, EventArgs e)
    {
        _previewCtaBannerTimer?.Stop();
        var generation = ++_previewCtaBannerGeneration;
        PreviewCtaBannerTransform.BeginAnimation(TranslateTransform.YProperty, null);
        PreviewCtaBanner.BeginAnimation(OpacityProperty, null);
        PreviewCtaBannerTransform.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0, -64, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            });
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180));
        fade.Completed += (_, _) =>
        {
            if (generation == _previewCtaBannerGeneration)
                PreviewCtaBanner.Visibility = Visibility.Collapsed;
        };
        PreviewCtaBanner.BeginAnimation(OpacityProperty, fade);
    }

    private void ShowToast(string message, bool warning = false, int durationSeconds = 6)
    {
        DismissToast();
        AppToastText.Text = message;
        AppToast.BorderBrush = warning ? new SolidColorBrush(Color.FromRgb(255, 170, 90)) : new SolidColorBrush(Color.FromRgb(139, 107, 255));
        AppToastActionButton.Tag = warning ? message : null;
        AppToastActionButton.Content = "Copy details";
        AppToastActionButton.ToolTip = "Copy this message to the clipboard";
        AppToastActionButton.Visibility = warning ? Visibility.Visible : Visibility.Collapsed;
        AppToastDismissButton.Content = "X";
        AppToastDismissButton.ToolTip = "Dismiss notification";
        AppToast.Visibility = Visibility.Visible;
        _toastTimer ??= new DispatcherTimer();
        _toastTimer.Interval = TimeSpan.FromSeconds(durationSeconds);
        _toastTimer.Stop();
        _toastTimer.Tick -= ToastTimer_Tick;
        _toastTimer.Tick += ToastTimer_Tick;
        if (durationSeconds > 0) _toastTimer.Start();
    }

    private void ShowCopyableErrorToast(string message, string details)
    {
        ShowToast(message, warning: true, durationSeconds: 0);
        AppToastActionButton.Content = "Copy error";
        AppToastActionButton.Tag = details;
    }

    private void ShowUpdateFailureToast(string message)
    {
        ShowToast(message, warning: true, durationSeconds: 0);
        AppToastActionButton.Content = "Open Releases";
        AppToastActionButton.ToolTip = "Open GitHub Releases to download the latest version manually";
        AppToastActionButton.Tag = OpenReleasePageAction;
    }

    private void ShowErrorDialog(Exception error, string title)
    {
        var details = error.ToString();
        var dialog = new Window
        {
            Owner = this,
            Title = title,
            Width = 700,
            Height = 460,
            MinWidth = 440,
            MinHeight = 280,
            ResizeMode = ResizeMode.CanResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        var layout = new Grid { Margin = new Thickness(16) };
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var detailsBox = new TextBox
        {
            Text = details,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new System.Windows.Media.FontFamily("Consolas")
        };
        layout.Children.Add(detailsBox);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        var copyButton = new Button { Content = "Copy error", MinWidth = 92, Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 8, 0) };
        copyButton.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(details);
                copyButton.Content = "Copied";
            }
            catch (Exception copyError)
            {
                copyButton.Content = $"Copy failed: {copyError.Message}";
            }
        };
        var closeButton = new Button { Content = "Close", MinWidth = 76, Padding = new Thickness(10, 6, 10, 6), IsDefault = true, IsCancel = true };
        closeButton.Click += (_, _) => dialog.Close();
        buttons.Children.Add(copyButton);
        buttons.Children.Add(closeButton);
        Grid.SetRow(buttons, 1);
        layout.Children.Add(buttons);
        dialog.Content = layout;
        dialog.ShowDialog();
    }

    private Task<bool> ShowActionToastAsync(string message, string actionLabel)
    {
        ShowToast(message, durationSeconds: 0);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _toastActionCompletion = completion;
        AppToastActionButton.Content = actionLabel;
        AppToastActionButton.Visibility = Visibility.Visible;
        AppToastDismissButton.Content = "Later";
        AppToastDismissButton.ToolTip = "Dismiss update notification";
        return completion.Task;
    }

    private void ToastTimer_Tick(object? sender, EventArgs e) => DismissToast();

    private void DismissToast_Click(object sender, RoutedEventArgs e) => DismissToast();

    private void ToastAction_Click(object sender, RoutedEventArgs e)
    {
        if (string.Equals(AppToastActionButton.Tag as string, OpenReleasePageAction, StringComparison.Ordinal))
        {
            try { Process.Start(new ProcessStartInfo(UpdateService.ReleasePageUrl) { UseShellExecute = true }); }
            catch (Exception ex) { AppToastText.Text = $"Could not open GitHub Releases. {ex.Message}"; }
            return;
        }

        if (AppToastActionButton.Tag is string copyText)
        {
            try
            {
                Clipboard.SetText(copyText);
                AppToastActionButton.Content = "Copied";
                return;
            }
            catch (Exception ex)
            {
                AppToastText.Text = $"Could not copy the message. {ex.Message}";
                return;
            }
        }

        var completion = _toastActionCompletion;
        _toastActionCompletion = null;
        HideToast();
        completion?.TrySetResult(true);
    }

    private void DismissToast()
    {
        var completion = _toastActionCompletion;
        _toastActionCompletion = null;
        HideToast();
        completion?.TrySetResult(false);
    }

    private void HideToast()
    {
        _toastTimer?.Stop();
        AppToast.Visibility = Visibility.Collapsed;
        AppToastActionButton.Visibility = Visibility.Collapsed;
        AppToastActionButton.Tag = null;
        AppToastDismissButton.Content = "X";
        AppToastDismissButton.ToolTip = "Dismiss notification";
    }

    private async Task RefreshHtmlForRecordingAsync()
    {
        _trimVideoPath = null;
        VideoTrimPanel.Visibility = Visibility.Collapsed;
        ResetAutoScroll();
        if (_surface is null) throw new InvalidOperationException("The browser surface is not ready.");
        if (_sourcePath is null) await _surface.LoadHtmlAsync(DemoHtml);
        else
        {
            await _surface.LoadFileAsync(_sourcePath, _useAbsoluteHtmlHandler);
            await _surface.ReloadAsync(clearSessionStorage: true);
        }
    }

    private void ResumePlayable() => _surface?.SetHidden(false);

    private void OpenHtml_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is not null) return;
        var dialog = new OpenFileDialog { Title = "Add HTML experiences to checklist", Filter = "HTML files (*.html;*.htm)|*.html;*.htm|All files (*.*)|*.*", CheckFileExists = true, Multiselect = true };
        if (dialog.ShowDialog(this) != true) return;
        var paths = _checklist.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = dialog.FileNames.Select(Path.GetFullPath).Where(paths.Add).Select(path => new HtmlChecklistItem(path)).ToArray();
        foreach (var item in added) _checklist.Add(item);
        UpdateChecklistProgress();
        if (ChecklistList.SelectedItem is null && _checklist.Count > 0)
        {
            ChecklistList.SelectedItem = ChecklistList.Items[0];
        }
    }

    private async void ImportDropboxTaskRange_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is not null) return;
        var dialog = new TaskRangeDialog { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var suggestedFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PlayableRecorder", "HTMLs");
        Directory.CreateDirectory(suggestedFolder);
        var rememberedFolder = GetDropboxHtmlSaveFolder();
        var folderDialog = new OpenFolderDialog
        {
            Title = "Choose where to save the imported task HTMLs",
            InitialDirectory = Directory.Exists(rememberedFolder) ? rememberedFolder : suggestedFolder
        };
        if (folderDialog.ShowDialog(this) != true) return;
        if (!_dropboxLinkService.IsConnected)
        {
            MessageBox.Show(this, "Connect Dropbox from the Dropbox menu, then run the import again.",
                "Dropbox is not connected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SaveDropboxHtmlSaveFolder(folderDialog.FolderName);

        try
        {
            var knownPaths = _checklist.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var imported = new List<HtmlChecklistItem>();
            var taskSet = dialog.SelectedTasks.ToHashSet();
            var batches = dialog.SelectedTasks.Select(task => ((task - 1) / 100) * 100 + 1).Distinct().Order().ToArray();
            foreach (var batch in batches)
            {
                SetBusy($"Downloading Dropbox tasks {batch}-{batch + 99}...");
                SetBusyProgress(null);
                var progress = new Progress<double?>(SetBusyProgress);
                var htmlPaths = await _dropboxLinkService.DownloadAndExtractTaskHtmlsAsync(
                    batch, taskSet, folderDialog.FolderName, progress);
                foreach (var path in htmlPaths.Where(knownPaths.Add)) imported.Add(new HtmlChecklistItem(path));
            }

            foreach (var item in imported) _checklist.Add(item);
            UpdateChecklistProgress();
            if (ChecklistList.SelectedItem is null && _checklist.Count > 0)
                ChecklistList.SelectedItem = ChecklistList.Items[0];
            FooterLabel.Text = imported.Count == 0
                ? "No new task HTMLs found in that selection"
                : $"Imported {imported.Count} task HTML{(imported.Count == 1 ? "" : "s")} from Dropbox";
            ShowToast(imported.Count == 0 ? "No new HTMLs were found in that task selection." : $"Added {imported.Count} task HTMLs to the showcase.");
        }
        catch (Exception ex)
        {
            ShowErrorDialog(ex, "Unable to import task HTMLs from Dropbox");
        }
        finally { SetBusy(null); }
    }

    private async void LocalHtmlFileMode_Click(object sender, RoutedEventArgs e) =>
        await SetHtmlLoadingModeAsync(useAbsoluteHandler: false);

    private async void LocalHtmlAbsoluteMode_Click(object sender, RoutedEventArgs e) =>
        await SetHtmlLoadingModeAsync(useAbsoluteHandler: true);

    private async Task SetHtmlLoadingModeAsync(bool useAbsoluteHandler)
    {
        if (_recorder is not null || _loadingChecklistItem)
        {
            UpdateHtmlLoadingModeMenu();
            ShowToast("Stop the recording or wait for the current HTML to finish loading before changing this setting.", warning: true);
            return;
        }

        if (_useAbsoluteHtmlHandler == useAbsoluteHandler)
        {
            UpdateHtmlLoadingModeMenu();
            return;
        }

        _useAbsoluteHtmlHandler = useAbsoluteHandler;
        UpdateHtmlLoadingModeMenu();
        SaveHtmlLoadingMode(useAbsoluteHandler);
        var modeName = useAbsoluteHandler ? "Absolute handler" : "File URL";
        if (_sourcePath is null || !File.Exists(_sourcePath))
        {
            ShowToast($"Local HTML loading set to {modeName}.");
            return;
        }

        ShowToast($"Switched to {modeName}; reloading the current HTML.");
        if (ChecklistList.SelectedItem is HtmlChecklistItem currentItem)
            await LoadChecklistItemAsync(currentItem);
    }

    private void UpdateHtmlLoadingModeMenu()
    {
        LocalHtmlFileMenuItem.IsChecked = !_useAbsoluteHtmlHandler;
        LocalHtmlAbsoluteMenuItem.IsChecked = _useAbsoluteHtmlHandler;
    }

    private static string HtmlLoadingModePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PlayableRecorder", "html-loading-mode.txt");

    private static string DefaultVideoSaveFolderPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PlayableRecorder", "default-video-save-folder.txt");

    private static string DropboxHtmlSaveFolderPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PlayableRecorder", "dropbox-html-save-folder.txt");

    private static string GetDropboxHtmlSaveFolder()
    {
        try
        {
            var folder = File.ReadAllText(DropboxHtmlSaveFolderPath).Trim();
            if (Directory.Exists(folder)) return folder;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PlayableRecorder", "HTMLs");
    }

    private static void SaveDropboxHtmlSaveFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DropboxHtmlSaveFolderPath)!);
            File.WriteAllText(DropboxHtmlSaveFolderPath, Path.GetFullPath(folder));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void ChooseDefaultVideoSaveFolder_Click(object sender, RoutedEventArgs e)
    {
        var currentFolder = GetDefaultVideoSaveFolder();
        var dialog = new OpenFolderDialog
        {
            Title = "Choose the default parent folder for new HTMLs",
            InitialDirectory = Directory.Exists(currentFolder) ? currentFolder : GetFallbackVideoSaveFolder()
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DefaultVideoSaveFolderPath)!);
            File.WriteAllText(DefaultVideoSaveFolderPath, Path.GetFullPath(dialog.FolderName));
            ShowToast($"New HTML recording folders will be created under {dialog.FolderName}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowToast($"Could not save the default video folder setting: {ex.Message}", warning: true);
        }
    }

    private async void ConnectDropbox_Click(object sender, RoutedEventArgs e)
        => await ConnectDropboxAsync();

    private async Task ConnectDropboxAsync()
    {
        try
        {
            SetBusy(_dropboxLinkService.IsConnected ? "Reconnecting to Dropbox..." : "Connecting to Dropbox...");
            var connected = await _dropboxLinkService.ConnectAsync(this);
            UpdateDropboxMenuItem();
            if (connected)
            {
                ShowToast("Dropbox connected. Folder links will copy when videos finish syncing.");
                OfferPendingDropboxLinkSyncs();
            }
        }
        catch (Exception ex)
        {
            ShowErrorDialog(ex, "Unable to connect Dropbox");
        }
        finally { SetBusy(null); }
    }

    private void ScanDropboxFolders_Click(object sender, RoutedEventArgs e)
    {
        var workspaces = _dropboxLinkService.ScanDropboxFolders();
        if (workspaces.Count == 0)
        {
            var locations = string.Join(Environment.NewLine,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Dropbox", "info.json"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dropbox", "info.json"));
            MessageBox.Show(this,
                "No Dropbox folders were detected for this Windows account. Dropbox folder metadata was not found or did not contain an existing folder.\n\n" +
                "Checked Dropbox metadata under these locations:\n" + locations,
                "Dropbox folder scan", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var details = string.Join(Environment.NewLine + Environment.NewLine, workspaces.Select(workspace =>
            $"{GetDropboxWorkspaceName(workspace.AccountType)}\n{workspace.LocalPath}"));
        MessageBox.Show(this,
            $"Detected {workspaces.Count} Dropbox folder{(workspaces.Count == 1 ? "" : "s")} for this Windows account:\n\n{details}",
            "Dropbox folder scan", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static string GetDropboxWorkspaceName(string accountType) => accountType.ToLowerInvariant() switch
    {
        "personal" => "Personal Dropbox",
        "business" => "Business Dropbox",
        _ => $"Dropbox ({accountType})"
    };

    private void DisconnectDropbox_Click(object sender, RoutedEventArgs e)
    {
        _dropboxLinkService.Disconnect();
        UpdateDropboxMenuItem();
        ShowToast("Dropbox disconnected.");
    }

    private void OfferPendingDropboxLinkSyncs()
    {
        var pending = _checklist
            .Where(item => !item.DropboxLinkReady)
            .Select(item => new
            {
                Item = item,
                Paths = item.SavedVideoPaths
                    .Where(path => File.Exists(path) && _dropboxLinkService.IsDropboxPath(path))
                    .ToArray()
            })
            .Where(entry => entry.Paths.Length > 0)
            .ToArray();
        var fileCount = pending.Sum(entry => entry.Paths.Length);
        if (fileCount == 0) return;

        var answer = MessageBox.Show(this,
            $"{fileCount} saved Dropbox video(s) don't have a ready folder link. Sync them now?",
            "Sync Dropbox saves", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        foreach (var entry in pending)
            StartDropboxFolderLinkSync(entry.Paths, entry.Item);
    }

    private void UpdateDropboxMenuItem()
    {
        if (ConnectDropboxMenuItem is not null)
            ConnectDropboxMenuItem.Header = _dropboxLinkService.IsConnected ? "Reconnect Dropbox..." : "Connect Dropbox...";
        if (DisconnectDropboxMenuItem is not null)
            DisconnectDropboxMenuItem.Visibility = _dropboxLinkService.IsConnected ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StartDropboxFolderLinkSync(string localVideoPath, HtmlChecklistItem? item)
        => StartDropboxFolderLinkSync([localVideoPath], item);

    private void StartDropboxFolderLinkSync(IReadOnlyList<string> localVideoPaths, HtmlChecklistItem? item)
    {
        if (localVideoPaths.Count == 0) return;
        if (!_dropboxLinkService.IsConnected)
        {
            item?.SetDropboxSyncFailed();
            if (item is not null) MarkSessionChanged();
            ShowToast("Video saved in Dropbox. Connect Dropbox from the Dropbox menu, then retry Dropbox sync to save its folder link.");
            return;
        }

        if (item is not null)
        {
            if (_dropboxLinkSyncs.TryGetValue(item, out var previous)) previous.Cancel();
            item.SetDropboxSyncing();
            MarkSessionChanged();
            UpdateTimestampActionAvailability();
        }

        var cancellation = new CancellationTokenSource();
        if (item is not null) _dropboxLinkSyncs[item] = cancellation;
        _ = CompleteDropboxFolderLinkSyncAsync(localVideoPaths, item, cancellation);
    }

    private async Task CompleteDropboxFolderLinkSyncAsync(IReadOnlyList<string> localVideoPaths, HtmlChecklistItem? item,
        CancellationTokenSource cancellation)
    {
        try
        {
            string? link = null;
            foreach (var localVideoPath in localVideoPaths)
                link = await _dropboxLinkService.CreateOrGetFolderLinkAsync(localVideoPath, null, cancellation.Token);
            if (link is null) throw new InvalidOperationException("The saved video is no longer inside a detected Dropbox folder.");
            if (item is not null && !IsCurrentDropboxSync(item, cancellation)) return;

            item?.SetDropboxFolderLink(link);
            if (item is not null) MarkSessionChanged();
            FooterLabel.Text = "Dropbox folder link saved to the session";
            ShowToast("Dropbox folder link is ready for Copy links or Copy selected.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (item is null || IsCurrentDropboxSync(item, cancellation))
            {
                item?.SetDropboxSyncFailed();
                if (item is not null) MarkSessionChanged();
                ShowToast("Video saved, but Dropbox link is not ready: " + ex.Message);
            }
        }
        finally
        {
            if (item is not null && IsCurrentDropboxSync(item, cancellation)) _dropboxLinkSyncs.Remove(item);
            cancellation.Dispose();
            UpdateTimestampActionAvailability();
        }
    }

    private bool IsCurrentDropboxSync(HtmlChecklistItem item, CancellationTokenSource cancellation) =>
        _dropboxLinkSyncs.TryGetValue(item, out var current) && ReferenceEquals(current, cancellation);

    private void ChooseTemporaryRecordingFolder_Click(object sender, RoutedEventArgs e)
    {
        var currentFolder = RecordingTempStorage.PreferredRoot;
        var dialog = new OpenFolderDialog
        {
            Title = "Choose where temporary recording files are stored",
            InitialDirectory = Directory.Exists(currentFolder) ? currentFolder : Path.GetTempPath()
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            RecordingTempStorage.SavePreference(dialog.FolderName);
            ShowToast($"Temporary recording files will be stored in {dialog.FolderName}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ShowToast($"Could not save the temporary recording folder setting: {ex.Message}", warning: true);
        }
    }

    private static bool GetUseAbsoluteHtmlHandler()
    {
        try
        {
            return string.Equals(File.ReadAllText(HtmlLoadingModePath).Trim(), "absolute", StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }

    private static void SaveHtmlLoadingMode(bool useAbsoluteHandler)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(HtmlLoadingModePath)!);
            File.WriteAllText(HtmlLoadingModePath, useAbsoluteHandler ? "absolute" : "file");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async void ChecklistList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingChecklistItem) return;
        if (_recorder is not null)
        {
            _loadingChecklistItem = true;
            ChecklistList.SelectedItem = _recordingChecklistItem;
            _loadingChecklistItem = false;
            return;
        }
        if (e.RemovedItems.OfType<HtmlChecklistItem>().FirstOrDefault() is { } previousItem)
            previousItem.GameName = GameNameBox.Text;
        if (ChecklistList.SelectedItem is not HtmlChecklistItem item) return;
        GameNameBox.Text = item.GameName ?? string.Empty;
        UpdateTaskStartAvailability();
        MarkSessionChanged();
        await LoadChecklistItemAsync(item);
    }

    private void GameName_Changed(object sender, TextChangedEventArgs e)
    {
        if (_isApplyingSession) return;
        if (ChecklistList.SelectedItem is HtmlChecklistItem item) item.GameName = GameNameBox.Text;
        MarkSessionChanged();
    }

    private void StartTask_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is not null || (sender as FrameworkElement)?.Tag is not HtmlChecklistItem item) return;
        var now = DateTime.Now;
        foreach (var activeTask in _checklist.Where(candidate =>
                     candidate.TaskStartedAt.HasValue && !candidate.TaskEndedAt.HasValue))
            activeTask.EndTaskForRecording(now);
        item.StartTask(now);
        UpdateTaskStartAvailability();
        MarkSessionChanged();
    }

    private void EndTask_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is HtmlChecklistItem item)
            item.EndTask(DateTime.Now);
        UpdateTaskStartAvailability();
        MarkSessionChanged();
    }

    private void UpdateTaskStartAvailability()
    {
        var currentItem = ChecklistList.SelectedItem as HtmlChecklistItem;
        foreach (var item in _checklist)
        {
            item.IsCurrentHtml = ReferenceEquals(item, currentItem);
            item.TaskStartAllowed = _recorder is null;
        }
        UpdateTimestampActionAvailability();
    }

    private void UpdateTimestampActionAvailability()
    {
        var enabled = _recorder is null && ChecklistList.SelectedItem is HtmlChecklistItem;
        CopySheetsInformationButton.IsEnabled = _checklist.Count > 0;
        CopyTimestampsButton.IsEnabled = enabled;
        EditTimestampsButton.IsEnabled = enabled;
        RetryDropboxLinkButton.IsEnabled = _recorder is null && ChecklistList.SelectedItem is HtmlChecklistItem item &&
            !item.DropboxSyncInProgress && !item.DropboxLinkReady &&
            item.SavedVideoPaths.Any(path => File.Exists(path) && _dropboxLinkService.IsDropboxPath(path));
    }

    private void RetryDropboxLink_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is not null || ChecklistList.SelectedItem is not HtmlChecklistItem item) return;
        var paths = item.SavedVideoPaths
            .Where(path => File.Exists(path) && _dropboxLinkService.IsDropboxPath(path))
            .ToArray();
        if (paths.Length == 0)
        {
            ShowToast("No saved video was found inside a detected Dropbox folder.", warning: true);
            UpdateTimestampActionAvailability();
            return;
        }
        StartDropboxFolderLinkSync(paths, item);
        UpdateTimestampActionAvailability();
    }

    private void SessionMetadata_Changed(object? sender, RoutedEventArgs e) => MarkSessionChanged();

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    private async void CheckForUpdatesMenu_Click(object sender, RoutedEventArgs e) => await CheckForUpdatesAsync(manual: true);

    private async void CheckForUpdatesFooter_Click(object sender, MouseButtonEventArgs e) => await CheckForUpdatesAsync(manual: true);

    private void CancelUpdateDownload_Click(object sender, RoutedEventArgs e) => _updateDownloadCancellation?.Cancel();

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_checkingForUpdates) return;
        _checkingForUpdates = true;
        var originalFooter = FooterLabel.Text;
        var downloadAccepted = false;
        var updateStage = "checking for the latest release";
        try
        {
            if (manual) FooterLabel.Text = "Checking for updates...";
            var release = await UpdateService.GetLatestReleaseAsync();
            if (release is null)
            {
                if (manual)
                    ShowToast("No stable release has been published yet.");
                return;
            }

            var currentVersion = UpdateService.CurrentVersion;
            if (UpdateService.CompareVersions(release.Version, currentVersion) <= 0)
            {
                if (manual)
                    ShowToast($"Playable Showcase is up to date (v{currentVersion}).");
                return;
            }

            var isSupportedInstall = UpdateService.TryGetInstallTarget(out var singleFile, out _);
            var updateAction = await ShowActionToastAsync(
                isSupportedInstall
                    ? $"Playable Showcase v{release.Version} is available."
                    : $"Playable Showcase v{release.Version} is available. This copy cannot update itself.",
                isSupportedInstall ? "Download" : "Open Release");
            if (!updateAction) return;

            if (!isSupportedInstall)
            {
                Process.Start(new ProcessStartInfo(UpdateService.ReleasePageUrl) { UseShellExecute = true });
                return;
            }

            downloadAccepted = true;

            updateStage = "downloading the update";
            FooterLabel.Text = $"Downloading update v{release.Version}...";
            var progress = new Progress<UpdateProgress>(value =>
            {
                if (IsLoaded && _updateDownloadCancellation?.IsCancellationRequested != true)
                    FooterLabel.Text = $"Downloading update v{release.Version} · {value.Percent}%";
            });
            string stagedPackage;
            using (var cancellation = new CancellationTokenSource())
            {
                _updateDownloadCancellation = cancellation;
                CancelUpdateButton.Visibility = Visibility.Visible;
                try
                {
                    stagedPackage = await UpdateService.DownloadAsync(release, singleFile, progress, cancellation.Token);
                }
                finally
                {
                    _updateDownloadCancellation = null;
                    CancelUpdateButton.Visibility = Visibility.Collapsed;
                }
            }
            updateStage = "waiting for the install choice";
            FooterLabel.Text = $"Update v{release.Version} is ready";

            var installNow = await ShowActionToastAsync(
                $"Playable Showcase v{release.Version} is ready. Save your work before restarting.",
                "Install and Restart");
            if (!installNow) return;
            if (_recorder is not null)
            {
                ShowToast("Stop the recording before installing an update.", warning: true);
                return;
            }
            if (!ConfirmSessionCanClose("installing the update")) return;

            updateStage = "preparing the update installer";
            var status = await Task.Run(() => UpdateInstaller.Start(stagedPackage, release.Version, singleFile));
            FooterLabel.Text = status;
            _skipCloseConfirmation = true;
            updateStage = "shutting down the browser before replacement";
            try { ShutdownBrowser(); }
            finally { Close(); }
        }
        catch (OperationCanceledException)
        {
            FooterLabel.Text = "Update download canceled";
        }
        catch (Exception ex)
        {
            FooterLabel.Text = "Update check failed";
            if (manual || downloadAccepted)
                ShowUpdateFailureToast($"Update failed while {updateStage}: {ex.Message}");
        }
        finally
        {
            _checkingForUpdates = false;
            _updateDownloadCancellation = null;
            if (CancelUpdateButton is not null) CancelUpdateButton.Visibility = Visibility.Collapsed;
            if (IsLoaded && (FooterLabel.Text is "Checking for updates..." or "Update check failed"))
                FooterLabel.Text = originalFooter;
        }
    }

    private bool ConfirmSessionCanClose(string action = "exiting")
    {
        if (!_hasUnsavedSessionChanges) return true;
        var choice = MessageBox.Show(this,
            $"This session has unsaved changes. Save the session before {action}?",
            "Unsaved session", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
        if (choice == MessageBoxResult.Cancel) return false;
        if (choice == MessageBoxResult.No) return true;

        SaveSession_Click(this, new RoutedEventArgs());
        return !_hasUnsavedSessionChanges;
    }

    private bool ConfirmNewSessionCanReplaceCurrent()
    {
        var hasTemporarySessionContent = _sessionFilePath is null && HasCurrentSessionContent();
        if (!_hasUnsavedSessionChanges && !hasTemporarySessionContent) return true;

        var message = _sessionFilePath is null
            ? "The current session is only saved temporarily. Save it as a named session before starting a new session?"
            : "The current session has unsaved changes. Save them before starting a new session?";
        var choice = MessageBox.Show(this, message,
            "Start new session", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
        if (choice == MessageBoxResult.Cancel) return false;
        if (choice == MessageBoxResult.No) return true;

        SaveSession_Click(this, new RoutedEventArgs());
        return _sessionFilePath is not null && !_hasUnsavedSessionChanges;
    }

    private bool HasCurrentSessionContent() =>
        _checklist.Count > 0 ||
        !string.IsNullOrWhiteSpace(GameNameBox.Text) ||
        !string.Equals(IterationBox.Text, "01", StringComparison.Ordinal) ||
        (RecordingDatePicker.SelectedDate?.Date is DateTime date && date != DateTime.Today) ||
        FrameRateBox.SelectedIndex != 1;

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;

        var shiftPressed = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var handled = true;
        switch (e.Key)
        {
            case Key.S when !shiftPressed:
                SaveSession_Click(this, new RoutedEventArgs());
                break;
            case Key.O when shiftPressed:
                OpenHtml_Click(this, new RoutedEventArgs());
                break;
            case Key.O:
                LoadSession_Click(this, new RoutedEventArgs());
                break;
            case Key.R when !shiftPressed:
                RefreshHtml_Click(this, new RoutedEventArgs());
                break;
            default:
                handled = false;
                break;
        }

        if (handled) e.Handled = true;
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void ToggleWindowState_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (MaximizeButton is null) return;
        var isMaximized = WindowState == WindowState.Maximized;
        MaximizeButton.Content = isMaximized ? "\u2750" : "\u25A1";
        MaximizeButton.ToolTip = isMaximized ? "Restore" : "Maximize";
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_skipCloseConfirmation)
        {
            _skipCloseConfirmation = false;
            foreach (var sync in _dropboxLinkSyncs.Values) sync.Cancel();
            return;
        }
        var allowClose = ConfirmSessionCanClose();
        e.Cancel = !allowClose;
        if (allowClose)
            foreach (var sync in _dropboxLinkSyncs.Values) sync.Cancel();
    }

    private void RepeatTutorial_Click(object sender, RoutedEventArgs e) => ShowTutorial();

    private void ShowTutorial() => new TutorialWindow { Owner = this }.ShowDialog();

    private void ClearCacheAndExit_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is not null)
        {
            ShowToast("Stop and save the recording before clearing temporary files.", warning: true);
            return;
        }
        if (_checkingForUpdates)
        {
            ShowToast("Wait for the update check or download to finish before clearing temporary files.", warning: true);
            return;
        }

        var appName = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
        foreach (var process in Process.GetProcessesByName(appName))
        {
            try
            {
                if (process.Id != Environment.ProcessId)
                {
                    ShowToast("Close other Playable Showcase windows before clearing temporary files.", warning: true);
                    return;
                }
            }
            finally { process.Dispose(); }
        }

        if (!ConfirmSessionCanClose("clearing temporary files and exiting")) return;
        var confirmation = MessageBox.Show(this,
            "This clears browser and temporary files, disconnects Dropbox from this app, and resets app settings to their defaults before exiting. Your save locations, temporary recording folder, audio device, and HTML loading preference will be reset. The tutorial and Dropbox introduction will show again next time. Saved sessions, source HTMLs, and completed MP4 videos are kept. Continue?",
            "Clear Cache and Exit", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirmation != MessageBoxResult.Yes) return;

        try
        {
            TemporaryFileCleaner.Start();
        }
        catch (Exception ex)
        {
            ShowErrorDialog(ex, "Unable to Start Cache Cleanup");
            return;
        }

        _skipCloseConfirmation = true;
        ShutdownBrowser();
        Close();
    }

    private void SaveSession_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is not null) return;

        var path = _sessionFilePath;
        if (path is null)
        {
            var dialog = new SaveFileDialog
            {
                Title = "Save recording session",
                    Filter = "Playable Showcase session (*.json)|*.json",
                DefaultExt = ".json",
                AddExtension = true,
                OverwritePrompt = true,
                    FileName = "PlayableShowcase-session.json"
            };
            if (dialog.ShowDialog(this) != true) return;
            path = dialog.FileName;
        }

        try
        {
            SaveSessionToPath(path);
            _sessionFilePath = path;
            DeleteRecoverySession();
            _hasRecoverySnapshot = false;
            _hasUnsavedSessionChanges = false;
            UpdateSessionStateLabel();
            FooterLabel.Text = $"Session saved · {path}";
        }
        catch (Exception ex)
        {
            ShowErrorDialog(ex, "Unable to save session");
        }
    }

    private async void LoadSession_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is not null) return;
        if (_checklist.Count > 0 && MessageBox.Show(this,
                "Loading a session will replace the current checklist and its progress. Continue?",
                "Load session", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        var dialog = new OpenFileDialog
        {
            Title = "Load recording session",
            Filter = "Playable Showcase session (*.json)|*.json|JSON files (*.json)|*.json",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;

        RecordingSession session;
        try { session = await ReadSessionAsync(dialog.FileName); }
        catch (Exception ex)
        {
            ShowErrorDialog(ex, "Unable to load session");
            return;
        }

        await ApplySessionAsync(session, dialog.FileName);
        DeleteRecoverySession();
        _hasRecoverySnapshot = false;
        UpdateSessionStateLabel();
        var missingFiles = _checklist.Count(item => !File.Exists(item.Path));
        FooterLabel.Text = missingFiles == 0
            ? $"Session loaded · {_checklist.Count} HTMLs"
            : $"Session loaded · {missingFiles} HTML file(s) not found";
    }

    private static async Task<RecordingSession> ReadSessionAsync(string path)
    {
        var json = await File.ReadAllTextAsync(path);
        var session = JsonSerializer.Deserialize<RecordingSession>(json, SessionJsonOptions)
            ?? throw new InvalidDataException("The selected file does not contain a recording session.");
        if (session.Version != 1)
            throw new InvalidDataException($"Session version {session.Version} is not supported.");
        if (session.Items is null)
            throw new InvalidDataException("The session file does not contain an HTML checklist.");
        return session;
    }

    private async Task TryLoadRecoverySessionAsync()
    {
        try
        {
            var session = await ReadSessionAsync(RecoverySessionPath);
            await ApplySessionAsync(session, RecoverySessionPath, recoverySession: true);
            _hasRecoverySnapshot = true;
            UpdateSessionStateLabel();
            FooterLabel.Text = $"Temporary session restored · {_checklist.Count} HTMLs";
        }
        catch (Exception ex)
        {
            LogApplicationException("Restoring temporary session", ex);
            FooterLabel.Text = $"Temporary session could not be restored · {ex.Message}";
        }
    }

    private async Task ApplySessionAsync(RecordingSession session, string path, bool recoverySession = false)
    {
        _redirectScanGeneration++;

        _isApplyingSession = true;
        try
        {
            _checklist.Clear();
            foreach (var savedItem in session.Items.Where(item => !string.IsNullOrWhiteSpace(item.Path)))
            {
                var item = new HtmlChecklistItem(savedItem.Path);
                item.RestoreState(savedItem.TaskStartedAt, savedItem.TaskEndedAt, savedItem.IsCompleted,
                    savedItem.RecordedFilePath, savedItem.SavedVideoCount, savedItem.VideoSaveFolderPath,
                    savedItem.GameName ?? (string.Equals(savedItem.Path, session.SelectedHtmlPath, StringComparison.OrdinalIgnoreCase)
                        ? session.GameName : null), savedItem.Comment, savedItem.SavedVideoPaths, savedItem.DropboxFolderLink);
                _checklist.Add(item);
            }

            GameNameBox.Text = session.GameName ?? string.Empty;
            IterationBox.Text = string.IsNullOrWhiteSpace(session.Iteration) ? "01" : session.Iteration;
            RecordingDatePicker.SelectedDate = session.RecordingDate == default ? DateTime.Today : session.RecordingDate;
            OutcomeBox.SelectedIndex = 2;
            FrameRateBox.SelectedIndex = session.FrameRate == 30 ? 0 : 1;
            _sessionFilePath = recoverySession ? null : path;
            UpdateChecklistProgress();
            _hasUnsavedSessionChanges = false;
            UpdateSessionStateLabel();
        }
        finally
        {
            _isApplyingSession = false;
        }

        var selectedItem = _checklist.FirstOrDefault(item =>
            string.Equals(item.Path, session.SelectedHtmlPath, StringComparison.OrdinalIgnoreCase) && File.Exists(item.Path) &&
            !string.IsNullOrWhiteSpace(item.Path));
        selectedItem ??= _checklist.FirstOrDefault(item => File.Exists(item.Path));
        _loadingChecklistItem = true;
        ChecklistList.SelectedItem = selectedItem;
        _isApplyingSession = true;
        GameNameBox.Text = selectedItem?.GameName ?? string.Empty;
        _isApplyingSession = false;
        _loadingChecklistItem = false;
        UpdateTaskStartAvailability();

        if (selectedItem is not null)
        {
            await LoadChecklistItemAsync(selectedItem);
        }
        else
        {
            _redirectScanGeneration++;
            _sourcePath = null;
            OpenExternalButton.IsEnabled = false;
            _redirectLinks = [];
            OpenRedirectButton.IsEnabled = false;
            if (_surface is not null)
            {
                ResumePlayable();
                await _surface.LoadHtmlAsync(DemoHtml);
            }
        }

        if (!recoverySession)
        {
            var missingFiles = _checklist.Count(item => !File.Exists(item.Path));
            FooterLabel.Text = missingFiles == 0
                ? $"Session loaded · {_checklist.Count} HTMLs"
                : $"Session loaded · {missingFiles} HTML file(s) not found";
        }
    }

    private async void NewSession_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is not null || _loadingChecklistItem)
        {
            ShowToast("Stop the recording or wait for the current HTML to finish loading before starting a new session.", warning: true);
            return;
        }
        if (!ConfirmNewSessionCanReplaceCurrent()) return;

        SetBusy("Starting new session...");
        _redirectScanGeneration++;
        _loadingChecklistItem = true;
        _isApplyingSession = true;
        try
        {
            _checklist.Clear();
            ChecklistList.SelectedItem = null;
            GameNameBox.Text = string.Empty;
            IterationBox.Text = "01";
            RecordingDatePicker.SelectedDate = DateTime.Today;
            OutcomeBox.SelectedIndex = 2;
            FrameRateBox.SelectedIndex = 1;
        }
        finally
        {
            _isApplyingSession = false;
            _loadingChecklistItem = false;
        }

        _sourcePath = null;
        _redirectLinks = [];
        OpenExternalButton.IsEnabled = false;
        OpenRedirectButton.IsEnabled = false;
        OpenButton.IsEnabled = true;
        RefreshHtmlButton.IsEnabled = true;
        RecordButton.IsEnabled = true;
        _sessionFilePath = null;
        _hasUnsavedSessionChanges = false;
        _hasRecoverySnapshot = false;
        DeleteRecoverySession();
        UpdateChecklistProgress();
        UpdateSessionStateLabel();

        try
        {
            if (_surface is not null)
            {
                ResumePlayable();
                await _surface.LoadHtmlAsync(DemoHtml);
            }
            FooterLabel.Text = "New session";
        }
        catch (Exception ex)
        {
            LogApplicationException("Starting new session", ex);
            FooterLabel.Text = $"New session · playable reset failed · {ex.Message}";
        }
        finally
        {
            SetBusy(null);
        }
    }

    private void SaveSessionToPath(string path)
    {
        var session = new RecordingSession
        {
            SavedAt = DateTime.Now,
            SelectedHtmlPath = (ChecklistList.SelectedItem as HtmlChecklistItem)?.Path,
            GameName = GameNameBox.Text,
            Iteration = IterationBox.Text,
            RecordingDate = RecordingDatePicker.SelectedDate ?? DateTime.Today,
            FrameRate = FrameRateBox.SelectedIndex == 0 ? 30 : 60,
            Items = _checklist.Select(item => new RecordingSessionItem
            {
                Path = item.Path,
                TaskStartedAt = item.TaskStartedAt,
                TaskEndedAt = item.TaskEndedAt,
                IsCompleted = item.IsCompleted,
                RecordedFilePath = item.RecordedFilePath,
                SavedVideoCount = item.SavedVideoCount,
                VideoSaveFolderPath = item.VideoSaveFolderPath,
                GameName = item.GameName,
                Comment = item.Comment,
                SavedVideoPaths = item.SavedVideoPaths.ToList(),
                DropboxFolderLink = item.DropboxFolderLink
            }).ToList()
        };

        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var temporaryPath = fullPath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(session, SessionJsonOptions));
        File.Move(temporaryPath, fullPath, overwrite: true);
    }

    private void MarkSessionChanged()
    {
        if (_isApplyingSession) return;
        _hasUnsavedSessionChanges = true;
        UpdateSessionStateLabel();
        AutoSaveSessionIfAvailable();
    }

    private void UpdateSessionStateLabel()
    {
        SessionStateLabel.Text = _hasUnsavedSessionChanges
            ? "Unsaved changes"
            : _sessionFilePath is not null ? "Session saved"
            : _hasRecoverySnapshot ? "Recovery autosaved" : "No session saved";
        SessionStateLabel.Foreground = _hasUnsavedSessionChanges
            ? (System.Windows.Media.Brush)FindResource("AccentHoverBrush")
            : (System.Windows.Media.Brush)FindResource("TextMutedBrush");
    }

    private void AutoSaveSessionIfAvailable()
    {
        if (_isApplyingSession) return;
        var path = _sessionFilePath ?? RecoverySessionPath;
        try
        {
            SaveSessionToPath(path);
            if (_sessionFilePath is null) _hasRecoverySnapshot = true;
            _hasUnsavedSessionChanges = false;
            UpdateSessionStateLabel();
        }
        catch (Exception ex)
        {
            FooterLabel.Text = $"Session autosave failed · {ex.Message}";
        }
    }

    private static void DeleteRecoverySession()
    {
        try { File.Delete(RecoverySessionPath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void CopyTimestamps_Click(object sender, RoutedEventArgs e)
    {
        if (ChecklistList.SelectedItem is not HtmlChecklistItem item) return;
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("DarkRedirectContextMenuStyle"),
            PlacementTarget = CopyTimestampsButton
        };
        AddSelectedCopyCommands(menu.Items);
        menu.IsOpen = true;
    }

    private void HtmlComment_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isApplyingSession || _loadingChecklistItem || sender is not TextBox textBox ||
            ChecklistList.SelectedItem is not HtmlChecklistItem item) return;
        item.Comment = textBox.Text;
        MarkSessionChanged();
    }

    private void CopySheetsInformation_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("DarkRedirectContextMenuStyle"),
            PlacementTarget = CopySheetsInformationButton
        };
        var copyTimestamps = new MenuItem { Header = "Copy timestamps" };
        copyTimestamps.Click += CopyAllTimestamps_Click;
        var copyComments = new MenuItem { Header = "Copy comments" };
        copyComments.Click += CopyComments_Click;
        var copyVideoCount = new MenuItem { Header = "Copy video count" };
        copyVideoCount.Click += CopyVideoCount_Click;
        var copyLinks = new MenuItem { Header = "Copy links" };
        copyLinks.Click += CopyLinks_Click;
        menu.Items.Add(copyTimestamps);
        menu.Items.Add(copyComments);
        menu.Items.Add(copyVideoCount);
        menu.Items.Add(copyLinks);
        menu.IsOpen = true;
    }

    private void AddSelectedCopyCommands(ItemCollection items)
    {
        var copyTimestamps = new MenuItem { Header = "Copy timestamps" };
        copyTimestamps.Click += CopySelectedTimestamps_Click;
        var copyComment = new MenuItem { Header = "Copy comment" };
        copyComment.Click += CopySelectedComment_Click;
        var copyVideoCount = new MenuItem { Header = "Copy video count" };
        copyVideoCount.Click += CopySelectedVideoCount_Click;
        var copyLink = new MenuItem { Header = "Copy link" };
        copyLink.Click += CopySelectedLink_Click;
        items.Add(copyTimestamps);
        items.Add(copyComment);
        items.Add(copyVideoCount);
        items.Add(copyLink);
    }

    private void CopySelectedTimestamps_Click(object sender, RoutedEventArgs e)
    {
        if (ChecklistList.SelectedItem is not HtmlChecklistItem item) return;
        Clipboard.SetText($"{FormatTaskTimestamp(item.TaskStartedAt)}\t{FormatTaskTimestamp(item.TaskEndedAt)}");
        ShowTimestampCopied(CopyTimestampsButton);
        FooterLabel.Text = $"Copied timestamps · {item.DisplayName}";
    }

    private void CopySelectedComment_Click(object sender, RoutedEventArgs e)
    {
        if (ChecklistList.SelectedItem is not HtmlChecklistItem item) return;
        var comment = (item.Comment ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
        Clipboard.SetText(comment);
        ShowTimestampCopied(CopyTimestampsButton);
        FooterLabel.Text = $"Copied comment · {item.DisplayName}";
    }

    private void CopySelectedVideoCount_Click(object sender, RoutedEventArgs e)
    {
        if (ChecklistList.SelectedItem is not HtmlChecklistItem item) return;
        Clipboard.SetText(item.SavedVideoCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
        ShowTimestampCopied(CopyTimestampsButton);
        FooterLabel.Text = $"Copied video count · {item.DisplayName}";
    }

    private void CopySelectedLink_Click(object sender, RoutedEventArgs e)
    {
        if (ChecklistList.SelectedItem is not HtmlChecklistItem item) return;
        if (string.IsNullOrWhiteSpace(item.DropboxFolderLink))
        {
            ShowToast($"No Dropbox folder link is ready for {item.DisplayName}.", warning: true);
            return;
        }

        Clipboard.SetText(item.DropboxFolderLink);
        ShowTimestampCopied(CopyTimestampsButton);
        FooterLabel.Text = $"Copied Dropbox link · {item.DisplayName}";
    }

    private void CopyAllTimestamps_Click(object sender, RoutedEventArgs e)
    {
        var rows = ChecklistList.Items.Cast<HtmlChecklistItem>()
            .Select(item => $"{FormatTaskTimestamp(item.TaskStartedAt)}\t{FormatTaskTimestamp(item.TaskEndedAt)}")
            .ToArray();
        if (rows.Length == 0) return;
        Clipboard.SetText(string.Join(Environment.NewLine, rows));
        ShowTimestampCopied(CopySheetsInformationButton);
        FooterLabel.Text = "All timestamps copied";
    }

    private void CopyComments_Click(object sender, RoutedEventArgs e)
    {
        var rows = ChecklistList.Items.Cast<HtmlChecklistItem>()
            .Select(item => (item.Comment ?? string.Empty).Replace("\r", " ").Replace("\n", " "))
            .ToArray();
        if (rows.Length == 0) return;
        Clipboard.SetText(string.Join(Environment.NewLine, rows));
        ShowTimestampCopied(CopySheetsInformationButton);
        FooterLabel.Text = "Comments copied";
    }

    private void CopyVideoCount_Click(object sender, RoutedEventArgs e)
    {
        var rows = ChecklistList.Items.Cast<HtmlChecklistItem>()
            .Select(item => item.SavedVideoCount.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
        if (rows.Length == 0) return;
        Clipboard.SetText(string.Join(Environment.NewLine, rows));
        ShowTimestampCopied(CopySheetsInformationButton);
        FooterLabel.Text = "Video counts copied";
    }

    private void CopyLinks_Click(object sender, RoutedEventArgs e)
    {
        var rows = ChecklistList.Items.Cast<HtmlChecklistItem>()
            .Select(item => item.DropboxFolderLink ?? string.Empty)
            .ToArray();
        if (rows.Length == 0) return;
        Clipboard.SetText(string.Join(Environment.NewLine, rows));
        ShowTimestampCopied(CopySheetsInformationButton);
        FooterLabel.Text = "Dropbox folder links copied";
    }

    private void ShowTimestampCopied(Button button)
    {
        RestoreTimestampCopyFeedback();
        _timestampCopyFeedbackButton = button;
        _timestampCopyFeedbackOriginalContent = button.Content;
        button.Content = "Copied!";
        button.Foreground = new SolidColorBrush(Color.FromRgb(97, 208, 149));
        _timestampCopyFeedbackTimer.Start();
    }

    private void RestoreTimestampCopyFeedback()
    {
        _timestampCopyFeedbackTimer.Stop();
        if (_timestampCopyFeedbackButton is not { } button) return;
        button.Content = _timestampCopyFeedbackOriginalContent;
        button.ClearValue(Control.ForegroundProperty);
        _timestampCopyFeedbackButton = null;
        _timestampCopyFeedbackOriginalContent = null;
    }

    private void EditTimestamps_Click(object sender, RoutedEventArgs e)
    {
        if (ChecklistList.SelectedItem is not HtmlChecklistItem item || _recorder is not null) return;
        try
        {
            var dialog = new TimestampEditorWindow(item.TaskStartedAt, item.TaskEndedAt) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            item.SetTaskTimestamps(dialog.StartedAt, dialog.EndedAt);
            UpdateTaskStartAvailability();
            MarkSessionChanged();
            FooterLabel.Text = $"Updated timestamps · {item.DisplayName}";
        }
        catch (Exception ex)
        {
            ShowErrorDialog(ex, "Unable to edit timestamps");
        }
    }

    private static string FormatTaskTimestamp(DateTime? timestamp) =>
        timestamp?.ToString("h:mm:ss tt", System.Globalization.CultureInfo.CurrentCulture) ?? string.Empty;

    private async Task LoadChecklistItemAsync(HtmlChecklistItem item)
    {
        _trimVideoPath = null;
        VideoTrimPanel.Visibility = Visibility.Collapsed;
        ResetAutoScroll();
        var scanGeneration = ++_redirectScanGeneration;
        var previewLoaded = false;
        OutcomeBox.SelectedIndex = 2;
        try
        {
            if (_surface is null) throw new InvalidOperationException("The browser surface is not ready.");
            _loadingChecklistItem = true;
            _sourcePath = null;
            _redirectLinks = [];
            OpenRedirectButton.IsEnabled = false;
            OpenButton.IsEnabled = false;
            RecordButton.IsEnabled = false;
            OpenExternalButton.IsEnabled = false;
            SetBusy("Loading HTML...");
            ResumePlayable();
            SetBusy("Loading preview...");
            await _surface.LoadFileAsync(item.Path, _useAbsoluteHtmlHandler);
            _sourcePath = item.Path;
            FooterLabel.Text = $"Loaded · {_sourcePath}";
            previewLoaded = true;
        }
        catch (Exception ex)
        {
            LogApplicationException($"Opening HTML: {item.Path}", ex);
            ShowErrorDialog(ex, "Unable to open HTML");
        }
        finally
        {
            SetBusy(null);
            _loadingChecklistItem = false;
            OpenButton.IsEnabled = true;
            RecordButton.IsEnabled = true;
            OpenExternalButton.IsEnabled = _sourcePath is not null && File.Exists(_sourcePath);
            OpenRedirectButton.IsEnabled = false;
        }

        if (previewLoaded) _ = ScanRedirectLinksAsync(item, scanGeneration);
    }

    private async Task ShowSavedVideoPreviewAsync(string videoPath)
    {
        if (_surface is null) return;
        try
        {
            PreviewCtaBanner.Visibility = Visibility.Collapsed;
            await _surface.LoadVideoPreviewAsync(videoPath);
            _trimVideoPath = Path.GetFullPath(videoPath);
            _autoScrollEnabled = false;
            _surface.SetAutoScroll(false, 70);
            AutoScrollButton.Content = "Trim Video";
            AutoScrollButton.Foreground = new SolidColorBrush(Color.FromRgb(242, 243, 247));
            _trimVideoDuration = 0;
            VideoTrimPanel.Visibility = Visibility.Collapsed;
            for (var attempt = 0; attempt < 40 && _trimVideoDuration <= 0; attempt++)
            {
                await Task.Delay(100);
                _trimVideoDuration = await _surface.GetVideoPreviewDurationAsync();
            }
            if (_trimVideoDuration > 0)
            {
                _trimStart = 0;
                _trimEnd = _trimVideoDuration;
                UpdateTrimTrack();
                UpdateTrimRangeLabel();
            }
        }
        catch (Exception ex)
        {
            LogApplicationException("Loading saved video preview", ex);
            ShowCopyableErrorToast("The recording was saved, but its preview could not be loaded.", ex.ToString());
        }
    }

    private void TrimTrackCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTrimTrack();

    private async void TrimStartThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_trimVideoDuration <= 0) return;
        var usableWidth = Math.Max(1, TrimTrackCanvas.ActualWidth - TrimStartThumb.Width);
        _trimStart = Math.Clamp(_trimStart + e.HorizontalChange / usableWidth * _trimVideoDuration, 0, _trimEnd - 0.04);
        UpdateTrimTrack();
        UpdateTrimRangeLabel();
        if (_surface is not null) await _surface.SeekVideoPreviewAsync(_trimStart);
    }

    private async void TrimEndThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_trimVideoDuration <= 0) return;
        var usableWidth = Math.Max(1, TrimTrackCanvas.ActualWidth - TrimEndThumb.Width);
        _trimEnd = Math.Clamp(_trimEnd + e.HorizontalChange / usableWidth * _trimVideoDuration, _trimStart + 0.04, _trimVideoDuration);
        UpdateTrimTrack();
        UpdateTrimRangeLabel();
        if (_surface is not null) await _surface.SeekVideoPreviewAsync(_trimEnd);
    }

    private void TrimTrackCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_trimVideoDuration <= 0) return;
        var ratio = Math.Clamp((e.GetPosition(TrimTrackCanvas).X - TrimStartThumb.Width / 2) /
            Math.Max(1, TrimTrackCanvas.ActualWidth - TrimStartThumb.Width), 0, 1);
        var value = ratio * _trimVideoDuration;
        var movingStart = Math.Abs(value - _trimStart) <= Math.Abs(value - _trimEnd);
        if (movingStart)
            _trimStart = Math.Clamp(value, 0, _trimEnd - 0.04);
        else
            _trimEnd = Math.Clamp(value, _trimStart + 0.04, _trimVideoDuration);
        UpdateTrimTrack();
        UpdateTrimRangeLabel();
        if (_surface is not null) _ = _surface.SeekVideoPreviewAsync(movingStart ? _trimStart : _trimEnd);
    }

    private void UpdateTrimTrack()
    {
        var width = TrimTrackCanvas.ActualWidth;
        if (width <= 0) return;
        var usableWidth = Math.Max(0, width - TrimStartThumb.Width);
        var startX = usableWidth * (_trimVideoDuration > 0 ? _trimStart / _trimVideoDuration : 0);
        var endX = usableWidth * (_trimVideoDuration > 0 ? _trimEnd / _trimVideoDuration : 1);
        TrimTrack.Width = width;
        Canvas.SetLeft(TrimStartThumb, startX);
        Canvas.SetLeft(TrimEndThumb, endX);
        Canvas.SetLeft(TrimSelectedTrack, startX + TrimStartThumb.Width / 2);
        TrimSelectedTrack.Width = Math.Max(0, endX - startX);
    }

    private void UpdateTrimRangeLabel() => TrimRangeLabel.Text =
        $"{FormatTrimTime(_trimStart)} – {FormatTrimTime(_trimEnd)}";

    private static string FormatTrimTime(double seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"mm\:ss\.f");

    private async void PlayTrimButton_Click(object sender, RoutedEventArgs e)
    {
        if (_surface is not null && _trimVideoDuration > 0)
            await _surface.PlayVideoPreviewRangeAsync(_trimStart, _trimEnd);
    }

    private async void SaveTrimButton_Click(object sender, RoutedEventArgs e)
    {
        if (_trimVideoPath is null || _trimVideoDuration <= 0 || _surface is null) return;
        var start = _trimStart;
        var end = _trimEnd;
        if (end - start < 0.05)
        {
            ShowToast("Choose a trim range longer than one frame.", warning: true);
            return;
        }
        var sourcePath = _trimVideoPath;
        var saveDialog = new SaveFileDialog
        {
            Title = "Save trimmed video",
            Filter = "MP4 video (*.mp4)|*.mp4",
            DefaultExt = ".mp4",
            AddExtension = true,
            OverwritePrompt = false,
            InitialDirectory = Path.GetDirectoryName(sourcePath),
            FileName = Path.GetFileName(sourcePath)
        };
        if (saveDialog.ShowDialog(this) != true) return;
        var destinationPath = Path.GetFullPath(saveDialog.FileName);
        if (File.Exists(destinationPath))
        {
            var isSameFileName = string.Equals(Path.GetFileName(destinationPath), Path.GetFileName(sourcePath), StringComparison.OrdinalIgnoreCase);
            var prompt = isSameFileName
                ? $"'{Path.GetFileName(destinationPath)}' already exists. Replace it with the trimmed video?"
                : $"'{destinationPath}' already exists. Replace it?";
            if (MessageBox.Show(this, prompt, "Confirm overwrite", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
        }
        var temporaryPath = Path.Combine(Path.GetDirectoryName(destinationPath)!, $".{Path.GetFileNameWithoutExtension(destinationPath)}.trim-{Guid.NewGuid():N}.mp4");
        try
        {
            SaveTrimButton.IsEnabled = false;
            SetBusy("Saving trimmed video...");
            await Dispatcher.Yield(DispatcherPriority.Render);
            var ffmpeg = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "bin", "ffmpeg.exe");
            if (!File.Exists(ffmpeg)) ffmpeg = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "win-x64", "ffmpeg.exe");
            if (!File.Exists(ffmpeg)) ffmpeg = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe");
            if (!File.Exists(ffmpeg)) ffmpeg = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
            if (!File.Exists(ffmpeg)) throw new FileNotFoundException("FFmpeg is missing from the application folder.");
            var info = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-y", "-hide_banner", "-loglevel", "error", "-ss", start.ToString(System.Globalization.CultureInfo.InvariantCulture), "-i", sourcePath, "-t", (end - start).ToString(System.Globalization.CultureInfo.InvariantCulture), "-map", "0:v:0", "-map", "0:a?", "-c:v", "h264_mf", "-hw_encoding", "0", "-rate_control", "quality", "-scenario", "archive", "-quality", "18", "-pix_fmt", "nv12", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", temporaryPath }) info.ArgumentList.Add(arg);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("FFmpeg could not be started.");
            var errorsTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var errors = await errorsTask;
            if (process.ExitCode != 0) throw new InvalidOperationException($"Could not trim video: {errors}");
            await _surface.UnloadVideoPreviewAsync();
            await MoveTrimmedFileWithRetryAsync(temporaryPath, destinationPath);
            await ShowSavedVideoPreviewAsync(destinationPath);
            FooterLabel.Text = $"Trimmed and saved · {destinationPath}";
        }
        catch (Exception ex)
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch { }
            ShowErrorDialog(ex, "Unable to trim video");
        }
        finally
        {
            SetBusy(null);
            SaveTrimButton.IsEnabled = true;
        }
    }

    private static async Task MoveTrimmedFileWithRetryAsync(string sourcePath, string destinationPath)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 10 && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(300);
            }
        }
    }

    private async Task ScanRedirectLinksAsync(HtmlChecklistItem item, int scanGeneration)
    {
        try
        {
            var links = await Task.Run(() => RedirectScanner.Scan(item.Path));
            await Dispatcher.InvokeAsync(() =>
            {
                if (scanGeneration != _redirectScanGeneration) return;
                _redirectLinks = links;
                OpenRedirectButton.IsEnabled = links.Count > 0;
            });
        }
        catch (Exception ex)
        {
            LogApplicationException($"Scanning redirect links: {item.Path}", ex);
        }
    }

    private async void RefreshHtml_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is not null || _surface is null || _loadingChecklistItem) return;
        OpenButton.IsEnabled = false;
        RefreshHtmlButton.IsEnabled = false;
        OpenExternalButton.IsEnabled = false;
        OpenRedirectButton.IsEnabled = false;
        RecordButton.IsEnabled = false;
        try
        {
            SetBusy("Refreshing HTML...");
            ResumePlayable();
            await RefreshHtmlForRecordingAsync();
            FooterLabel.Text = _sourcePath is null ? "Ready" : $"Loaded: {_sourcePath}";
        }
        catch (Exception ex)
        {
            ShowErrorDialog(ex, "Unable to refresh HTML");
        }
        finally
        {
            SetBusy(null);
            OpenButton.IsEnabled = true;
            RefreshHtmlButton.IsEnabled = true;
            OpenExternalButton.IsEnabled = _sourcePath is not null && File.Exists(_sourcePath);
            OpenRedirectButton.IsEnabled = _redirectLinks.Count > 0;
            RecordButton.IsEnabled = true;
        }
    }

    private void OpenExternal_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is not null || _sourcePath is null || !File.Exists(_sourcePath)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _sourcePath,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ShowErrorDialog(ex, "Unable to open HTML in the default browser");
        }
    }

    private void OpenRedirect_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is not null || _redirectLinks.Count == 0) return;
        if (_redirectLinks.Count == 1)
        {
            OpenRedirectUrl(_redirectLinks[0].Url);
            return;
        }

        var menu = new ContextMenu
        {
            Style = (Style)FindResource("DarkRedirectContextMenuStyle"),
            Background = new SolidColorBrush(Color.FromRgb(25, 29, 39)),
            Foreground = new SolidColorBrush(Color.FromRgb(242, 243, 247)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(52, 57, 71)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4)
        };
        foreach (var link in _redirectLinks)
        {
            var item = new MenuItem { Header = $"{link.Host} · {link.Url}", ToolTip = link.Url, Tag = link.Url };
            item.Click += (_, _) => OpenRedirectUrl((string)item.Tag);
            menu.Items.Add(item);
        }
        menu.PlacementTarget = OpenRedirectButton;
        menu.IsOpen = true;
    }

    private void OpenRedirectUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ShowErrorDialog(ex, "Unable to open redirect in the default browser");
        }
    }

    private void RecordingDatePicker_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is DatePicker datePicker && e.OriginalSource is DependencyObject source &&
            FindVisualParent<DatePickerTextBox>(source) is not null)
        {
            datePicker.IsDropDownOpen = true;
        }
    }

    private static T? FindVisualParent<T>(DependencyObject child) where T : DependencyObject
    {
        for (var current = child; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is T match) return match;
        return null;
    }
    private async void RemoveHtml_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is not null || (sender as FrameworkElement)?.Tag is not HtmlChecklistItem item) return;
        if (MessageBox.Show(this, $"Remove '{item.DisplayName}' from the checklist? Its timestamps and saved progress will also be removed from this session.",
                "Remove HTML", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        var wasSelected = ReferenceEquals(ChecklistList.SelectedItem, item);
        _checklist.Remove(item);
        UpdateChecklistProgress();
        if (!wasSelected) return;
        _loadingChecklistItem = true;
        ChecklistList.SelectedItem = ChecklistList.Items.Cast<HtmlChecklistItem>().FirstOrDefault();
        _loadingChecklistItem = false;
        UpdateTaskStartAvailability();
        if (ChecklistList.SelectedItem is HtmlChecklistItem next) await LoadChecklistItemAsync(next);
        else
        {
            _redirectScanGeneration++;
            _sourcePath = null;
            OpenExternalButton.IsEnabled = false;
            _redirectLinks = [];
            OpenRedirectButton.IsEnabled = false;
            if (_surface is not null) { ResumePlayable(); await _surface.LoadHtmlAsync(DemoHtml); }
            FooterLabel.Text = "Ready";
        }
    }

    private void UpdateChecklistProgress()
    {
        UpdateTaskStartAvailability();
        ChecklistProgressLabel.Text = _checklist.Count == 0
            ? "No HTMLs added"
            : $"{_checklist.Count(item => item.IsCompleted)} / {_checklist.Count} recorded";
        UpdateTimestampActionAvailability();
        MarkSessionChanged();
    }
    private async void Record_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is null)
        {
            if (string.IsNullOrWhiteSpace(GameNameBox.Text))
            {
                MessageBox.Show(this, "Enter the game name before recording.", "Game name required",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                GameNameBox.Focus();
                return;
            }
            _recordingGameName = GameNameBox.Text.Trim();
            GameNameBox.IsEnabled = false;
            try
            {
                if (_surface is null) throw new InvalidOperationException("The browser surface is not ready.");
                _trimVideoPath = null;
                VideoTrimPanel.Visibility = Visibility.Collapsed;
                ResetAutoScroll();
                var fps = FrameRateBox.SelectedIndex == 0 ? 30 : 60;
                _recordingFps = fps;
                RotatePreviewButton.IsEnabled = false;
                _surface.ResetPerformanceMetrics();
                await _surface.SetFrameRateAsync(fps);
                ResumePlayable();
                SetBusy("Refreshing playable...");
                await RefreshHtmlForRecordingAsync();
                SetBusy("Waiting for first frame...");
                await _surface.WaitForFrameAsync();
                _recordingStartedAt = DateTime.Now;
                _recordingChecklistItem = ChecklistList.SelectedItem as HtmlChecklistItem;
                OpenButton.IsEnabled = false;
                RefreshHtmlButton.IsEnabled = false;
                OpenExternalButton.IsEnabled = false;
                OpenRedirectButton.IsEnabled = false;
                using var firstFrame = _surface.GetLatestFrame()
                    ?? throw new InvalidOperationException("The HTML surface has not rendered its first frame yet.");
                SetBusy("Starting recording...");
                _recorder = await Mp4Recorder.CreateAsync((uint)Environment.ProcessId, fps,
                    _surface.Width, _surface.Height, firstFrame);
                UpdateTaskStartAvailability();
                if (_recordingChecklistItem is { } item)
                {
                    foreach (var activeTask in _checklist.Where(candidate =>
                                 candidate.TaskStartedAt.HasValue && !candidate.TaskEndedAt.HasValue &&
                                 !ReferenceEquals(candidate, item)))
                    {
                        activeTask.EndTaskForRecording(_recordingStartedAt);
                    }

                    UpdateTaskStartAvailability();
                    if (item.TaskStartedAt is null || item.TaskEndedAt.HasValue)
                        item.StartTask(_recordingStartedAt);
                    UpdateTaskStartAvailability();
                    MarkSessionChanged();
                }
                RecordButton.Content = "Stop";
                RecordButton.Background = System.Windows.Media.Brushes.DarkRed;
                CancelRecordingButton.Visibility = Visibility.Visible;
                RecordingTimerLabel.Text = FormatRecordingDuration(_recorder.Elapsed);
                RecordingTimerLabel.Visibility = Visibility.Visible;
                _recordingTimer.Start();
                FooterLabel.Text = $"Recording · {fps} fps · quality {_recorder.EncoderQuality} · native {_surface.Width} X {_surface.Height} · " +
                    (_recorder.UsesHardwareEncoding ? "hardware encoder" : "software encoder");
                SetBusy(null);
            }
            catch (Exception ex)
            {
                SetBusy(null);
                _recorder?.Dispose();
                _recorder = null;
                RotatePreviewButton.IsEnabled = _surface is not null;
                if (_surface is not null) await _surface.SetFrameRateAsync(30);
                UpdateTaskStartAvailability();
                _recordingChecklistItem = null;
                _recordingGameName = null;
                GameNameBox.IsEnabled = true;
                OpenButton.IsEnabled = true;
                RefreshHtmlButton.IsEnabled = true;
                OpenExternalButton.IsEnabled = _sourcePath is not null && File.Exists(_sourcePath);
                OpenRedirectButton.IsEnabled = _redirectLinks.Count > 0;
                ShowErrorDialog(ex, "Unable to start recording");
            }
            return;
        }

        RecordButton.IsEnabled = false;
        CancelRecordingButton.Visibility = Visibility.Collapsed;
        ResetAutoScroll();
        _recordingTimer.Stop();
        var recordingDuration = _recorder.Elapsed;
        var performanceReported = false;
        RecordingTimerLabel.Text = FormatRecordingDuration(recordingDuration);
        try
        {
            SetBusy("Finalizing MP4...");
            if (_surface is not null) await _surface.PausePageAsync();
            FooterLabel.Text = $"Recording finished · {FormatRecordingDuration(recordingDuration)} · preparing MP4";
            var completedFile = await _recorder.StopAsync();
            WriteRecordingPerformanceReport(recordingDuration);
            performanceReported = true;
            var videosFolder = GetDefaultVideoSaveFolder();
            Directory.CreateDirectory(videosFolder);
            var saveFolder = _recordingChecklistItem?.VideoSaveFolderPath;
            if (string.IsNullOrWhiteSpace(saveFolder) || !Directory.Exists(saveFolder))
            {
                saveFolder = videosFolder;
                if (_recordingChecklistItem is not null)
                {
                    var htmlFolderName = BuildVideoFolderName(_recordingChecklistItem.Path, _recordingGameName ?? GameNameBox.Text);
                    var folderDialog = new OpenFolderDialog
                    {
                        Title = $"Choose a parent folder for {htmlFolderName}",
                        InitialDirectory = videosFolder
                    };
                    var parentFolder = folderDialog.ShowDialog(this) == true
                        ? folderDialog.FolderName
                        : videosFolder;
                    saveFolder = Path.Combine(parentFolder, htmlFolderName);
                    Directory.CreateDirectory(saveFolder);
                    _recordingChecklistItem.SetVideoSaveFolder(saveFolder);
                    MarkSessionChanged();
                }
            }
            var fileName = BuildRecordingFileName();
            var dialog = new SaveFileDialog
            {
                Title = "Save completed recording",
                Filter = "MP4 video (*.mp4)|*.mp4",
                DefaultExt = ".mp4",
                AddExtension = true,
                OverwritePrompt = true,
                InitialDirectory = saveFolder,
                FileName = fileName
            };
            SetBusy(null);
            if (dialog.ShowDialog(this) != true)
            {
                _recorder.CleanupTemporaryFiles();
                FooterLabel.Text = "Recording discarded";
                return;
            }
            var destination = dialog.FileName;
            SetBusy("Saving MP4...");
            await Dispatcher.Yield(DispatcherPriority.Render);
            if (string.Equals(Path.GetPathRoot(completedFile), Path.GetPathRoot(destination), StringComparison.OrdinalIgnoreCase))
                File.Move(completedFile, destination, overwrite: true);
            else
            {
                File.Copy(completedFile, destination, overwrite: true);
                File.Delete(completedFile);
            }
            _recorder.CleanupTemporaryFiles();
            if (_recordingChecklistItem is not null)
            {
                _recordingChecklistItem.MarkRecorded(destination);
                UpdateChecklistProgress();
            }
            await ShowSavedVideoPreviewAsync(destination);
            FooterLabel.Text = $"Saved · {FormatRecordingDuration(recordingDuration)} · {destination}";
            if (_dropboxLinkService.IsDropboxPath(destination))
                StartDropboxFolderLinkSync(destination, _recordingChecklistItem);
        }
        catch (Exception ex)
        {
            FooterLabel.Text = $"Recording failed · {FormatRecordingDuration(recordingDuration)}";
            ShowErrorDialog(ex, "Unable to finish recording");
        }
        finally
        {
            SetBusy(null);
            if (!performanceReported) WriteRecordingPerformanceReport(recordingDuration);
            _recorder?.Dispose();
            _recorder = null;
            if (_surface is not null) await _surface.SetFrameRateAsync(30);
            UpdateTaskStartAvailability();
            _recordingChecklistItem = null;
            _recordingGameName = null;
            GameNameBox.IsEnabled = true;
            OpenButton.IsEnabled = true;
            RefreshHtmlButton.IsEnabled = true;
            OpenExternalButton.IsEnabled = _sourcePath is not null && File.Exists(_sourcePath);
            OpenRedirectButton.IsEnabled = _redirectLinks.Count > 0;
            RecordButton.Content = "Record";
            RecordButton.Background = (System.Windows.Media.Brush)FindResource("AccentBrush");
            RecordButton.IsEnabled = true;
            RotatePreviewButton.IsEnabled = _surface is not null;
            RecordingTimerLabel.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateRecordingTimer()
    {
        if (_recorder is not null)
            RecordingTimerLabel.Text = FormatRecordingDuration(_recorder.Elapsed);
    }

    private void WriteRecordingPerformanceReport(TimeSpan recordingDuration)
    {
        try
        {
            var reportPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PlayableRecorder", "recording-performance.log");
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
            var html = _recordingChecklistItem?.Path ?? _sourcePath ?? "(demo or unknown HTML)";
            var report = $"{DateTimeOffset.Now:O} | fps={_recordingFps} | duration={recordingDuration.TotalSeconds:F1}s | html={html}{Environment.NewLine}" +
                         $"  {_surface?.GetPerformanceSummary() ?? "CEF metrics unavailable"}{Environment.NewLine}" +
                         $"  {_recorder?.PerformanceSummary ?? "Recorder metrics unavailable"}{Environment.NewLine}";
            File.AppendAllText(reportPath, report);
        }
        catch (Exception ex)
        {
            LogApplicationException("Recording performance report", ex);
        }
    }

    private static string FormatRecordingDuration(TimeSpan duration) =>
        $"{(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}";

    private async void CancelRecording_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is null) return;
        ResetAutoScroll();
        ResetAutoScroll();
        _recordingTimer.Stop();
        var recordingDuration = _recorder.Elapsed;
        RecordButton.IsEnabled = false;
        CancelRecordingButton.IsEnabled = false;
        SetBusy("Discarding recording...");
        try
        {
            await _recorder.CancelAsync();
            _recorder.CleanupTemporaryFiles();
            FooterLabel.Text = "Recording discarded";
        }
        catch (Exception ex)
        {
            FooterLabel.Text = "Could not discard recording";
            ShowErrorDialog(ex, "Unable to cancel recording");
        }
        finally
        {
            SetBusy(null);
            WriteRecordingPerformanceReport(recordingDuration);
            _recorder?.Dispose();
            _recorder = null;
            if (_surface is not null) await _surface.SetFrameRateAsync(30);
            UpdateTaskStartAvailability();
            _recordingChecklistItem = null;
            _recordingGameName = null;
            GameNameBox.IsEnabled = true;
            OpenButton.IsEnabled = true;
            RefreshHtmlButton.IsEnabled = true;
            OpenExternalButton.IsEnabled = _sourcePath is not null && File.Exists(_sourcePath);
            OpenRedirectButton.IsEnabled = _redirectLinks.Count > 0;
            RecordButton.Content = "Record";
            RecordButton.Background = (System.Windows.Media.Brush)FindResource("AccentBrush");
            RecordButton.IsEnabled = true;
            RotatePreviewButton.IsEnabled = _surface is not null;
            CancelRecordingButton.Visibility = Visibility.Collapsed;
            CancelRecordingButton.IsEnabled = true;
            RecordingTimerLabel.Visibility = Visibility.Collapsed;
        }
    }

    private void BrowserPreview_MouseMove(object sender, MouseEventArgs e)
    {
        var (x, y) = GetBrowserPoint(e.GetPosition(BrowserPreview));
        var modifiers = GetModifiers();
        if (_previewCapturedAsTouch)
        {
            _surface?.SendPreviewTouch(CefSharp.Enums.TouchEventType.Moved, x, y);
            return;
        }
        if (e.LeftButton == MouseButtonState.Pressed) modifiers |= CefEventFlags.LeftMouseButton;
        if (e.MiddleButton == MouseButtonState.Pressed) modifiers |= CefEventFlags.MiddleMouseButton;
        if (e.RightButton == MouseButtonState.Pressed) modifiers |= CefEventFlags.RightMouseButton;
        _surface?.SendMouseMove(x, y, modifiers);
    }

    private void BrowserPreview_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_previewPointerCaptured) _surface?.SendMouseLeave();
    }

    private void BrowserPreview_MouseDown(object sender, MouseButtonEventArgs e)
    {
        BrowserPreview.Focus();
        _surface?.Focus(true);
        var (x, y) = GetBrowserPoint(e.GetPosition(BrowserPreview));
        _previewCapturedButton = ToCefButton(e.ChangedButton);
        _previewPointerCaptured = Mouse.Capture(BrowserPreview, CaptureMode.Element);
        _previewCapturedAsTouch = _previewUsesTouchInput && e.ChangedButton == MouseButton.Left;
        if (_previewCapturedAsTouch)
            _surface?.SendPreviewTouch(CefSharp.Enums.TouchEventType.Pressed, x, y);
        else
            _surface?.SendMouseButton(x, y, _previewCapturedButton, released: false, clickCount: 1, GetModifiers());
        e.Handled = true;
    }

    private void BrowserPreview_MouseUp(object sender, MouseButtonEventArgs e)
    {
        var (x, y) = GetBrowserPoint(e.GetPosition(BrowserPreview));
        if (_previewCapturedAsTouch)
            _surface?.SendPreviewTouch(CefSharp.Enums.TouchEventType.Released, x, y);
        else
            _surface?.SendMouseButton(x, y, ToCefButton(e.ChangedButton), released: true, clickCount: 1, GetModifiers());
        _previewCapturedAsTouch = false;
        _previewPointerCaptured = false;
        if (Mouse.Captured == BrowserPreview) Mouse.Capture(null);
        e.Handled = true;
    }

    private void BrowserPreview_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_previewPointerCaptured) return;
        _previewPointerCaptured = false;
        var (x, y) = GetBrowserPoint(e.GetPosition(BrowserPreview));
        if (_previewCapturedAsTouch)
            _surface?.SendPreviewTouch(CefSharp.Enums.TouchEventType.Released, x, y);
        else
            _surface?.SendMouseButton(x, y, _previewCapturedButton, released: true, clickCount: 1, GetModifiers());
        _previewCapturedAsTouch = false;
    }

    private void PreviewInputMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _previewUsesTouchInput = PreviewInputModeCombo.SelectedIndex == 1;
    }

    private void BrowserPreview_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        var (x, y) = GetBrowserPoint(e.GetPosition(BrowserPreview));
        if (_previewUsesTouchInput)
            _surface?.SendPinchZoom(x, y, e.Delta);
        else
            _surface?.SendMouseWheel(x, y, e.Delta, GetModifiers());
        e.Handled = true;
    }

    private void BrowserPreview_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var virtualKey = KeyInterop.VirtualKeyFromKey(key);
        var message = e.Key == Key.System ? 0x0104 : 0x0100;
        _surface?.SendKey(message, virtualKey, GetKeyMessageFlags(virtualKey, keyUp: false, isSystemKey: e.Key == Key.System));
        e.Handled = !ShouldAllowTextComposition(key, Keyboard.Modifiers);
    }

    private void BrowserPreview_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var virtualKey = KeyInterop.VirtualKeyFromKey(key);
        var message = e.Key == Key.System ? 0x0105 : 0x0101;
        _surface?.SendKey(message, virtualKey, GetKeyMessageFlags(virtualKey, keyUp: true, isSystemKey: e.Key == Key.System));
        e.Handled = true;
    }

    private void BrowserPreview_TextInput(object sender, TextCompositionEventArgs e)
    {
        foreach (var character in e.Text)
            _surface?.SendCharacter(character, GetModifiers());
        e.Handled = true;
    }

    private static bool ShouldAllowTextComposition(Key key, ModifierKeys modifiers)
    {
        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0) return false;
        return key is not (Key.Back or Key.Tab or Key.Enter or Key.Escape or Key.Delete or Key.Insert or
            Key.Home or Key.End or Key.PageUp or Key.PageDown or Key.Left or Key.Right or Key.Up or Key.Down or
            Key.PrintScreen or Key.Pause or Key.CapsLock or Key.NumLock or Key.Scroll or
            Key.F1 or Key.F2 or Key.F3 or Key.F4 or Key.F5 or Key.F6 or Key.F7 or Key.F8 or
            Key.F9 or Key.F10 or Key.F11 or Key.F12 or Key.F13 or Key.F14 or Key.F15 or Key.F16 or
            Key.F17 or Key.F18 or Key.F19 or Key.F20 or Key.F21 or Key.F22 or Key.F23 or Key.F24);
    }

    private static int GetKeyMessageFlags(int virtualKey, bool keyUp, bool isSystemKey)
    {
        uint scanCode = 0;
        try
        {
            scanCode = MapVirtualKey((uint)virtualKey, MapVirtualKeyToScanCode);
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }

        uint flags = 1 | ((scanCode & 0xFF) << 16);
        if (IsExtendedVirtualKey(virtualKey)) flags |= 1u << 24;
        if (isSystemKey) flags |= 1u << 29;
        if (keyUp) flags |= (1u << 30) | (1u << 31);
        return unchecked((int)flags);
    }

    private static bool IsExtendedVirtualKey(int virtualKey) => virtualKey is
        0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or
        0x2D or 0x2E or 0x2C or 0x5B or 0x5C or 0x5D or 0x6F or 0x90 or 0xA3 or 0xA5;

    private (int X, int Y) GetBrowserPoint(Point point)
    {
        var width = Math.Max(1, BrowserPreview.ActualWidth);
        var height = Math.Max(1, BrowserPreview.ActualHeight);
        var viewportWidth = _surface?.ViewportWidth ?? 360;
        var viewportHeight = _surface?.ViewportHeight ?? 640;
        return (
            Math.Clamp((int)(point.X / width * viewportWidth), 0, viewportWidth - 1),
            Math.Clamp((int)(point.Y / height * viewportHeight), 0, viewportHeight - 1));
    }

    private static CefEventFlags GetModifiers()
    {
        var modifiers = Keyboard.Modifiers;
        var flags = CefEventFlags.None;
        if ((modifiers & ModifierKeys.Shift) != 0) flags |= CefEventFlags.ShiftDown;
        if ((modifiers & ModifierKeys.Control) != 0) flags |= CefEventFlags.ControlDown;
        if ((modifiers & ModifierKeys.Alt) != 0) flags |= CefEventFlags.AltDown;
        return flags;
    }

    private static MouseButtonType ToCefButton(MouseButton button) => button switch
    {
        MouseButton.Left => MouseButtonType.Left,
        MouseButton.Right => MouseButtonType.Right,
        MouseButton.Middle => MouseButtonType.Middle,
        _ => MouseButtonType.Left
    };

    private async Task InitializeAudioOutputsAsync()
    {
        IReadOnlyList<AudioOutputDevice> devices;
        var savedId = ReadAudioOutputPreference();
        try
        {
            devices = await Task.Run(AudioOutputRouter.GetOutputDevices);
        }
        catch (Exception ex)
        {
            if (_browserShutdown) return;
            _audioOutputRouterError = ex.Message;
            AudioOutputBox.ItemsSource = new[] { new AudioOutputDevice(null, "Unable to scan audio devices") };
            AudioOutputBox.ToolTip = $"Could not enumerate Windows audio output devices: {ex.Message}";
            AudioOutputBox.IsEnabled = true;
            return;
        }

        if (_browserShutdown) return;
        _loadingAudioOutputs = true;
        AudioOutputBox.ItemsSource = new[] { new AudioOutputDevice(null, "System default") }.Concat(devices).ToArray();
        _selectedAudioOutput = devices.FirstOrDefault(device => string.Equals(device.Id, savedId, StringComparison.Ordinal))
            ?? (AudioOutputDevice)AudioOutputBox.Items[0];
        AudioOutputBox.SelectedItem = _selectedAudioOutput;
        AudioOutputBox.IsEnabled = false;

        if (devices.Count == 0)
            AudioOutputBox.ToolTip = "Windows did not report any active audio output devices.";

        _audioOutputRouter = new AudioOutputRouter();
        try
        {
            var router = _audioOutputRouter;
            var selectedId = _selectedAudioOutput.Id;
            await Task.Run(() => router.SetOutputDevice(selectedId));
            if (_browserShutdown)
            {
                router.Dispose();
                return;
            }
            _audioOutputRouterError = null;
            _audioOutputRefreshTimer.Start();
        }
        catch (Exception ex)
        {
            _audioOutputRouterError = ex.ToString();
            AudioOutputBox.ToolTip = $"Audio devices were scanned, but Windows app routing could not be initialized: {ex.Message}";
            ShowCopyableErrorToast($"Windows app audio routing could not be initialized. {ex.Message}", ex.ToString());
        }
        finally
        {
            _loadingAudioOutputs = false;
            AudioOutputBox.IsEnabled = true;
        }

    }

    private void AudioOutputBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingAudioOutputs || AudioOutputBox.SelectedItem is not AudioOutputDevice device) return;
        try
        {
            if (_audioOutputRouter is null)
                throw new InvalidOperationException(_audioOutputRouterError ?? "The Windows app audio router could not be initialized.");
            _audioOutputRouter.SetOutputDevice(device.Id);
            _selectedAudioOutput = device;
            SaveAudioOutputPreference(device.Id);
            _audioOutputRefreshTimer.Start();
            ShowToast($"Windows saved {device.Name} as this app's audio output. Restart currently playing audio to apply it.");
        }
        catch (Exception ex)
        {
            try { SaveAudioOutputPreference(_selectedAudioOutput?.Id); }
            catch { }
            RestoreAudioOutputSelection();
            ShowCopyableErrorToast($"Could not route app audio to {device.Name}. {ex.Message}", ex.ToString());
        }
    }

    private static string? ReadAudioOutputPreference()
    {
        try
        {
            var deviceId = File.ReadAllText(AudioOutputPreferencePath).Trim();
            return string.IsNullOrEmpty(deviceId) ? null : deviceId;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static void SaveAudioOutputPreference(string? deviceId)
    {
        var directory = Path.GetDirectoryName(AudioOutputPreferencePath)!;
        Directory.CreateDirectory(directory);
        File.WriteAllText(AudioOutputPreferencePath, deviceId ?? string.Empty);
    }

    private void RestoreAudioOutputSelection()
    {
        _loadingAudioOutputs = true;
        AudioOutputBox.SelectedItem = _selectedAudioOutput ?? AudioOutputBox.Items[0];
        _loadingAudioOutputs = false;
    }

    private string BuildRecordingFileName()
    {
        var gameName = new string((_recordingGameName ?? GameNameBox.Text)
            .Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant)
            .ToArray());
        if (string.IsNullOrWhiteSpace(gameName)) gameName = "game";

        var iterationDigits = new string(IterationBox.Text.Where(char.IsDigit).ToArray());
        var iteration = int.TryParse(iterationDigits, out var parsedIteration) ? parsedIteration : 1;
        var iterationText = iteration.ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
        var recordingDate = RecordingDatePicker.SelectedDate ?? DateTime.Today;
        var outcomeCode = (OutcomeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "01";
        var outcomeSuffix = outcomeCode switch
        {
            "01" => "_win",
            "02" => "_fail",
            _ => string.Empty
        };
        return $"{gameName}_{recordingDate:MMddyyyy}_{iterationText}{outcomeSuffix}.mp4";
    }

    private static string BuildVideoFolderName(string htmlPath, string gameName)
    {
        var htmlName = Path.GetFileNameWithoutExtension(htmlPath);
        var gameNamePart = new string(gameName
            .Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant)
            .ToArray());
        if (string.IsNullOrWhiteSpace(gameNamePart)) gameNamePart = "game";
        return $"{htmlName}-{gameNamePart}";
    }
    private static string GetAvailablePath(string folder, string fileName)
    {
        var candidate = Path.Combine(folder, fileName);
        if (!File.Exists(candidate)) return candidate;
        var name = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var suffix = 2; ; suffix++)
        {
            candidate = Path.Combine(folder, $"{name}-{suffix}{extension}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    private static string GetDefaultVideoSaveFolder()
    {
        try
        {
            var configuredFolder = File.ReadAllText(DefaultVideoSaveFolderPath).Trim();
            if (!string.IsNullOrWhiteSpace(configuredFolder) && Directory.Exists(configuredFolder))
                return configuredFolder;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return GetFallbackVideoSaveFolder();
    }

    private static string GetFallbackVideoSaveFolder()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userProfile))
            userProfile = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(userProfile, "Videos", "PlayableShowcase");
    }

    private const string DemoHtml = """
        <!doctype html><html><head><meta name="viewport" content="width=device-width,initial-scale=1">
        <style>*{box-sizing:border-box}body{margin:0;height:100vh;display:grid;place-items:center;background:radial-gradient(circle at 30% 20%,#5939b9,#17131f 60%);font:16px system-ui;color:white}.card{text-align:center;padding:32px}button{border:0;border-radius:999px;background:#fff;color:#35246f;padding:14px 24px;margin:6px;font-weight:700;font-size:16px}small{display:block;color:#c9bdf5;margin-top:20px}</style>
        <script>function playTestTone(){const c=new AudioContext(),o=c.createOscillator(),g=c.createGain();g.gain.value=.12;o.frequency.value=440;o.connect(g);g.connect(c.destination);o.start();o.stop(c.currentTime+2.5);setTimeout(()=>c.close(),2800)}</script></head>
        <body><div class="card"><h1>Make it move.</h1><button onclick="this.textContent='Nice!'">Try an interaction</button><button onclick="playTestTone()">Play 2.5s sound</button><small>Portrait HTML preview · 9:16</small></div></body></html>
        """;
}

