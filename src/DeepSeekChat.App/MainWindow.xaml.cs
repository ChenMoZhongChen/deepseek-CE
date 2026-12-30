using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using DeepSeekChat.Bridge;
using DeepSeekChat.Core;
using Microsoft.Web.WebView2.Core;
using Forms = System.Windows.Forms;

namespace DeepSeekChat;

public partial class MainWindow : Window
{
    private const int WmNcLButtonDown = 0x00A1;
    private const int HtCaption = 0x0002;
    private const int WmGetMinMaxInfo = 0x0024;
    private const int WmNcHitTest = 0x0084;
    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtTop = 12;
    private const int HtTopLeft = 13;
    private const int HtTopRight = 14;
    private const int HtBottom = 15;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;
    private const int MonitorDefaultToNearest = 0x00000002;

    private readonly WebBridge _bridge;
    private readonly AppStartOptions _options;
    private Forms.NotifyIcon? _tray;

    public MainWindow()
        : this(AppStartOptions.Parse([]))
    {
    }

    public MainWindow(AppStartOptions options)
    {
        InitializeComponent();
        _options = options;
        _bridge = new WebBridge(this);
        Closed += (_, _) => _bridge.Shutdown();
        EnsureInstalledIntegration();
        SetupTray();
        if (options.Width is > 0 && options.Height is > 0)
        {
            Width = options.Width.Value;
            Height = options.Height.Value;
        }

        Loaded += OnLoadedAsync;
        SourceInitialized += OnSourceInitialized;
        StateChanged += (_, _) => ApplyMaximizedState();
    }

    private void ApplyMaximizedState()
    {
        if (Web.CoreWebView2 is null)
        {
            return;
        }

        _ = Web.CoreWebView2.ExecuteScriptAsync(
            $"window.__dsSetMaximized?.({(WindowState == WindowState.Maximized ? "true" : "false")})");
    }

    private async void OnLoadedAsync(object sender, RoutedEventArgs e)
    {
        Log("window loaded");
        try
        {
            Log("creating webview2 environment: " + AppPaths.WebViewDataDir);
            var environment = await CoreWebView2Environment.CreateAsync(null, AppPaths.WebViewDataDir);
            Log("environment ready, ensuring controller");
            await Web.EnsureCoreWebView2Async(environment);
            Log("webview2 ready");
            ApplyMaximizedState();

            var core = Web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreDevToolsEnabled = _options.DevTools;
            core.Settings.IsWebMessageEnabled = true;

            core.SetVirtualHostNameToFolderMapping(
                "app.deepseek",
                Path.Combine(AppContext.BaseDirectory, "demo"),
                CoreWebView2HostResourceAccessKind.DenyCors);

            core.WebMessageReceived += (_, args) => _bridge.Handle(args.WebMessageAsJson);
            core.NavigationCompleted += OnNavigationCompleted;
            core.PermissionRequested += OnPermissionRequested;

            await core.AddScriptToExecuteOnDocumentCreatedAsync(BuildHostScript(SecretStore.LoadApiKey()));
            core.Navigate("https://app.deepseek/index.html");
            Log("navigate requested");
        }
        catch (Exception ex)
        {
            Log("init failed: " + ex);
            MessageBox.Show(
                "WebView2 初始化失败：" + ex.Message,
                "DeepSeek Chat",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Close();
        }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return;
        }

        e.Handled = true;
        OpenExternal(uri.AbsoluteUri);
    }

