// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// MainWindow partial（2026-10-24）：同一声明域。
// 职责：四网盘登录态、头像、容量。

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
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
using GeZi.Core.Accounts;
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
using GeZi.Providers.PikPak;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;
using ShapePath = System.Windows.Shapes.Path;   // 避免与 System.IO.Path 撞名

namespace GeZi
{
    public partial class MainWindow : Window
    {

        /// <summary>登录入口按钮的**显示名**（四个网盘卡上统一用这个）。</summary>
        private const string LoginEntryName = "登录账号";

        /// <summary>把 provider **当前**的令牌写回配置（只在真的变了时才写盘）。</summary>
        private void PersistProviderToken()
        {
            PersistProviderTokenFrom(_panAccount.OwnProvider, _panAccount.ActiveKind);
        }

        /// <summary>把指定 provider 当前的令牌写回配置（校验用的临时 provider 也走这里，避免轮换后的 refresh_token 丢失）。</summary>
        /// <summary>本网盘主账号的档案 key（写回账号库用；读不到退回全局当前账号 key）。</summary>
        private string PrimaryKeyOf(PanKind kind)
        {
            try
            {
                var primary = AccountStore.GetPrimary((int)kind);
                if (primary != null && !string.IsNullOrEmpty(primary.Key))
                    return primary.Key;
            }
            catch
            {
                // 账号库不可用则退回 CurrentAccountKey
            }
            return _settings.CurrentAccountKey ?? "";
        }

        private void PersistProviderTokenFrom(IPanProvider provider, PanKind kind)
        {
            if (provider == null)
                return;
            // 令牌型统一判据（阿里/迅雷/PikPak）；Cookie 型各家不走这里。
            if (!CredentialPolicies.IsTokenKind(kind))
                return;
            try
            {
                if (kind == PanKind.Aliyun)
                {
                    var a = provider as AliyunClient;
                    if (a == null)
                        return;
                    string cur = a.RefreshToken ?? "";
                    bool changed = false;
                    if (!string.IsNullOrEmpty(cur) && cur != _settings.AliyunRefreshToken)
                    {
                        _settings.AliyunRefreshToken = cur;
                        _settings.AliyunAccessToken = "";   // 有了可续期凭证就不再留短期令牌
                        changed = true;
                        // 2026-12-22：轮换后的 refresh_token 必须同步写回账号库——否则重启/切号读账号库旧值会立刻失效。
                        // 2026-12-26：账号库 key 必须用**本网盘主账号**（旧版用全局 CurrentAccountKey，激活别家时写到错账号上）。
                        try
                        {
                            string stored = "rt:" + cur;
                            string key = PrimaryKeyOf(PanKind.Aliyun);
                            AccountMirror.MirrorSecret(PanKind.Aliyun, key,
                                GeZi.Core.Support.AccountIdentity.Fingerprint(stored, _settings.AliyunUserId),
                                stored);
                        }
                        catch { /* 账号库同步失败不影响本次刷新；下次轮换或登录会再写。 */ }
                        LogDetail("阿里 refresh_token 已轮换，已更新保存。");
                    }
                    // 短期令牌：access_token落盘，否则旧值。
                    string shortLived = a.IsShortLivedOnly ? (a.AccessToken ?? "") : "";
                    if (a.IsShortLivedOnly && !string.IsNullOrEmpty(shortLived)
                        && shortLived != _settings.AliyunAccessToken)
                    {
                        _settings.AliyunAccessToken = shortLived;
                        changed = true;
                    }
                    if (changed)
                        SettingsStore.Save(_settings);
                }
                else if (kind == PanKind.Xunlei)
                {
                    var x = provider as XunleiClient;
                    if (x == null)
                        return;
                    string cur = x.PanToken ?? "";
                    if (string.IsNullOrEmpty(cur))
                        return;
                    bool changed = cur != _settings.XunleiPanToken;
                    if (changed)
                    {
                        _settings.XunleiPanToken = cur;
                        SettingsStore.Save(_settings);
                    }
                    // 2026-12-30：无论 settings 是否已由 TokenRenewed 回调更新，都要把最新
                    // access_token 写回账号库；否则账号库停在旧值，下次启动仍拿旧 token 校验。
                    try
                    {
                        MirrorXunleiSecret(cur);
                    }
                    catch { /* 账号库同步失败不影响本次刷新；下次轮换或登录会再写。 */ }
                    if (changed)
                        LogDetail("迅雷 pan_token 已更新，已保存。");
                }
                else if (kind == PanKind.PikPak)
                {
                    // PikPak 设备指纹须与登录时一致；refresh_token 续期可能轮换，两者变了就落盘。
                    var p = provider as PikPakClient;
                    if (p == null)
                        return;
                    string dev = p.DeviceId ?? "";
                    string rt = p.CurrentRefreshToken ?? "";
                    if (!string.IsNullOrEmpty(rt)
                        && !rt.StartsWith("pprt:", StringComparison.Ordinal)
                        && !rt.StartsWith("ppw:", StringComparison.Ordinal))
                        rt = "pprt:" + rt;
                    string prevRt = _settings.PikPakRefreshToken ?? "";
                    bool devChanged = !string.IsNullOrEmpty(dev) && dev != _settings.PikPakDeviceId;
                    bool rtChanged = !string.IsNullOrEmpty(rt) && rt != _settings.PikPakRefreshToken;
                    if (devChanged || rtChanged)
                    {
                        if (devChanged) _settings.PikPakDeviceId = dev;
                        if (rtChanged) _settings.PikPakRefreshToken = rt;
                        SettingsStore.Save(_settings);
                        LogDetail("PikPak 凭证已更新（设备指纹/refresh_token），已保存。");
                        LogDetail("[PikPak] 保存凭证：旧rt=" + PikPakClient.Fingerprint(prevRt)
                            + " 新rt=" + PikPakClient.Fingerprint(rt)
                            + " devChanged=" + devChanged + " rtChanged=" + rtChanged);
                    }
                    // 2026-12-26：轮换后的令牌必须同步账号库——PanCredentialFor 账号库优先，
                    // 只写配置不写账号库会导致重启/切号读到旧令牌 → invalid_grant。
                    if (!string.IsNullOrEmpty(rt))
                    {
                        try
                        {
                            AccountMirror.MirrorSecret(PanKind.PikPak, PrimaryKeyOf(PanKind.PikPak),
                                GeZi.Core.Support.AccountIdentity.Fingerprint(rt), rt);
                        }
                        catch { /* 账号库同步失败不影响本次刷新；下次轮换或登录会再写。 */ }
                    }
                }
            }
            catch
            {
                // refresh_token/pan_token轮换仅此落盘；Save吞异常只记LastError⇒重启旧令牌。
            }
        }

