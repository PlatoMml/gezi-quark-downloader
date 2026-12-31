using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using GeZi.Core.Api;
using GeZi.Core.Support;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using GeZi.Providers;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Xunlei;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;

using GeZi.Services;
namespace GeZi
{
    /// <summary>迅雷「网页路线」的验证码取用器。</summary>
    internal static class XunleiCaptchaFetcher
    {
        private const string LoginUrl = "https://pan.xunlei.com/";
        private const int WaitMs = 30000;

        /// <summary>「现在能不能开 WebView2」的判据（由 MainWindow 挂上）。</summary>
        public static Func<bool> IsBlocked { get; set; }

        /// <summary>取到新设备号时的回调（由 MainWindow 挂上，把最新设备号写回配置文件）。</summary>
        public static Action<string> DeviceIdSink { get; set; }

        /// <summary>同一时刻只允许一个取码窗口在跑；并发请求共用它的结果。</summary>
        private static readonly object FetchLock = new object();
        private static Task<(string captcha, string deviceId, string altDeviceId)> _inflight;
        private static (string captcha, string deviceId, string altDeviceId) _cached;
        private static DateTime _cachedUntilUtc = DateTime.MinValue;
        private static DateTime _cooldownUntilUtc = DateTime.MinValue;
        private static int _failStreak;

        /// <summary>取一次 captcha（并发安全）。</summary>
        /// <summary>2026-12-27：手动续期时清掉进程内冷却/失败计数，避免「手动点续期也被 60 秒冷却挡住」。</summary>
        public static void ResetCooldown()
        {
            lock (FetchLock)
            {
                _cooldownUntilUtc = DateTime.MinValue;
                _failStreak = 0;
                // 2026-12-30：手动续期只清冷却不够；120 秒缓存里的旧 captcha/device
                // 仍会被复用，导致「手动点续期还是失败，重启后成功」。一并清掉。
                _cached = (null, null, null);
                _cachedUntilUtc = DateTime.MinValue;
            }
        }

        /// <summary>服务端拒绝旧 captcha 时清掉缓存，让下一次取码重新打开网页签发。</summary>
        public static void Invalidate()
        {
            lock (FetchLock)
            {
                _cached = (null, null, null);
                _cachedUntilUtc = DateTime.MinValue;
            }
        }

        public static async Task<(string captcha, string deviceId, string altDeviceId)> FetchAsync(string clientId)
        {
            Task<(string captcha, string deviceId, string altDeviceId)> shared;
            lock (FetchLock)
            {
                var now = DateTime.UtcNow;
                if (now < _cachedUntilUtc && !string.IsNullOrEmpty(_cached.captcha))
                    return _cached;
                if (now < _cooldownUntilUtc)
                    return (null, null, null);
                if (_inflight == null)
                    _inflight = FetchCoreAsync(clientId);
                shared = _inflight;
            }

            var result = await shared.ConfigureAwait(false);

            lock (FetchLock)
            {
                if (ReferenceEquals(_inflight, shared))
                    _inflight = null;
                if (!string.IsNullOrEmpty(result.captcha))
                {
                    _cached = result;
                    _cachedUntilUtc = DateTime.UtcNow.AddSeconds(120);
                    _failStreak = 0;
                    _cooldownUntilUtc = DateTime.MinValue;
                }
                else
                {
                    _failStreak++;
                    // 2026-12-31：冷却封顶 120 秒。旧版指数退避到 480 秒，一次超时会让用户
                    // 8 分钟内刷新也取不到码；现在最多等 2 分钟，手动刷新还会清冷却。
                    int shift = Math.Min(_failStreak - 1, 1);
                    int seconds = Math.Min(120, 60 * (1 << shift));
                    _cooldownUntilUtc = DateTime.UtcNow.AddSeconds(seconds);
                    FileLog.Write(LogLevel.Detail,
                        "[迅雷] 网页路线取 captcha 失败，冷却 " + seconds + " 秒（连续第 " + _failStreak + " 次）");
                }
            }
            return result;
        }

