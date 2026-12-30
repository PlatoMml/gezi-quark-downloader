// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using GeZi.Core.Api;
using GeZi.Core.Accounts;
using GeZi.Core.Support;
using GeZi.Providers;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Xunlei;
using GeZi.Providers.C139;
using GeZi.Providers.Pan115;
using GeZi.Providers.Tianyi;
using GeZi.Providers.PikPak;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;

using GeZi.Services;
namespace GeZi
{
    /// <summary>登录窗已经校验通过的凭证与实例；交给主窗直接接管，避免再校验一次。</summary>
    internal sealed class LoginCapture : IDisposable
    {
        public string Credential { get; set; } = "";
        public string Nick { get; set; } = "";
        public string AvatarUrl { get; set; } = "";
        public string AccountId { get; set; } = "";
        public string AccountSig { get; set; } = "";
        public bool Prevalidated { get; set; }
        public QuarkClient QuarkClient { get; set; }
        public IPanProvider Provider { get; set; }
        public bool Adopted { get; set; }

        public void Dispose()
        {
            if (Adopted) return;
            try { QuarkClient?.Dispose(); } catch { /* 登录窗回调没接管时释放临时客户端；释放失败不影响登录结果。 */ }
            try { Provider?.Dispose(); } catch { /* 同上：临时 provider 释放失败最多晚一点回收连接。 */ }
            QuarkClient = null;
            Provider = null;
        }
    }

    /// <summary>登录窗一次校验的结果（含可接管的客户端/provider 实例）。</summary>
    internal sealed class LoginValidation
    {
        public bool Ok { get; set; }
        public string Nick { get; set; } = "";
        public string Error { get; set; } = "";
        public string AvatarUrl { get; set; } = "";
        public string AccountId { get; set; } = "";
        public string AccountSig { get; set; } = "";
        public string NewToken { get; set; } = "";
        public QuarkClient QuarkClient { get; set; }
        public IPanProvider Provider { get; set; }

        public void DisposeUnused()
        {
            try { QuarkClient?.Dispose(); } catch { /* 校验失败时释放临时客户端；释放失败不影响失败结论。 */ }
            try { Provider?.Dispose(); } catch { /* 校验失败时释放临时 provider；释放失败不影响失败结论。 */ }
            QuarkClient = null;
            Provider = null;
        }
    }

    /// <summary>网盘内嵌登录窗口：加载官方登录页，用户登录后自动把 Cookie 抓回来。</summary>
    internal sealed partial class WebLoginWindow : Window
    {
        /// <summary>轮询间隔：读 Cookie 很便宜，1.5 秒足够灵敏。</summary>
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

        /// <summary>真实网络校验的最小间隔（登录过程会先出现中间态 Cookie）。</summary>
        private static readonly TimeSpan ValidateThrottle = TimeSpan.FromSeconds(1.5);

        private readonly PanKind _kind;
        private readonly Action<LoginCapture> _onCaptured;     // 拿到有效凭证后回调（UI 线程）
        private readonly Action<string> _log;

        private WebView2 _web;
        private TextBlock _status;

        /// <summary>状态圆点（2026-11-03 新增）：颜色随状态变，替代原来的一长串技术说明。</summary>
        private System.Windows.Shapes.Ellipse _statusDot;

        /// <summary>打开时是否先清掉内嵌浏览器的登录状态（见构造函数的参数说明）。</summary>
        private readonly bool _clearSessionOnStart;

        /// <summary>2026-11-04：打开时导航到的**自定义地址**。</summary>
        private readonly string _startUrl;

        /// <summary>2026-12-22：WebView2 用户数据目录键；null = 按网盘共享（profile-aliyun）。</summary>
        private readonly string _profileKey;

        /// <summary>2026-12-26：阿里校验令牌时复用已有设备身份，避免每次内嵌登录都新建设备（设备上限 10 台）。</summary>
        private readonly string _aliyunDeviceId;
        private readonly string _aliyunDevicePrivateKey;

