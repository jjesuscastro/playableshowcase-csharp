using CefSharp;
using CefSharp.Handler;
using CefSharp.OffScreen;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Buffers;
using System.Globalization;
using System.Windows;
using System.Windows.Media.Imaging;

namespace PlayableRecorder;

internal sealed class CefHtmlSurface : IDisposable
{
    public const int Width = 1080;
    public const int Height = 1920;
    public const int ViewportWidth = 360;
    public const int ViewportHeight = 640;
    // A 360x640 logical phone viewport rendered at 3x for 1080x1920 capture.
    public const float DeviceScaleFactor = 3;
    private const int FrameByteCount = Width * Height * 4;
    private const string AudioVolumeScript = """
        (() => {
          if (window.__playableRecorderSetOutputVolume) return;
          let outputVolume = __INITIAL_VOLUME__;
          const contextStates = new Map();
          const nativeConnect = window.AudioNode?.prototype.connect;
          let nativeDestinationGetter = null;
          if (window.AudioContext) {
            for (let prototype = window.AudioContext.prototype; prototype; prototype = Object.getPrototypeOf(prototype)) {
              const descriptor = Object.getOwnPropertyDescriptor(prototype, 'destination');
              if (descriptor?.get) {
                nativeDestinationGetter = descriptor.get;
                break;
              }
            }
          }
          if (nativeConnect && nativeDestinationGetter) {
            window.AudioNode.prototype.connect = function(destination, ...args) {
              let context;
              let realDestination;
              try {
                context = this.context;
                realDestination = nativeDestinationGetter.call(context);
              } catch { }
              if (context && destination === realDestination) {
                let state = contextStates.get(context);
                if (!state) {
                  const gain = context.createGain();
                  gain.gain.value = outputVolume;
                  nativeConnect.call(gain, realDestination);
                  state = { context, gain };
                  contextStates.set(context, state);
                }
                return nativeConnect.call(this, state.gain, ...args);
              }
              return nativeConnect.call(this, destination, ...args);
            };
          }

          const mediaPrototype = window.HTMLMediaElement?.prototype;
          const nativeMediaVolume = mediaPrototype && Object.getOwnPropertyDescriptor(mediaPrototype, 'volume');
          const mediaBaseVolumes = new WeakMap();
          const mediaElements = new Set();
          const clamp = value => Math.max(0, Math.min(1, Number(value) || 0));
          const applyMediaVolume = element => {
            if (!nativeMediaVolume?.get || !nativeMediaVolume?.set) return;
            if (!mediaBaseVolumes.has(element)) mediaBaseVolumes.set(element, nativeMediaVolume.get.call(element));
            nativeMediaVolume.set.call(element, mediaBaseVolumes.get(element) * outputVolume);
            mediaElements.add(element);
          };
          if (nativeMediaVolume?.get && nativeMediaVolume?.set) {
            Object.defineProperty(mediaPrototype, 'volume', {
              configurable: true,
              enumerable: nativeMediaVolume.enumerable,
              get() {
                return mediaBaseVolumes.has(this) ? mediaBaseVolumes.get(this) : nativeMediaVolume.get.call(this);
              },
              set(value) {
                const baseVolume = clamp(value);
                mediaBaseVolumes.set(this, baseVolume);
                nativeMediaVolume.set.call(this, baseVolume * outputVolume);
                mediaElements.add(this);
              }
            });
            const nativePlay = mediaPrototype.play;
            mediaPrototype.play = function(...args) {
              applyMediaVolume(this);
              return nativePlay.apply(this, args);
            };
            document.addEventListener('play', event => applyMediaVolume(event.target), true);
            new MutationObserver(records => {
              for (const record of records) {
                for (const node of record.addedNodes) {
                  if (node instanceof HTMLMediaElement) applyMediaVolume(node);
                  node.querySelectorAll?.('audio,video').forEach(applyMediaVolume);
                }
              }
            }).observe(document, { childList: true, subtree: true });
          }

          window.__playableRecorderSetOutputVolume = value => {
            outputVolume = clamp(value);
            for (const { context, gain } of contextStates.values()) {
              try { gain.gain.setTargetAtTime(outputVolume, context.currentTime, 0.015); } catch { }
            }
            for (const element of mediaElements) applyMediaVolume(element);
          };
        })();
        """;
    private readonly object _frameLock = new();
    private SharedVideoFrame? _latestFrame;
    private readonly TaskCompletionSource _browserInitialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ChromiumWebBrowser _browser;
    private readonly ObsLocalFileHandler _localFileHandler = new();
    private readonly NavigationGuardState _navigationGuard = new();
    private float _outputVolume = 1f;
    private bool _isMuted;
    private bool _audioVolumeScriptRegistered;