        /// <summary>打开一次隐藏的 WebView2，读出网页当前的 captcha 与设备号。</summary>
        private static async Task<(string captcha, string deviceId, string altDeviceId)> FetchCoreAsync(string clientId)
        {
            var app = Application.Current;
            if (app == null)
                return (null, null, null);

            // 内嵌登录窗开着→同 profile 抢不到，直接放弃。
            // 返 null 让调用方走「暂无 captcha」降级，勿开必败窗口。
            try
            {
                var blocked = IsBlocked;
                if (blocked != null && blocked())
                {
                    FileLog.Write(LogLevel.Detail,
                        "[迅雷] 网页路线跳过：内嵌登录窗正在使用 profile-xunlei");
                    return (null, null, null);
                }
            }
            catch
            {
                return (null, null, null);
            }

            try
            {
                var op = app.Dispatcher.InvokeAsync(() => FetchOnUiThreadAsync(clientId));
                return await op.Task.Unwrap().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                FileLog.Write(LogLevel.Detail, "[迅雷] 网页路线取 captcha 抛异常：" + ex.GetType().Name + " " + ex.Message);
                return (null, null, null);
            }
        }

        private static async Task<(string captcha, string deviceId, string altDeviceId)> FetchOnUiThreadAsync(string clientId)
        {
            Window win = null;
            WebView2 web = null;
            try
            {
                win = new Window
                {
                    Width = 420,
                    Height = 320,
                    // 放屏幕外+不抢焦点：点「刷新列表」勿弹窗。
                    Left = -32000,
                    Top = -32000,
                    ShowInTaskbar = false,
                    WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize,
                    ShowActivated = false,
                    Title = "迅雷验证码",
                };

                web = new WebView2();
                win.Content = web;
                win.Show();

                string folder = WebView2Runtime.CreateIsolatedDataFolder(PanKind.Xunlei.ToString());
                var env = await CoreWebView2Environment.CreateAsync(null, folder).ConfigureAwait(true);
                await web.EnsureCoreWebView2Async(env).ConfigureAwait(true);

                try
                {
                    web.CoreWebView2.Settings.UserAgent = XunleiConstants.DesktopUa;
                }
                catch
                {
                    // UA 只决定网页给哪套页面；设不上用默认 UA，网页仍写 captcha 进 localStorage
                }

                try
                {
                    web.CoreWebView2.NavigationCompleted += (s2, e2) =>
                    {
                        try
                        {
                            string src = "";
                            try
                            {
                                var u = new Uri(web.CoreWebView2.Source);
                                src = u.Scheme + "://" + u.Host + u.AbsolutePath;
                            }
                            catch
                            {
                                // URL 解析失败只少一个诊断字段。
                            }
                            FileLog.Write(LogLevel.Detail,
                                "[迅雷] 网页路线导航完成：success=" + e2.IsSuccess
                                + " status=" + e2.WebErrorStatus + " url=" + src);
                        }
                        catch
                        {
                            // 诊断日志失败不影响取码。
                        }
                    };
                    web.CoreWebView2.ProcessFailed += (s2, e2) =>
                    {
                        try
                        {
                            FileLog.Write(LogLevel.Detail,
                                "[迅雷] 网页路线进程异常：" + e2.ProcessFailedKind);
                        }
                        catch
                        {
                            // 诊断日志失败不影响取码。
                        }
                    };
                }
                catch
                {
                    // 挂诊断事件失败不影响取码。
                }

                web.CoreWebView2.Navigate(LoginUrl);

                // 键名：先用 token 自声明 client_id，再退网页默认值。
                // aud 非默认时键名不同，写死取不到对应 captcha。
                string cid = string.IsNullOrEmpty(clientId) ? XunleiConstants.ClientId : clientId.Trim();
                string[] captchaKeys = cid == XunleiConstants.ClientId
                    ? new[] { "captcha_" + cid }
                    : new[] { "captcha_" + cid, "captcha_" + XunleiConstants.ClientId };

                DateTime started = DateTime.UtcNow;
                DateTime deadline = started.AddMilliseconds(WaitMs);
                // 首次遇过期 captcha：清键并重载网页，逼其重签（实测每次打开都会写新 captcha_xxx）。
                // 2026-12-27：重载后重新给足等待时间（最多重载 2 次）——旧版只重载一次且不续期 deadline，
                // 首次 WebView2 冷启动/重载慢时 25 秒内等不到新 captcha 就超时，续期只能靠必败的 App 路线。
                int reloadCount = 0;
                while (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(700).ConfigureAwait(true);

                    string cap = null;
                    string capKey = null;
                    foreach (var key in captchaKeys)
                    {
                        cap = await ReadStorageAsync(web, key).ConfigureAwait(true);
                        if (!string.IsNullOrEmpty(cap))
                        {
                            capKey = key;
                            break;
                        }
                    }
                    if (string.IsNullOrEmpty(cap))
                        continue;

                    string token = ExtractCaptchaToken(cap);
                    if (string.IsNullOrEmpty(token) || token.Length < 16)
                        continue;

                    if (IsExpired(cap))
                    {
                        // 2026-11-15 修：原直接 continue，永远拿到旧值，服务端回 captcha_invalid / "no client info found"。
                        // 今删过期键并重载网页，逼其重签（实测每次打开写新 captcha_xxx）。
                        if (reloadCount < 2)
                        {
                            reloadCount++;
                            await RemoveStorageAsync(web, capKey).ConfigureAwait(true);
                            try { web.CoreWebView2.Reload(); } catch { /* 清掉过期键后让网页重载以重签；Reload 失败时下一轮仍读到空键，超时返回 null 交上层换路线 */ }
                            deadline = DateTime.UtcNow.AddMilliseconds(WaitMs);
                        }
                        continue;
                    }

                    // 设备号两份都取：localStorage 原样，Cookie 按 refs/YunX 归一。
                    string dev = await ReadStorageAsync(web, "deviceid").ConfigureAwait(true);
                    dev = string.IsNullOrEmpty(dev) ? null : dev.Trim();

                    string cookieDev = NormalizeCookieDeviceId(await ReadCookieDeviceIdAsync(web).ConfigureAwait(true));

                    // 首选 localStorage（同 XunleiWebDeviceId），备用 Cookie（refs/YunX 取法）。
                    string primary = !string.IsNullOrEmpty(dev) ? dev : cookieDev;
                    string alt = !string.IsNullOrEmpty(dev) && !string.IsNullOrEmpty(cookieDev) && cookieDev != dev
                        ? cookieDev
                        : null;

                    // 设备号须与 captcha 同源：服务端绑定签发设备，异号必判 device not match。
                    // 新设备号回写上层，下次启动免试错。
                    try
                    {
                        var sink = DeviceIdSink;
                        if (sink != null && !string.IsNullOrEmpty(primary))
                            sink(primary);
                    }
                    catch
                    {
                        // 回写失败只影响下次启动初始设备号；本次仍返 primary。
                    }

                    FileLog.Write(LogLevel.Detail,
                        "[迅雷] 网页路线取到 captcha：key=" + capKey
                        + " token=" + MaskDiag(token) + " deviceId=" + MaskDiag(primary)
                        + " 备用设备号=" + MaskDiag(alt));
                    return (token, primary, alt);
                }

                FileLog.Write(LogLevel.Detail,
                    "[迅雷] 网页路线超时：没读到未过期的 captcha，clientId=" + MaskDiag(clientId)
                    + "；试过 " + captchaKeys.Length + " 个键，重载=" + reloadCount
                    + "，耗时=" + (int)(DateTime.UtcNow - started).TotalMilliseconds + "ms");
                return (null, null, null);
            }
            catch (Exception ex)
            {
                FileLog.Write(LogLevel.Detail,
                    "[迅雷] 网页路线异常：" + ex.GetType().Name + " " + ex.Message);
                return (null, null, null);
            }
            finally
            {
                try
                {
                    if (web != null)
                    {
                        web.Dispose();
                    }
                }
                catch
                {
                    // 收尾：WebView2 随隐藏窗关闭，Dispose 失败仅进程回收。
                }
                try
                {
                    if (win != null)
                    {
                        win.Close();
                    }
                }
                catch
                {
                    // 收尾：屏外隐藏窗，关不掉亦不可见，进程退回收。
                }
            }
        }