        private Button _manualBtn;
        // 🚨 2026-11-03：「换账号」按钮已从界面删除（用户要求），

        private System.Windows.Threading.DispatcherTimer _poll;
        /// <summary>页面宽度适配的防抖定时器（导航完成/窗口改大小后重算缩放）。</summary>
        private System.Windows.Threading.DispatcherTimer _fitTimer;
        private DateTime _lastValidateAt = DateTime.MinValue;
        private string _lastFailedCookie = "";
        /// <summary>localStorage 键名诊断是否已经记过（只记一次，避免刷日志）。</summary>
        private bool _diagLogged;

        /// <summary>状态栏上一次写过的文本。</summary>
        private string _lastStatusText = "";
        private bool _finished;
        private bool _validating;
        private string _dataFolder;

        /// <param name="kind">要登录的网盘。</param>
        /// <param name="onCaptured">拿到并验证通过的 Cookie（原始整串）。</param>
        /// <param name="log">日志回调（可为 null）。</param>
        /// <param name="clearSessionOnStart">打开时是否先清掉内嵌浏览器记住的登录状态。</param>
        /// <param name="startUrl">2026-11-04 新增：打开时导航到的自定义地址；null = 用默认登录页。</param>
        public WebLoginWindow(PanKind kind, Action<LoginCapture> onCaptured, Action<string> log,
            bool clearSessionOnStart = false, string startUrl = null, string profileKey = null,
            string aliyunDeviceId = null, string aliyunDevicePrivateKey = null)
        {
            _kind = kind;
            _onCaptured = onCaptured;
            _log = log;
            _clearSessionOnStart = clearSessionOnStart;
            _startUrl = startUrl;
            _profileKey = profileKey;
            _aliyunDeviceId = aliyunDeviceId;
            _aliyunDevicePrivateKey = aliyunDevicePrivateKey;

            Title = PanUrlParser.DisplayNameOf(kind) + " 登录";
            // 与其它弹窗统一：自绘标题栏 + 主题背景 + 主题字体。
            Rect wa = SystemParameters.WorkArea;
            double winW = wa.Width > 0 ? Math.Min(960, Math.Max(840, wa.Width - 240)) : 960;
            double winH = wa.Height > 0 ? Math.Min(740, Math.Max(580, wa.Height - 200)) : 740;
            DialogChrome.StyleWindow(this, winW, winH);

            BuildLayout();
            Loaded += OnLoaded;
            Closed += OnClosed;
        }