        /// <summary>迅雷账号库记录：把 access_token、网页/账号两套 refresh_token、设备号一起打包，避免账号库只剩短期 token。</summary>
        private string XunleiArchiveSecret(string accessToken, string deviceId = null)
        {
            if (string.IsNullOrEmpty(accessToken))
                return "";
            string dev = !string.IsNullOrEmpty(deviceId) ? deviceId : _settings.XunleiWebDeviceId;
            if (string.IsNullOrEmpty(_settings.XunleiWebRefreshToken)
                && string.IsNullOrEmpty(_settings.XunleiRefreshToken)
                && string.IsNullOrEmpty(_settings.XunleiWebSub)
                && string.IsNullOrEmpty(dev)
                && string.IsNullOrEmpty(_settings.XunleiCaptchaToken))
                return accessToken;
            return XunleiProtocol.BuildRecord(accessToken, _settings.XunleiWebRefreshToken,
                _settings.XunleiWebSub, dev, _settings.XunleiCaptchaToken,
                _settings.XunleiRefreshToken);
        }

        /// <summary>把迅雷最新 access_token（必要时连同 refresh_token）写回账号库；传 accountKey 时只写那一行。</summary>
        private void MirrorXunleiSecret(string accessToken, string accountKey = null,
            string newWebRefresh = null, string newAppRefresh = null)
        {
            if (string.IsNullOrEmpty(accessToken))
                return;
            if (!string.IsNullOrEmpty(accountKey))
            {
                try
                {
                    var p = AccountStore.Get((int)PanKind.Xunlei, accountKey);
                    if (p != null)
                    {
                        string at, rt, sub, dev, cap, appRt;
                        XunleiProtocol.TryParseRecord(p.Cookie ?? "", out at, out rt, out sub,
                            out dev, out cap, out appRt);
                        if (!string.IsNullOrEmpty(newWebRefresh)) rt = newWebRefresh;
                        if (!string.IsNullOrEmpty(newAppRefresh)) appRt = newAppRefresh;
                        if (string.IsNullOrEmpty(rt)) rt = _settings.XunleiWebRefreshToken;
                        if (string.IsNullOrEmpty(appRt)) appRt = _settings.XunleiRefreshToken;
                        if (string.IsNullOrEmpty(dev)) dev = _settings.XunleiWebDeviceId;
                        if (string.IsNullOrEmpty(cap)) cap = _settings.XunleiCaptchaToken;
                        if (string.IsNullOrEmpty(sub)) sub = p.AccountId;
                        string updated = XunleiProtocol.BuildRecord(accessToken, rt, sub, dev, cap, appRt);
                        AccountStore.Save(accountKey, p.Nick, updated, (int)PanKind.Xunlei, p.AccountId);
                        return;
                    }
                }
                catch
                {
                    // 行读不到时退回主账号写回
                }
            }
            string secret = XunleiArchiveSecret(accessToken);
            string key = !string.IsNullOrEmpty(accountKey) ? accountKey : PrimaryKeyOf(PanKind.Xunlei);
            AccountMirror.MirrorSecret(PanKind.Xunlei, key,
                GeZi.Core.Support.AccountIdentity.Fingerprint(secret, _settings.XunleiWebSub), secret);
        }

        /// <summary>当前阿里/迅雷账号的**凭证原文**（阿里是 refresh_token，迅雷是 pan_token）。</summary>
        private string OwnProviderToken()
        {
            // 令牌型统一判据；Cookie 型各家没有「令牌原文」。
            if (!CredentialPolicies.IsTokenKind(_panAccount.ActiveKind))
                return "";
            try
            {
                if (_panAccount.ActiveKind == PanKind.Aliyun)
                {
                    var a = _panAccount.OwnProvider as AliyunClient;
                    return a == null ? "" : (a.RefreshToken ?? "");
                }
                if (_panAccount.ActiveKind == PanKind.Xunlei)
                {
                    var x = _panAccount.OwnProvider as XunleiClient;
                    return x == null ? "" : (x.PanToken ?? "");
                }
                if (_panAccount.ActiveKind == PanKind.PikPak)
                {
                    // PikPak 客户端未暴露运行中的 refresh_token，导出用配置里保存的那份。
                    return _settings.PikPakRefreshToken ?? "";
                }
            }
            catch
            {
                // 令牌原文仅影响导出/卡片；空串=无令牌，登录态归_panAccount.OwnProvider。
            }
            return "";
        }

