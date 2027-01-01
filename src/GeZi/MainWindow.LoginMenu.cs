// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// MainWindow partial（拆分自 MainWindow.QrLogin.cs）：登录菜单、网页内嵌登录入口与注册链接

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;   // ToggleButton（续传列表的真复选框）
using System.Windows.Data;                  // Binding（同上）
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;   // RenderTargetBitmap（主题切换的双快照）
using System.Windows.Threading;
using GeZi.Core.Api;
using GeZi.DownloadEngine;
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.Services;
using System.Text.RegularExpressions;
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;
using SelectionMode = System.Windows.Controls.SelectionMode;
using MessageBox = System.Windows.MessageBox;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Run = System.Windows.Documents.Run;
using TextTrimming = System.Windows.TextTrimming;
using DiagClock = System.Diagnostics.Stopwatch;
using GeZi.Providers;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Xunlei;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;
using ShapePath = System.Windows.Shapes.Path;   // 避免与 System.IO.Path 撞名

namespace GeZi
{
    public partial class MainWindow : Window
{
        /// <summary>给迅雷 provider 挂上「网页取验证码」与「请求层自动续期落盘」的钩子。</summary>
        private IPanProvider AttachXunleiCaptcha(IPanProvider provider)
        {
            var xunlei = provider as XunleiClient;
            if (xunlei != null)
            {
                xunlei.CaptchaRefresher = XunleiCaptchaFetcher.FetchAsync;
                xunlei.CaptchaInvalidated = XunleiCaptchaFetcher.Invalidate;
                // 2026-12-07：验证码换盾加 Detail 日志（client_id/device_id/拒发，掩码）。
                XunleiClient.Log = msg => FileLog.Write(LogLevel.Detail, msg);
                GeZi.Providers.Pan115.Pan115Client.Log = msg => FileLog.Write(LogLevel.Detail, msg);
                // 2026-12-20：请求层 401 自动续期成功后立刻落盘 ——
                // refresh_token 单次有效，不存就会作废，下次启动反而要重新登录。
                xunlei.TokenRenewed = (access, refresh, fromWeb) =>
                {
                    try
                    {
                        if (_settings == null)
                            return;
                        string oldPan = xunlei.LastRenewedOldPanToken ?? "";
                        bool activeProvider = ReferenceEquals(xunlei, _panAccount.OwnProvider);
                        bool primaryRow = false;
                        if (!string.IsNullOrEmpty(oldPan))
                        {
                            try
                            {
                                string primaryKey = PrimaryKeyOf(PanKind.Xunlei);
                                primaryRow = !string.IsNullOrEmpty(primaryKey)
                                    && string.Equals(
                                        AccountStore.FindKeyByCredential((int)PanKind.Xunlei, oldPan),
                                        primaryKey, StringComparison.Ordinal);
                            }
                            catch
                            {
                                // 账号库查询失败时退回按 settings 判断
                            }
                        }
                        bool settingsOwns = activeProvider
                            || primaryRow
                            || string.IsNullOrEmpty(oldPan)
                            || string.Equals(_settings.XunleiPanToken, oldPan, StringComparison.Ordinal);
                        if (settingsOwns)
                        {
                            _settings.XunleiPanToken = access;
                            if (!string.IsNullOrEmpty(refresh))
                            {
                                if (fromWeb)
                                    _settings.XunleiWebRefreshToken = refresh;
                                else
                                    _settings.XunleiRefreshToken = refresh;
                            }
                            SettingsStore.Save(_settings);
                        }
                        // 2026-12-30：账号库优先于 settings；只写 settings 会让账号库停在旧
                        // access_token，下次启动仍拿旧 token 校验。这里同步写回账号库。
                        // 2026-12-31：按旧 pan_token 找到它所属的那一行，避免非主账号续期覆盖主账号。
                        bool updatedRow = !string.IsNullOrEmpty(oldPan)
                            && AccountStore.UpdateXunleiSecretByOldPan(oldPan, access, refresh, fromWeb);
                        if (!updatedRow)
                            MirrorXunleiSecret(access, null,
                                fromWeb ? refresh : null,
                                fromWeb ? null : refresh);
                        string fp = string.IsNullOrEmpty(refresh)
                            ? "无" : SafeTokenFingerprint(refresh);
                        LogDetail("迅雷令牌已在请求中自动续期并保存（"
                            + (fromWeb ? "网页" : "账号") + "，refresh指纹=" + fp + "）");
                    }
                    catch (Exception ex)
                    {
                        LogDetail("迅雷自动续期落盘失败：" + ex.Message);
                    }
                };
            }
            return provider;
        }