    /// <summary>只对本应用页面放行摄像头/麦克风，不弹系统级站点权限窗口；其余请求保持默认拒绝。</summary>
    private void OnPermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs e)
    {
        if (e.PermissionKind is not (CoreWebView2PermissionKind.Camera or CoreWebView2PermissionKind.Microphone))
        {
            return;
        }

        var allowed = Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps &&
            string.Equals(uri.Host, "app.deepseek", StringComparison.OrdinalIgnoreCase);
        e.State = allowed ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
        e.Handled = true;
        Log($"web permission {e.PermissionKind}: {(allowed ? "allow" : "deny")}");
    }

    private void OpenExternal(string url)
    {
        if (TryOpenInFreshBrowser(url))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return;
        }
        catch (Exception ex)
        {
            Log("open browser (shell) failed: " + ex.Message);
        }

        try
        {
            Process.Start(new ProcessStartInfo("rundll32.exe", $"url.dll,FileProtocolHandler \"{url}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            return;
        }
        catch (Exception ex)
        {
            Log("open browser (rundll32) failed: " + ex.Message);
        }

        try
        {
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c start \"\" \"{url}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch (Exception ex)
        {
            Log("open browser (cmd) failed: " + ex.Message);
        }
    }
    private bool TryOpenInFreshBrowser(string url)
    {
        try
        {
            var browser = GetDefaultBrowserPath();
            if (string.IsNullOrWhiteSpace(browser) || !File.Exists(browser))
            {
                return false;
            }

            var name = Path.GetFileNameWithoutExtension(browser);
            if (!IsBrowserElevated(name))
            {
                return false;
            }

            var profile = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DeepSeekCE",
                "browser-profile");
            Directory.CreateDirectory(profile);

            ProcessStartInfo startInfo;
            switch (name.ToLowerInvariant())
            {
                case "msedge":
                case "chrome":
                case "brave":
                case "vivaldi":
                case "opera":
                    startInfo = new ProcessStartInfo(
                        browser,
                        $"--user-data-dir=\"{profile}\" --new-window \"{url}\"");
                    break;
                case "firefox":
                    startInfo = new ProcessStartInfo(
                        browser,
                        $"-new-instance -no-remote -profile \"{profile}\" \"{url}\"");
                    break;
                default:
                    return false;
            }

            startInfo.UseShellExecute = false;
            Process.Start(startInfo);
            Log("opened link with fresh browser profile (elevated browser detected)");
            return true;
        }
        catch (Exception ex)
        {
            Log("fresh browser launch failed: " + ex.Message);
            return false;
        }
    }

    private static string? GetDefaultBrowserPath()
    {
        var size = 1024;
        var buffer = new StringBuilder(size);
        var result = AssocQueryString(0, 2, "http", "open", buffer, ref size);
        return result == 0 ? buffer.ToString() : null;
    }

    private static bool IsBrowserElevated(string processName)
    {
        foreach (var process in Process.GetProcessesByName(processName))
        {
            var processHandle = IntPtr.Zero;
            var tokenHandle = IntPtr.Zero;
            try
            {
                processHandle = OpenProcess(0x1000, false, process.Id);
                if (processHandle == IntPtr.Zero ||
                    !OpenProcessToken(processHandle, 0x0008, out tokenHandle))
                {
                    continue;
                }

                if (GetTokenInformation(tokenHandle, 20, out var elevation, 4, out _) &&
                    elevation.TokenIsElevated != 0)
                {
                    return true;
                }
            }
            catch
            {
                // 忽略无法读取的进程
            }
            finally
            {
                if (tokenHandle != IntPtr.Zero) CloseHandle(tokenHandle);
                if (processHandle != IntPtr.Zero) CloseHandle(processHandle);
            }
        }

        return false;
    }

    private struct TokenElevation
    {
        public int TokenIsElevated;
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryString(
        int flags,
        int str,
        string assoc,
        string extra,
        StringBuilder outBuffer,
        ref int outBufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint access, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int informationClass,
        out TokenElevation information,
        uint informationLength,
        out uint returnLength);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
    private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        Log($"navigation completed success={e.IsSuccess} status={e.WebErrorStatus}");
        ApplyMaximizedState();
        if (!e.IsSuccess || string.IsNullOrWhiteSpace(_options.ScreenshotPath))
        {
            return;
        }

        try
        {
            await Task.Delay(1600);

            if (_options.OpenSettings)
            {
                await Web.CoreWebView2.ExecuteScriptAsync("window.__ds && window.__ds.demoSettings && window.__ds.demoSettings('general')");
                await Task.Delay(600);
            }
            else if (_options.DemoData)
            {
                await Web.CoreWebView2.ExecuteScriptAsync("window.__ds && window.__ds.demoSettings && window.__ds.demoSettings('data')");
                await Task.Delay(600);
            }
            else if (_options.DemoConversation)
            {
                await Web.CoreWebView2.ExecuteScriptAsync("window.__ds && window.__ds.demoConversation && window.__ds.demoConversation()");
                await Task.Delay(700);
            }
            else if (_options.DemoCode)
            {
                await Web.CoreWebView2.ExecuteScriptAsync("window.__ds && window.__ds.demoCode && window.__ds.demoCode()");
                await Task.Delay(700);
            }
            else if (_options.DemoMath)
            {
                await Web.CoreWebView2.ExecuteScriptAsync("window.__ds && window.__ds.demoMath && window.__ds.demoMath()");
                await Task.Delay(900);
            }
            else if (_options.DemoStream)
            {
                await Web.CoreWebView2.ExecuteScriptAsync("window.__ds && window.__ds.demoStream && window.__ds.demoStream()");
                await Task.Delay(620);
            }
            else if (_options.DemoAccount)
            {
                await Web.CoreWebView2.ExecuteScriptAsync(
                    "Array.from(document.querySelectorAll('button')).find((b) => (b.textContent || '').trim() === '设置')?.click()");
                await Task.Delay(500);
                await Web.CoreWebView2.ExecuteScriptAsync(
                    "Array.from(document.querySelectorAll('button[role=tab]')).find((b) => (b.textContent || '').includes('账户管理'))?.click()");
                await Task.Delay(1500);
            }
            else if (_options.DemoPlatform)
            {
                await Web.CoreWebView2.ExecuteScriptAsync(
                    "window.chrome.webview.postMessage({ type: 'account.login' })");
                await Task.Delay(3000);
                var dump = await Web.CoreWebView2.ExecuteScriptAsync(
                    "(() => { const els = Array.from(document.querySelectorAll('div,section,aside')); const hit = els.find((e) => (e.textContent || '').includes('点击查看详情') && e.children.length <= 4 && e.getBoundingClientRect().top < 100 && e.getBoundingClientRect().height < 90); if (!hit) return 'none'; const chain = []; let el = hit; for (let i = 0; i < 4 && el; i += 1) { chain.push(el.tagName + '.' + String(el.className)); el = el.parentElement; } return JSON.stringify(chain); })()");
                Log("platform banner dump: " + dump);
            }
            else if (_options.DemoWelcome)
            {
                await Web.CoreWebView2.ExecuteScriptAsync("window.__ds && window.__ds.demoWelcome && window.__ds.demoWelcome()");
                await Task.Delay(500);
            }
            else if (!string.IsNullOrWhiteSpace(_options.SearchDemo))
            {
                var query = JsonSerializer.Serialize(_options.SearchDemo);
                await Web.CoreWebView2.ExecuteScriptAsync($"window.__ds && window.__ds.demoSearch && window.__ds.demoSearch({query})");
                await Task.Delay(1100);
            }

            if (_options.DemoCollapsed)
            {
                await Web.CoreWebView2.ExecuteScriptAsync("window.__ds && window.__ds.demoCollapse && window.__ds.demoCollapse()");
                await Task.Delay(400);
            }

            var path = _options.ScreenshotPath!;
            var diagnostic = await Web.CoreWebView2.ExecuteScriptAsync(
                "JSON.stringify({dark: document.body.hasAttribute('data-ds-dark-theme'), bg: getComputedStyle(document.body).backgroundColor, modal: !!document.querySelector('.modal-mask'), katex: document.querySelectorAll('.katex').length, mermaid: document.querySelectorAll('.mermaid-diagram svg').length, price: document.body.innerText.includes('$2.00')})");
            Log("diagnostic: " + diagnostic);
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await using var stream = File.Create(path);
            await Web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
            Log("screenshot written: " + path);
        }
        catch (Exception ex)
        {
            Log("screenshot failed: " + ex);
        }
        finally
        {
            Application.Current.Shutdown();
        }
    }

    private static string BuildHostScript(string? apiKey)
    {
        var keyLiteral = JsonSerializer.Serialize(apiKey ?? "");

        return $$"""
        (function () {
          let nativeKeyValue = {{keyLiteral}};

          const post = (type, payload) => {
            try {
              window.chrome.webview.postMessage({ type, payload });
            } catch (error) {}
          };

          window.addEventListener('error', (event) => {
            post('app.log', { message: 'js-error: ' + event.message + ' @ ' + event.filename + ':' + event.lineno });
          });
          window.addEventListener('unhandledrejection', (event) => {
            const reason = event.reason;
            post('app.log', { message: 'js-rejection: ' + (reason && (reason.stack || reason.message) ? (reason.stack || reason.message) : String(reason)) });
          });

          try {
            const proto = Storage.prototype;
            const getItem = proto.getItem;
            const setItem = proto.setItem;
            const removeItem = proto.removeItem;
            proto.getItem = function (key) {
              if (key === 'chat-demo:api-key') {
                return nativeKeyValue;
              }
              return getItem.call(this, key);
            };
            proto.setItem = function (key, value) {
              if (key === 'chat-demo:api-key') {
                nativeKeyValue = value;
                post('settings.key', { key: value });
                return;
              }
              return setItem.call(this, key, value);
            };
            proto.removeItem = function (key) {
              if (key === 'chat-demo:api-key') {
                nativeKeyValue = null;
                post('settings.key', { key: null });
                return;
              }
              return removeItem.call(this, key);
            };
          } catch (error) {}

          const mountPlatform = () => {
            if (document.getElementById('ds-platform-back')) {
              return;
            }

            const style = document.createElement('style');
            style.textContent = `
              aside, [class*="sider"], [class*="Sidebar"], [class*="sidebar"], .semi-navigation { display: none !important; }
              [class*="layout"] { padding-left: 0 !important; }
              #ds-platform-header { position: fixed; top: 0; left: 0; right: 0; height: 40px; z-index: 2147483647; display: flex; align-items: center; padding: 0 12px; background: var(--dsw-alias-bg-base, #151517); border-bottom: 1px solid rgba(127,127,127,.22); }
              #ds-platform-back { display: flex; align-items: center; height: 28px; padding: 0 8px; margin-left: -8px; border: none; border-radius: 6px; background: transparent; color: var(--dsw-alias-label-secondary, #a3a3a3); font: 13px/1 "Segoe UI", system-ui, sans-serif; cursor: pointer; }
              #ds-platform-back:hover { background: rgba(127,127,127,.16); color: var(--dsw-alias-label-primary, #eee); }
              ._47c279e { display: none !important; }
              #root { transform: translateY(40px); height: calc(100vh - 40px) !important; }
              html, body { scrollbar-width: none; }
              html::-webkit-scrollbar, body::-webkit-scrollbar { width: 0; height: 0; }
            `;
            document.head.appendChild(style);

            const header = document.createElement('div');
            header.id = 'ds-platform-header';

            const back = document.createElement('button');
            back.id = 'ds-platform-back';
            back.textContent = '\u2190 \u8fd4\u56de DeepSeek CE';
            back.addEventListener('click', () => post('platform.back'));

            header.appendChild(back);
            document.body.appendChild(header);
            const hideBanner = () => {
              document.querySelectorAll('._47c279e').forEach((element) => {
                element.style.display = 'none';
              });

              const hit = Array.from(document.querySelectorAll('div')).find((element) => {
                const text = (element.textContent || '').trim();
                if (!text.includes('\u70b9\u51fb\u67e5\u770b\u8be6\u60c5') || text.length > 240) {
                  return false;
                }
                const rect = element.getBoundingClientRect();
                return rect.top <= 8 && rect.height > 0 && rect.height < 90 && element.children.length <= 4;
              });

              if (hit) {
                hit.style.display = 'none';
              }
            };

            hideBanner();


            const getToken = () => {
              try {
                const raw = localStorage.getItem('userToken');
                if (!raw) {
                  return null;
                }
                const value = JSON.parse(raw);
                return typeof value === 'string' ? value : (value && value.value) || null;
              } catch (error) {
                return null;
              }
            };

            const authFetch = (url) => {
              const token = getToken();
              return fetch(url, {
                credentials: 'include',
                headers: token ? { Authorization: 'Bearer ' + token } : {},
              });
            };

            const hideTopUp = () => {
              if (location.pathname.indexOf('/usage') !== 0) {
                return;
              }
              document.querySelectorAll('button, a').forEach((element) => {
                if ((element.textContent || '').trim() === '\u53bb\u5145\u503c') {
                  element.style.display = 'none';
                }
              });
            };

            const hideProfileExtras = () => {
              if (location.pathname.indexOf('/profile') !== 0) {
                return;
              }

              const textOf = (element) => (element.textContent || '').replace(/\s+/g, '').trim();

              document.querySelectorAll('button, a, [role="button"]').forEach((element) => {
                const text = textOf(element);
                if (text === '\u9000\u51fa\u767b\u5f55' || text === '\u6ce8\u9500') {
                  element.style.display = 'none';
                }
              });

              document.querySelectorAll('div, span, label').forEach((element) => {
                if (element.children.length) {
                  return;
                }
                const text = textOf(element);
                if (text !== '\u8272\u5f69\u4e3b\u9898' && text !== '\u8bed\u8a00') {
                  return;
                }

                let row = element;
                for (let i = 0; i < 4 && row; i += 1) {
                  const rect = row.getBoundingClientRect();
                  if (
                    rect.height > 20 &&
                    rect.height < 160 &&
                    row.querySelector('button, select, [role="combobox"], [class*="select"]')
                  ) {
                    row.style.display = 'none';
                    break;
                  }
                  row = row.parentElement;
                }
              });
            };

            hideTopUp();
            hideProfileExtras();
            setInterval(() => {
              hideBanner();
              hideTopUp();
              hideProfileExtras();
            }, 1000);

            const selectApiKeyFilter = async () => {
              if (location.pathname.indexOf('/usage') !== 0) {
                return;
              }

              const configured = String(nativeKeyValue || '');
              if (!configured) {
                return;
              }

              const suffix = configured.slice(-4).toLowerCase();
              const prefix = configured.slice(3, 8).toLowerCase();

              const controls = Array.from(
                document.querySelectorAll('button, [role="button"], [class*="select"], [class*="Select"]')
              );
              const filter = controls.find((element) => {
                const text = (element.textContent || '').replace(/\s+/g, ' ').trim();
                return text.indexOf('API Key') >= 0 && text.indexOf('\u5168\u90e8') >= 0;
              });

              if (!filter) {
                return;
              }

              filter.click();
              await new Promise((resolve) => window.setTimeout(resolve, 500));

              const options = Array.from(
                document.querySelectorAll(
                  '[role="option"], li, [class*="option"], [class*="Option"], [class*="item"], [class*="Item"]'
                )
              );

              const candidates = options
                .map((element) => {
                  const text = (element.textContent || '').toLowerCase();
                  let score = 0;
                  if (text.indexOf('sk-') >= 0) {
                    score += 1;
                  }
                  if (suffix && text.indexOf(suffix) >= 0) {
                    score += 2;
                  }
                  if (prefix && text.indexOf(prefix) >= 0) {
                    score += 3;
                  }
                  return { element, score };
                })
                .filter((entry) => entry.score >= 3)
                .sort((a, b) => b.score - a.score);

              if (candidates.length) {
                candidates[0].element.click();
              }
            };

            window.setTimeout(() => {
              if (!selectApiKeyFilter.done) {
                selectApiKeyFilter.done = true;
                void selectApiKeyFilter();
              }
            }, 2200);
            let sent = false;
            const tick = async () => {
              if (sent || /sign_in|signin|login/i.test(location.pathname)) {
                return;
              }

              let user = null;
              try {
                const response = await authFetch('/auth-api/v0/users/current');
                const json = await response.json();
                user = (json && json.data && json.data.biz_data) || null;
              } catch (error) {}

              let balance = '';
              try {
                const response = await authFetch('/api/v0/users/get_user_summary');
                const json = await response.json();
                const data = json && json.data && json.data.biz_data;
                if (data) {
                  const wallets = []
                    .concat(data.normal_wallets || [], data.bonus_wallets || [])
                    .filter((wallet) => wallet && wallet.currency === 'CNY');
                  if (wallets.length) {
                    balance = wallets
                      .reduce((sum, wallet) => sum + Number(wallet.balance || 0), 0)
                      .toFixed(2);
                  }
                }
              } catch (error) {}

              if (!user && !balance) {
                return;
              }

              sent = true;
              const profile = (user && user.id_profile) || {};
              let avatar = profile.picture || (user && user.avatar_url) || '';
              if (avatar && avatar.indexOf('http') !== 0) {
                avatar = location.origin + (avatar.charAt(0) === '/' ? '' : '/') + avatar;
              }

              post('account.profile', {
                name: profile.name || (user && user.name) || '',
                phone: (user && (user.mobile || user.mobile_number)) || '',
                email: (user && user.email) || '',
                avatar,
                balance,
                token: getToken() || '',
              });
            };

            setInterval(tick, 1500);
            tick();
          };

          const mount = () => {
            if (document.getElementById('ds-win-controls')) {
              return;
            }

            const style = document.createElement('style');
            style.textContent = `
              #ds-win-controls { position: fixed; top: 0; right: 0; z-index: 2147483647; display: flex; height: 32px; }
              #ds-win-controls button { display: flex; align-items: center; justify-content: center; width: 44px; height: 32px; padding: 0; border: none; background: transparent; color: var(--dsw-alias-label-secondary, #9a9a9a); cursor: pointer; }
              #ds-win-controls button:hover { background-color: var(--dsw-alias-interactive-bg-hover, rgba(127,127,127,.2)); }
              #ds-win-controls button[data-close]:hover { background-color: #e81123; color: #fff; }
            `;
            document.head.appendChild(style);

            const controls = document.createElement('div');
            controls.id = 'ds-win-controls';

            const min = document.createElement('button');
            min.innerHTML = '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.2"><path d="M5 12h14"/></svg>';
            min.title = '\u6700\u5c0f\u5316';

            const max = document.createElement('button');
            max.innerHTML = '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.2"><rect x="5" y="5" width="14" height="14" rx="2"/></svg>';
            max.title = '\u6700\u5927\u5316';

            const close = document.createElement('button');
            close.innerHTML = '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.2"><path d="M6 6l12 12M18 6L6 18"/></svg>';
            close.title = '\u5173\u95ed';
            close.dataset.close = '1';

            controls.append(min, max, close);
            document.body.appendChild(controls);

            min.addEventListener('click', () => post('window.minimize'));
            max.addEventListener('click', () => post('window.maximizeToggle'));
            close.addEventListener('click', () => post('window.close'));

            const interactive = 'button, a, input, textarea, select, svg, [role="button"], [contenteditable="true"], [tabindex]';

            document.addEventListener('mousedown', (event) => {
              if (event.button !== 0 || event.clientY > 40) {
                return;
              }
              const edge = 5;
              if (
                event.clientX < edge ||
                event.clientY < edge ||
                event.clientX > window.innerWidth - edge ||
                event.clientY > window.innerHeight - edge
              ) {
                return;
              }
              if (event.target.closest(interactive)) {
                return;
              }

              // 超过阈值才进入拖动，保证双击标题栏能正常最大/还原
              const startX = event.clientX;
              const startY = event.clientY;
              let dragging = false;
              const cleanup = () => {
                document.removeEventListener('mousemove', onMove, true);
                document.removeEventListener('mouseup', onUp, true);
              };
              const onMove = (moveEvent) => {
                if (dragging) {
                  return;
                }
                if (Math.abs(moveEvent.clientX - startX) > 3 || Math.abs(moveEvent.clientY - startY) > 3) {
                  dragging = true;
                  cleanup();
                  post('window.drag');
                }
              };
              const onUp = () => cleanup();
              document.addEventListener('mousemove', onMove, true);
              document.addEventListener('mouseup', onUp, true);
            }, true);

            document.addEventListener('dblclick', (event) => {
              const edge = 5;
              if (
                event.clientY > 40 ||
                event.clientX < edge ||
                event.clientY < edge ||
                event.clientX > window.innerWidth - edge ||
                event.clientY > window.innerHeight - edge ||
                event.target.closest(interactive)
              ) {
                return;
              }
              post('window.maximizeToggle');
            }, true);

            let hit = 0;
            let maximized = false;
            window.__dsSetMaximized = (value) => {
              maximized = !!value;
              max.title = maximized ? '\u8fd8\u539f' : '\u6700\u5927\u5316';
              max.setAttribute('aria-label', max.title);
              max.innerHTML = maximized
                ? '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.2"><rect x="8" y="8" width="11" height="11" rx="1.5"/><path d="M16 8V6a2 2 0 0 0-2-2H6a2 2 0 0 0-2 2v8a2 2 0 0 0 2 2h2"/></svg>'
                : '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.2"><rect x="5" y="5" width="14" height="14" rx="2"/></svg>';
              if (maximized) {
                hit = 0;
                document.body.style.cursor = '';
              }
            };
            const cursorFor = (value) => ({
              10: 'w-resize',
              11: 'e-resize',
              12: 'n-resize',
              15: 's-resize',
              13: 'nwse-resize',
              17: 'nwse-resize',
              14: 'nesw-resize',
              16: 'nesw-resize',
            })[value] || '';

            document.addEventListener('mousemove', (event) => {
              if (maximized) {
                return;
              }
              const margin = 5;
              const left = event.clientX < margin;
              const right = event.clientX > window.innerWidth - margin;
              const top = event.clientY < margin;
              const bottom = event.clientY > window.innerHeight - margin;
              hit = left && top ? 13 : right && top ? 14 : left && bottom ? 16 : right && bottom ? 17 : left ? 10 : right ? 11 : top ? 12 : bottom ? 15 : 0;
              document.body.style.cursor = cursorFor(hit);
            }, true);

            document.addEventListener('mousedown', (event) => {
              if (maximized) {
                return;
              }
              if (hit && event.button === 0) {
                event.preventDefault();
                event.stopPropagation();
                post('window.resize', { hit });
              }
            }, true);

            if (location.hostname === 'platform.deepseek.com') {
              mountPlatform();
            }
          };

          if (document.readyState === 'loading') {
            document.addEventListener('DOMContentLoaded', mount, { once: true });
          } else {
            mount();
          }
        })();
        """;
    }

    private bool _platformLoginMode;

    public void OpenPlatformInApp(string url, bool login)
    {
        if (!url.StartsWith("https://platform.deepseek.com/", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _platformLoginMode = login;
        Web.CoreWebView2?.Navigate(url);
    }

    public void NavigateApp()
    {
        _platformLoginMode = false;
        Web.CoreWebView2?.Navigate("https://app.deepseek/index.html");
    }

    public bool ConsumePlatformLogin()
    {
        var value = _platformLoginMode;
        _platformLoginMode = false;
        return value;
    }

    private void EnsureInstalledIntegration()
    {
        try
        {
            var dir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            var marker = Path.Combine(dir, "installed.txt");
            if (!File.Exists(marker))
            {
                return;
            }

            var exe = Path.Combine(dir, "DeepSeekChat.exe");
            if (!File.Exists(exe))
            {
                return;
            }

            var desktop = File.ReadAllText(marker).Contains("desktop=1", StringComparison.OrdinalIgnoreCase);
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            EnsureShortcut(Path.Combine(programs, "DeepSeek CE.lnk"), exe, dir);
            if (desktop)
            {
                EnsureShortcut(
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "DeepSeek CE.lnk"),
                    exe,
                    dir);
            }

            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DeepSeekCE");
            key.SetValue("DisplayName", "DeepSeek CE");
            key.SetValue("DisplayVersion", "0.1.0");
            key.SetValue("Publisher", "XJoffice ChenMoZhongChen");
            key.SetValue("DisplayIcon", exe);
            key.SetValue("InstallLocation", dir);
            key.SetValue("UninstallString", $"powershell -NoProfile -ExecutionPolicy Bypass -File \"{Path.Combine(dir, "uninstall.ps1")}\"");
            key.SetValue("NoModify", 1, Microsoft.Win32.RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, Microsoft.Win32.RegistryValueKind.DWord);
        }
        catch
        {
            // 安装集成失败不影响启动
        }
    }

    private static void EnsureShortcut(string linkPath, string exePath, string workingDirectory)
    {
        if (File.Exists(linkPath))
        {
            return;
        }

        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null)
        {
            return;
        }

        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic shortcut = shell.CreateShortcut(linkPath);
        shortcut.TargetPath = exePath;
        shortcut.WorkingDirectory = workingDirectory;
        shortcut.IconLocation = exePath + ",0";
        shortcut.Save();
    }

    internal static void Log(string message)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(AppPaths.LogsDir, "boot.log"),
                $"{DateTimeOffset.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败不影响启动
        }
    }

    public void PostToWeb(string type, object? payload, string? requestId = null)
    {
        var message = new Dictionary<string, object?>
        {
            ["type"] = type,
            ["id"] = requestId,
            ["payload"] = payload,
        };

        var json = JsonSerializer.Serialize(message, JsonDefaults.Options);
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => PostRaw(json)));
            return;
        }

        PostRaw(json);
    }

    private void PostRaw(string json) => Web.CoreWebView2?.PostWebMessageAsJson(json);

    public void MinimizeWindow() => WindowState = WindowState.Minimized;

    public void ToggleMaximizeWindow() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    public void CloseWindow() => Close();

    public void StartDrag()
    {
        if (WindowState == WindowState.Maximized)
        {
            GetCursorPos(out var cursor);
            var dpi = VisualTreeHelper.GetDpi(this);
            var screenX = cursor.X / dpi.DpiScaleX;
            var screenY = cursor.Y / dpi.DpiScaleY;
            var ratio = ActualWidth > 0 ? (screenX - Left) / ActualWidth : 0.5;
            ratio = Math.Clamp(ratio, 0.05, 0.95);

            WindowState = WindowState.Normal;
            Left = screenX - Width * ratio;
            Top = Math.Max(0, screenY - 16);
        }

        ReleaseCapture();
        SendMessage(Handle, WmNcLButtonDown, HtCaption, IntPtr.Zero);
        RestoreWebFocusAfterWindowMove();
    }

    public void StartResize(int hitTest)
    {
        if (hitTest <= 0 || WindowState == WindowState.Maximized)
        {
            return;
        }

        ReleaseCapture();
        SendMessage(Handle, WmNcLButtonDown, hitTest, IntPtr.Zero);
        RestoreWebFocusAfterWindowMove();
    }

    /// <summary>
    /// 拖动/缩放会让系统接管鼠标捕获，个别输入法的 TSF 上下文会因此丢失焦点。
    /// 等系统移动循环结束后重新聚焦 WebView，让输入法重新挂到页面输入框上。
    /// </summary>
    private void RestoreWebFocusAfterWindowMove()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                if (!IsActive)
                {
                    Activate();
                }
                Web.Focus();
            }
            catch
            {
                // 窗口关闭或 WebView2 尚未就绪时忽略
            }
        }), System.Windows.Threading.DispatcherPriority.Input);
    }

    private IntPtr Handle => new WindowInteropHelper(this).Handle;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WndProc);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmNcHitTest)
        {
            if (WindowState != WindowState.Maximized)
            {
                var value = lParam.ToInt64();
                var screenPoint = new System.Windows.Point(
                    (short)(value & 0xFFFF),
                    (short)((value >> 16) & 0xFFFF));
                var point = PointFromScreen(screenPoint);
                const double edge = 6;

                var left = point.X < edge;
                var right = point.X > ActualWidth - edge;
                var top = point.Y < edge;
                var bottom = point.Y > ActualHeight - edge;

                var hit = 0;
                if (left && top)
                {
                    hit = HtTopLeft;
                }
                else if (right && top)
                {
                    hit = HtTopRight;
                }
                else if (left && bottom)
                {
                    hit = HtBottomLeft;
                }
                else if (right && bottom)
                {
                    hit = HtBottomRight;
                }
                else if (left)
                {
                    hit = HtLeft;
                }
                else if (right)
                {
                    hit = HtRight;
                }
                else if (top)
                {
                    hit = HtTop;
                }
                else if (bottom)
                {
                    hit = HtBottom;
                }

                if (hit != 0)
                {
                    handled = true;
                    return new IntPtr(hit);
                }
            }

            return IntPtr.Zero;
        }

        if (msg != WmGetMinMaxInfo)
        {
            return IntPtr.Zero;
        }

        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        var info = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
        {
            return IntPtr.Zero;
        }

        var minMax = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        var work = info.rcWork;
        var monitorArea = info.rcMonitor;
        minMax.ptMaxPosition.X = work.Left - monitorArea.Left;
        minMax.ptMaxPosition.Y = work.Top - monitorArea.Top;
        minMax.ptMaxSize.X = work.Right - work.Left;
        minMax.ptMaxSize.Y = work.Bottom - work.Top;
        Marshal.StructureToPtr(minMax, lParam, false);
        handled = true;
        return IntPtr.Zero;
    }

    private void SetupTray()
    {
        try
        {
            var path = Environment.ProcessPath;
            var icon = path is null ? null : System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon is null)
            {
                return;
            }

            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("打开 DeepSeek CE", null, (_, _) => RestoreFromTray());
            menu.Items.Add("退出", null, (_, _) => Close());

            _tray = new Forms.NotifyIcon
            {
                Icon = icon,
                Text = "DeepSeek CE",
                Visible = true,
                ContextMenuStrip = menu,
            };
            _tray.DoubleClick += (_, _) => RestoreFromTray();
        }
        catch
        {
            // 托盘不可用时忽略
        }
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnClosed(EventArgs e)
    {
        _tray?.Dispose();
        _tray = null;

        try
        {
            Web.Dispose();
        }
        catch
        {
            // 关闭时释放失败可忽略
        }

        base.OnClosed(e);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Point ptReserved;
        public Point ptMaxSize;
        public Point ptMaxPosition;
        public Point ptMinTrackSize;
        public Point ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int cbSize;
        public Rect rcMonitor;
        public Rect rcWork;
        public int dwFlags;
    }

    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);
}