        /// <summary>按网盘种类用设置里的凭证建客户端。</summary>
        private IPanProvider CreateProviderFor(PanKind kind)
        {
            // 夸克/UC同用Cookie但域异，混用错登录态⇒按kind分发。
            return AttachXunleiCaptcha(PanProviderRegistry.Create(kind, BuildCredential(kind)));
        }

        /// <summary>2026-12-28：确保迅雷 App 路线有 32 位 hex 设备号（captcha_sign 必须用它）。</summary>
        private string EnsureXunleiAppDeviceId()
        {
            string id = _settings.XunleiDeviceId;
            if (!XunleiProtocol.IsIdentifier(id))
            {
                id = XunleiProtocol.NewIdentifier();
                _settings.XunleiDeviceId = id;
                try { SettingsStore.Save(_settings); } catch { /* 保存失败下次仍会生成；本次请求先用这个设备号。 */ }
            }
            return id;
        }

        /// <summary>从配置组装八家通用的凭证集合（本文件私有，勿跨文件调用 Tasks.cs 的同构逻辑）。</summary>
        private PanCredential BuildCredential(PanKind kind)
        {
            var cred = new PanCredential
            {
                QuarkCookie = _settings.Cookie ?? "",
                UcCookie = _settings.UcCookie ?? "",
                RefreshToken = _settings.AliyunRefreshToken ?? "",
                // 🚨阿里网页登录仅access_token（~2h）；缺refresh_token必败。
                AccessToken = _settings.AliyunAccessToken ?? "",
                AliyunDeviceId = _settings.AliyunDeviceId ?? "",
                AliyunDevicePrivateKey = _settings.AliyunDevicePrivateKey ?? "",
                PanToken = _settings.XunleiPanToken ?? "",
                CaptchaToken = _settings.XunleiCaptchaToken ?? "",
                // 2026-12-31：App token 用账号设备号，网页 token 用网页设备号（两套设备号不能混）。
                DeviceId = XunleiProtocol.IsAppToken(_settings.XunleiPanToken)
                    ? EnsureXunleiAppDeviceId()
                    : (!string.IsNullOrEmpty(_settings.XunleiWebDeviceId)
                        ? _settings.XunleiWebDeviceId
                        : (_settings.XunleiDeviceId ?? "")),
                // 2026-12-30：请求层 401 自动续期需要两套 refresh_token；此前注册表建客户端时
                // 这两个参数恒为 null，导致 CreateProviderFor 路径遇 401 只能失败。
                XunleiRefreshToken = _settings.XunleiRefreshToken ?? "",
                XunleiWebRefreshToken = _settings.XunleiWebRefreshToken ?? "",
                // 2026-12-27：App 路线 captcha_sign 必须用 32 位 hex 安卓设备号。
                XunleiAppDeviceId = EnsureXunleiAppDeviceId(),
                C139Cookie = _settings.C139Cookie ?? "",
                Pan115Cookie = _settings.Pan115Cookie ?? "",
                TianyiCookie = _settings.TianyiCookie ?? "",
                PikPakRefreshToken = _settings.PikPakRefreshToken ?? "",
                PikPakDeviceId = _settings.PikPakDeviceId ?? "",
            };
            // 2026-12-26：账号库优先（与 PanCredentialFor 一致）——凭证只在账号库、配置字段为空时，
            // 旧版建出未登录 provider，启动校验直接跳过（阿里显示「凭证已保存」）。
            string secret = PanCredentialFor(kind) ?? "";
            if (string.IsNullOrEmpty(secret))
                return cred;
            switch (kind)
            {
                case PanKind.Quark:
                    cred.QuarkCookie = secret;
                    break;
                case PanKind.Uc:
                    cred.UcCookie = secret;
                    break;
                case PanKind.Aliyun:
                    if (secret.StartsWith("at:", StringComparison.Ordinal))
                    {
                        cred.AccessToken = secret.Substring(3);
                        cred.RefreshToken = "";
                    }
                    else
                    {
                        cred.RefreshToken = secret.StartsWith("rt:", StringComparison.Ordinal)
                            ? secret.Substring(3)
                            : secret;
                    }
                    break;
                case PanKind.Xunlei:
                    {
                        string at, rt, sub, dev, cap, appRt;
                        if (XunleiProtocol.TryParseRecord(secret, out at, out rt, out sub, out dev, out cap, out appRt))
                        {
                            if (!string.IsNullOrEmpty(at))
                                cred.PanToken = at;
                            if (!string.IsNullOrEmpty(rt))
                                cred.XunleiWebRefreshToken = rt;
                            if (!string.IsNullOrEmpty(appRt))
                                cred.XunleiRefreshToken = appRt;
                            if (!string.IsNullOrEmpty(dev))
                                cred.DeviceId = dev;
                            if (!string.IsNullOrEmpty(cap))
                                cred.CaptchaToken = cap;
                        }
                        else if (secret.StartsWith("xlrt:", StringComparison.Ordinal))
                        {
                            string xlrt = secret.Substring(5);
                            if (!string.IsNullOrEmpty(xlrt))
                            {
                                if (string.Equals(xlrt, _settings.XunleiWebRefreshToken, StringComparison.Ordinal))
                                    cred.XunleiWebRefreshToken = xlrt;
                                else
                                    cred.XunleiRefreshToken = xlrt;
                            }
                        }
                        else
                        {
                            cred.PanToken = secret;
                        }
                    }
                    break;
                case PanKind.C139:
                    cred.C139Cookie = secret;
                    break;
                case PanKind.Pan115:
                    cred.Pan115Cookie = secret;
                    break;
                case PanKind.Tianyi:
                    cred.TianyiCookie = secret;
                    break;
                case PanKind.PikPak:
                    cred.PikPakRefreshToken = secret;
                    break;
            }
            return cred;
        }

