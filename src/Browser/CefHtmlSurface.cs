using CefSharp;
using CefSharp.Enums;
using CefSharp.Handler;
using CefSharp.OffScreen;
using CefSharp.Structs;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Buffers;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace PlayableRecorder;

internal sealed class CefHtmlSurface : IDisposable
{
    private const int PortraitWidth = 1080;
    private const int PortraitHeight = 1920;
    private const int PortraitViewportWidth = 360;
    private const int PortraitViewportHeight = 640;
    public const int DefaultPreviewWidth = PortraitWidth / 2;
    public const int DefaultPreviewHeight = PortraitHeight / 2;
    // A 360x640 or 640x360 logical viewport rendered at 3x for capture.
    public const float DeviceScaleFactor = 3;
    public int Width => _landscape ? PortraitHeight : PortraitWidth;
    public int Height => _landscape ? PortraitWidth : PortraitHeight;
    public int PreviewWidth => Width / 2;
    public int PreviewHeight => Height / 2;
    public int ViewportWidth => _landscape ? PortraitViewportHeight : PortraitViewportWidth;
    public int ViewportHeight => _landscape ? PortraitViewportWidth : PortraitViewportHeight;
    public bool IsLandscape => _landscape;
    private int FrameByteCount => Width * Height * 4;
    private static string VideoPreviewTempDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PlayableRecorder", "temp", "video-preview");
    private readonly object _frameLock = new();
    private SharedVideoFrame? _latestFrame;
    private long _frameSequence;
    private long _lastCopiedPreviewSequence = -1;
    private long _paintCount;
    private long _paintCopyTicks;
    private long _previewCopyCount;
    private long _previewCopyTicks;
    private byte[] _previewBuffer = new byte[DefaultPreviewWidth * DefaultPreviewHeight * 4];
    private volatile bool _landscape;
    private TaskCompletionSource? _orientationFrameReady;
    private string? _videoPreviewHtmlPath;
    private readonly HashSet<string> _temporaryVideoPreviewHtmlPaths = [];
    private readonly Queue<int> _pendingPinchZooms = new();
    private readonly CancellationTokenSource _pinchZoomCancellation = new();
    private bool _pinchZoomRunning;
    private readonly TaskCompletionSource _browserInitialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ChromiumWebBrowser _browser;
    private readonly ObsLocalFileHandler _localFileHandler = new();
    private readonly NavigationGuardState _navigationGuard = new();
    private readonly DispatcherTimer _autoScrollTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private double _autoScrollSpeed = 70;
    private long _autoScrollStartedAt;
    private bool _autoScrollTouchActive;
    private float _autoScrollTouchY;
    private long _autoScrollTouchCycle = -1;
    private const double AutoScrollTouchSegmentDistance = 300;
    public event Action<SharedVideoFrame>? FramePainted;
    public event Action<string, string>? NavigationBlocked;

    public CefHtmlSurface()
    {
        CleanupStaleVideoPreviewHtml();
        // Keep idle rendering at the common recording rate; raise it only for 60 fps captures.
        var settings = new BrowserSettings { WindowlessFrameRate = 30 };
        _browser = new ChromiumWebBrowser(
            "about:blank", settings, automaticallyCreateBrowser: false);
        if (!Cef.GetGlobalRequestContext().RegisterSchemeHandlerFactory("http", "absolute", _localFileHandler))
            throw new InvalidOperationException("CEF could not register the OBS-style local file handler.");
        _browser.LifeSpanHandler = new PopupBlocker(_navigationGuard);
        _browser.RequestHandler = new MainFrameNavigationBlocker(_navigationGuard);
        _browser.DisplayHandler = new ConsoleErrorLogger();
        _navigationGuard.Blocked += (kind, url) => NavigationBlocked?.Invoke(kind, url);
        _browser.Size = new System.Drawing.Size(ViewportWidth, ViewportHeight);
        _browser.DeviceScaleFactor = DeviceScaleFactor;
        _browser.BrowserInitialized += (_, _) => _browserInitialized.TrySetResult();
        _browser.Paint += OnPaint;
        _autoScrollTimer.Tick += AutoScrollTimer_Tick;
        _browser.CreateBrowser();
    }