        /// <summary>诊断用掩码：保留前 4 位，其余打星（日志会进诊断包，不能留完整凭证）。</summary>
        private static string MaskDiag(string v)
        {
            if (string.IsNullOrEmpty(v)) return "(空)";
            return v.Length <= 8 ? "***" : v.Substring(0, 4) + "***";
        }

        private static async Task<string> ReadStorageAsync(WebView2 web, string key)
        {
            try
            {
                if (web == null || web.CoreWebView2 == null)
                    return null;
                string script = "(function(){try{var v=localStorage.getItem('" + key + "');"
                              + "return v===null?'':v;}catch(e){return '';}})()";
                string raw = await web.CoreWebView2.ExecuteScriptAsync(script).ConfigureAwait(true);
                return Unquote(raw);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>读 Cookie 里的 deviceid（网页另有一份在 localStorage）。</summary>
        private static async Task<string> ReadCookieDeviceIdAsync(WebView2 web)
        {
            try
            {
                if (web == null || web.CoreWebView2 == null)
                    return null;
                string script = "(function(){try{var cs=String(document.cookie||'').split(';');"
                              + "for(var i=0;i<cs.length;i++){var d=cs[i].replace(/^\\s+/,'');"
                              + "if(d.indexOf('deviceid=')===0) return d.substring(9);}return '';}"
                              + "catch(e){return '';}})()";
                string raw = await web.CoreWebView2.ExecuteScriptAsync(script).ConfigureAwait(true);
                return Unquote(raw);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Cookie 里的设备号归一：div101.&lt;64hex&gt; → 取点号后半段的前 32 位。</summary>
        internal static string NormalizeCookieDeviceId(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return null;
            string d = raw.Trim();
            if (d.Length == 0)
                return null;
            int dot = d.IndexOf('.');
            if (dot > 0 && d.Length > 32)
                d = d.Substring(dot + 1);
            if (d.Length > 32)
                d = d.Substring(0, 32);
            return d.Length == 0 ? null : d;
        }

        /// <summary>从 captcha_&lt;cid&gt; 的 JSON 里取 token。</summary>
        private static string ExtractCaptchaToken(string json)
        {
            if (string.IsNullOrEmpty(json))
                return null;
            var m = Regex.Match(json, "\\x22token\\x22\\s*:\\s*\\x22([^\\x22]+)\\x22");
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>判断 expires_at 是否已过期。</summary>
        /// <para>
        /// 🚨 2026-11-15 修：以前解析不出来就当「没过期」，于是把一枚早就过期的 captcha
        /// 交了上去，服务端回 <c>captcha_invalid / detail="no client info found"</c>。
        /// 现在<b>解析不出来一律当已过期</b> —— 宁可多等一轮，也绝不能拿过期盾去打。
        /// </para>
        /// </summary>
        private static bool IsExpired(string json)
        {
            if (string.IsNullOrEmpty(json))
                return true;
            var m = Regex.Match(json, "\\x22expires_at\\x22\\s*:\\s*\\x22([^\\x22]+)\\x22");
            if (!m.Success)
                return true;
            DateTimeOffset when;
            if (!TryParseExpiresAt(m.Groups[1].Value, out when))
                return true;
            return when <= DateTimeOffset.UtcNow.AddSeconds(-5);
        }

        /// <summary>按网页（JavaScript Date.parse）的语义解析 expires_at。</summary>
        internal static bool TryParseExpiresAt(string raw, out DateTimeOffset when)
        {
            when = DateTimeOffset.MinValue;
            if (string.IsNullOrEmpty(raw))
                return false;
            string s = raw.Trim();

            // 去尾部时区名，如「(中国标准时间)」
            int paren = s.IndexOf('(');
            if (paren > 0 && s.EndsWith(")"))
                s = s.Substring(0, paren).Trim();

            // GMT+0800 → +08:00；单独 GMT → +00:00
            s = Regex.Replace(s, "GMT([+-])(\\d{2})(\\d{2})", "$1$2:$3");
            s = Regex.Replace(s, "\\bGMT\\b", "+00:00");

            // 去星期前缀（Sun/Mon/...）
            s = Regex.Replace(s, "^(Sun|Mon|Tue|Wed|Thu|Fri|Sat)[a-z]*,?\\s+", "", RegexOptions.IgnoreCase);

            return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out when);
        }

        /// <summary>删掉 localStorage 里的一个键（用来清掉过期 captcha，逼网页重签）。</summary>
        private static async Task RemoveStorageAsync(WebView2 web, string key)
        {
            try
            {
                if (web == null || web.CoreWebView2 == null || string.IsNullOrEmpty(key))
                    return;
                string script = "(function(){try{localStorage.removeItem('" + key + "');return 'ok';}"
                              + "catch(e){return 'err';}})()";
                await web.CoreWebView2.ExecuteScriptAsync(script).ConfigureAwait(true);
            }
            catch
            {
                // 删键失败则继续读，过期 captcha 由 IsExpired 跳过，超时返 null 换路线
            }
        }

        /// <summary>ExecuteScriptAsync 的结果是 JSON 编码过的字符串，去掉外层引号。</summary>
        private static string Unquote(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return "";
            string s = raw.Trim();
            if (s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"')
            {
                s = s.Substring(1, s.Length - 2);
                s = s.Replace("\\\"", "\"").Replace("\\\\", "\\")
                     .Replace("\\n", "\n").Replace("\\r", "\r").Replace("\\t", "\t")
                     .Replace("\\/", "/");
            }
            return s;
        }
    }
}