        private void BuildLayout()
        {
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // ---------- 顶部说明 ----------
            // 2026-12-25（用户：「下方空间太大，应该让更多空间留给网页」）：
            // 上下两条都压紧（顶部 16→10、底部 12/14→8/8、按钮行 34→30 高），
            // 省出来的 ~70px 全给 WebView2。
            var top = new Border
            {
                Padding = new Thickness(24, 10, 24, 10),
                BorderThickness = new Thickness(0, 0, 0, 1),
            };
            top.SetResourceReference(Border.BackgroundProperty, "AppBgBrush");
            top.SetResourceReference(Border.BorderBrushProperty, "BorderBrushSoft");

            // 🚨 2026-11-03 重做顶部（用户报「怎么这么多奇怪的字，普通用户根本不懂」）：
            var topPanel = new StackPanel();
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
            var titleText = new TextBlock
            {
                Text = PanUrlParser.DisplayNameOf(_kind) + " 登录",
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            };
            titleText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            titleRow.Children.Add(titleText);
            topPanel.Children.Add(titleRow);

            // 状态行：圆点 + 一句话（圆点颜色随状态变，比长句更直观）
            var statusRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 4, 0, 0),
            };
            _statusDot = new System.Windows.Shapes.Ellipse
            {
                Width = 7,
                Height = 7,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            };
            _statusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "TextTertiaryBrush");
            statusRow.Children.Add(_statusDot);

            _status = new TextBlock
            {
                Text = "正在加载…",
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };
            _status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            statusRow.Children.Add(_status);
            topPanel.Children.Add(statusRow);
            top.Child = topPanel;
            Grid.SetRow(top, 0);
            root.Children.Add(top);

            // WebView2 容器
            _web = new WebView2 { Visibility = Visibility.Hidden };
            Grid.SetRow(_web, 1);
            root.Children.Add(_web);

            // ---------- 底部按钮 ----------
            // 2026-12-26（用户：「这里下方的俩按钮不好看」）：
            // 原来底部栏是 AppBg 灰底 + 两个透明底灰字按钮（像文字链接）。
            // 改成白底栏 + 两个描边按钮（SecondaryButton 样式：白底 + 1px 边框 + 圆角 8）。
            var bottom = new Border
            {
                Padding = new Thickness(20, 8, 20, 8),
                BorderThickness = new Thickness(0, 1, 0, 0),
            };
            bottom.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            bottom.SetResourceReference(Border.BorderBrushProperty, "BorderBrushSoft");

            var outlineStyle = TryFindResource("SecondaryButton") as Style;
            _manualBtn = DialogChrome.SecondaryButton("导入 Cookie");
            if (outlineStyle != null) _manualBtn.Style = outlineStyle;
            _manualBtn.ToolTip = "自动检测没反应时，从浏览器 DevTools 复制整串 Cookie 粘贴进来";
            _manualBtn.Click += (s, e) => ShowManualInput();

            // 🚨 2026-10-26 用户反馈：「点了内嵌登录之后，窗口一出现就自动登录回之前的账号，
            // 根因：内嵌浏览器用的是**按网盘固定的 profile 目录**（profile-aliyun / -quark …），

            var closeBtn = DialogChrome.SecondaryButton("取消");
            if (outlineStyle != null) closeBtn.Style = outlineStyle;
            closeBtn.IsCancel = true;
            closeBtn.Click += (s, e) => Close();

            var btnRow = DialogChrome.ButtonRow(_manualBtn, closeBtn);
            btnRow.HorizontalAlignment = HorizontalAlignment.Right;
            // 压紧按钮条：去掉上方 16px 外边距、内边距 10→6、按钮 34→30 高（省 ~54px 给网页）。
            btnRow.Margin = new Thickness(0);
            btnRow.Padding = new Thickness(10, 6, 10, 6);
            _manualBtn.Height = 32;
            closeBtn.Height = 32;
            bottom.Child = btnRow;
            Grid.SetRow(bottom, 2);
            root.Children.Add(bottom);

            Content = root;
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            try
            {
                // 独立的用户数据目录：不污染本机 Edge 的配置与会话。
                _dataFolder = WebView2Runtime.CreateIsolatedDataFolder(
                    string.IsNullOrEmpty(_profileKey) ? _kind.ToString() : _profileKey);

                // 2026-12-26：天翼 COOKIE_LOGIN_USER 绑定登录出口 IP；WebView2 默认走 IPv6、API 走 IPv4 会 check ip error。
                // 天翼登录窗口强制 IPv4 直连，与 TianyiClient 的请求出口保持一致。
                CoreWebView2EnvironmentOptions envOptions = null;
                if (_kind == PanKind.Tianyi)
                    envOptions = new CoreWebView2EnvironmentOptions("--disable-ipv6 --no-proxy-server");

                var env = await CoreWebView2Environment.CreateAsync(
                    browserExecutableFolder: null,
                    userDataFolder: _dataFolder,
                    options: envOptions);

                await _web.EnsureCoreWebView2Async(env);

                var s = _web.CoreWebView2.Settings;
                s.AreDevToolsEnabled = false;
                s.AreDefaultContextMenusEnabled = false;
                s.IsStatusBarEnabled = false;
                s.IsPasswordAutosaveEnabled = false;
                s.IsGeneralAutofillEnabled = false;
                // 保留脚本/存储/第三方 Cookie —— 登录页是 SPA，全靠这些
                s.IsScriptEnabled = true;
                s.AreHostObjectsAllowed = false;

                // 桌面 UA：不伪装会拿到移动版布局，UC 登录页在窄视口下几乎没法操作
                _web.CoreWebView2.Settings.UserAgent =
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
                    + "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

                _web.CoreWebView2.NavigationCompleted += (s2, e2) =>
                {
                    _status.Text = e2.IsSuccess
                        ? "请在页面中完成登录。登录成功后本窗口会自动关闭。"
                        : "页面加载失败（" + e2.WebErrorStatus + "），可点「导入 Cookie」。";
                    if (e2.IsSuccess)
                    {
                        // 2026-12-22：SPA 渲染完再测页面宽度，宽于视口就自动缩小到完整显示。
                        // 原来两次 Schedule 共用一个 _fitTimer，后一次会覆盖前一次；改成按序列多次测量。
                        _fitAfterZoom = 0;
                        _ = FitSequenceAsync(++_fitSeq);
                    }
                };
                _web.SizeChanged += (s2, e2) => ScheduleFitWebContent(350);

                // 🚨🚨 2026-11-03：登新账号时必须先清掉内嵌浏览器记住的登录状态。
                // 否则阿里/迅雷的页面会**瞬间跳进已登录首页**（用户报「点登录账号
                if (_clearSessionOnStart)
                {
                    SetStatus("正在准备登录…");
                    try
                    {
                        await ClearBrowsingDataAsync(_web.CoreWebView2);
                        _log?.Invoke("[登录] 已清除内嵌浏览器的登录状态（新账号模式）");
                    }
                    catch (Exception ex)
                    {
                        // 清不掉不阻塞：最坏情况是用户看到已登录页，还能点「导入 Cookie」。
                        _log?.Invoke("[登录] 清除登录状态失败（继续打开）：" + ex.Message);
                    }
                }

                _web.Visibility = Visibility.Visible;
                // 2026-11-04：有自定义地址就用它（注册流程），否则用默认登录页。
                string startUrl = string.IsNullOrEmpty(_startUrl) ? LoginUrlFor(_kind) : _startUrl;
                _web.CoreWebView2.Navigate(startUrl);

                StartPolling();
            }
            catch (Exception ex)
            {
                // 运行时缺失 / 创建失败：明确告知，并引导手动通道
                _status.Text = "内嵌登录无法启动：" + ex.Message
                    + "。可点下方「导入 Cookie」继续。";
                _log?.Invoke("[登录] WebView2 启动失败: " + ex.Message);
            }
        }

        /// <summary>防抖后重算页面缩放（导航完成 / 窗口改大小都会调）。</summary>
        private void ScheduleFitWebContent(int delayMs)
        {
            try
            {
                if (_web == null || _web.CoreWebView2 == null) return;
                if (_fitTimer == null)
                {
                    _fitTimer = new System.Windows.Threading.DispatcherTimer
                    {
                        Interval = TimeSpan.FromMilliseconds(delayMs),
                    };
                    _fitTimer.Tick += (s, e) =>
                    {
                        try { _fitTimer.Stop(); } catch { }
                        _ = FitWebContentAsync();
                    };
                }
                _fitTimer.Stop();
                _fitTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
                _fitTimer.Start();
            }
            catch
            {
                // 适配失败只影响观感，页面照常可操作。
            }
        }

        private int _fitAfterZoom;
        private int _fitSeq;

        /// <summary>导航完成后按 1s / 2.2s / 4.5s 再各测一次（SPA 慢渲染），直到页面宽度稳定。</summary>
        private async Task FitSequenceAsync(int seq)
        {
            int[] delays = { 1000, 2200, 4500 };
            foreach (int delay in delays)
            {
                try { await Task.Delay(delay); } catch { return; }
                if (seq != _fitSeq || _web == null || _web.CoreWebView2 == null) return;
                await FitWebContentAsync();
            }
        }

        /// <summary>页面比视口宽时按比例缩小（ZoomFactor），让桌面版登录页完整显示不裁右侧； 页面不宽时恢复 1.0。</summary>
        private async Task FitWebContentAsync()
        {
            try
            {
                var core = _web != null ? _web.CoreWebView2 : null;
                if (core == null) return;
                // 2026-12-22：天翼等页面用 overflow-x:hidden 裁掉右侧登录面板，scrollWidth 测不出真实内容宽；
                // 遍历可见元素取最大右边界（position:fixed 相对视口，不算），再与 scrollWidth 取较大者。
                string json = await core.ExecuteScriptAsync(
                    "(function(){var d=document.documentElement,b=document.body;"
                    + "var w=Math.max(d?d.scrollWidth:0,b?b.scrollWidth:0);"
                    + "var sx=window.scrollX||0;"
                    + "if(b&&b.querySelectorAll){var els=b.querySelectorAll('*');"
                    + "for(var i=0;i<els.length;i++){var el=els[i];"
                    + "if(!el.getClientRects||el.getClientRects().length===0)continue;"
                    + "var st=window.getComputedStyle?window.getComputedStyle(el):null;"
                    + "if(st&&(st.visibility==='hidden'||st.position==='fixed'))continue;"
                    + "var r=el.getBoundingClientRect();"
                    + "if(r.width<=0||r.height<=0)continue;"
                    + "var right=r.right+sx;if(right>w)w=right;}}"
                    + "var v=window.innerWidth||0;return String(Math.round(w))+'|'+String(Math.round(v));})()");
                string raw = (json ?? "").Trim();
                if (raw.Length >= 2 && raw[0] == '"' && raw[raw.Length - 1] == '"')
                    raw = raw.Substring(1, raw.Length - 2);
                string[] parts = raw.Split('|');
                double contentW, viewW;
                if (parts.Length != 2
                    || !double.TryParse(parts[0], out contentW)
                    || !double.TryParse(parts[1], out viewW)
                    || contentW <= 0 || viewW <= 0)
                    return;

                double cur = _web.ZoomFactor;
                if (cur <= 0) cur = 1.0;
                // viewW 随 ZoomFactor 反向变化（zoom=1 时的视口宽 = viewW * cur），用它算目标缩放可避免来回振荡。
                double baseView = viewW * cur;
                double target = cur;
                if (contentW > baseView + 8)
                    target = Math.Max(0.5, Math.Round(baseView / contentW * 100) / 100.0);
                else if (cur < 0.999)
                    target = 1.0;
                if (Math.Abs(target - cur) > 0.02)
                {
                    _web.ZoomFactor = target;
                    // 缩放后页面可能重新排版：延迟复测一次（最多两次，防止死循环）。
                    if (_fitAfterZoom < 2)
                    {
                        _fitAfterZoom++;
                        ScheduleFitWebContent(600);
                    }
                }
            }
            catch
            {
                // 页面还没就绪 / 已关闭：下次导航或改窗口大小时会再试。
            }
        }

        /// <summary>「换账号」：清掉内嵌浏览器记住的登录状态，回到干净的登录页。</summary>
        /// <summary>清掉内嵌浏览器记住的登录状态（Cookie / localStorage / IndexedDB）。</summary>
        private static async Task ClearBrowsingDataAsync(CoreWebView2 core)
        {
            if (core == null) return;

            // 🚨 2026-10-28 的教训（保留说明）：原来的做法是两半：
            // 只清登录态相关的几类，保留 Cache —— 否则重新加载登录页会慢一大截。
            await core.Profile.ClearBrowsingDataAsync(
                CoreWebView2BrowsingDataKinds.Cookies
                | CoreWebView2BrowsingDataKinds.LocalStorage
                | CoreWebView2BrowsingDataKinds.IndexedDb);

            // 再补一发页面内清理：有些 SPA 把状态挂在内存 store 里，
            // 光清存储不清内存，页面自己还以为登着。这发只作为兜底。
            try
            {
                const string wipe =
                    "try{localStorage.clear();}catch(e){}"
                    + "try{sessionStorage.clear();}catch(e){}";
                await core.ExecuteScriptAsync(wipe);
            }
            catch
            {
                // 主清理已由 Profile.ClearBrowsingDataAsync 按存储类型覆盖所有 origin，这段页面内脚本只是补刀
            }

            // 给 Cookie 管理器一点落盘时间
            await Task.Delay(300);
        }

        private async Task SwitchAccountAsync()
        {
            var core = _web != null ? _web.CoreWebView2 : null;
            if (core == null) return;

            _status.Text = "正在清除内嵌浏览器记住的登录状态…";
            try
            {
                // 清理逻辑已抽到 ClearBrowsingDataAsync（打开时与换账号共用同一份）
                await ClearBrowsingDataAsync(core);

                // 重新打开登录页（加时间戳绕开缓存）
                string url = LoginUrlFor(_kind);
                core.Navigate(url + (url.Contains("?") ? "&" : "?") + "_r="
                    + DateTime.Now.Ticks.ToString(CultureInfo.InvariantCulture));

                _status.Text = "已清除上次的登录状态，请用另一个账号登录。已保存的账号不受影响。";
                _log?.Invoke("[登录] 已清除内嵌浏览器的登录状态（换账号）");
            }
            catch (Exception ex)
            {
                _status.Text = "清除登录状态失败：" + ex.Message + "，可直接点「导入 Cookie」。";
                _log?.Invoke("[登录] 清除内嵌登录状态失败: " + ex.Message);
            }
            finally
            {
            }
        }

        /// <summary>提示当前网盘需要哪几个关键 Cookie。</summary>
        /// <summary>统一设置状态：文字 + 圆点颜色。</summary>
        /// <param name="text">给人看的一句话。</param>
        /// <param name="brushKey">圆点颜色的资源键；null = 默认三级色。</param>
        private void SetStatus(string text, string brushKey = null)
        {
            try
            {
                if (_status != null) _status.Text = text ?? "";
                if (_statusDot != null)
                {
                    _statusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
                        string.IsNullOrEmpty(brushKey) ? "TextTertiaryBrush" : brushKey);
                }
            }
            catch
            {
                // 窗口可能已关闭或控件已释放；状态文字只影响提示，登录结论由 Cookie 回调决定
            }
        }

        private string RequiredFieldsHint()
        {
            switch (_kind)
            {
                case PanKind.Uc:
                    return UcConstants.CookiePus + " / " + UcConstants.CookiePuus;
                case PanKind.Quark:
                    return UcConstants.CookiePus + " / " + QuarkConstants.LoginCookieKey;
                case PanKind.C139:
                    return "authorization / auth_token";
                case PanKind.Pan115:
                    return "UID / CID / SEID";
                case PanKind.Tianyi:
                    return "COOKIE_LOGIN_USER / LOGIN_USER";
                default:
                    return "登录凭证";
            }
        }

        private async Task<LoginValidation> ValidateAsync(string cookie)
        {
            try
            {
                switch (_kind)
                {
                    case PanKind.Uc:
                        using (var uc = new UcDriveClient(cookie))
                        {
                            var (ok, nick, error) = await uc.ValidateCookieAsync(cookie).ConfigureAwait(true);
                            return new LoginValidation
                            {
                                Ok = ok,
                                Nick = ok ? (nick ?? "") : "",
                                Error = ok ? "" : (error ?? ""),
                                AvatarUrl = ok ? (uc.AvatarUrl ?? "") : "",
                                AccountId = ok ? (uc.AccountId ?? "") : "",
                            };
                        }
                    case PanKind.Quark:
                        // pan.quark.cn，会被 TLS 指纹 RST），失败后自动回退到 ListDirAsync，
                        var q = new QuarkClient(cookie);
                        try
                        {
                            var (qok, qnick) = await q.ValidateAsync().ConfigureAwait(true);
                            if (!qok)
                            {
                                q.Dispose();
                                return new LoginValidation { Ok = false, Error = "Cookie 校验未通过（可能未登录或已过期）" };
                            }
                            return new LoginValidation
                            {
                                Ok = true,
                                Nick = qnick ?? "",
                                AvatarUrl = q.AvatarUrl ?? "",
                                AccountSig = q.AccountSig ?? "",
                                QuarkClient = q,
                            };
                        }
                        catch
                        {
                            try { q.Dispose(); } catch { /* 校验抛异常时先释放临时客户端；释放失败不掩盖原始异常。 */ }
                            throw;
                        }
                    case PanKind.C139:
                        var c139 = new C139Client(cookie);
                        try
                        {
                            var (ok139, nick139) = await c139.ValidateAsync().ConfigureAwait(true);
                            if (!ok139)
                            {
                                string err139 = string.IsNullOrEmpty(c139.LastError) ? "Cookie 无效或已过期" : c139.LastError;
                                c139.Dispose();
                                return new LoginValidation { Ok = false, Error = err139 };
                            }
                            return new LoginValidation
                            {
                                Ok = true,
                                Nick = nick139 ?? "",
                                AvatarUrl = c139.AvatarUrl ?? "",
                                AccountId = c139.AccountId ?? "",
                                Provider = c139,
                            };
                        }
                        catch
                        {
                            try { c139.Dispose(); } catch { /* 校验抛异常时先释放临时 provider；释放失败不掩盖原始异常。 */ }
                            throw;
                        }
                    case PanKind.Pan115:
                        var ct = new Pan115Client(cookie);
                        try
                        {
                            var (okct, nickct) = await ct.ValidateAsync().ConfigureAwait(true);
                            if (!okct)
                            {
                                string errct = string.IsNullOrEmpty(ct.LastError) ? "Cookie 无效或已过期" : ct.LastError;
                                ct.Dispose();
                                return new LoginValidation { Ok = false, Error = errct };
                            }
                            return new LoginValidation
                            {
                                Ok = true,
                                Nick = nickct ?? "",
                                AvatarUrl = ct.AvatarUrl ?? "",
                                AccountId = ct.AccountId ?? "",
                                Provider = ct,
                            };
                        }
                        catch
                        {
                            try { ct.Dispose(); } catch { /* 校验抛异常时先释放临时 provider；释放失败不掩盖原始异常。 */ }
                            throw;
                        }
                    case PanKind.Tianyi:
                        var ty = new TianyiClient(cookie);
                        try
                        {
                            var (okty, nickty) = await ty.ValidateAsync().ConfigureAwait(true);
                            if (!okty)
                            {
                                string errty = string.IsNullOrEmpty(ty.LastError) ? "Cookie 无效或已过期" : ty.LastError;
                                ty.Dispose();
                                return new LoginValidation { Ok = false, Error = errty };
                            }
                            return new LoginValidation
                            {
                                Ok = true,
                                Nick = nickty ?? "",
                                AvatarUrl = ty.AvatarUrl ?? "",
                                AccountId = ty.AccountId ?? "",
                                Provider = ty,
                            };
                        }
                        catch
                        {
                            try { ty.Dispose(); } catch { /* 校验抛异常时先释放临时 provider；释放失败不掩盖原始异常。 */ }
                            throw;
                        }
                    default:
                        // 其它网盘：先按"拿到 Cookie"接受（阿里/迅雷用的是 token 不是 Cookie，
                        // 后续单独实现），这里保持行为明确而不是假装成功。
                        return new LoginValidation { Ok = false, Error = "该网盘的内嵌登录尚未实现，请用手动粘贴。" };
                }
            }
            catch (Exception ex)
            {
                return new LoginValidation { Ok = false, Error = ex.Message ?? "" };
            }
        }

        private void ShowManualInput()
        {
            var dlg = new ManualCookieDialog(this, _kind);
            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.Cookie))
            {
                _finished = true;
                try { _poll?.Stop(); } catch { /* 手动粘贴成功后即将关窗，OnClosed 会再停一次轮询 */ }
                _onCaptured?.Invoke(new LoginCapture { Credential = dlg.Cookie.Trim(), Prevalidated = false });
                Close();
            }
        }

        private void OnClosed(object sender, EventArgs e)
        {
            try { _poll?.Stop(); } catch { /* 关窗收尾：轮询可能已停过，重复 Stop 无害 */ }

            try
            {
                if (_web != null)
                {
                    _web.Dispose();
                    _web = null;
                }
            }
            catch
            {
                // WebView2 已随窗口关闭，Dispose 失败也只是进程退出时回收
            }

            // 不删数据目录：这里是按网盘固定的 profile，删掉就等于把登录态一起扔了。
            // 目录本身在 %LOCALAPPDATA%\GeZi\webview2 下，属于用户配置，应当保留。
            _dataFolder = null;
        }
    }

    /// <summary>手动粘贴 Cookie 的兜底对话框。</summary>
    internal sealed class ManualCookieDialog : Window
    {
        public string Cookie { get; private set; }

        public ManualCookieDialog(Window owner, PanKind kind)
        {
            Owner = owner;
            Title = "导入 " + PanUrlParser.DisplayNameOf(kind) + " Cookie";
            // 与其它弹窗统一外壳（自绘标题栏 + 主题背景 + 主题字体）
            DialogChrome.StyleWindow(this, 640, 340);

            var root = DialogChrome.DialogRoot();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // ⚠️ 这里**不再**画 <c>PageTitle</c>：标题栏（BuildCaption）已经把

            string hint = kind == PanKind.Uc
                ? "需要同时包含 __pus 与 __puus。获取方式：登录 drive.uc.cn → F12 → Application → Cookies → 复制整串。"
                : kind == PanKind.Quark
                    ? "需要同时包含 __pus 与 __puus。获取方式：登录 pan.quark.cn → F12 → Application → Cookies → 复制整串。"
                    : kind == PanKind.C139
                        ? "需要包含 authorization 或 auth_token。获取方式：登录 yun.139.com → F12 → Application → Cookies → 复制整串。"
                        : kind == PanKind.Pan115
                            ? "需要包含 UID、CID、SEID。获取方式：登录 115.com → F12 → Application → Cookies → 复制整串。"
                            : kind == PanKind.Tianyi
                                ? "需要包含 COOKIE_LOGIN_USER 或 LOGIN_USER。获取方式：登录 cloud.189.cn → F12 → Application → Cookies → 复制整串。"
                                : kind == PanKind.PikPak
                                    ? "需要 refresh_token。获取方式：网页登录 mypikpak.com → F12 → Application → Local Storage → credentials_* → 复制 refresh_token。"
                                    : "请粘贴完整的凭证串。";

            var body = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var tip = DialogChrome.Hint(hint, 0, 8);
            Grid.SetRow(tip, 0);
            body.Children.Add(tip);

            // 🚨 2026-10-26 用户反馈（附截图）：「这个输入框太丑太僵硬」。
            // 根因：这个 TextBox 原来**没有套任何样式**，走的是 WPF 默认外观 ——
            var box = new TextBox
            {
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Consolas, monospace"),
                FontSize = 12,
                Padding = new Thickness(12, 10, 12, 10),
                VerticalContentAlignment = VerticalAlignment.Top,
            };
            var tbStyle = TryFindResource("AppTextBox") as Style;
            if (tbStyle != null) box.Style = tbStyle;
            // 样式里的单行约定（Disabled）在样式应用之后覆盖，顺序不能反。
            box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            box.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            Grid.SetRow(box, 1);
            body.Children.Add(box);
            Grid.SetRow(body, 1);
            root.Children.Add(body);

            var ok = DialogChrome.PrimaryButton("确定");
            ok.IsDefault = true;
            ok.MinWidth = 84;
            ok.Click += (s, e) =>
            {
                Cookie = box.Text;
                DialogResult = true;
            };
            var cancel = DialogChrome.SecondaryButton("取消");
            cancel.IsCancel = true;
            cancel.MinWidth = 84;

            var row = DialogChrome.ButtonRow(ok, cancel);
            row.HorizontalAlignment = HorizontalAlignment.Right;
            row.Margin = new Thickness(0, 12, 0, 0);
            Grid.SetRow(row, 2);
            root.Children.Add(row);

            Content = root;
        }
    }
}