    public async Task InitializeAsync()
    {
        await _browserInitialized.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    public Task LoadHtmlAsync(string html)
    {
        const string baseUrl = "https://playable-recorder.local/";
        _navigationGuard.SetDocumentUrl(baseUrl);
        return NavigateAsync(() => _browser.LoadHtml(html, baseUrl));
    }

    public Task LoadHtmlAsync(string html, string baseUrl)
    {
        _navigationGuard.SetDocumentUrl(baseUrl);
        return NavigateAsync(() => _browser.LoadHtml(html, baseUrl));
    }

    public async Task LoadVideoPreviewAsync(string path)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(VideoPreviewTempDirectory);
        var previewPath = Path.Combine(VideoPreviewTempDirectory, $"preview-{Guid.NewGuid():N}.html");
        var encodedVideoUri = System.Net.WebUtility.HtmlEncode(new Uri(fullPath, UriKind.Absolute).AbsoluteUri);
        var html = $$$"""<!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><style>html,body{margin:0;width:100%;height:100%;overflow:hidden;background:#08090c;color:#d3d6df;font:14px Segoe UI, sans-serif}video{display:block;width:100%;height:100%;object-fit:contain}#status{position:absolute;inset:0;display:grid;place-items:center;pointer-events:none}</style></head><body><video id="saved" controls controlslist="nofullscreen noplaybackrate nodownload noremoteplayback" disablepictureinpicture playsinline src="{{{encodedVideoUri}}}"></video><div id="status">Loading saved video...</div><script>const v=document.getElementById('saved'),s=document.getElementById('status');v.addEventListener('loadeddata',()=>s.remove());v.addEventListener('error',()=>{s.textContent='Video failed to load (media error '+(v.error?.code??'unknown')+').';console.error('Saved video preview failed',v.error);});window.trimPreview={duration:()=>v.duration||0,seek:t=>{v.pause();v.currentTime=Math.max(0,Math.min(v.duration||0,t));},play:(a,b)=>{v.pause();v.currentTime=a;v.play();v.ontimeupdate=()=>{if(v.currentTime>=b){v.pause();v.ontimeupdate=null;}};}};</script></body></html>""";

        try
        {
            _temporaryVideoPreviewHtmlPaths.Add(previewPath);
            await File.WriteAllTextAsync(previewPath, html);
            await LoadFileAsync(previewPath);
            _videoPreviewHtmlPath = previewPath;
        }
        catch
        {
            DeleteTemporaryVideoPreviewHtml(previewPath);
            throw;
        }
    }

    public async Task<double> GetVideoPreviewDurationAsync()
    {
        var result = await _browser.EvaluateScriptAsync("window.trimPreview?.duration() ?? 0");
        return result.Success && result.Result is not null
            ? Convert.ToDouble(result.Result, System.Globalization.CultureInfo.InvariantCulture)
            : 0;
    }

    public Task SeekVideoPreviewAsync(double seconds) =>
        _browser.EvaluateScriptAsync($"window.trimPreview?.seek({seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)})");

    public Task PlayVideoPreviewRangeAsync(double start, double end) =>
        _browser.EvaluateScriptAsync($"window.trimPreview?.play({start.ToString(System.Globalization.CultureInfo.InvariantCulture)},{end.ToString(System.Globalization.CultureInfo.InvariantCulture)})");

    public Task UnloadVideoPreviewAsync() => LoadHtmlAsync(
        "<!doctype html><html><body style='margin:0;background:#08090c'></body></html>",
        "https://playable-recorder.local/video-unloaded/");