        /// <summary>日志用安全指纹：只取 SHA-256 前 6 字节，绝不输出 refresh_token 原文。</summary>
        private static string SafeTokenFingerprint(string token)
        {
            if (string.IsNullOrEmpty(token)) return "";
            try
            {
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(token));
                    var sb = new StringBuilder(12);
                    for (int i = 0; i < 6; i++) sb.Append(h[i].ToString("x2"));
                    return sb.ToString();
                }
            }
            catch
            {
                return "len:" + token.Length;
            }
        }

        // ---- 内嵌登录（WebView2） ----

        /// <summary>UC 内嵌登录：开 WebView2 窗口加载官方登录页，登录成功后自动把 Cookie 填回输入框。</summary>
        /// <summary>「缺少 WebView2 运行时」的统一提示。</summary>
        private void ShowWebView2Missing(string fallbackHint)
        {
            AppDialog.Show(this,
                "缺少 WebView2 运行时，内嵌登录用不了。\n\n"
                + "不影响使用 —— " + fallbackHint + "\n\n"
                + "想用内嵌登录的话，装一下 WebView2 运行时即可（约 2 MB）：\n"
                + WebView2Runtime.ConsumerDownloadUrl,
                "缺少 WebView2 运行时", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        internal void OnUcWebLogin(object sender, RoutedEventArgs e)
        {
            if (!WebView2Runtime.IsInstalled)
            {
                ShowWebView2Missing("仍然可以在下方输入框里手动粘贴 Cookie。");
                return;
            }

            try
            {
                var win = new WebLoginWindow(PanKind.Uc,
                    capture =>
                    {
                        // 复用扫码：校验→保存→保活→建档；登录窗已校验过，直接接管结果。
                        string cookie = capture.Credential;
                        if (_loginPage.UcCookieBox != null)
                            _loginPage.UcCookieBox.Text = cookie;
                        _ = ApplyLoginAsync(cookie, PanKind.Uc, false, capture);
                        Log("UC网盘 内嵌登录成功，凭证已保存。");
                        RefreshUcRuntimeStatus();
                    },
                    // 新账号→先清 Cookie。
                    msg => LogDetail(msg), clearSessionOnStart: true)
                {
                    Owner = this,
                };
                ShowLoginWindowWithGuard(win);
            }
            catch (Exception ex)
            {
                Log("打开内嵌登录失败: " + ex.Message);
            }
        }

        /// <summary>夸克内嵌登录：与 UC 同一套 WebView2 方案。</summary>
        // ==== 登录菜单/注册（2026-11-02） ====

        /// <summary>统一的「打开内嵌登录窗口登新账号」入口（账号列表等处调用）。</summary>
        private void OpenWebLoginForNewAccount(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Quark: OnQuarkWebLogin(this, new RoutedEventArgs()); break;
                case PanKind.Uc: OnUcWebLogin(this, new RoutedEventArgs()); break;
                case PanKind.Aliyun: OpenProviderWebLogin(PanKind.Aliyun, newAccount: true); break;
                case PanKind.Xunlei: OnXunleiWebLogin(this, new RoutedEventArgs()); break;
                // 2026-12-22：八家统一走内嵌网页登录（115网盘/PikPak 也支持了内嵌登录）。
                case PanKind.C139: OnC139WebLogin(this, new RoutedEventArgs()); break;
                case PanKind.Tianyi: OnTianyiWebLogin(this, new RoutedEventArgs()); break;
                case PanKind.Pan115: OnPan115WebLogin(this, new RoutedEventArgs()); break;
                case PanKind.PikPak: OnPikPakWebLogin(this, new RoutedEventArgs()); break;
            }
        }

        /// <summary>夸克「登录账号」：弹出扫码 / 内嵌两种方式。</summary>
        internal void OnQuarkLoginMenu(object sender, RoutedEventArgs e)
        {
            ShowChoiceMenu(sender, new[]
            {
                Tuple.Create("扫码登录", (Action)(() => OnQuarkPanScan(sender, e))),
                Tuple.Create("内嵌登录", (Action)(() => OnQuarkWebLogin(sender, e))),
            });
        }

        /// <summary>夸克「注册账号」：软件内注册（完成后自动登录）/ 浏览器打开。</summary>
        internal void OnQuarkRegisterMenu(object sender, RoutedEventArgs e)
        {
            ShowChoiceMenu(sender, new[]
            {
                Tuple.Create("软件内注册",
                    (Action)(() => OpenWebLoginForRegister(PanKind.Quark))),
                Tuple.Create("浏览器打开",
                    (Action)(() => OpenRegisterInBrowser(PanKind.Quark))),
            });
        }

        /// <summary>UC / 阿里 / 迅雷「注册账号」：两种方式同上。</summary>
        internal void OnPanRegisterMenu(object sender, RoutedEventArgs e)
        {
            var fe = sender as FrameworkElement;
            PanKind kind;
            if (fe == null || !Enum.TryParse(fe.Tag as string, true, out kind))
                return;

            ShowChoiceMenu(sender, new[]
            {
                Tuple.Create("软件内注册",
                    (Action)(() => OpenWebLoginForRegister(kind))),
                Tuple.Create("浏览器打开",
                    (Action)(() => OpenRegisterInBrowser(kind))),
            });
        }

        /// <summary>在按钮下方弹一个轻量选择菜单（ContextMenu），而不是整块对话框。</summary>
        private void ShowChoiceMenu(object sender, Tuple<string, Action>[] items)
        {
            var fe = sender as FrameworkElement;
            if (fe == null || items == null || items.Length == 0)
                return;

            // 🚨🚨2026-11-03 重做：
            var pop = new System.Windows.Controls.Primitives.Popup
            {
                PlacementTarget = fe,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
                StaysOpen = false,
                AllowsTransparency = true,
                VerticalOffset = 6,
                HorizontalOffset = 0,
            };

            var panel = new StackPanel();
            foreach (var it in items)
            {
                var btn = new Button
                {
                    Content = it.Item1,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    // 2026-11-08：改 GhostButton（透明+浅灰圆角）。
                    Style = (Style)TryFindResource("GhostButton"),
                    Padding = new Thickness(14, 9, 14, 9),
                    FontSize = 13,
                    Cursor = System.Windows.Input.Cursors.Hand,
                };
                btn.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
                var action = it.Item2;
                btn.Click += (s2, e2) =>
                {
                    try { pop.IsOpen = false; } catch { /* 关菜单失败只是 Popup 留在原地；下一行 action 照常执行，再点一次会重开/关闭。 */ }
                    try { action(); } catch (Exception ex) { Log("操作失败：" + ex.Message); }
                };
                panel.Children.Add(btn);
            }

            var border = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(4),
                Child = panel,
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = 16,
                    ShadowDepth = 2,
                    Direction = 270,
                    Opacity = 0.10,
                },
            };
            border.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            border.SetResourceReference(Border.BorderBrushProperty, "BorderBrushSoft");
            pop.Child = border;
            pop.IsOpen = true;
        }

        /// <summary>打开内嵌窗口做**注册**（不是登录）。</summary>
        private void OpenWebLoginForRegister(PanKind kind)
        {
            if (!WebView2Runtime.IsInstalled)
            {
                ShowWebView2Missing("可以改用「用浏览器打开注册页」。");
                return;
            }
            try
            {
                var win = new WebLoginWindow(kind,
                    capture =>
                    {
                        string captured = capture.Credential;
                        if (LinkRoutePolicy.ChannelOf(kind) == LinkChannel.QuarkLike)
                        {
                            _ = ApplyLoginAsync(captured, kind, false, capture);
                            Log(PanUrlParser.DisplayNameOf(kind) + " 内嵌注册完成，已自动登录。");
                        }
                        else
                        {
                            // 阿里/迅雷返令牌，走 provider；登录窗已校验过，直接接管结果。
                            _ = ApplyProviderLoginAsync(kind, captured, true, prevalidated: capture);
                            Log(PanUrlParser.DisplayNameOf(kind) + " 内嵌注册完成，已自动登录。");
                        }
                    },
                    // 注册=新账号→先清 Cookie。
                    msg => LogDetail(msg), clearSessionOnStart: true,
                    // 🚨2026-11-04：注册开指定分享链接；三处共用 RegisterUrlFor。
                    startUrl: RegisterUrlFor(kind))
                {
                    Owner = this,
                    Title = PanUrlParser.DisplayNameOf(kind) + " 注册",
                };
                ShowLoginWindowWithGuard(win);
            }
            catch (Exception ex)
            {
                Log("打开注册窗口失败: " + ex.Message);
            }
        }

        /// <summary>用系统默认浏览器打开注册页。</summary>
        private void OpenRegisterInBrowser(PanKind kind)
        {
            string url = RegisterUrlFor(kind);
            if (ShellLaunch.OpenUrl(url))
            {
                Log("已用浏览器打开" + PanUrlParser.DisplayNameOf(kind) + "注册页：" + url);
                AppDialog.Show(this,
                    "已用浏览器打开注册页。\n\n"
                    + "注册并登录后，回到本软件点「登录账号 → 内嵌登录」即可完成绑定。\n"
                    + "（软件不会去读取你浏览器的登录信息。）",
                    "用浏览器注册", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                Log("打不开浏览器，请手动访问：" + url);
                AppDialog.Show(this,
                    "无法启动浏览器。\n\n请手动复制下方地址到浏览器打开：\n\n" + url,
                    "需要手动打开", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        /// <summary>各家网盘的**注册页地址**（2026-11-04 用户提供）。</summary>
        internal static string RegisterUrlFor(PanKind kind)
        {
            switch (kind)
            {
                // 夸克：用户分享链接。
                case PanKind.Quark:
                    return "https://pan.quark.cn/s/234325c983b4";
                // UC：public=1 公开页。
                case PanKind.Uc:
                    return "https://drive.uc.cn/s/0ba8ff14f51a4?public=1";
                // 迅雷：pwd=h279。
                case PanKind.Xunlei:
                    return "https://pan.xunlei.com/s/VP5uYi2KNhi70haf2_c09hZFA1?pwd=h279#";
                // 阿里：官网首页。
                case PanKind.Aliyun:
                    return "https://www.alipan.com/";
                // 139：移动云盘官网。
                case PanKind.C139:
                    return "https://yun.139.com/";
                // 115：官网首页。
                case PanKind.Pan115:
                    return "https://115.com/";
                // 天翼：天翼云盘官网。
                case PanKind.Tianyi:
                    return "https://cloud.189.cn/";
                // PikPak：官网首页（境外接口需网络可达）。
                case PanKind.PikPak:
                    return "https://mypikpak.com/";
                default:
                    return "https://pan.quark.cn/";
            }
        }

        internal void OnQuarkWebLogin(object sender, RoutedEventArgs e)
        {
            if (!WebView2Runtime.IsInstalled)
            {
                ShowWebView2Missing("仍然可以用上面的二维码登录。");
                return;
            }

            try
            {
                var win = new WebLoginWindow(PanKind.Quark,
                    capture =>
                    {
                        // 复用扫码：校验→保存→保活→存档；登录窗已校验过，直接接管结果。
                        _ = ApplyLoginAsync(capture.Credential, PanKind.Quark, false, capture);
                        Log("夸克网盘 内嵌登录成功，凭证已保存。");
                    },
                    // 新账号→先清 Cookie。
                    msg => LogDetail(msg), clearSessionOnStart: true)
                {
                    Owner = this,
                };
                ShowLoginWindowWithGuard(win);
            }
            catch (Exception ex)
            {
                Log("打开内嵌登录失败: " + ex.Message);
            }
        }

        /// <summary>阿里云盘内嵌登录：登录后自动从 localStorage 取 refresh_token。</summary>
        internal void OnAliyunWebLogin(object sender, RoutedEventArgs e)
        {
            OpenProviderWebLogin(PanKind.Aliyun);
        }

        /// <summary>迅雷「登录账号」：弹出短信登录 / 内嵌登录两种方式（2026-12-22 同夸克）。</summary>
        internal void OnXunleiLoginMenu(object sender, RoutedEventArgs e)
        {
            ShowChoiceMenu(sender, new[]
            {
                Tuple.Create("短信登录", (Action)(() => OnXunleiAccountLogin(sender, e))),
                Tuple.Create("内嵌登录", (Action)(() => OnXunleiWebLogin(sender, e))),
            });
        }

        /// <summary>迅雷云盘短信登录（手机号 + 验证码）：拿长期 refresh_token，比网页登录更耐用。</summary>
        private void OnXunleiAccountLogin(object sender, RoutedEventArgs e)
        {
            try
            {
                var win = new XunleiLoginWindow(_settings.XunleiDeviceId,
                    (result, deviceId) =>
                    {
                        // 设备标识必须存下来复用，否则下次登录会被当成新设备。
                        if (!string.IsNullOrEmpty(deviceId))
                            _settings.XunleiDeviceId = deviceId;
                        _settings.XunleiRefreshToken = result.RefreshToken ?? "";

                        // access_token 就是业务令牌，直接当 pan_token 用。
                        if (_loginPage.XunleiTokenBox != null)
                            _loginPage.XunleiTokenBox.Text = result.AccessToken ?? "";

                        ApplySettings();
                        Log("迅雷账号登录成功，已保存长期令牌（昵称=" + (result.NickName ?? "") + "）。");
                        if (!string.IsNullOrEmpty(result.NickName))
                            _settings.Who = result.NickName;

                        // 立刻设成当前账号
                        _ = ApplyProviderLoginAsync(PanKind.Xunlei, result.AccessToken ?? "");
                    },
                    msg => LogDetail(msg))
                {
                    Owner = this,
                };
                ShowLoginWindowWithGuard(win);
            }
            catch (Exception ex)
            {
                Log("迅雷账号登录失败: " + ex.Message);
                AppDialog.Show(this, "打开账号登录失败：\n\n" + ex.Message,
                    "迅雷登录", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>迅雷云盘内嵌登录：登录后自动从 localStorage 取 pan_token。</summary>
        private void OnXunleiWebLogin(object sender, RoutedEventArgs e)
        {
            OpenProviderWebLogin(PanKind.Xunlei);
        }

        /// <summary>移动 139 内嵌登录：登录后自动抓网页 Cookie（yun.139.com 域）。</summary>
        internal void OnC139WebLogin(object sender, RoutedEventArgs e)
        {
            OpenProviderWebLogin(PanKind.C139);
        }

        /// <summary>天翼云盘内嵌登录：登录后自动抓网页 Cookie（cloud.189.cn 域）。</summary>
        internal void OnTianyiWebLogin(object sender, RoutedEventArgs e)
        {
            OpenProviderWebLogin(PanKind.Tianyi);
        }

        /// <summary>115网盘「登录账号」：弹出密码登录 / 内嵌登录两种方式（2026-12-22 同夸克）。</summary>
        internal void OnPan115LoginMenu(object sender, RoutedEventArgs e)
        {
            // 115 只支持内嵌网页登录（账密登录需要 RSA 加密密码 + 验证码，未实现）。
            OpenProviderWebLogin(PanKind.Pan115);
        }

        /// <summary>PikPak「登录账号」：弹出密码登录 / 内嵌登录两种方式（2026-12-22 同夸克）。</summary>
        internal void OnPikPakLoginMenu(object sender, RoutedEventArgs e)
        {
            CheckPikPakProxyRuleOnLogin();
            ShowChoiceMenu(sender, new[]
            {
                Tuple.Create("密码登录", (Action)(() => OnPikPakPasswordLogin(sender, e))),
                Tuple.Create("内嵌登录", (Action)(() => OnPikPakWebLogin(sender, e))),
            });
        }

        /// <summary>115网盘内嵌登录：网页登录 my.pan115.com 后自动抓 Cookie。</summary>
        private void OnPan115WebLogin(object sender, RoutedEventArgs e)
        {
            OpenProviderWebLogin(PanKind.Pan115);
        }

        /// <summary>PikPak 内嵌登录：网页登录 mypikpak.com 后自动从 localStorage 取 refresh_token。</summary>
        private void OnPikPakWebLogin(object sender, RoutedEventArgs e)
        {
            CheckPikPakProxyRuleOnLogin();
            OpenProviderWebLogin(PanKind.PikPak);
        }

        /// <summary>PikPak 账密登录：开 PanPasswordLoginWindow，成功后写 refresh_token + 设备指纹。</summary>
        private void OnPikPakPasswordLogin(object sender, RoutedEventArgs e)
        {
            CheckPikPakProxyRuleOnLogin();
            OpenPasswordLogin(PanKind.PikPak);
        }

        /// <summary>115网盘 / PikPak 共用的账密小窗入口：成功→写字段→保存→刷卡片→校验设当前账号。</summary>
        private void OpenPasswordLogin(PanKind kind)
        {
            try
            {
                var win = new PanPasswordLoginWindow(kind,
                    kind == PanKind.PikPak ? _settings.PikPakDeviceId : null)
                {
                    Owner = this,
                };
                if (win.ShowDialog() != true)
                    return;

                string credential;
                if (kind == PanKind.Pan115)
                {
                    throw new NotSupportedException("115 网盘请用「内嵌登录」或手动粘贴 Cookie。");
                }
                else
                {
                    // PikPak 统一存 pprt: 前缀串；设备指纹登录时生成、永久保存。
                    string rt = win.OutRefreshToken ?? "";
                    credential = rt.StartsWith("pprt:", StringComparison.Ordinal) ? rt : "pprt:" + rt;
                    _settings.PikPakRefreshToken = credential;
                    if (!string.IsNullOrEmpty(win.OutDeviceId))
                        _settings.PikPakDeviceId = win.OutDeviceId;
                }
                SettingsStore.Save(_settings);
                RefreshPanCards();
                Log(PanUrlParser.DisplayNameOf(kind) + " 账密登录成功，凭证已保存。");
                // 即设当前账号（内部会再校验一次并建档）。
                _ = ApplyProviderLoginAsync(kind, credential);
            }
            catch (Exception ex)
            {
                Log("打开账密登录失败: " + ex.Message);
            }
        }

        /// <summary>手动登录窗统一互斥：打开期间阻止后台自动续期/取码再开 WebView2。</summary>
        private bool? ShowLoginWindowWithGuard(Window win)
        {
            _panWebLoginOpen = true;
            try { return win.ShowDialog(); }
            finally { _panWebLoginOpen = false; }
        }

        /// <summary>provider 通道各家共用的内嵌登录入口（2026-12-22 起 PikPak 也支持内嵌网页登录）。</summary>
        private void OpenProviderWebLogin(PanKind kind, bool newAccount = false)
        {
            if (!WebView2Runtime.IsInstalled)
            {
                ShowWebView2Missing("仍然可以在下方输入框里手动粘贴令牌。");
                return;
            }

            try
            {
                // 2026-12-22：登录新账号用全新的 WebView2 profile（不再清共享 profile 的旧账号登录态）；
                // 阿里登录成功后把 profile 登记到账号映射，之后续期只打开该账号自己的 profile，不串号、不重复占设备。
                // 2026-12-26：阿里「登录账号」复用当前账号已有 profile（同一浏览器设备，不新增阿里后台设备记录）；
                // 只有「登录新账号」才新建 profile，避免串号。
                string newProfileKey = "aliyun-new-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                if (kind == PanKind.Aliyun && !newAccount)
                {
                    try
                    {
                        string uid = _settings.AliyunUserId ?? "";
                        string existing;
                        if (!string.IsNullOrEmpty(uid)
                            && WebView2Runtime.TryGetAccountProfile("aliyun", uid, out existing)
                            && !string.IsNullOrEmpty(existing))
                            newProfileKey = existing;
                    }
                    catch { /* 读账号 profile 映射失败就按新 profile 处理 */ }
                }
                var win = new WebLoginWindow(kind,
                    capture =>
                    {
                        // 迅雷内嵌返回打包记录（access_token+refresh_token+
                        string token = capture.Credential;
                        string shown = kind == PanKind.Xunlei ? ConsumeXunleiRecord(token) : token;
                        // 阿里/迅雷写隐藏凭证框；新 Cookie 三家没有隐藏框，直接写配置字段。
                        switch (kind)
                        {
                            case PanKind.Aliyun:
                                if (_loginPage.AliyunTokenBox != null) _loginPage.AliyunTokenBox.Text = shown;
                                break;
                            case PanKind.Xunlei:
                                if (_loginPage.XunleiTokenBox != null) _loginPage.XunleiTokenBox.Text = shown;
                                break;
                            case PanKind.C139:
                                _settings.C139Cookie = shown;
                                break;
                            case PanKind.Pan115:
                                _settings.Pan115Cookie = shown;
                                break;
                            case PanKind.Tianyi:
                                _settings.TianyiCookie = shown;
                                break;
                            case PanKind.PikPak:
                                // 2026-12-26：网页登录返回打包串 ppw:<refresh_token>|<device_id>|<sub>|<captcha_token>；
                                // 保留打包串（网页 client_id + 网页设备号才能刷新），设备号同步写配置。
                                _settings.PikPakRefreshToken = shown.StartsWith("pprt:", StringComparison.Ordinal)
                                    || shown.StartsWith("ppw:", StringComparison.Ordinal)
                                    ? shown
                                    : "pprt:" + shown;
                                if (shown.StartsWith("ppw:", StringComparison.Ordinal))
                                {
                                    string[] pp = shown.Substring(4).Split('|');
                                    if (pp.Length > 1 && !string.IsNullOrEmpty(pp[1]))
                                        _settings.PikPakDeviceId = pp[1];
                                }
                                break;
                        }
                        ApplySettings();
                        Log(PanUrlParser.DisplayNameOf(kind) + " 内嵌登录成功，凭证已保存。");
                        // 即设当前账号；阿里把本次新 profile 登记到账号映射（续期按账号打开自己的 profile）。
                        _ = ApplyProviderLoginAsync(kind, shown, false,
                            kind == PanKind.Aliyun ? newProfileKey : null,
                            prevalidated: capture);
                    },
                    // 新账号→先清 Cookie。
                    // 🚨阿里/迅雷：不清会跳已登录首页。
                    msg => LogDetail(msg),
                    clearSessionOnStart: kind != PanKind.Aliyun,
                    profileKey: kind == PanKind.Aliyun ? newProfileKey : null,
                    aliyunDeviceId: kind == PanKind.Aliyun ? _settings.AliyunDeviceId : null,
                    aliyunDevicePrivateKey: kind == PanKind.Aliyun ? _settings.AliyunDevicePrivateKey : null)
                {
                    Owner = this,
                };
                // 手动登录时自动续期让路：WebView2 user data folder 按网盘固定（profile-aliyun），不可双进程占用。
                ShowLoginWindowWithGuard(win);
            }
            catch (Exception ex)
            {
                Log("打开内嵌登录失败: " + ex.Message);
            }
        }
    }
}
