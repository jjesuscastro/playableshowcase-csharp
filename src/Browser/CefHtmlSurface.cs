using CefSharp;
using CefSharp.Handler;
using CefSharp.OffScreen;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Buffers;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media.Imaging;

namespace PlayableRecorder;

internal sealed class CefHtmlSurface : IDisposable
{
    public const int Width = 1080;
    public const int Height = 1920;
    public const int ViewportWidth = 360;
    public const int ViewportHeight = 640;
    public const float DeviceScaleFactor = 3;
    private const int FrameByteCount = Width * Height * 4;
    private readonly object _frameLock = new();
    private SharedVideoFrame? _latestFrame;
    private readonly TaskCompletionSource _browserInitialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ChromiumWebBrowser _browser;
    private readonly NavigationGuardState _navigationGuard = new();
    private float _outputVolume = 1f;
    private bool _isMuted;

    public event Action<SharedVideoFrame>? FramePainted;
    public event Action<string, string>? NavigationBlocked;

    public CefHtmlSurface()
    {
        var settings = new BrowserSettings { WindowlessFrameRate = 60 };
        _browser = new ChromiumWebBrowser(
            "about:blank", settings, automaticallyCreateBrowser: false);
        _browser.LifeSpanHandler = new PopupBlocker(_navigationGuard);
        _browser.RequestHandler = new MainFrameNavigationBlocker(_navigationGuard);
        _browser.DisplayHandler = new ConsoleErrorLogger();
        _navigationGuard.Blocked += (kind, url) => NavigationBlocked?.Invoke(kind, url);
        _browser.JavascriptObjectRepository.Register("playableRecorder", new NavigationToastBridge(_navigationGuard.NotifyBlocked), BindingOptions.DefaultBinder);
        _browser.Size = new System.Drawing.Size(ViewportWidth, ViewportHeight);
        _browser.DeviceScaleFactor = DeviceScaleFactor;
        _browser.BrowserInitialized += (_, _) => _browserInitialized.TrySetResult();
        _browser.Paint += OnPaint;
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
        return NavigateAsync(() => _browser.LoadHtml(InjectExceptionDiagnostics(html), baseUrl));
    }

    public Task LoadHtmlAsync(string html, string baseUrl)
    {
        _navigationGuard.SetDocumentUrl(baseUrl);
        return NavigateAsync(() => _browser.LoadHtml(InjectExceptionDiagnostics(html), baseUrl));
    }

    private static string InjectExceptionDiagnostics(string html)
    {
        const string marker = "__playableRecorderExceptionDiagnostics";
        if (html.Contains(marker, StringComparison.Ordinal)) return html;

        const string script = """
            <script>
            (() => {
              window.__playableRecorderExceptionDiagnostics = true;
              const describe = value => {
                if (!value || (typeof value !== 'object' && typeof value !== 'function')) return String(value);
                let result = [];
                for (const key of ['name', 'message', 'code', 'stack']) {
                  try { if (value[key]) result.push(key + '=' + String(value[key])); } catch (_) {}
                }
                try { result.push('type=' + Object.prototype.toString.call(value)); } catch (_) {}
                return result.join(' | ') || String(value);
              };
              const originalError = console.error;
              console.error = function(...args) {
                originalError.apply(this, args);
                for (const value of args) {
                  let type = '';
                  try { type = Object.prototype.toString.call(value); } catch (_) {}
                  if (value instanceof Error || type.endsWith('Error]') || type.endsWith('Exception]'))
                    originalError.call(this, '[PlayableRecorder exception detail]', describe(value));
                }
              };
              const nativeAtob = window.atob.bind(window);
              window.atob = value => {
                const input = String(value);
                try { return nativeAtob(input); }
                catch (error) {
                  const invalid = [];
                  for (let i = 0; i < input.length && invalid.length < 12; i++)
                    if (input.charCodeAt(i) > 255) invalid.push({ index: i, code: input.charCodeAt(i) });
                  console.error('[PlayableRecorder atob input]', JSON.stringify({ length: input.length, prefix: input.slice(0, 100), invalid }));
                  throw error;
                }
              };
              addEventListener('error', event => console.warn('[PlayableRecorder window error detail]', describe(event.error || event.message), event.filename + ':' + event.lineno + ':' + event.colno), true);
              addEventListener('unhandledrejection', event => console.warn('[PlayableRecorder rejection detail]', describe(event.reason)));
            })();
            </script>
            """;

        var head = Regex.Match(html, "<head\\b[^>]*>", RegexOptions.IgnoreCase);
        if (head.Success) return html.Insert(head.Index + head.Length, script);
        var htmlTag = Regex.Match(html, "<html\\b[^>]*>", RegexOptions.IgnoreCase);
        if (htmlTag.Success) return html.Insert(htmlTag.Index + htmlTag.Length, "<head>" + script + "</head>");
        return script + html;
    }

