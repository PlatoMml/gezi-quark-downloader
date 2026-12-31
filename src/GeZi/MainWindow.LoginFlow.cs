// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// MainWindow partial（拆分自 MainWindow.Account.cs）：登录流程、缓存网盘切换与登录失效处理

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
        /// <summary>换账号（登录成功 / 登出）时把**"网盘侧"的缓存与快照作废**。</summary>
        /// <remarks>
        /// 用户反馈：「登录了新账号，但从下载页切回我的网盘，
        /// 显示的还是旧账号的网盘内容」。
        /// 根因是换账号时只清了直链缓存（<see cref="LinkCache"/>），没清这两样：
        ///   ① 目录缓存 <c>_dirCache</c> / <c>_dirSizeCache</c> —— fid 是**账号内的编号**，
        ///      换账号后同一个 fid 指向的文件完全不同，留着必然张冠李戴；
        ///   ② 网盘导航快照 <c>_driveNav</c> —— 最要命：<see cref="OnModeChanged"/>
        ///      见到快照非空会**直接把旧列表铺开、连请求都不发**
        ///      （那是为"切回来不丢状态"特意做的），于是旧账号的文件原样重现。
        /// ⚠️ **刻意不动分享侧状态**（<c>_shareNav</c> / <c>_share.PwdId</c> / <c>_share.Stoken</c>）：
        /// 分享（pwd_id + stoken + 每条的 fid_token）是**账号无关**的，匿名也能列目录/取链，
        /// 其 stoken 与 token 又是成组存放的、切换账号后依旧自洽。
        /// 若一并清掉，当用户正停在「分享」模式时（<c>_files</c> 还显示着分享内容），
        /// 再点下载会因 <c>_share.PwdId</c>/<c>_share.Stoken</c> 变成 null 而失效 —— 那是自造的回归。
        /// </remarks>
        private void InvalidateAccountCaches()
        {
            _linkCache.Clear();
            // 目录键含"s:"/"d:"+指纹，整体清（分享侧仅重取，网盘必清）。
            _dirCache.Clear();
            _dirSizeCache.Clear();

            // 账号变⇒重算指纹。
            _dirCacheAccountTag = null;

            // 快照重置；ShareFileItem整体换新。
            _driveNav.Files = new List<ShareFileItem>();
            _driveNav.CurFid = "0";
            _driveNav.FidStack = new List<string>();
            _driveNav.PathList = new List<string>();
            _driveNav.PwdId = null;
            _driveNav.Stoken = null;
        }

        /// <summary>备选登录：拉起默认浏览器，在网页里扫码登录夸克网盘， 再把浏览器里的 Cookie 拿回来粘贴导入。</summary>
        private void OnAltLogin(object sender, RoutedEventArgs e)
        {
            try
            {
                // UseShellExecute+URL⇒默认浏览器打开。
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "https://pan.quark.cn/",
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                Log("打开浏览器失败：" + ex.Message);
                AppDialog.Show(this,
                    "没能打开默认浏览器。\n\n请手动访问 pan.quark.cn ，登录后在浏览器里"
                    + "复制 Cookie，再粘回上方的「导入 Cookie」输入框。",
                    "备选登录", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            Log("已打开浏览器（pan.quark.cn）进行备选登录。");
            AppDialog.Show(this,
                "已在浏览器打开夸克网盘。登录后按 F12 →「网络」→ 任选一个请求，"
                + "复制请求头里的整条 Cookie，粘回上方输入框即可。\n"
                + "（也可以用浏览器扩展导出 Cookie 文件，回来点「从文件导入」）",
                "备选登录", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        /// <summary>退出登录：清掉内存里的客户端 + 配置里保存的 Cookie/昵称/头像。</summary>
        /// <remarks>
        /// 登录页那个「登出」按钮已按用户要求删掉，但这个能力没丢 ——
        /// 它被挪进了「切换账号」窗口（那里才是账号管理的地方），
        /// 并且**删除当前账号时也会走这里**（否则只删档案、Cookie 还在配置里，
        /// 表现为"删了但账号还存在"，正是用户反馈的旧版问题）。
        /// </remarks>
        private void DoLogout(string reason, PanKind? kind = null)
        {
            // 2026-12-22：按「被登出的网盘」清，而不是永远清当前激活网盘——
            // 删除别家账号时原来会把当前激活那家（如夸克）的凭证一起清掉。
            PanKind target = kind ?? _panAccount.ActiveKind;
            bool isActive = _panAccount.ActiveKind == target;
            if (isActive)
            {
                try { _panAccount.Client?.StopKeepAlive(); } catch { /* 登出先停心跳再 Dispose；StopKeepAlive 失败不影响紧接着的 Dispose，_panAccount.Client 随后置空，缓存与凭证也会继续清理。 */ }
                _panAccount.Client?.Dispose();
                _panAccount.Client = null;
                // 阿里/迅雷客户端亦须释放置空，否则IsLoggedInAny仍true。
                try { _panAccount.OwnProvider?.Dispose(); } catch { /* 旧 provider 释放失败只会晚一点回收连接；随后置空，不会继续被当成当前会话。 */ }
                _panAccount.OwnProvider = null;
            }
            // 缓存实例亦须销毁，否则复活已登出会话。
            DropCachedPan(target);
            // 🚨2026-12-20：登出/删号后仍显示「已登录」的根因 ——
            // PanSignedIn 先看 PanLive（实测通过的缓存），登出只清客户端与凭证、不动 PanLive。
            InvalidatePanLive(target);
            if (isActive)
            {
                // 登出=换账号：直链/目录/导航快照皆废（InvalidateAccountCaches）。
                InvalidateAccountCaches();
            }
            // 只清本家凭证：登出UC勿抹夸克Cookie。
            switch (target)
            {
                case PanKind.Uc:
                    _settings.UcCookie = "";
                    break;
                case PanKind.Aliyun:
                    _settings.AliyunRefreshToken = "";
                    _settings.AliyunAccessToken = "";
                    // 🚨2026-12-20：设备身份（device_id + secp256k1）**登出时不清**。
                    break;
                case PanKind.Xunlei:
                    _settings.XunleiPanToken = "";
                    break;
                case PanKind.C139:
                    _settings.C139Cookie = "";
                    break;
                case PanKind.Pan115:
                    _settings.Pan115Cookie = "";
                    break;
                case PanKind.Tianyi:
                    _settings.TianyiCookie = "";
                    break;
                case PanKind.PikPak:
                    _settings.PikPakRefreshToken = "";
                    // 设备指纹不是凭证，登出不清（同阿里设备身份的处理）。
                    break;
                default:
                    _settings.Cookie = "";
                    break;
            }
            if (isActive)
            {
                _settings.Who = "";
                _settings.AvatarUrl = "";
                _settings.CurrentAccountKey = "";
            }
            SettingsStore.Save(_settings);
            if (isActive)
            {
                UpdateAccountCard(null, 0, 0);
                // 勿隐藏「切换账号」：兼登录入口（有档名「选择账号」），显示归SyncLoginPageState。
                // 若在「我的网盘」则清空列表。
                if (!ShareMode)
                    ResetNav();
            }
            try { SyncCredentialBoxesFromSettings(); } catch { /* 设置页输入框可能还没建好；保存时按差异判断不会覆盖凭证。 */ }
            Log(string.IsNullOrEmpty(reason) ? "已登出" : reason);
        }

        /// <summary>销毁并移除某一家网盘的缓存实例（登出、凭证被替换、校验失败时用）。</summary>
        private void DropCachedPan(PanKind kind)
        {
            QuarkClient qc;
            if (_panAccount.QuarkCache.TryGetValue(kind, out qc))
            {
                _panAccount.QuarkCache.Remove(kind);
                if (qc != null && !ReferenceEquals(qc, _panAccount.Client))
                {
                    try { qc.StopKeepAlive(); } catch { /* 先从 _panAccount.QuarkCache 移除再停心跳；即使 StopKeepAlive 抛错，下面仍会 Dispose，缓存里已经查不到这个实例。 */ }
                    try { qc.Dispose(); } catch { /* Dispose 失败只留下一个已从字典移除的客户端，登出或换凭证后的新实例不会复用它。 */ }
                }
            }

            IPanProvider pp;
            if (_panAccount.ProviderCache.TryGetValue(kind, out pp))
            {
                _panAccount.ProviderCache.Remove(kind);
                if (pp != null && !ReferenceEquals(pp, _panAccount.OwnProvider))
                {
                    try { pp.Dispose(); } catch { /* provider 已从 _panAccount.ProviderCache 移除；Dispose 失败不影响 _panAccount.OwnProvider 与后续重新登录，废实例不会再被取到。 */ }
                }
            }
        }

        /// <summary>把「当前正在用」的那家网盘实例**存进缓存**（停心跳，但不销毁）。</summary>
        private void ParkCurrentPan(PanKind? replacing = null)
        {
            // replacing非空=本家即换新凭证/实例，旧实例直接销毁。
            bool dropQuark = replacing.HasValue && _panAccount.ActiveKind == replacing.Value;
            bool dropProvider = replacing.HasValue && _panAccount.ActiveKind == replacing.Value;

            if (_panAccount.Client != null)
            {
                try { _panAccount.Client.StopKeepAlive(); } catch { /* 停心跳失败不影响下一行的缓存或销毁分支；实例要么进 _panAccount.QuarkCache 复用，要么被 Dispose，不会两边同时持有。 */ }
                if (IsLoggedInAny && !dropQuark)
                    _panAccount.QuarkCache[_panAccount.ActiveKind] = _panAccount.Client;
                else
                {
                    try { _panAccount.Client.Dispose(); } catch { /* replacing 有值说明这家马上换新凭证，旧实例不再入缓存；Dispose 失败只会留下无引用对象。 */ }
                }
            }

            if (_panAccount.OwnProvider != null)
            {
                if (IsLoggedInAny && !dropProvider)
                    _panAccount.ProviderCache[_panAccount.ActiveKind] = _panAccount.OwnProvider;
                else
                {
                    try { _panAccount.OwnProvider.Dispose(); } catch { /* 阿里或迅雷的旧 provider 不再入缓存，Dispose 失败不影响新实例接管 _panAccount.OwnProvider。 */ }
                }
            }
        }

        /// <summary>直接启用**缓存里已经登录好的**那家网盘，不发任何校验请求。</summary>
        /// <returns>缓存里有这家就返回 true（切换完成）；没有返回 false（调用方去走完整登录）。</returns>
        /// <remarks>
        /// 只做「指针切换 + 界面同步 + 载目录」，**不做** ValidateAsync / ResolveAccountInfoAsync
        /// —— 那两步正是「切一次卡 5~6 秒」的全部来源。
        /// </remarks>
        private async Task<bool> ActivateCachedPanAsync(PanKind kind, bool deferBrowse = false)
        {
            QuarkClient qc;
            IPanProvider pp;
            bool haveQuark = _panAccount.QuarkCache.TryGetValue(kind, out qc) && qc != null;
            bool haveProvider = _panAccount.ProviderCache.TryGetValue(kind, out pp) && pp != null;
            if (!haveQuark && !haveProvider)
                return false;

            // 取出即移出字典（Client/OwnProvider持有）；不移则DropCachedPan漏。
            _panAccount.QuarkCache.Remove(kind);
            _panAccount.ProviderCache.Remove(kind);

            // 🚨旧当前实例须先入缓存；旧版只StopKeepAlive并置null⇒「夸克→阿里→夸克」重登3~4秒（缓存命中则秒切）。
            ParkCurrentPan();
            _panAccount.Client = null;
            _panAccount.OwnProvider = null;

            if (haveQuark)
            {
                _panAccount.Client = qc;
                _panAccount.ActiveKind = kind;
                _panAccount.Client.LoginExpired -= _cachedLoginExpiredHandler;
                _panAccount.Client.LoginExpired += _cachedLoginExpiredHandler;
                _panAccount.Client.CookieChanged -= _cachedCookieChangedHandler;
                _panAccount.Client.CookieChanged += _cachedCookieChangedHandler;
                _panAccount.Client.StartKeepAlive();
            }
            else
            {
                _panAccount.OwnProvider = pp;
                _panAccount.ActiveKind = kind;
            }

            _panAccount.LoginExpired = false;
            InvalidateAccountCaches();

            // 🚨方案A（2026-10-25）：切网盘=只切浏览，勿动ActivePanKind/Who/AvatarUrl/CurrentAccountKey。
            string nick = PanLiveNick(kind);
            if (string.IsNullOrEmpty(nick) && haveQuark && !string.IsNullOrEmpty(qc.AccountSig))
                nick = qc.AccountSig;
            if (string.IsNullOrEmpty(nick) && haveProvider && !string.IsNullOrEmpty(pp.AccountName))
                nick = pp.AccountName;
            if (string.IsNullOrEmpty(nick))
                nick = PanUrlParser.DisplayNameOf(kind);

            // 传kind：nick属刚切家，勿猜ActiveKind（2026-11-02）。
            UpdateAccountCard(nick, 0, 0, kind);
            LogDetail("已切换到 " + PanUrlParser.DisplayNameOf(kind) + "（复用已登录会话，未重新登录）");

            // 记「最后浏览」，启动直达；只写LastBrowsePanKind。
            RememberBrowsePan(kind);

            if (!ShareMode && !deferBrowse)
            {
                ResetNav();
                await LoadDirAsync("0");
            }
            if (!deferBrowse)
                await RefreshCapacityAsync();
            return true;
        }

        /// <summary>记住「最后浏览的是哪家网盘」，下次启动先打开它。</summary>
        private void RememberBrowsePan(PanKind kind)
        {
            try
            {
                if (_settings.LastBrowsePanKind == (int)kind) return;
                _settings.LastBrowsePanKind = (int)kind;
                SettingsStore.Save(_settings);
            }
            catch (Exception ex)
            {
                // 记不住仅回退旧逻辑。
                LogDetail("记住上次浏览的网盘失败：" + ex.Message);
            }
        }

        /// <summary>缓存实例复用时挂的「登录过期」回调（与完整登录时行为一致）。</summary>
        private void _cachedLoginExpiredHandler()        {
            try
            {
                // 心跳仅服务端明确凭据无效时触发（T66），带出原因。
                var c = _panAccount.Client;
                string reason = c != null && c.LoginState != null && !string.IsNullOrEmpty(c.LoginState.Reason)
                    ? "保活心跳连续失败：" + c.LoginState.Reason
                    : "保活心跳连续失败";
                Dispatcher.BeginInvoke(new Action(() => ShowLoginExpired(reason)));
            }
            catch
            {
                // 后台回调，此处切UI弹「已过期」；Dispatcher关闭则免。
            }
        }

        /// <summary>会话 Cookie 被自动续期后的落盘回调。</summary>
        private void _cachedCookieChangedHandler()
        {
            try
            {
                // 节流：401风暴勿全量写。
                if ((DateTime.UtcNow - _panAccount.LastCookiePersistUtc).TotalSeconds < 60)
                    return;
                _panAccount.LastCookiePersistUtc = DateTime.UtcNow;

                var c = _panAccount.Client;
                if (c == null)
                    return;
                string cookie = c.CookieStr;
                if (string.IsNullOrEmpty(cookie))
                    return;

                PanKind kind = _panAccount.ActiveKind;
                // 客户端必须属于当前激活网盘，否则续期写错家。
                if (c.Kind != kind)
                    return;
                // 只写本家字段；混存则UC Cookie登夸克。
                if (kind == PanKind.Uc)
                    _settings.UcCookie = cookie;
                else if (kind == PanKind.Quark)
                    _settings.Cookie = cookie;
                else
                    return;   // 阿里/迅雷不走 Cookie，别在这里乱写
                SettingsStore.Save(_settings);

                // 档案副本同同步，否则切回仍旧Cookie。
                // 🚨2026-11-22修「串账号」：旧版CurrentAccountKey归属、Cookie用ActiveKind⇒AccountStore.Save(夸克key,…,网盘=UC)建档。
                string acctKey = AccountStore.FindKeyByCookie((int)kind, cookie);
                if (string.IsNullOrEmpty(acctKey)
                    && _settings.ActivePanKind == (int)kind
                    && !string.IsNullOrEmpty(_settings.CurrentAccountKey))
                {
                    // 指纹不识但登录即本家⇒key安全。
                    acctKey = _settings.CurrentAccountKey;
                }

                if (!string.IsNullOrEmpty(acctKey))
                {
                    // 2026-12-26：昵称必须取本家自己的——旧版用全局 _settings.Who，
                    // 登录阿里后 Who=阿里云盘，夸克 Cookie 续期落盘会把夸克档案昵称覆盖成「阿里云盘」（账号互相污染）。
                    string nick = "";
                    string ownNick;
                    if (_panAccount.PanNick.TryGetValue(kind, out ownNick) && !string.IsNullOrEmpty(ownNick))
                        nick = ownNick;
                    if (string.IsNullOrEmpty(nick))
                    {
                        try
                        {
                            var primary = AccountStore.GetPrimary((int)kind);
                            if (primary != null)
                                nick = primary.Nick ?? "";
                        }
                        catch
                        {
                            // 读不到档案昵称就传空串：AccountStore.Save 保留原昵称，绝不拿别家昵称覆盖。
                        }
                    }
                    if (AccountStore.IsNickFromOtherPan(kind, nick))
                        nick = "";
                    AccountStore.Save(acctKey, nick, cookie, (int)kind);
                }
                else
                {
                    LogDetail("Cookie 已续期落盘，但没能确定它属于哪份账号档案（不写档案，避免串号）");
                }

                // 🚨2026-10-28：续期成功须撤「已过期」；旧版仅重登录清，抖动后红字挂到重启。
                // 事件在后台线程⇒切UI改状态。
                if (_panAccount.LoginExpired)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            _panAccount.LoginExpired = false;
                            UpdateAccountCard(PanLiveNick(_panAccount.ActiveKind), 0, 0);
                        }
                        catch
                        {
                            // 仅撤「已过期」红字（LoginExpired=false）；失败由SyncLoginPageState重画。
                        }
                    }));
                }
            }
            catch
            {
                // 新Cookie仅此落盘；Save吞异常⇒重启旧__puus、首请求401；记Detail或返回失败。
            }
        }

        /// <summary>校验并启用一个账号的凭证。</summary>
        /// <param name="deferBrowse">true = 只切指针，目录加载/容量刷新交给调用方在锁外做。</param>
        /// <param name="prevalidated">登录窗已校验通过的结果；非空时直接接管，不再重复校验/取账号信息。</param>
        private async Task ApplyLoginAsync(string cookie, PanKind kind, bool deferBrowse = false, LoginCapture prevalidated = null)
        {
            // 2026-12-06卡顿打点（仅Detail）。
            var sw = Stopwatch.StartNew();
            try
            {
                // 新凭证⇒仅作废本家实测。
                InvalidatePanLive(kind);
                QuarkClient client;
                bool valid;
                string nick;
                string realAvatar = null;
                if (prevalidated != null && prevalidated.Prevalidated)
                {
                    // 2026-12-30：内嵌登录窗已经做过一次真实校验；这里直接接管结果，
                    // 不再重复 account/info + 桥请求（旧版登录一次校验两遍，慢 1~2 秒）。
                    client = prevalidated.QuarkClient ?? new QuarkClient(cookie, kind);
                    prevalidated.Adopted = true;
                    if (!string.IsNullOrEmpty(prevalidated.AvatarUrl)) client.SetAvatarUrl(prevalidated.AvatarUrl);
                    if (!string.IsNullOrEmpty(prevalidated.AccountSig)) client.SetAccountSig(prevalidated.AccountSig);
                    valid = true;
                    nick = prevalidated.Nick ?? "";
                    realAvatar = prevalidated.AvatarUrl ?? "";
                    LogDetail("[耗时] quark.校验 0ms（复用登录窗校验）"); sw.Restart();
                    // 登录窗校验若只拿到兜底昵称/空头像，仍走一次桥补真实信息；正常情况直接跳过。
                    if (string.IsNullOrEmpty(nick) || nick == FallbackNick || string.IsNullOrEmpty(realAvatar))
                    {
                        var resolved = await ResolveAccountInfoAsync(client, cookie, true, nick);
                        if (!string.IsNullOrEmpty(resolved.nick)) nick = resolved.nick;
                        realAvatar = resolved.avatar ?? realAvatar;
                    }
                    LogDetail("[耗时] quark.账号信息(含桥) " + sw.ElapsedMilliseconds + "ms"); sw.Restart();
                }
                else
                {
                    client = new QuarkClient(cookie, kind);
                    var r = await client.ValidateAsync();
                    valid = r.Item1;
                    nick = r.Item2;
                    LogDetail("[耗时] quark.校验 " + sw.ElapsedMilliseconds + "ms"); sw.Restart();

                    // ⚠️account/info在pan.quark.cn，.NET必被RST（WAF按ClientHello指纹过滤SChannel）⇒兜底「已登录用户」+空头像。
                    // 借OpenSSL补真实信息。
                    if (valid)
                    {
                        var resolved = await ResolveAccountInfoAsync(client, cookie, valid, nick);
                        LogDetail("[耗时] quark.账号信息(含桥) " + sw.ElapsedMilliseconds + "ms"); sw.Restart();
                        valid = resolved.valid;
                        if (!string.IsNullOrEmpty(resolved.nick)) nick = resolved.nick;
                        realAvatar = resolved.avatar;
                    }
                }

                if (valid && AccountStore.IsNickFromOtherPan(kind, nick))
                    nick = PanUrlParser.DisplayNameOf(kind);

                if (valid)
                {
                    // 换账号：旧实例入缓存（四家标签常切回）；同kind被新实例替换者直接销毁。
                    ParkCurrentPan(kind);

                    _panAccount.Client = client;
                    // 切回夸克系：旧provider入缓存勿Dispose。
                    _panAccount.OwnProvider = null;
                    // 归属随本次登录；卡片名/网盘接口由此定。
                    _panAccount.ActiveKind = kind;
                    // 2026-12-06：当前实例勿入QuarkCache；双引用破坏ReferenceEquals⇒DoLogout/DropCachedPan各Dispose。
                    _panAccount.Client.LoginExpired -= _cachedLoginExpiredHandler;
                    _panAccount.Client.LoginExpired += _cachedLoginExpiredHandler;
                    _panAccount.Client.CookieChanged -= _cachedCookieChangedHandler;
                    _panAccount.Client.CookieChanged += _cachedCookieChangedHandler;
                    _panAccount.Client.StartKeepAlive();
                    _panAccount.LoginExpired = false;   // 新登录成功 → 清掉"已过期"标记
                    // 换账号⇒直链/目录/导航快照全废（InvalidateAccountCaches）。
                    InvalidateAccountCaches();
                    // 凭证写对应网盘字段；混存则UC Cookie登夸克必败。
                    if (kind == PanKind.Uc)
                        _settings.UcCookie = client.CookieStr;
                    else
                        _settings.Cookie = client.CookieStr;
                    _settings.ActivePanKind = (int)kind;
                    // 登录成功顺记「最后浏览」。
                    _settings.LastBrowsePanKind = (int)kind;
                    _settings.Who = nick;
                    // 记昵称：切回走缓存路径、不再ValidateAsync。
                    _panAccount.PanNick[kind] = nick ?? "";
                    // 2026-12-22：刚登录成功就是实测可用，记下来让启动校验跳过重复请求。
                    _panAccount.PanLive[kind] = true;
                    _panAccount.PanNeedRenew.Remove(kind);
                    // 头像存探测值；空串回退首字。
                    _settings.AvatarUrl = realAvatar ?? client.AvatarUrl ?? "";
                    _panAccount.PanAvatar[kind] = _settings.AvatarUrl;
                    _panAccount.PanAccountKey[kind] = client.AccountSig ?? "";

                    // 登录成功存档案，可在「切换账号」一键切回；标识优先夸克uid，缺则昵称。
                    string acctKey = !string.IsNullOrEmpty(client.AccountSig) ? client.AccountSig : nick;
                    // 2026-12-13：AccountSig/昵称可空⇒acctKey空则跳过建档；兜底唯一标识必落盘，指纹查重收敛。
                    if (string.IsNullOrEmpty(acctKey))
                    {
                        acctKey = "acct-" + (int)kind + "-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                        LogDetail("账号标识为空，已用兜底标识建档: " + acctKey);
                    }
                    // 记「当前账号」，列表据此置灰「切换」；⚠️须在SettingsStore.Save前赋值（实测仍存迅雷用户）。
                    _settings.CurrentAccountKey = acctKey ?? "";
                    SettingsStore.Save(_settings);
                    LogDetail("[耗时] quark.写配置 " + sw.ElapsedMilliseconds + "ms"); sw.Restart();

                    if (!string.IsNullOrEmpty(acctKey))
                    {
                        AccountStore.Save(acctKey, nick, client.CookieStr, (int)kind);
                    LogDetail("[耗时] quark.写档案 " + sw.ElapsedMilliseconds + "ms"); sw.Restart();
                    // 头像URL写档（取不到留原值）。
                    AccountStore.UpdateAvatar((int)kind, acctKey, realAvatar ?? client.AvatarUrl ?? "");
                        // 本次=本家主账号。
                        AccountStore.SetPrimary((int)kind, acctKey);
                    }

                    // 传kind：登录网盘即事实源。
                    UpdateAccountCard(nick, 0, 0, kind);
                    LogDetail("[耗时] quark.刷账号卡 " + sw.ElapsedMilliseconds + "ms"); sw.Restart();
                    // 「切换账号」显示归SyncLoginPageState。
                    Log("登录成功: " + nick);

                    // 若在「我的网盘」：缓存已清而界面仍旧⇒立即载新账号根目录（本次bug）。
                    if (!ShareMode && !deferBrowse)
                    {
                        ResetNav();
                        await LoadDirAsync("0");
                    }

                    if (!deferBrowse)
                        await RefreshCapacityAsync();
                    LogDetail("[耗时] quark.容量+目录 " + sw.ElapsedMilliseconds + "ms");
                }
                else
                {
                    var state = client.LoginState;
                    client.Dispose();

                    if (state.NeedsRelogin)
                    {
                        UpdateAccountCard(null, 0, 0);
                        // 须说明种类：缺__pus（重登录）vs __puus过期（已试刷新）。
                        LogDetail("登录校验失败原因：" + DescribeLoginFailure(cookie, nick));
                        Log("登录校验失败: " + nick);
                    }
                    else
                    {
                        // 🚨T66：网络/风控/未知≠登录失效；弹重登录徒增扫码；卡片「凭证已保存」。
                        LogDetail("暂时无法确认登录态：" + state.Reason + "（未判为失效，稍后重试即可）");
                        Log("登录校验未完成: " + state.Reason);
                        RefreshPanCards();
                    }
                }
            }
            catch (Exception ex)
            {
                Log("登录出错: " + ex.Message);
            }
        }

        /// <summary>登录校验失败时给出一句**能指导用户动作**的提示。</summary>
        private static string DescribeLoginFailure(string cookie, string reason)
        {
            var dict = QuarkSession.ParseCookies(cookie);
            string pus, puus;
            dict.TryGetValue(UcConstants.CookiePus, out pus);
            dict.TryGetValue(UcConstants.CookiePuus, out puus);

            if (string.IsNullOrEmpty(pus))
                return "登录凭证不完整：缺少 __pus（长效凭证），请重新登录";
            if (string.IsNullOrEmpty(puus))
                return "登录凭证不完整：缺少 __puus（会话凭证），请重新登录";

            // 双凭证在⇒会话作废或风控。
            if (!string.IsNullOrEmpty(reason)
                && (reason.Contains("401") || reason.Contains("412")))
                return "登录态已被服务端作废（自动续期未成功），请重新登录";
            if (!string.IsNullOrEmpty(reason)
                && (reason.Contains("超时") || reason.Contains("网络")))
                return "网络异常，未能确认登录态，请稍后重试";

            return "Cookie 已失效，请重新登录";
        }

        /// <summary>启动快速登录后后台补加载迅雷目录与容量；不阻塞登录任务与续传询问。</summary>
        private async Task LoadStartupXunleiBrowseAsync()
        {
            try { await LoadDirAsync("0", background: true).ConfigureAwait(true); } catch { /* LoadDirAsync 自己记日志并更新空态；这里只兜底观察异常。 */ }
            try { await RefreshCapacityAsync().ConfigureAwait(true); } catch { /* RefreshCapacityAsync 自己吞异常并保留旧容量；这里只兜底观察异常。 */ }
        }

        /// <summary>校验并启用一个 **provider 通道网盘**账号（阿里 / 迅雷 / 139 / 115网盘 / 天翼 / PikPak）。</summary>
        /// <param name="kind">接受全部 provider 通道网盘（阿里 / 迅雷 / 139 / 115网盘 / 天翼 / PikPak）。</param>
        /// <param name="credential">阿里 = rt:&lt;refresh_token&gt; 或 at:&lt;access_token&gt;（可无前缀，按 refresh_token）； 迅雷 = pan_token；139 / 115网盘 / 天翼 =…</param>
        /// <param name="notifyFailure">失败时是否弹窗告知原因。</param>
        /// <param name="deferBrowse">true = 只切指针，目录加载/容量刷新交给调用方在锁外做。</param>
        /// <param name="startupFast">true = 启动自动登录：迅雷遇到验证码先按登录有效处理，目录/容量后台加载，避免卡住启动。</param>
        private async Task<bool> ApplyProviderLoginAsync(PanKind kind, string credential,
            bool notifyFailure = false, string profileKey = null, bool deferBrowse = false,
            string xunleiDeviceOverride = null, LoginCapture prevalidated = null,
            bool startupFast = false)
        {
            // 2026-12-06启动分段计时（Detail）。
            var swLogin = Stopwatch.StartNew();
            // provider 通道统一判据：夸克/UC 走 ApplyLoginAsync，其余六家都走这里。
            if (!LinkRoutePolicy.IsProviderKind(kind))
            {
                Log("内部错误：ApplyProviderLoginAsync 只处理 provider 通道网盘（非夸克/UC）。");
                return false;
            }

            // 新凭证⇒仅作废本家实测。
            InvalidatePanLive(kind);

            // 存原始凭证：迅雷续期覆盖credential，丢xlrec设备号。
            string credentialForArchive = credential;

            // AliyunTokenScript：rt:=可续refresh_token；at:=短期token（~2h）；无前缀按refresh_token。
            string aliyunRt = "";
            string aliyunAt = "";
            if (kind == PanKind.Aliyun)
            {
                string raw = credential ?? "";
                if (raw.StartsWith("at:", StringComparison.Ordinal))
                    aliyunAt = raw.Substring(3);
                else if (raw.StartsWith("rt:", StringComparison.Ordinal))
                    aliyunRt = raw.Substring(3);
                else
                    aliyunRt = raw;
            }

            IPanProvider provider = null;
            bool landed = false;
            try
            {
                // xlrec:at|rt|sub|dev|cap；device_id随机⇒captcha_required。
                string xunleiToken = credential;
                // ⚠️XunleiWebDeviceId；XunleiDeviceId=账号登录⇒400 captcha_required。
                // 续期时按实际刷新来源传入 override，避免账号 refresh_token 配网页设备号。
                string xunleiDeviceId = !string.IsNullOrEmpty(xunleiDeviceOverride)
                    ? xunleiDeviceOverride
                    : (!string.IsNullOrEmpty(_settings.XunleiWebDeviceId)
                        ? _settings.XunleiWebDeviceId
                        : _settings.XunleiDeviceId);
                string xunleiCaptcha = _settings.XunleiCaptchaToken;
                string xlRt = null, xlSub = null;
                string recAt, recDev, recCap;
                if (kind == PanKind.Xunlei
                    && XunleiProtocol.TryParseRecord(credential ?? "",
                        out recAt, out xlRt, out xlSub, out recDev, out recCap))
                {
                    xunleiToken = recAt;
                    if (!string.IsNullOrEmpty(recDev))
                    {
                        xunleiDeviceId = recDev;
                        _settings.XunleiWebDeviceId = recDev;
                    }
                    if (!string.IsNullOrEmpty(recCap))
                    {
                        xunleiCaptcha = recCap;
                        _settings.XunleiCaptchaToken = recCap;
                    }
                    if (!string.IsNullOrEmpty(xlSub))
                        _settings.XunleiWebSub = xlSub;

                    // 🚨🚨2026-11-01：xlrec含rt，旧版弃xlRt⇒XunleiWebRefreshToken恒空⇒只能试账号登录那套（OAuth不同）⇒必败。
                    // 日志：仅「登录成功:迅雷用户」，无「迅雷令牌续期成功」，16:03:41/16:04:10相隔29秒重登⇒必须存rt。
                    if (!string.IsNullOrEmpty(xlRt))
                        _settings.XunleiWebRefreshToken = xlRt;
                }

                // 🚨2026-11-01：xlrt:=仅refresh_token；须先换access_token，否则ValidateAsync必401。
                if (prevalidated?.Provider == null
                    && kind == PanKind.Xunlei && !string.IsNullOrEmpty(credential)
                    && credential.StartsWith("xlrt:", StringComparison.Ordinal))
                {
                    string rt = credential.Substring(5);
                    bool isWeb = !string.IsNullOrEmpty(_settings.XunleiWebRefreshToken)
                        && string.Equals(rt, _settings.XunleiWebRefreshToken, StringComparison.Ordinal);
                    try
                    {
                        using (var refresher = new XunleiLoginService(xunleiDeviceId))
                        {
                            XunleiLoginResult renewed = isWeb
                                ? await refresher.RefreshWebAsync(rt, _settings.XunleiWebDeviceId).ConfigureAwait(true)
                                : await refresher.RefreshAsync(rt).ConfigureAwait(true);

                            if (renewed != null && renewed.Ok
                                && !string.IsNullOrEmpty(renewed.AccessToken))
                            {
                                xunleiToken = renewed.AccessToken;
                                if (!string.IsNullOrEmpty(refresher.DeviceId))
                                    _settings.XunleiDeviceId = refresher.DeviceId;
                                if (!string.IsNullOrEmpty(renewed.RefreshToken))
                                {
                                    if (isWeb) _settings.XunleiWebRefreshToken = renewed.RefreshToken;
                                    else _settings.XunleiRefreshToken = renewed.RefreshToken;
                                }
                                Log("迅雷令牌续期成功（已用刷新令牌换新）。");
                            }
                            else
                            {
                                Log("迅雷令牌续期失败：" + (refresher.LastError ?? "需要重新登录。"));
                            }
                        }
                    }
                    catch (Exception rex)
                    {
                        Log("迅雷令牌续期异常：" + rex.Message);
                    }
                }

                bool valid;
                string nick;
                bool xunleiCaptchaDeferred = false;
                if (prevalidated != null && prevalidated.Prevalidated && prevalidated.Provider != null)
                {
                    // 2026-12-30：登录窗已经用同一个 provider 做过真实校验；直接接管实例，
                    // 不再重复 ValidateAsync（阿里/迅雷/PikPak 一次校验 2 秒左右，重复一次就是 4 秒）。
                    if (kind == PanKind.Xunlei)
                    {
                        // 迅雷登录窗里的临时客户端没有挂验证码刷新器/两套 refresh_token；
                        // 用已校验通过的令牌重建一个完整客户端，避免后续 401 续期失效。
                        try { prevalidated.Provider.Dispose(); } catch { /* 临时校验实例释放失败不影响下面重建完整客户端。 */ }
                        prevalidated.Provider = null;
                        var xunleiRebuilt = new XunleiClient(xunleiToken, xunleiCaptcha, null, xunleiDeviceId,
                            null, _settings.XunleiRefreshToken, _settings.XunleiWebRefreshToken,
                            EnsureXunleiAppDeviceId());
                        xunleiRebuilt.SetAccountProfile(prevalidated.Nick, prevalidated.AvatarUrl);
                        provider = AttachXunleiCaptcha(xunleiRebuilt);
                    }
                    else
                    {
                        provider = prevalidated.Provider;
                    }
                    prevalidated.Adopted = true;
                    valid = true;
                    nick = prevalidated.Nick ?? "";
                    LogDetail("[耗时] provider.校验 0ms（复用登录窗校验）");
                    swLogin.Restart();
                }
                else
                {
                    if (kind == PanKind.Aliyun)
                    {
                        provider = !string.IsNullOrEmpty(aliyunAt)
                            ? new AliyunClient(null, null, null, aliyunAt,
                                _settings.AliyunDeviceId, _settings.AliyunDevicePrivateKey)
                            : new AliyunClient(aliyunRt, null, null, null,
                                _settings.AliyunDeviceId, _settings.AliyunDevicePrivateKey);
                    }
                    else if (kind == PanKind.Xunlei)
                    {
                        var xunleiClient = new XunleiClient(xunleiToken, xunleiCaptcha, null, xunleiDeviceId,
                            null, _settings.XunleiRefreshToken, _settings.XunleiWebRefreshToken,
                            EnsureXunleiAppDeviceId());
                        xunleiClient.DeferCaptcha = startupFast;
                        provider = AttachXunleiCaptcha(xunleiClient);
                    }
                    else
                    {
                        // 新四家：注册表统一建客户端；本次传入的凭证优先于配置旧值
                        // （账号列表「切换」直接交档案凭证，配置里可能还是别号的）。
                        var cred = BuildCredential(kind);
                        if (!string.IsNullOrEmpty(credential))
                        {
                            switch (kind)
                            {
                                case PanKind.C139: cred.C139Cookie = credential; break;
                                case PanKind.Pan115: cred.Pan115Cookie = credential; break;
                                case PanKind.Tianyi: cred.TianyiCookie = credential; break;
                                case PanKind.PikPak: cred.PikPakRefreshToken = credential; break;
                            }
                        }
                        provider = PanProviderRegistry.Create(kind, cred);
                    }

                    var r = await provider.ValidateAsync().ConfigureAwait(true);
                    valid = r.Item1;
                    nick = r.Item2;
                    var xunleiValidated = provider as XunleiClient;
                    if (xunleiValidated != null)
                    {
                        xunleiCaptchaDeferred = xunleiValidated.CaptchaDeferred;
                        xunleiValidated.DeferCaptcha = false;
                    }
                    // 2026-12-06打点：校验。
                    LogDetail("[耗时] provider.校验 " + swLogin.ElapsedMilliseconds + "ms");
                    swLogin.Restart();
                }

                // 迅雷pan_token 2h；有refresh_token则静默换新；两套OAuth：账号登录（client_secret）→网页（JSON+桌面UA）。
                if (!valid && kind == PanKind.Xunlei
                    && (!string.IsNullOrEmpty(_settings.XunleiRefreshToken)
                        || !string.IsNullOrEmpty(_settings.XunleiWebRefreshToken))
                    && _settings.XunleiRefreshFailStreak < 2)
                {
                    Log("迅雷令牌已过期，正在用刷新令牌自动续期…");
                    try
                    {
                        using (var refresher = new XunleiLoginService(_settings.XunleiDeviceId))
                        {
                            XunleiLoginResult renewed = null;

                            if (!string.IsNullOrEmpty(_settings.XunleiRefreshToken))
                            {
                                renewed = await refresher.RefreshAsync(_settings.XunleiRefreshToken)
                                    .ConfigureAwait(true);
                                if (renewed != null && renewed.Ok)
                                {
                                    if (!string.IsNullOrEmpty(refresher.DeviceId))
                                        _settings.XunleiDeviceId = refresher.DeviceId;
                                    if (!string.IsNullOrEmpty(renewed.RefreshToken))
                                        _settings.XunleiRefreshToken = renewed.RefreshToken;
                                }
                                else
                                {
                                    Log("账号登录刷新令牌续期失败：" + refresher.LastError);
                                    renewed = null;
                                }
                            }

                            if (renewed == null && !string.IsNullOrEmpty(_settings.XunleiWebRefreshToken))
                            {
                                renewed = await refresher.RefreshWebAsync(
                                    _settings.XunleiWebRefreshToken, _settings.XunleiWebDeviceId)
                                    .ConfigureAwait(true);
                                if (renewed != null && renewed.Ok)
                                {
                                    if (!string.IsNullOrEmpty(renewed.RefreshToken))
                                        _settings.XunleiWebRefreshToken = renewed.RefreshToken;
                                }
                                else
                                {
                                    Log("网页登录刷新令牌续期失败：" + refresher.LastError);
                                    renewed = null;
                                }
                            }

                            if (renewed != null && renewed.Ok)
                            {
                                // T35：续期成功⇒归零。
                                if (_settings.XunleiRefreshFailStreak != 0)
                                {
                                    _settings.XunleiRefreshFailStreak = 0;
                                    try { SettingsStore.Save(_settings); } catch { /* 不能静默：连续被拒计数归零后落盘失败，重启仍是旧计数，会让「已停止自动续期」继续生效；SettingsStore.Save 静默吞异常，应记 Detail。 */ }
                                }
                                credential = renewed.AccessToken;
                                if (_loginPage.XunleiTokenBox != null)
                                    _loginPage.XunleiTokenBox.Text = renewed.AccessToken;
                                _settings.XunleiPanToken = renewed.AccessToken;

                                try { provider.Dispose(); } catch { /* 换新令牌前先释放旧 provider；Dispose 失败不影响下面 new XunleiClient 接管，旧实例已不再被引用。 */ }
                                var renewedClient = new XunleiClient(renewed.AccessToken, _settings.XunleiCaptchaToken,
                                    null, xunleiDeviceId, null, null, null,
                                    _settings.XunleiDeviceId);
                                renewedClient.DeferCaptcha = startupFast;
                                provider = AttachXunleiCaptcha(renewedClient);
                                var again = await provider.ValidateAsync().ConfigureAwait(true);
                                valid = again.Item1;
                                nick = again.Item2;
                                xunleiCaptchaDeferred = renewedClient.CaptchaDeferred;
                                renewedClient.DeferCaptcha = false;
                                Log(valid ? "迅雷令牌续期成功。" : "迅雷令牌续期后仍无效：" + provider.LastError);
                            }
                            else
                            {
                                // T35：仅400/invalid_grant算吊销；抖动/超时不计数。
                                string lastErr = refresher.LastError ?? "";
                                bool revoked = lastErr.IndexOf("HTTP 400", StringComparison.OrdinalIgnoreCase) >= 0
                                    || lastErr.IndexOf("invalid_grant", StringComparison.OrdinalIgnoreCase) >= 0;
                                if (revoked)
                                {
                                    _settings.XunleiRefreshFailStreak++;
                                    try { SettingsStore.Save(_settings); } catch { /* 不能静默：被服务端拒绝的次数靠这次落盘跨重启；Save 静默失败会让重启后计数归零、自动续期再多试一次，应记 Detail。 */ }
                                }

                                if (_settings.XunleiRefreshFailStreak >= 2)
                                {
                                    Log("迅雷刷新令牌已连续 " + _settings.XunleiRefreshFailStreak
                                        + " 次被服务端拒绝（" + lastErr + "），已停止自动续期。"
                                        + "请到设置页重新登录迅雷（扫码），登录成功后会自动恢复。");
                                }
                                else
                                {
                                    Log("迅雷令牌续期失败：需要重新登录。");
                                }
                            }

                            // 🚨刷新令牌单次有效、用即轮换：成败皆可能发新值；旧版仅登录成功才Save，失败return⇒新值丢失、旧值作废⇒下次登录失效；立即落盘。
                            try { SettingsStore.Save(_settings); } catch { }
                        }
                    }
                    catch (Exception rex)
                    {
                        Log("迅雷令牌续期异常：" + rex.Message);
                    }
                }

                // T35：登录有效（扫码/续期）⇒被拒计数归零。
                if (valid && kind == PanKind.Xunlei && _settings.XunleiRefreshFailStreak != 0)
                {
                    _settings.XunleiRefreshFailStreak = 0;
                    try { SettingsStore.Save(_settings); } catch { /* 不能静默：登录态已有效、连续被拒计数清零，落盘失败会让重启后仍按「已停止自动续期」处理，应记 Detail。 */ }
                }

                if (valid && AccountStore.IsNickFromOtherPan(kind, nick))
                    nick = PanUrlParser.DisplayNameOf(kind);

                if (!valid)
                {
                    // 失败原因用provider记录（过期/拒绝/网络），缺则统一结论。
                    var state = (provider as IPanLoginStateSource)?.LoginState
                        ?? PanLoginState.Unknown(provider.LastError);
                    string reason = string.IsNullOrEmpty(provider.LastError)
                        ? state.Reason : provider.LastError;
                    string panName = PanUrlParser.DisplayNameOf(kind);

                    try { provider.Dispose(); } catch { /* 校验失败的 provider 不接管 _panAccount.OwnProvider，这里释放；Dispose 失败不影响后面 UpdateAccountCard 与日志揭示的失败结论。 */ }

                    if (state.NeedsRelogin)
                    {
                        string hint = string.IsNullOrEmpty(reason)
                            ? panName + " 登录态无效，请重新登录"
                            : panName + " 登录态无效：" + reason;

                        UpdateAccountCard(null, 0, 0);
                        LogDetail(hint);
                        Log(panName + " 登录校验失败" + (string.IsNullOrEmpty(reason) ? "" : "：" + reason));

                        if (notifyFailure)
                        {
                            AppDialog.Show(this,
                                hint + "\n\n请重新点「" + LoginEntryName + "」；"
                                + "手动粘贴的话注意要把整条凭证复制完整。",
                                panName + " 登录失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                        }
                    }
                    else
                    {
                        // 🚨T66：超时/5xx/风控/验证码≠失效；凭证留。
                        RefreshPanCards();
                        string hint = panName + " 暂时无法确认登录态：" + reason
                            + "（未判为失效，稍后重试即可）";
                        LogDetail(hint);
                        Log(panName + " 登录校验未完成：" + reason);

                        if (notifyFailure)
                        {
                            AppDialog.Show(this, hint,
                                panName + " 校验未完成", MessageBoxButton.OK, MessageBoxImage.Information);
                        }
                    }
                    return false;
                }

                // 请求层 401 自动续期会更新 provider 内的 pan_token；写配置/档案前取最新值，避免把旧令牌写回去。
                if (kind == PanKind.Xunlei)
                {
                    var xunleiCurrent = provider as XunleiClient;
                    if (xunleiCurrent != null && !string.IsNullOrEmpty(xunleiCurrent.PanToken))
                        xunleiToken = xunleiCurrent.PanToken;
                }

                // 换账号：旧夸克客户端/provider入缓存；同kind被替换者销毁。
                ParkCurrentPan(kind);

                _panAccount.Client = null;                  // 阿里/迅雷不用 QuarkClient
                _panAccount.OwnProvider = provider;
                _panAccount.ActiveKind = kind;
                _panAccount.ProviderCache[kind] = provider;

                InvalidateAccountCaches();

                // 登录成功写本家凭证字段；混存则别家凭证登本家必败。
                switch (kind)
                {
                    case PanKind.Aliyun:
                        // 阿里：refresh_token优先，否则access_token。
                        _settings.AliyunRefreshToken = aliyunRt;
                        _settings.AliyunAccessToken = aliyunAt;
                        // 设备身份须落盘，否则每次启动如新设备登录、触发风控。
                        var aliClient = provider as AliyunClient;
                        if (aliClient != null)
                        {
                            if (!string.IsNullOrEmpty(aliClient.DeviceId))
                                _settings.AliyunDeviceId = aliClient.DeviceId;
                            if (!string.IsNullOrEmpty(aliClient.DevicePrivateKey))
                                _settings.AliyunDevicePrivateKey = aliClient.DevicePrivateKey;
                        }
                        break;
                    case PanKind.Xunlei:
                        _settings.XunleiPanToken = xunleiToken;
                        break;
                    case PanKind.C139:
                        _settings.C139Cookie = credential;
                        break;
                    case PanKind.Pan115:
                        _settings.Pan115Cookie = credential;
                        break;
                    case PanKind.Tianyi:
                        _settings.TianyiCookie = credential;
                        break;
                    case PanKind.PikPak:
                        // PikPak 统一存 pprt: 前缀串（网页登录是 ppw: 打包串，保留原样）；设备指纹随登录落盘。
                        // 2026-12-26：校验会轮换 refresh_token——优先保存 provider 手里的最新令牌，旧令牌已作废。
                        var ppClient = provider as PikPakClient;
                        string ppCred = ppClient != null && !string.IsNullOrEmpty(ppClient.CurrentRefreshToken)
                            ? ppClient.CurrentRefreshToken
                            : (credential ?? "");
                        _settings.PikPakRefreshToken =
                            ppCred.StartsWith("pprt:", StringComparison.Ordinal)
                            || ppCred.StartsWith("ppw:", StringComparison.Ordinal)
                                ? ppCred
                                : "pprt:" + ppCred;
                        if (ppClient != null && !string.IsNullOrEmpty(ppClient.DeviceId))
                            _settings.PikPakDeviceId = ppClient.DeviceId;
                        // 2026-12-26：校验会轮换 refresh_token——账号库必须存轮换后的最新令牌，
                        // 否则重启/切号读账号库旧令牌必报 invalid_grant（用户反馈「开了全局也无法登录」）。
                        credentialForArchive = _settings.PikPakRefreshToken;
                        LogDetail("[PikPak] 登录保存：旧rt=" + PikPakClient.Fingerprint(credential ?? "")
                            + " 新rt=" + PikPakClient.Fingerprint(_settings.PikPakRefreshToken)
                            + " dev=" + (_settings.PikPakDeviceId ?? ""));
                        break;
                }
                _settings.ActivePanKind = (int)kind;
                // 登录成功顺记「最后浏览」。
                _settings.LastBrowsePanKind = (int)kind;
                _settings.Who = string.IsNullOrEmpty(nick) ? PanUrlParser.DisplayNameOf(kind) : nick;
                // 记昵称：切回不再ValidateAsync。
                _panAccount.PanNick[kind] = _settings.Who;
                // 2026-12-22：刚登录成功就是实测可用，记下来让启动校验跳过重复请求。
                _panAccount.PanLive[kind] = true;
                _panAccount.PanNeedRenew.Remove(kind);
                landed = true;
                // 头像：阿里/v2/user/get、迅雷/drive/v1/about；空串回退首字。
                _settings.AvatarUrl = provider.AvatarUrl ?? "";

                // 2026-12-30：迅雷账号库存打包记录（access + 网页 refresh + sub/dev/cap），
                // 避免账号库只剩 2 小时 access_token；BuildCredential 会拆开还原。
                // 须在算 accountId/acctKey 之前打包，否则账号库记录里拿不到 sub/设备号。
                if (kind == PanKind.Xunlei)
                    credentialForArchive = XunleiArchiveSecret(xunleiToken, xunleiDeviceId);

                // 🚨🚨2026-11-03：迅雷AccountName恒空⇒acctKey回退「迅雷用户」重复4份（-8715cdad/-9e173f7f/-03064786）⇒须以设备号参与Key。
                // 🚨2026-11-22：身份优先账号id——阿里user_id（provider.AccountId）、迅雷xlrec的sub；设备号属登录方式级，仅兜底。
                string accountId = provider.AccountId;
                if (string.IsNullOrEmpty(accountId))
                    accountId = AccountStore.AccountIdOf(credentialForArchive ?? "");
                // 落盘供ComputeAccountTag判同一账号；空值勿覆盖。
                if (!string.IsNullOrEmpty(accountId))
                {
                    if (kind == PanKind.Aliyun && _settings.AliyunUserId != accountId)
                        _settings.AliyunUserId = accountId;
                    else if (kind == PanKind.Xunlei && _settings.XunleiWebSub != accountId)
                        _settings.XunleiWebSub = accountId;
                    // 2026-12-22：登录新账号时用的新 profile 登记到账号映射（续期按账号打开自己的 profile）。
                    if (kind == PanKind.Aliyun && !string.IsNullOrEmpty(profileKey))
                        WebView2Runtime.RegisterAccountProfile("aliyun", accountId, profileKey);
                }
                _panAccount.PanAvatar[kind] = provider.AvatarUrl ?? "";
                _panAccount.PanAccountKey[kind] = accountId ?? "";
                string acctKey = provider.AccountName;
                if (string.IsNullOrEmpty(acctKey))
                {
                    if (!string.IsNullOrEmpty(accountId))
                    {
                        acctKey = _settings.Who + "-"
                            + accountId.Substring(0, Math.Min(8, accountId.Length));
                    }
                    else
                    {
                        string dev = AccountStore.ExtractDeviceIdForDisplay(credentialForArchive ?? "");
                        acctKey = string.IsNullOrEmpty(dev)
                            ? _settings.Who
                            : _settings.Who + "-" + dev.Substring(0, Math.Min(8, dev.Length));
                    }
                }

                // 🚨2026-11-22：CurrentAccountKey须等于档案key；旧写_settings.Who⇒列表高亮（Account.cs:752）与续期写档错位。
                if (string.IsNullOrEmpty(acctKey))
                    acctKey = _settings.Who;
                // 2026-12-13：昵称可空（迅雷AccountName恒空）⇒acctKey空跳过建档；兜底唯一标识，指纹查重收敛。
                if (string.IsNullOrEmpty(acctKey))
                {
                    acctKey = "acct-" + (int)kind + "-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                    LogDetail("账号标识为空，已用兜底标识建档: " + acctKey);
                }
                _settings.CurrentAccountKey = acctKey;
                SettingsStore.Save(_settings);
                LogDetail("[耗时] provider.写配置 " + swLogin.ElapsedMilliseconds + "ms");
                swLogin.Restart();

                if (!string.IsNullOrEmpty(acctKey))
                {
                    AccountStore.Save(acctKey, _settings.Who, credentialForArchive ?? "", (int)kind, accountId);
                    // 头像：/v2/user/get、/drive/v1/about。
                    AccountStore.UpdateAvatar((int)kind, acctKey, provider.AvatarUrl ?? "");
                    // 本次账号=本家主账号。
                    AccountStore.SetPrimary((int)kind, acctKey);
                }
                // 校验或已换refresh_token。
                PersistProviderToken();

                // 传kind：登录即kind家，勿用ActiveKind。
                UpdateAccountCard(_settings.Who, 0, 0, kind);
                LogDetail("[耗时] provider.刷账号卡(含四卡/状态行) " + swLogin.ElapsedMilliseconds + "ms");
                swLogin.Restart();
                Log("登录成功: " + _settings.Who + "（" + ActivePanDisplayName + "）");
                if (kind == PanKind.Aliyun && !string.IsNullOrEmpty(aliyunAt))
                    Log("提示：本次只拿到阿里的短期令牌（无 refresh_token），约两小时后失效，届时需重新登录。");
                // 设备会话失败则「我的网盘」无目录，须当场说明。
                var aliForNote = provider as AliyunClient;
                if (aliForNote != null && !string.IsNullOrEmpty(aliForNote.DeviceSessionNote))
                {
                    Log("阿里云盘设备会话未建立：" + aliForNote.DeviceSessionNote);
                    LogDetail("已登录（设备会话未建立，网盘列表可能打不开）");
                    // 2026-12-05：阿里登录设备达上限，改灵动岛提示去清。
                    bool deviceLimit = aliForNote.DeviceSessionNote.IndexOf("登录设备", StringComparison.Ordinal) >= 0
                        || aliForNote.DeviceSessionNote.IndexOf("result", StringComparison.OrdinalIgnoreCase) >= 0;
                    ShowIslandNotice(deviceLimit
                        ? "阿里登录设备已到上限，请清理后再登录使用"
                        : "阿里设备会话未建立，网盘列表可能打不开");
                }

                bool deferXunleiBrowse = startupFast && kind == PanKind.Xunlei && xunleiCaptchaDeferred;
                if (!ShareMode && !deferBrowse)
                {
                    ResetNav();
                    if (deferXunleiBrowse)
                        _ = LoadStartupXunleiBrowseAsync();
                    else
                        await LoadDirAsync("0");
                }

                if (!deferBrowse && !deferXunleiBrowse)
                    await RefreshCapacityAsync();
                LogDetail("[耗时] provider.容量+目录 " + swLogin.ElapsedMilliseconds + "ms"
                    + (deferXunleiBrowse ? "（迅雷验证码延后，后台加载）" : ""));
            }
            catch (Exception ex)
            {
                if (provider != null && !ReferenceEquals(provider, _panAccount.OwnProvider))
                {
                    try { provider.Dispose(); } catch { /* 登录整体失败时释放临时 provider（_panAccount.OwnProvider 另有归属），Dispose 失败不影响下面的 Log 与错误弹窗。 */ }
                }
                Log("登录出错: " + ex.Message);
                if (notifyFailure)
                {
                    AppDialog.Show(this,
                        PanUrlParser.DisplayNameOf(kind) + " 登录失败："
                        + ErrorText.Describe(ex) + "。",
                        "登录失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            return landed;
        }

        /// <summary>登录已失效的统一提示（心跳发现 / 手动刷新发现 都走这里）。</summary>
        private void ShowLoginExpired(string reason)
        {
            _panAccount.LoginExpired = true;
            try
            {
                // 侧栏账号卡已删，此处只刷「当前状态」为未登录；「已过期」归BuildPanStateRow。
                SyncLoginPageState(null, 0, 0);
            }
            catch
            {
                // LoginExpired已true；此处刷未登录；失败由SyncLoginPageState再读。
            }

            Log("登录已过期：" + (reason ?? "") + " 请到「登录」页重新扫码。");
            try
            {
                _tray?.ShowBalloon("登录已过期",
                    ActivePanDisplayName + " 登录状态已失效，请打开主窗口到「登录」页重新登录。");
            }
            catch
            {
                // 托盘气泡仅补充；失败有日志，主窗下次仍显过期。
            }
        }
    }
}