        /// <summary>验证当前输入框里的 UC Cookie 是否真的有效（调 account/info）。</summary>
        /// <summary>把 UcDriveClient.ValidateCookieAsync 返回的技术原因翻译成人话。</summary>
        private static string UcCookieReason(string error)
        {
            if (string.IsNullOrEmpty(error)) return "登录态无效，请重新登录。";

            // 缺/残令牌
            if (error.IndexOf("不完整", StringComparison.Ordinal) >= 0
                || error.IndexOf("__pus", StringComparison.Ordinal) >= 0
                || error.IndexOf("__puus", StringComparison.Ordinal) >= 0)
                return "缺少登录令牌。请在网页版登录后，用浏览器扩展重新导出整条 Cookie 再粘贴。";

            if (error.IndexOf("为空", StringComparison.Ordinal) >= 0)
                return "没有填写 Cookie。";

            if (error.IndexOf("过期", StringComparison.Ordinal) >= 0
                || error.IndexOf("失效", StringComparison.Ordinal) >= 0
                || error.IndexOf("未登录", StringComparison.Ordinal) >= 0)
                return "登录已过期。请重新登录后再导出 Cookie。";

            // 余下或为网络原文⇒统一归因
            return "请重新登录后再试。";
        }

        internal async void OnUcVerifyLogin(object sender, RoutedEventArgs e)
        {
            string cookie = _loginPage.UcCookieBox == null ? "" : (_loginPage.UcCookieBox.Text ?? "").Trim();
            if (string.IsNullOrEmpty(cookie))
            {
                AppDialog.Show(this, "请先填入 UC Cookie，或点「" + LoginEntryName + "」获取。",
                    "没有凭证", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            long t0 = BusyClock();
            try
            {
                if (!BeginBusy(_loginPage.UcVerifyBtn, "验证中")) return;
                using (var uc = new UcDriveClient(cookie))
                {
                    var (ok, nick, error) = await uc.ValidateCookieAsync(cookie);
                    if (ok)
                    {
                        if (_loginPage.UcCookieBox != null)
                            _loginPage.UcCookieBox.Text = cookie;
                        ApplySettings();
                        Log("UC网盘 登录态有效：" + nick);

                        // ⚠️旧版只弹框、卡片仍走夸克⇒空白。现校验即设当前账号，ApplyLoginAsync换客户端、存UC凭证、拉容量/根。
                        await ApplyLoginAsync(cookie, PanKind.Uc);
                        AppDialog.Show(this,
                            "UC网盘 登录态有效，已切换为当前账号。\n\n账号：" + nick,
                            "验证通过", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    else
                    {
                        Log("UC网盘 登录态无效: " + error);
                        AppDialog.Show(this,
                            "这串 Cookie 不能用来登录 UC网盘：" + UcCookieReason(error),
                            "验证未通过", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
            }
            catch (Exception ex)
            {
                Log("验证 UC 登录态失败: " + ex.Message);
            }
            finally
            {
                await EndBusyAsync(_loginPage.UcVerifyBtn, t0);
            }
        }

        /// <summary>迅雷账号登录（手机号 + 短信验证码）。</summary>
        internal async void OnAliyunVerifyLogin(object sender, RoutedEventArgs e)
        {
            await VerifyProviderLoginAsync(PanKind.Aliyun);
        }

        internal async void OnXunleiVerifyLogin(object sender, RoutedEventArgs e)
        {
            await VerifyProviderLoginAsync(PanKind.Xunlei);
        }

        /// <summary>令牌型网盘共用的"验证登录态"：校验输入框里的令牌并设为当前账号。</summary>
        private async Task VerifyProviderLoginAsync(PanKind kind)
        {
            // 隐藏凭证框只有阿里/迅雷两家；PikPak 走账密小窗，没有粘贴框。
            TextBox box;
            Button btn;
            switch (kind)
            {
                case PanKind.Aliyun: box = _loginPage.AliyunTokenBox; btn = _loginPage.AliyunVerifyBtn; break;
                case PanKind.Xunlei: box = _loginPage.XunleiTokenBox; btn = _loginPage.XunleiVerifyBtn; break;
                default: box = null; btn = null; break;
            }
            string panName = PanUrlParser.DisplayNameOf(kind);
            if (box == null)
            {
                AppDialog.Show(this, panName + " 请点「" + LoginEntryName + "」登录，不支持手动粘贴令牌。",
                    "没有凭证", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            string token = (box.Text ?? "").Trim();

            if (string.IsNullOrEmpty(token))
            {
                AppDialog.Show(this, "请先填入 " + panName + " 令牌，或点「" + LoginEntryName + "」获取。",
                    "没有凭证", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            long t0 = BusyClock();
            try
            {
                if (!BeginBusy(btn, "验证中")) return;
                // notifyFailure:true⇒主动点击须见结果。
                await ApplyProviderLoginAsync(kind, token, true);
            }
            finally
            {
                await EndBusyAsync(btn, t0);
            }
        }

        /// <summary>刷新"运行时是否可用"的界面状态。</summary>
        private void RefreshUcRuntimeStatus()
        {
            if (_loginPage == null) return;
            try
            {
                bool installed = WebView2Runtime.IsInstalled;

                if (_loginPage.UcWebLoginBtn != null)
                {
                    _loginPage.UcWebLoginBtn.IsEnabled = installed;
                    _loginPage.UcWebLoginBtn.ToolTip = installed
                        ? "打开官方登录页，登录成功后自动填入 Cookie"
                        : "需要 WebView2 运行时（Windows 11 预装；Win10 多数已有）。缺失时请用手动粘贴。";
                }

                if (_loginPage.UcRuntimeStatusText != null)
                {
                    // 🎨2026-11-01：旧版恒显WebView2已就绪(156.0.4314.58)=噪音，改仅缺失显示。
                    bool runtimeOk = WebView2Runtime.IsInstalled;
                    _loginPage.UcRuntimeStatusText.Text = runtimeOk ? "" : WebView2Runtime.DescribeStatus();
                    _loginPage.UcRuntimeStatusText.Visibility = runtimeOk
                        ? Visibility.Collapsed
                        : Visibility.Visible;
                }

                // 缺运行时仅置灰，粘贴可用。
                string tip = installed
                    ? "打开官方登录页，登录成功后自动填入令牌"
                    : "需要 WebView2 运行时（Windows 11 预装；Win10 多数已有）。缺失时请手动粘贴。";
                if (_loginPage.AliyunWebLoginBtn != null)
                {
                    _loginPage.AliyunWebLoginBtn.IsEnabled = installed;
                    _loginPage.AliyunWebLoginBtn.ToolTip = tip;
                }
                if (_loginPage.XunleiWebLoginBtn != null)
                {
                    _loginPage.XunleiWebLoginBtn.IsEnabled = installed;
                    _loginPage.XunleiWebLoginBtn.ToolTip = tip;
                }
            }
            catch
            {
                // 探测失败按钮仍启用；内嵌仅便利入口，手动粘贴始终可用。
            }
        }

        // ----多网盘账号卡片（登录页）----

        /// <summary>刷新登录页八张网盘卡的状态（夸克 / UC / 阿里 / 迅雷 / 139 / 115网盘 / 天翼 / PikPak）。</summary>
        private void RefreshPanCards()
        {
            if (_loginPage == null) return;
            try
            {
                // ⚠️2026-11-01：删「自动续期」等技术后缀⇒loggedHint传空、savedHint改操作指引。
                // 🚨2026-11-03：按钮统一「登录账号」，提示必用LoginEntryName，否则指向不存在的「内嵌登录」。
                const string SavedTip = "点「" + LoginEntryName + "」刷新";

                ApplyPanCard(PanKind.Quark, _loginPage.QuarkPanStatusText, _loginPage.QuarkPanHintText,
                    PanCardHasCredential(PanKind.Quark), PanSignedIn(PanKind.Quark),
                    PanAccountName(PanKind.Quark),
                    "", SavedTip, "扫码或" + LoginEntryName);

                ApplyPanCard(PanKind.Uc, _loginPage.UcPanStatusText, _loginPage.UcPanHintText,
                    PanCardHasCredential(PanKind.Uc), PanSignedIn(PanKind.Uc),
                    PanAccountName(PanKind.Uc),
                    "", SavedTip, LoginEntryName + "或粘贴 Cookie");

                ApplyPanCard(PanKind.Aliyun, _loginPage.AliyunPanStatusText, _loginPage.AliyunPanHintText,
                    PanCardHasCredential(PanKind.Aliyun),
                    PanSignedIn(PanKind.Aliyun),
                    PanAccountName(PanKind.Aliyun),
                    "", SavedTip, LoginEntryName + "或粘贴令牌");

                // 迅雷「短信登录」已删，空态勿提。
                ApplyPanCard(PanKind.Xunlei, _loginPage.XunleiPanStatusText, _loginPage.XunleiPanHintText,
                    PanCardHasCredential(PanKind.Xunlei), PanSignedIn(PanKind.Xunlei),
                    PanAccountName(PanKind.Xunlei),
                    "", SavedTip, LoginEntryName + "或粘贴令牌");

                // 新四家：C139/115网盘/天翼为网页 Cookie，PikPak 为账密换 refresh_token。
                ApplyPanCard(PanKind.C139, _loginPage.C139PanStatusText, _loginPage.C139PanHintText,
                    PanCardHasCredential(PanKind.C139), PanSignedIn(PanKind.C139),
                    PanAccountName(PanKind.C139),
                    "", SavedTip, "网页登录 · Cookie 自动保存");

                ApplyPanCard(PanKind.Pan115, _loginPage.Pan115PanStatusText, _loginPage.Pan115PanHintText,
                    PanCardHasCredential(PanKind.Pan115), PanSignedIn(PanKind.Pan115),
                    PanAccountName(PanKind.Pan115),
                    "", SavedTip, "网页登录 · Cookie 自动保存");

                ApplyPanCard(PanKind.Tianyi, _loginPage.TianyiPanStatusText, _loginPage.TianyiPanHintText,
                    PanCardHasCredential(PanKind.Tianyi), PanSignedIn(PanKind.Tianyi),
                    PanAccountName(PanKind.Tianyi),
                    "", SavedTip, "网页登录 · Cookie 自动保存");

                ApplyPanCard(PanKind.PikPak, _loginPage.PikPakPanStatusText, _loginPage.PikPakPanHintText,
                    PanCardHasCredential(PanKind.PikPak), PanSignedIn(PanKind.PikPak),
                    PanAccountName(PanKind.PikPak),
                    "", SavedTip, "账号密码登录");
            }
            catch
            {
                // 各卡派生自登录态；失败由RefreshPanStateList重画。
            }
        }

        /// <summary>这张卡有没有可用的已保存凭证（配置字段或账号库里存有档案，与「当前状态」同源）。</summary>
        private bool PanCardHasCredential(PanKind kind)
        {
            if (HasPanCredential(kind))
                return true;
            try { return AccountStore.GetPrimary((int)kind) != null; } catch { return false; }
        }

        /// <summary>这张网盘卡该显示哪个账号名。</summary>
        private string PanAccountName(PanKind kind)
        {
            string nick = PanLiveNick(kind);
            if (!string.IsNullOrWhiteSpace(nick))
                return nick.Trim();
            try
            {
                var p = AccountStore.GetPrimary((int)kind);
                if (p != null)
                {
                    if (AccountStore.IsAvatarFromOtherPan(kind, p.AvatarUrl)
                        || AccountStore.IsNickFromOtherPan(kind, p.Nick))
                    {
                        // 档案被串号污染：昵称不可信；有备注用备注，夸克/UC 的 Key 通常就是昵称，可安全回退。
                        if (!string.IsNullOrWhiteSpace(p.Remark))
                            return p.Remark.Trim();
                        if ((kind == PanKind.Quark || kind == PanKind.Uc)
                            && !string.IsNullOrWhiteSpace(p.Key))
                            return p.Key.Trim();
                        return "";
                    }
                    string cap = p.Caption;
                    if (!string.IsNullOrWhiteSpace(cap))
                        return cap.Trim();
                }
            }
            catch
            {
                // 档案读不到⇒空串，卡片退「凭证已保存/未登录」。
            }
            return "";
        }

        /// <summary>单张网盘卡的状态渲染（RefreshPanCards 的辅助方法）。</summary>
        private void ApplyPanCard(PanKind kind, TextBlock status, TextBlock hint,
            bool hasCredential, bool live, string accountName,
            string loggedHint, string savedHint, string emptyHint)
        {
            if (status == null) return;

            if (live)
            {
                status.Text = "已登录";
                status.Foreground = (Brush)FindResource("CapacityLowBrush");
                if (hint != null)
                {
                    // 2026-11-01：loggedHint可空。
                    // 2026-12-05：四家俱「已登录」，激活家标「使用中」。
                    string tail = (IsLoggedInAny && _panAccount.ActiveKind == kind) ? "使用中" : null;
                    if (string.IsNullOrEmpty(loggedHint))
                        loggedHint = tail;
                    else if (tail != null)
                        loggedHint = tail + "  ·  " + loggedHint;
                    if (string.IsNullOrEmpty(loggedHint))
                        hint.Text = accountName ?? "";
                    else
                        hint.Text = string.IsNullOrEmpty(accountName)
                            ? loggedHint
                            : accountName + "  ·  " + loggedHint;
                }
                return;
            }

            if (hasCredential)
            {
                status.Text = "凭证已保存";
                status.Foreground = (Brush)FindResource("CapacityMidBrush");
                if (hint != null) hint.Text = savedHint;
                return;
            }

            status.Text = "未登录";
            status.Foreground = (Brush)FindResource("TextTertiaryBrush");
            if (hint != null) hint.Text = emptyHint;
        }

        /// <summary>夸克卡上的「扫码登录」按钮：弹出扫码登录窗口并立刻取一张二维码。</summary>
        private void OnQuarkPanScan(object sender, RoutedEventArgs e)
        {
            OnQrLogin(sender, e);
        }

        /// <summary>当前展开的粘贴面板（"Uc"/"Aliyun"/"Xunlei"，null = 全部收起）。</summary>
        private string _panPasteKind;

        /// <summary>展开 / 收起「手动粘贴」输入区。</summary>
        private void OnTogglePanPaste(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            string key = btn != null ? (btn.Tag as string) : null;

            // 「收起」（Tag="close"/无）：三块全关。
            if (string.IsNullOrEmpty(key) || key == "close")
            {
                SetPanPaste(null);
                return;
            }

            // 同钮收起，异钮切换。
            bool sameOpen = key == _panPasteKind;
            SetPanPaste(sameOpen ? null : key);
            if (sameOpen) return;

            try
            {
                // 2026-11-01：CookieImportBox删⇒夸克不需Focus。
                if (key == "Uc" && _loginPage.UcCookieBox != null) _loginPage.UcCookieBox.Focus();
                else if (key == "Aliyun" && _loginPage.AliyunTokenBox != null) _loginPage.AliyunTokenBox.Focus();
                else if (key == "Xunlei" && _loginPage.XunleiTokenBox != null) _loginPage.XunleiTokenBox.Focus();
            }
            catch
            {
                // Focus仅定光标；失败面板已展（SetPanPaste）。
            }
        }

        /// <summary>统一设置三块粘贴面板的显隐。</summary>
        private void SetPanPaste(string kind)
        {
            _panPasteKind = kind;
            bool show = kind != null;

            if (_loginPage.QuarkPastePanel != null)
                _loginPage.QuarkPastePanel.Visibility = kind == "Quark" ? Visibility.Visible : Visibility.Collapsed;
            if (_loginPage.UcPastePanel != null)
                _loginPage.UcPastePanel.Visibility = kind == "Uc" ? Visibility.Visible : Visibility.Collapsed;
            if (_loginPage.AliyunPastePanel != null)
                _loginPage.AliyunPastePanel.Visibility = kind == "Aliyun" ? Visibility.Visible : Visibility.Collapsed;
            if (_loginPage.XunleiPastePanel != null)
                _loginPage.XunleiPastePanel.Visibility = kind == "Xunlei" ? Visibility.Visible : Visibility.Collapsed;

            if (_loginPage.PanPasteRow != null)
                _loginPage.PanPasteRow.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

            if (_loginPage.PanPasteLabel != null)
            {
                _loginPage.PanPasteLabel.Text =
                    kind == "Quark" ? "夸克网盘 Cookie"
                    : kind == "Uc" ? "UC 网盘 Cookie"
                    : kind == "Aliyun" ? "阿里云盘 refresh_token"
                    : kind == "Xunlei" ? "迅雷云盘 Bearer 令牌"
                    : "";
            }
        }

        // ----下载----

        /// <summary>未登录时使用「必须登录」的功能（下载 / 获取直链等）， 用**灵动岛**轻提示（用户 m18669/m18688：所有需登录提示都改走灵动岛，不再弹模态框）， 并切到登录页。</summary>
        private bool RequireLogin(string action)
        {
            if (IsLoggedInAny) return true;

            // 🚨2026-10-26：_panAccount.StartupLoginTask恢复期点击401⇒提示稍候。
            if (IsLoginPending)
            {
                // 恢复中：稍候，不切页。
                NoticeNeedLogin("登录态正在恢复中，请稍等几秒再试（不用重新登录）", false);
                Log("登录态正在恢复，已跳过本次「" + action + "」。稍等几秒再试即可。");
                return false;
            }

            // 未登录：灵动岛提示+切登录页。
            NoticeNeedLogin(action + "需要先登录，已为你切到登录页。");
            return false;
        }

        /// <summary>启动时那次「恢复上次登录态」还在跑吗？</summary>
        private bool IsLoginPending
        {
            get
            {
                var t = _panAccount.StartupLoginTask;
                return t != null && !t.IsCompleted;
            }
        }

        /// <summary>按「登录态是否就绪」刷新下载按钮的可用性与提示。</summary>
        private void UpdateLoginPendingUi()
        {
            bool pending = IsLoginPending && !IsLoggedInAny;
            try
            {
                if (_downloadPage.DownloadSelBtn != null)
                {
                    _downloadPage.DownloadSelBtn.IsEnabled = !pending;
                    _downloadPage.DownloadSelBtn.ToolTip = pending ? "登录态正在恢复中，请稍候…" : null;
                }
                if (_downloadPage.DownloadAllBtn != null)
                {
                    _downloadPage.DownloadAllBtn.IsEnabled = !pending;
                    _downloadPage.DownloadAllBtn.ToolTip = pending ? "登录态正在恢复中，请稍候…" : null;
                }
            }
            catch
            {
                // 仅等待期置灰下载；异常仍可用（点击被拦），登录后恢复。
            }
        }

        // ----登录----

        // OnLoginClick（仅Tabs.SelectedIndex=3）随「登录」删；与「获取二维码」「导入Cookie」重复。

        /// <summary>打开账号管理弹窗：列出**这一家网盘**保存的账号，可一键切换 / 删除。</summary>
        /// <remarks>
        /// 用户要求「点夸克的账号列表时只显示夸克的账号，点迅雷的显示迅雷的」，
        /// 所以按发送者身上的 Tag（网盘名）过滤。Tag 为空时（理论上不会）退化为全部。
        /// </remarks>
        internal void OnOpenAccounts(object sender, RoutedEventArgs e)
        {
            PanKind? filter = null;
            var fe = sender as FrameworkElement;
            string tag = fe != null ? (fe.Tag as string) : null;
            if (!string.IsNullOrEmpty(tag))
            {
                PanKind parsed;
                if (Enum.TryParse(tag, true, out parsed))
                    filter = parsed;
            }

            // 本家无档勿弹空列表；IsLoggedInAny：阿里/迅雷_panAccount.Client null亦已登录。
            if (!IsLoggedInAny)
            {
                int saved = CountSavedAccounts(filter);
                if (saved == 0)
                {
                    if (filter == null || filter == PanKind.Quark)
                    {
                        // 仅夸克扫码，余内嵌。
                        Log("还没有已保存的账号，正在获取二维码…请用夸克 App 扫码登录。");
                        OnQrLogin(sender, e);
                        return;
                    }
                    AppDialog.Show(this,
                        "还没有保存的" + PanUrlParser.DisplayNameOf(filter.Value)
                        + "账号。请点该卡片上的「内嵌登录」，登录成功后会自动保存。",
                        "账号列表", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
            }
            ShowAccountsDialog(filter);
        }

        /// <summary>数一数本机保存了几个账号（可按网盘过滤）。</summary>
        private static int CountSavedAccounts(PanKind? filter)
        {
            try
            {
                // 只读本家子目录。
                return AccountStore.LoadAll(filter).Count;
            }
            catch { return 0; }
        }

        /// <summary>从**文件**导入 Cookie 并登录。</summary>
        /// <remarks>
        /// 用户反馈「为什么没有导入 cookie 文件进行登录的功能」——
        /// 原来只能把 Cookie 文本粘进输入框，而浏览器扩展导出的是**文件**。
        /// 支持 .json（Cookie-Editor / EditThisCookie 的导出格式）与 .txt（原始 Cookie 串），
        /// 解析交给 <see cref="GeZi.Core.Support.CookieText"/>。
        /// </remarks>
        /// <summary>导出当前登录 Cookie 到桌面文件。</summary>
        private void OnExportCookie(object sender, RoutedEventArgs e)
        {
            if (!IsLoggedInAny)
            {
                NoticeNeedLogin("导出凭证需要先登录，已切到登录页");
                return;
            }
            try
            {
                // 夸克系导出Cookie；阿里/迅雷导出令牌本身；文件名/文案随变。
                bool quarkLike = OwnIsQuarkLike && _panAccount.Client != null;
                string secret = quarkLike ? _panAccount.Client.CookieStr : (OwnProviderToken() ?? "");
                string label = quarkLike
                    ? "Cookie"
                    : (PanUrlParser.DisplayNameOf(_panAccount.ActiveKind) + " 令牌");
                if (string.IsNullOrWhiteSpace(secret))
                {
                    Log("当前账号没有可导出的凭证");
                    return;
                }
                string outFile = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                    "GeZi-" + (quarkLike ? "Cookie" : "Token") + "-"
                        + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
                File.WriteAllText(outFile, secret, new UTF8Encoding(false));

                Log("已导出 " + label + "：" + outFile);
                AppDialog.Show(this,
                    "已把当前登录 " + label + " 导出到：\n\n" + outFile +
                    "\n\n注意：它等同于账号登录凭证，请勿分享给他人。",
                    "导出完成", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                Log("导出凭证失败：" + ex.Message);
                AppDialog.Show(this,
                    "导出失败：" + ErrorText.Describe(ex) + "。",
                    "导出失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>定时刷容量（默认 5 分钟，与保活心跳同频）。</summary>
        private async void OnCapacityTick()
        {
            if (_panAccount.LoginExpired) return;
            try { await RefreshCapacityAsync(); } catch { /* RefreshCapacityAsync 自己吞掉全部异常并保留旧容量显示；async void 定时器这里只是双保险，不会让 UI 线程崩掉。 */ }
        }

        /// <summary>当前登录账号的昵称（按网盘各自取）。</summary>
        private string ActivePanNick()
        {
            string nick = PanLiveNick(_panAccount.ActiveKind);
            if (!string.IsNullOrEmpty(nick))
                return nick;
            // 全局 Who 只属于配置里记录的当前网盘；切到别家时不能拿它兜底，否则串名。
            if (_settings.ActivePanKind == (int)_panAccount.ActiveKind
                && !AccountStore.IsNickFromOtherPan(_panAccount.ActiveKind, _settings.Who))
                return _settings.Who ?? "";
            return "";
        }

        private async Task RefreshCapacityAsync()
        {
            // 2026-12-06：原仅OwnCapacityAsync()查激活家，余三家停留启动值；现四家并发刷。
            try
            {
                var kinds = new[]
                {
                    PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                    PanKind.C139, PanKind.Pan115, PanKind.Tianyi, PanKind.PikPak,
                };
                var tasks = new List<Task>();
                foreach (var kind in kinds)
                {
                    if (!PanSignedIn(kind) && !HasPanCredential(kind))
                        continue;
                    tasks.Add(FillPanCapacityAsync(kind));
                }
                // 2026-12-27：总超时——一家网盘接口挂起不拖累其他家，超时后仍用已有容量刷新界面。
                await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(15000));

                // 登录页顶卡仅显当前账号容量。
                PanKind activeKind = _panAccount.ActiveKind;
                long total = PanTotalOf(activeKind);
                long used = PanUsedOf(activeKind);
                UpdateAccountCard(ActivePanNick(), total > 0 ? used : 0, total > 0 ? total : 0);
                RefreshPanStateList(force: true);
            }
            catch (Exception ex)
            {
                // 容量5分钟一查；失败保留上次「已用/总量」，记Detail。
                LogDetail("[账号] 容量刷新失败: " + ex.GetType().Name + " " + ex.Message);
            }
        }

        /// <summary>账号状态的**唯一入口**：昵称与容量进「登录」页的「当前状态」卡。</summary>
        /// <param name="nick">昵称；null 或空表示未登录</param>
        /// <param name="used">已用容量（字节）</param>
        /// <param name="total">总容量（字节）；≤0 表示未知</param>
        /// <param name="kind">这个昵称/容量属于哪家网盘。</param>
        private void UpdateAccountCard(string nick, long used, long total, PanKind? kind = null)
        {
            SyncLoginPageState(nick, used, total, kind);
        }
    }
}