    public event Action<SharedVideoFrame>? FramePainted;
    public event Action<string, string>? NavigationBlocked;

    public CefHtmlSurface()
    {
        // CEF's windowless frame rate is a ceiling. Keep enough headroom for either recording target.
        var settings = new BrowserSettings { WindowlessFrameRate = 60 };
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
        _browser.CreateBrowser();
    }

    public async Task InitializeAsync()
    {
        await _browserInitialized.Task.WaitAsync(TimeSpan.FromSeconds(30));
        if (_audioVolumeScriptRegistered) return;

        try
        {
            using var devTools = _browser.GetBrowser().GetDevToolsClient();
            await devTools.Page.EnableAsync();
            var initialVolume = _outputVolume.ToString(CultureInfo.InvariantCulture);
            var script = AudioVolumeScript.Replace("__INITIAL_VOLUME__", initialVolume, StringComparison.Ordinal);
            await devTools.Page.AddScriptToEvaluateOnNewDocumentAsync(script);
            _audioVolumeScriptRegistered = true;
        }
        catch
        {
            // Volume control falls back to mute/unmute if the Chromium script hook is unavailable.
        }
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
        bitmap.WritePixels(new Int32Rect(0, 0, Width, Height), frame.Buffer, Width * 4, 0);
        return true;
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

    public void SetOutputVolume(float volume)
    {
        _outputVolume = Math.Clamp(volume, 0f, 1f);
        _ = ApplyOutputVolumeAsync();
    }

    public void SetMuted(bool muted)
    {
        _isMuted = muted;
        _ = ApplyOutputVolumeAsync();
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
            await ApplyOutputVolumeAsync();
        }
        finally
        {
            _browser.LoadingStateChanged -= handler;
        }
    }

    private async Task ApplyOutputVolumeAsync()
    {
        if (!_browser.IsBrowserInitialized) return;
        try
        {
            var volume = _outputVolume;
            var muted = _isMuted || volume <= 0f;
            await Cef.UIThreadTaskFactory.StartNew(() =>
                _browser.GetBrowser().GetHost().SetAudioMuted(muted));
            if (_audioVolumeScriptRegistered)
            {
                var volumeText = volume.ToString(CultureInfo.InvariantCulture);
                await _browser.EvaluateScriptAsync($"window.__playableRecorderSetOutputVolume?.({volumeText});");
            }
        }
        catch
        {
            // A transient page or Chromium state must not break the volume slider.
        }
    }

    private void OnPaint(object? sender, OnPaintEventArgs args)
    {
        if (args.IsPopup || args.Width != Width || args.Height != Height || args.BufferHandle == IntPtr.Zero)
            return;

        var buffer = ArrayPool<byte>.Shared.Rent(FrameByteCount);
        try
        {
            Marshal.Copy(args.BufferHandle, buffer, 0, FrameByteCount);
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
        var frame = new SharedVideoFrame(buffer, FrameByteCount);
        SharedVideoFrame? previousFrame;
        lock (_frameLock)
        {
            previousFrame = _latestFrame;
            _latestFrame = frame.AddReference();
        }
        previousFrame?.Dispose();
        _firstFrame.TrySetResult();
        try { FramePainted?.Invoke(frame); }
        finally { frame.Dispose(); }
    }

    public void Dispose()
    {
        _browser.Paint -= OnPaint;
        _browser.Dispose();
        lock (_frameLock)
        {
            _latestFrame?.Dispose();
            _latestFrame = null;
        }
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