    public Task LoadFileAsync(string path, bool useAbsoluteHandler = false)
    {
        var fullPath = Path.GetFullPath(path);
        string url;
        if (useAbsoluteHandler)
        {
            _localFileHandler.SetRootDirectory(Path.GetDirectoryName(fullPath)!);
            url = ToAbsoluteHandlerUrl(fullPath);
        }
        else
        {
            url = new Uri(fullPath).AbsoluteUri;
        }
        _navigationGuard.SetDocumentUrl(url);
        return NavigateAsync(() => _browser.Load(url));
    }

    private static string ToAbsoluteHandlerUrl(string path)
    {
        var normalizedPath = path.Replace('\\', '/');
        var escapedPath = Uri.EscapeDataString(normalizedPath)
            .Replace("%2F", "/", StringComparison.OrdinalIgnoreCase)
            .Replace("%3A", ":", StringComparison.OrdinalIgnoreCase);
        return $"http://absolute/{escapedPath}";
    }

    public async Task WaitForFrameAsync()
    {
        await _firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    public async Task SetLandscapeAsync(bool landscape)
    {
        if (_landscape == landscape) return;
        await InitializeAsync();
        SetAutoScroll(false, _autoScrollSpeed);
        _landscape = landscape;
        _previewBuffer = new byte[PreviewWidth * PreviewHeight * 4];
        _lastCopiedPreviewSequence = -1;
        var frameReady = _orientationFrameReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Cef.UIThreadTaskFactory.StartNew(() =>
        {
            _browser.DeviceScaleFactor = DeviceScaleFactor;
            _browser.Size = new System.Drawing.Size(ViewportWidth, ViewportHeight);
        });
        await frameReady.Task.WaitAsync(TimeSpan.FromSeconds(15));
        if (ReferenceEquals(_orientationFrameReady, frameReady)) _orientationFrameReady = null;
    }

    public async Task ReloadAsync(bool clearSessionStorage)
    {
        await InitializeAsync();
        SetHidden(false);

        if (clearSessionStorage)
        {
            try { await _browser.EvaluateScriptAsync("window.sessionStorage.clear();"); }
            catch { /* Some local documents do not expose session storage. */ }
        }

        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<LoadingStateChangedEventArgs>? handler = null;
        handler = (_, args) =>
        {
            if (!args.IsLoading) loaded.TrySetResult();
        };
        _browser.LoadingStateChanged += handler;
        try
        {
            _browser.GetBrowser().Reload(ignoreCache: true);
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await WaitForFrameAsync();
        }
        finally
        {
            _browser.LoadingStateChanged -= handler;
        }
    }

    public bool CopyLatestFrameTo(WriteableBitmap bitmap)
    {
        using var frame = GetLatestFrame();
        if (frame is null) return false;
        if (frame.Sequence == _lastCopiedPreviewSequence) return false;
        var started = Stopwatch.GetTimestamp();
        var source = frame.Buffer;
        for (var y = 0; y < PreviewHeight; y++)
        {
            var sourceOffset = y * 2 * Width * 4;
            var destinationOffset = y * PreviewWidth * 4;
            for (var x = 0; x < PreviewWidth; x++)
            {
                var sourcePixel = sourceOffset + x * 8;
                var destinationPixel = destinationOffset + x * 4;
                _previewBuffer[destinationPixel] = source[sourcePixel];
                _previewBuffer[destinationPixel + 1] = source[sourcePixel + 1];
                _previewBuffer[destinationPixel + 2] = source[sourcePixel + 2];
                _previewBuffer[destinationPixel + 3] = source[sourcePixel + 3];
            }
        }
        bitmap.WritePixels(new Int32Rect(0, 0, PreviewWidth, PreviewHeight), _previewBuffer, PreviewWidth * 4, 0);
        Interlocked.Increment(ref _previewCopyCount);
        Interlocked.Add(ref _previewCopyTicks, Stopwatch.GetTimestamp() - started);
        _lastCopiedPreviewSequence = frame.Sequence;
        return true;
    }

    public void ResetPerformanceMetrics()
    {
        Interlocked.Exchange(ref _paintCount, 0);
        Interlocked.Exchange(ref _paintCopyTicks, 0);
        Interlocked.Exchange(ref _previewCopyCount, 0);
        Interlocked.Exchange(ref _previewCopyTicks, 0);
    }

    public string GetPerformanceSummary()
    {
        var frequency = (double)Stopwatch.Frequency;
        var paintCount = Interlocked.Read(ref _paintCount);
        var previewCount = Interlocked.Read(ref _previewCopyCount);
        var paintMs = Interlocked.Read(ref _paintCopyTicks) * 1000d / frequency;
        var previewMs = Interlocked.Read(ref _previewCopyTicks) * 1000d / frequency;
        return $"CEF mode=standard paint, paints={paintCount}, paint-copy total={paintMs:F1} ms, preview copies={previewCount}, preview-copy total={previewMs:F1} ms";
    }

    public SharedVideoFrame? GetLatestFrame()
    {
        lock (_frameLock)
        {
            return _latestFrame?.AddReference();
        }
    }

    public void SetHidden(bool hidden)
    {
        if (_browser.IsBrowserInitialized)
            _browser.GetBrowser().GetHost().WasHidden(hidden);
    }

    public Task SetFrameRateAsync(int fps)
    {
        if (!_browser.IsBrowserInitialized) return Task.CompletedTask;
        var browser = _browser.GetBrowser();
        return Cef.UIThreadTaskFactory.StartNew(() =>
            browser.GetHost().WindowlessFrameRate = Math.Clamp(fps, 1, 60));
    }

    public void SetAutoScroll(bool enabled, double pixelsPerSecond)
    {
        _autoScrollSpeed = Math.Clamp(pixelsPerSecond, 20, 600);
        if (enabled && _browser.IsBrowserInitialized)
        {
            _autoScrollStartedAt = Stopwatch.GetTimestamp();
            _autoScrollTouchActive = false;
            _autoScrollTouchCycle = -1;
            _autoScrollTouchY = ViewportHeight / 2f;
            _autoScrollTimer.Start();
            return;
        }

        _autoScrollTimer.Stop();
        ReleaseAutoScrollTouch();
    }

    private void AutoScrollTimer_Tick(object? sender, EventArgs e)
    {
        if (!_browser.IsBrowserInitialized) return;

        var elapsedSeconds = (Stopwatch.GetTimestamp() - _autoScrollStartedAt) / (double)Stopwatch.Frequency;
        var cycleSeconds = AutoScrollTouchSegmentDistance / _autoScrollSpeed;
        var cycle = (long)(elapsedSeconds / cycleSeconds);
        var phaseSeconds = elapsedSeconds % cycleSeconds;
        if (_autoScrollTouchActive && cycle != _autoScrollTouchCycle)
        {
            _autoScrollTouchY = (float)(ViewportHeight / 2d - AutoScrollTouchSegmentDistance);
            SendAutoScrollTouchEvent(TouchEventType.Released, _autoScrollTouchY);
            _autoScrollTouchActive = false;
        }

        if (!_autoScrollTouchActive)
        {
            SendAutoScrollTouchEvent(TouchEventType.Pressed, ViewportHeight / 2f);
            _autoScrollTouchActive = true;
            _autoScrollTouchCycle = cycle;
        }

        var y = (float)(ViewportHeight / 2d - _autoScrollSpeed * phaseSeconds);
        if (Math.Abs(y - _autoScrollTouchY) >= 0.5f)
        {
            _autoScrollTouchY = y;
            SendAutoScrollTouchEvent(TouchEventType.Moved, y);
        }
    }

    private void ReleaseAutoScrollTouch()
    {
        if (!_autoScrollTouchActive || !_browser.IsBrowserInitialized) return;
        _autoScrollTouchActive = false;
        SendAutoScrollTouchEvent(TouchEventType.Released, _autoScrollTouchY);
    }

    private void SendAutoScrollTouchEvent(TouchEventType type, float y)
    {
        _browser.GetBrowser().GetHost().SendTouchEvent(new TouchEvent
        {
            Id = 0,
            X = ViewportWidth / 2f,
            Y = y,
            PointerType = PointerType.Touch,
            Type = type,
            Pressure = type == TouchEventType.Released ? 0 : 0.5f,
            Modifiers = CefEventFlags.None
        });
    }

    public async Task PausePageAsync()
    {
        if (!_browser.IsBrowserInitialized) return;
        try
        {
            await _browser.EvaluateScriptAsync("""
                (() => {
                  document.querySelectorAll('audio, video').forEach(media => media.pause());
                  document.getAnimations().forEach(animation => animation.pause());
                  window.dispatchEvent(new Event('playablerecorder:pause'));
                })();
                """);
        }
        catch
        {
            // Hiding the CEF browser below also suspends its visual updates.
        }
        SetHidden(true);
    }

    public void Focus(bool focused)
    {
        if (_browser.IsBrowserInitialized)
            _browser.GetBrowser().GetHost().SendFocusEvent(focused);
    }

    public void SendMouseMove(int x, int y, CefEventFlags modifiers)
    {
        if (_browser.IsBrowserInitialized)
            _browser.GetBrowser().GetHost().SendMouseMoveEvent(x, y, false, modifiers);
    }

    public void SendPreviewTouch(TouchEventType type, int x, int y, int id = 1)
    {
        if (!_browser.IsBrowserInitialized) return;
        _browser.GetBrowser().GetHost().SendTouchEvent(new TouchEvent
        {
            Id = id,
            X = x,
            Y = y,
            PointerType = PointerType.Touch,
            Type = type,
            Pressure = type == TouchEventType.Released ? 0 : 0.5f,
            Modifiers = CefEventFlags.None
        });
    }

    public void SendPinchZoom(int x, int y, int wheelDelta)
    {
        if (!_browser.IsBrowserInitialized || wheelDelta == 0) return;

        _pendingPinchZooms.Enqueue(Math.Sign(wheelDelta) * Math.Clamp(Math.Abs(wheelDelta), 30, 360));
        if (!_pinchZoomRunning)
            _ = RunPinchZoomQueueAsync(x, y);
    }

    private async Task RunPinchZoomQueueAsync(int x, int y)
    {
        _pinchZoomRunning = true;
        try
        {
            while (_pendingPinchZooms.TryDequeue(out var wheelDelta) && _browser.IsBrowserInitialized)
            {
                var halfStart = 16f;
                var notches = Math.Clamp(Math.Abs(wheelDelta) / 120f, 0.25f, 3f);
                var halfEnd = Math.Clamp(halfStart + Math.Sign(wheelDelta) * 28f * notches, 3f, 64f);
                var centerX = Math.Clamp(x, 68, ViewportWidth - 68);
                var centerY = Math.Clamp(y, 68, ViewportHeight - 68);
                var host = _browser.GetBrowser().GetHost();
                var pressed = false;
                try
                {
                    SendPinchFinger(host, TouchEventType.Pressed, 2, centerX - halfStart, centerY);
                    SendPinchFinger(host, TouchEventType.Pressed, 3, centerX + halfStart, centerY);
                    pressed = true;
                    await Task.Delay(34, _pinchZoomCancellation.Token);
                    for (var step = 1; step <= 5; step++)
                    {
                        var half = halfStart + (halfEnd - halfStart) * step / 5f;
                        SendPinchFinger(host, TouchEventType.Moved, 2, centerX - half, centerY);
                        SendPinchFinger(host, TouchEventType.Moved, 3, centerX + half, centerY);
                        await Task.Delay(34, _pinchZoomCancellation.Token);
                    }
                }
                finally
                {
                    if (pressed && _browser.IsBrowserInitialized)
                    {
                        SendPinchFinger(host, TouchEventType.Released, 2, centerX - halfEnd, centerY);
                        SendPinchFinger(host, TouchEventType.Released, 3, centerX + halfEnd, centerY);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _pinchZoomRunning = false;
            if (_pendingPinchZooms.Count > 0 && _browser.IsBrowserInitialized && !_pinchZoomCancellation.IsCancellationRequested)
                _ = RunPinchZoomQueueAsync(x, y);
        }
    }

    private static void SendPinchFinger(IBrowserHost host, TouchEventType type, int id, float x, float y) =>
        host.SendTouchEvent(new TouchEvent
        {
            Id = id,
            X = x,
            Y = y,
            PointerType = PointerType.Touch,
            Type = type,
            Pressure = type == TouchEventType.Released ? 0 : 0.5f,
            Modifiers = CefEventFlags.None
        });

    public void SendMouseLeave()
    {
        if (_browser.IsBrowserInitialized)
            _browser.GetBrowser().GetHost().SendMouseMoveEvent(ViewportWidth, ViewportHeight, true, CefEventFlags.None);
    }

    public void SendMouseButton(int x, int y, MouseButtonType button, bool released, int clickCount, CefEventFlags modifiers)
    {
        if (_browser.IsBrowserInitialized)
            _browser.GetBrowser().GetHost().SendMouseClickEvent(x, y, button, released, clickCount, modifiers);
    }

    public void SendMouseWheel(int x, int y, int delta, CefEventFlags modifiers)
    {
        if (_browser.IsBrowserInitialized)
            _browser.GetBrowser().GetHost().SendMouseWheelEvent(x, y, 0, delta, modifiers);
    }

    public void SendKey(int message, int virtualKey, int flags)
    {
        if (_browser.IsBrowserInitialized)
            _browser.GetBrowser().GetHost().SendKeyEvent(message, virtualKey, flags);
    }

    public void SendCharacter(char character, CefEventFlags modifiers)
    {
        if (_browser.IsBrowserInitialized)
        {
            _browser.GetBrowser().GetHost().SendKeyEvent(new KeyEvent
            {
                Type = KeyEventType.Char,
                WindowsKeyCode = character,
                Modifiers = modifiers
            });
        }
    }

    private async Task NavigateAsync(Action navigate)
    {
        var previousVideoPreviewHtmlPath = _videoPreviewHtmlPath;
        await InitializeAsync();
        SetHidden(false);
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<LoadingStateChangedEventArgs>? handler = null;
        handler = (_, args) =>
        {
            if (!args.IsLoading) loaded.TrySetResult();
        };
        _browser.LoadingStateChanged += handler;
        try
        {
            navigate();
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await WaitForFrameAsync();
            if (previousVideoPreviewHtmlPath is not null)
            {
                if (string.Equals(_videoPreviewHtmlPath, previousVideoPreviewHtmlPath, StringComparison.OrdinalIgnoreCase))
                    _videoPreviewHtmlPath = null;
                DeleteTemporaryVideoPreviewHtml(previousVideoPreviewHtmlPath);
            }
        }
        finally
        {
            _browser.LoadingStateChanged -= handler;
        }
    }

    private void OnPaint(object? sender, OnPaintEventArgs args)
    {
        if (args.IsPopup || args.Width != Width || args.Height != Height || args.BufferHandle == IntPtr.Zero)
            return;

        var buffer = ArrayPool<byte>.Shared.Rent(FrameByteCount);
        var started = Stopwatch.GetTimestamp();
        try
        {
            Marshal.Copy(args.BufferHandle, buffer, 0, FrameByteCount);
            Interlocked.Increment(ref _paintCount);
            Interlocked.Add(ref _paintCopyTicks, Stopwatch.GetTimestamp() - started);
            PublishFrame(buffer);
            buffer = null!;
        }
        finally
        {
            if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void PublishFrame(byte[] buffer)
    {
        var frame = new SharedVideoFrame(buffer, FrameByteCount, Interlocked.Increment(ref _frameSequence));
        SharedVideoFrame? previousFrame;
        lock (_frameLock)
        {
            previousFrame = _latestFrame;
            _latestFrame = frame.AddReference();
        }
        previousFrame?.Dispose();
        _firstFrame.TrySetResult();
        _orientationFrameReady?.TrySetResult();
        try { FramePainted?.Invoke(frame); }
        finally { frame.Dispose(); }
    }

    public void Dispose()
    {
        _pinchZoomCancellation.Cancel();
        _pinchZoomCancellation.Dispose();
        _autoScrollTimer.Stop();
        _autoScrollTimer.Tick -= AutoScrollTimer_Tick;
        ReleaseAutoScrollTouch();
        _browser.Paint -= OnPaint;
        _browser.Dispose();
        foreach (var previewPath in _temporaryVideoPreviewHtmlPaths.ToArray())
            DeleteTemporaryVideoPreviewHtml(previewPath);
        _videoPreviewHtmlPath = null;
        lock (_frameLock)
        {
            _latestFrame?.Dispose();
            _latestFrame = null;
        }
    }

    private void DeleteTemporaryVideoPreviewHtml(string path)
    {
        try
        {
            File.Delete(path);
            _temporaryVideoPreviewHtmlPaths.Remove(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void CleanupStaleVideoPreviewHtml()
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(VideoPreviewTempDirectory, "preview-*.html"))
                TryDeleteStalePreview(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteStalePreview(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class ConsoleErrorLogger : DisplayHandler
    {
        protected override bool OnConsoleMessage(IWebBrowser chromiumWebBrowser, ConsoleMessageEventArgs args)
        {
            if (args.Level < LogSeverity.Warning) return false;

            try
            {
                var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PlayableRecorder");
                Directory.CreateDirectory(directory);
                var line = $"{DateTimeOffset.Now:O} [{args.Level}] {args.Message} ({args.Source}:{args.Line}){Environment.NewLine}";
                File.AppendAllText(Path.Combine(directory, "cef-console.log"), line);
            }
            catch { }

            return false;
        }
    }

    private sealed class NavigationGuardState
    {
        private string _documentUrl = "about:blank";

        public event Action<string, string>? Blocked;

        public void SetDocumentUrl(string url) => _documentUrl = url;

        public bool IsCurrentDocument(string url)
        {
            if (Uri.TryCreate(_documentUrl, UriKind.Absolute, out var document) &&
                Uri.TryCreate(url, UriKind.Absolute, out var requested))
            {
                return string.Equals(document.GetLeftPart(UriPartial.Path), requested.GetLeftPart(UriPartial.Path), StringComparison.OrdinalIgnoreCase);
            }
            return string.Equals(_documentUrl, url, StringComparison.OrdinalIgnoreCase);
        }

        public void NotifyBlocked(string kind, string? url) => Blocked?.Invoke(kind, url ?? string.Empty);
    }

    private sealed class PopupBlocker(NavigationGuardState guard) : LifeSpanHandler
    {
        protected override bool OnBeforePopup(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame,
            string targetUrl, string targetFrameName, WindowOpenDisposition targetDisposition, bool userGesture,
            IPopupFeatures popupFeatures, IWindowInfo windowInfo, IBrowserSettings browserSettings,
            ref bool noJavascriptAccess, out IWebBrowser newBrowser)
        {
            newBrowser = null!;
            guard.NotifyBlocked("Popup", targetUrl);
            return true;
        }
    }

    private sealed class MainFrameNavigationBlocker(NavigationGuardState guard) : RequestHandler
    {
        protected override bool OnBeforeBrowse(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame,
            IRequest request, bool userGesture, bool isRedirect)
        {
            if (!frame.IsMain || guard.IsCurrentDocument(request.Url)) return false;
            guard.NotifyBlocked(isRedirect ? "Redirect" : "Navigation", request.Url);
            return true;
        }


    }
}