    public Task LoadFileAsync(string path)
    {
        var url = new Uri(path).AbsoluteUri;
        _navigationGuard.SetDocumentUrl(url);
        return NavigateAsync(() => _browser.Load(url));
    }

    public async Task WaitForFrameAsync()
    {
        await _firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(15));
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
        var volume = _isMuted ? 0f : _outputVolume;
        var script = $"window.__PlayableRecorderSetVolume?.({volume.ToString(System.Globalization.CultureInfo.InvariantCulture)});";
        try { await _browser.EvaluateScriptAsync(script); }
        catch { }
    }

    private void OnPaint(object? sender, OnPaintEventArgs args)
    {
        if (args.IsPopup || args.Width != Width || args.Height != Height || args.BufferHandle == IntPtr.Zero)
            return;

        var buffer = ArrayPool<byte>.Shared.Rent(FrameByteCount);
        Marshal.Copy(args.BufferHandle, buffer, 0, FrameByteCount);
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

    private sealed class NavigationToastBridge(Action<string, string> notify)
    {
        public void Blocked(string kind, string url) => notify(kind, url);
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
        private const string InterceptorScript = """
            (() => {
              if (window.__playableRecorderNavigationGuard) return;
              window.__playableRecorderNavigationGuard = true;
              let masterVolume = 1;
              const audioGains = [];
              const nativeConnect = AudioNode.prototype.connect;
              AudioNode.prototype.connect = function(destination, ...args) {
                if (destination === this.context.destination && this.context instanceof AudioContext) {
                  let entry = audioGains.find(item => item.context === this.context);
                  if (!entry) {
                    const gain = this.context.createGain();
                    nativeConnect.call(gain, destination);
                    gain.gain.value = masterVolume;
                    entry = { context: this.context, gain };
                    audioGains.push(entry);
                  }
                  return nativeConnect.call(this, entry.gain, ...args);
                }
                return nativeConnect.call(this, destination, ...args);
              };
              const volumeDescriptor = Object.getOwnPropertyDescriptor(HTMLMediaElement.prototype, 'volume');
              Object.defineProperty(HTMLMediaElement.prototype, 'volume', {
                configurable: volumeDescriptor.configurable,
                enumerable: volumeDescriptor.enumerable,
                get() { return volumeDescriptor.get.call(this); },
                set(value) {
                  this.__playableRecorderBaseVolume = Math.max(0, Math.min(1, Number(value)));
                  volumeDescriptor.set.call(this, this.__playableRecorderBaseVolume * masterVolume);
                }
              });
              window.__PlayableRecorderSetVolume = value => {
                masterVolume = Math.max(0, Math.min(1, Number(value)));
                for (const media of document.querySelectorAll('audio, video')) {
                  const base = media.__playableRecorderBaseVolume ?? volumeDescriptor.get.call(media);
                  media.__playableRecorderBaseVolume = base;
                  volumeDescriptor.set.call(media, base * masterVolume);
                }
                for (const entry of audioGains) {
                  if (entry.context.state !== 'closed')
                    entry.gain.gain.setTargetAtTime(masterVolume, entry.context.currentTime, 0.015);
                }
              };
              const notify = (kind, url) => {
                try {
                  if (window.CefSharp && CefSharp.BindObjectAsync) {
                    CefSharp.BindObjectAsync('playableRecorder').then(() => {
                      if (window.playableRecorder) window.playableRecorder.blocked(kind, String(url || ''));
                    });
                  }
                } catch (_) {}
              };
              const originalOpen = window.open;
              window.open = function(url) { notify('Popup', url); return null; };
              window.open.__playableRecorderOriginal = originalOpen;

              const wrapMraid = value => {
                if (!value || (typeof value !== 'object' && typeof value !== 'function')) return value;
                return new Proxy(value, {
                  get(target, property, receiver) {
                    if (property === 'open') return url => { notify('MRAID CTA', url); };
                    return Reflect.get(target, property, receiver);
                  },
                  set(target, property, next, receiver) {
                    if (property === 'open') return Reflect.set(target, property, next, receiver);
                    return Reflect.set(target, property, next, receiver);
                  }
                });
              };
              // Playables expect their host to provide mraid.js; emulate its API for local preview.
              const missingMraid = new Proxy({
                getState() { return 'default'; },
                getVersion() { return '2.0'; },
                getPlacementType() { return 'inline'; },
                isViewable() { return true; },
                getMaxSize() { return { width: window.innerWidth, height: window.innerHeight }; },
                getScreenSize() { return { width: window.innerWidth, height: window.innerHeight }; },
                getCurrentPosition() { return { x: 0, y: 0, width: window.innerWidth, height: window.innerHeight }; },
                getDefaultPosition() { return { x: 0, y: 0, width: window.innerWidth, height: window.innerHeight }; },
                getExpandProperties() { return { width: window.innerWidth, height: window.innerHeight, useCustomClose: false, isModal: false }; },
                getResizeProperties() { return { width: window.innerWidth, height: window.innerHeight, offsetX: 0, offsetY: 0, customClosePosition: 'top-right', allowOffscreen: true }; },
                getAudioVolume() { return 1; },
                getVolume() { return 1; },
                supports() { return false; },
                addEventListener() {},
                removeEventListener() {},
                close() {},
                createCalendarEvent() {},
                playVideo() {},
                resize() {},
                setExpandProperties() {},
                setResizeProperties() {},
                storePicture() {},
                useCustomClose() {},
                openStoreURL(url) {
                  notify('MRAID CTA', url);
                },
                open(url) {
                  notify('MRAID CTA', url);
                }
              }, {
                get(target, property, receiver) {
                  if (Reflect.has(target, property)) return Reflect.get(target, property, receiver);
                  if (typeof property === 'string' && property !== 'then') return () => undefined;
                  return undefined;
                }
              });
              let mraidValue = wrapMraid(window.mraid) || missingMraid;
              try {
                Object.defineProperty(window, 'mraid', {
                  configurable: true,
                  get: () => mraidValue,
                  set: value => { mraidValue = wrapMraid(value) || missingMraid; }
                });
              } catch (_) {}

              document.addEventListener('click', event => {
                let node = event.target;
                while (node && node !== document && !(node instanceof HTMLAnchorElement)) node = node.parentElement;
                if (!(node instanceof HTMLAnchorElement)) return;
                const rawUrl = node.getAttribute('href') || '';
                const url = node.href || rawUrl;
                if (!rawUrl || rawUrl.startsWith('#') || /^javascript:/i.test(rawUrl)) return;
                event.preventDefault();
                event.stopImmediatePropagation();
                notify('Link', url);
              }, true);
            })();
            """;

        protected override bool OnBeforeBrowse(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame,
            IRequest request, bool userGesture, bool isRedirect)
        {
            if (!frame.IsMain || guard.IsCurrentDocument(request.Url)) return false;
            guard.NotifyBlocked(isRedirect ? "Redirect" : "Navigation", request.Url);
            return true;
        }

        protected override void OnDocumentAvailableInMainFrame(IWebBrowser chromiumWebBrowser, IBrowser browser)
        {
            browser.MainFrame.ExecuteJavaScriptAsync(InterceptorScript);
        }
    }
}
