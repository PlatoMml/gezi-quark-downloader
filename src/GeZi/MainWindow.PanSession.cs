// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// MainWindow partial（拆分自 MainWindow.PanState.cs）：网盘会话校验、容量刷新、清理续费与空状态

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
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;
using ShapePath = System.Windows.Shapes.Path;   // 避免与 System.IO.Path 撞名

namespace GeZi
{
    public partial class MainWindow : Window
{
        /// <summary>「当前状态」里那家网盘的「续期」按钮。</summary>
        /// <summary>「当前状态」行左侧的清理图标：确认后清掉这家网盘里由本程序转存的中转文件。</summary>
        private async void OnPanCleanupClick(object sender, RoutedEventArgs e)
        {
            var fe = sender as FrameworkElement;
            PanKind kind;
            if (fe == null || !Enum.TryParse(fe.Tag as string, true, out kind))
                return;

            string name = PanUrlParser.DisplayNameOf(kind);
            if (HasLiveTaskRows())
            {
                AppDialog.Show(this,
                    "还有任务在下载，先暂停或等它下完再清理。\n\n"
                    + "中转文件正在被下载使用，现在删会让在途分片全部回源失败。",
                    "清理" + name + "中转文件", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var r = AppDialog.Show(this,
                "确定清理「" + name + "」里由鸽子下载产生的中转文件吗？\n\n"
                + "只删本程序为取直链而转存的副本，不会动你自己网盘里的文件。",
                "清理中转文件", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (r != MessageBoxResult.OK)
                return;

            try
            {
                // 2026-12-26（A2）：八家统一按「恢复日志」里登记的转存 id 清理（CleanupStoredAsync），
                // 不再只有迅雷能清；用户主动点的清理无视「自动清理」开关。
                var ids = StoredIdsFor(kind);
                if (ids.Count > 0)
                {
                    await CleanupStoredByKindAsync(kind, ids, ignoreAutoClean: true).ConfigureAwait(true);
                    Log("已清理 " + name + " 的 " + ids.Count + " 个中转文件。");
                }
                if (kind == PanKind.Xunlei)
                {
                    // 迅雷另有固定中转文件夹：日志里没登记的历史副本也一并清掉。
                    var x = ResolveProviderForCleanup(kind) as GeZi.Providers.Xunlei.XunleiClient;
                    if (x != null)
                    {
                        int n = await x.PurgeTempFolderAsync().ConfigureAwait(true);
                        if (n > 0) Log("已清空 " + name + " 中转文件夹里的 " + n + " 个历史副本。");
                    }
                }
                if (ids.Count == 0 && kind != PanKind.Xunlei)
                    Log(name + " 没有需要清理的中转文件。");
            }
            catch (Exception ex)
            {
                Log("清理 " + name + " 中转文件失败：" + ex.Message);
            }
        }

        private void OnPanRenewClick(object sender, RoutedEventArgs e)
        {
            var fe = sender as FrameworkElement;
            PanKind kind;
            if (fe == null || !Enum.TryParse(fe.Tag as string, true, out kind))
                return;

            LogDetail("用户手动点了「续期」：" + PanUrlParser.DisplayNameOf(kind));
            bool started = false;
            if (kind == PanKind.Aliyun)
                started = TryAutoRenewAliyunCredential("用户点了续期", manual: true);
            else if (kind == PanKind.Xunlei)
                started = TryAutoRenewXunleiCredential("用户点了续期", manual: true);
            else if (GeZi.Core.Accounts.CredentialPolicies.IsTokenKind(kind))
            {
                // 其余令牌型（PikPak）：provider 内部会自动 refresh，
                // 没有独立的外部续期入口 —— 重跑一次本家校验即完成续期。
                _ = RenewPikPakAsync(kind);
                started = true;
            }
            else
            {
                // 2026-12-26：Cookie 型 5 家（夸克/UC/移动/115网盘/天翼）没有续期机制，不再显示续期按钮；
                // 这里直接返回，避免误触发清会话重登（会触发风控/设备验证，反而登录不上）。
                return;
            }

            // 即反馈：续期开内嵌登录，几十秒无变化会茫然。
            if (started)
                try { ShowIslandNotice(PanUrlParser.DisplayNameOf(kind) + "续期中…"); } catch { /* 灵动岛提示失败不影响续期流程。 */ }
        }

        /// <summary>PikPak 手动续期：重跑一次本家校验，并按结果给灵动岛 + 软弹窗提示。</summary>
        private async Task RenewPikPakAsync(PanKind kind)
        {
            if (_panAccount.PanLiveValidating)
            {
                try { ShowIslandNotice("正在校验登录状态…"); } catch { /* 灵动岛提示失败不影响续期流程。 */ }
                return;
            }
            await ValidatePanSessionsAsync(kind).ConfigureAwait(true);
            bool live;
            bool ok = _panAccount.PanLive.TryGetValue(kind, out live) && live;
            ShowRenewResultNotice(ok, PanUrlParser.DisplayNameOf(kind),
                ok ? "" : "请点「登录账号」重新登录。");
        }

        /// <summary>把资源画刷换成同色的半透明版本（状态胶囊底色用），主题切换后自动跟随。</summary>
        private static SolidColorBrush WithAlpha(Brush src, byte alpha)
        {
            var scb = src as SolidColorBrush;
            Color c = scb != null ? scb.Color : Color.FromRgb(0x88, 0x88, 0x88);
            return new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        }

        /// <summary>这家网盘在本机有没有可用的凭证（与 RefreshPanCards 的判据保持一致）。</summary>
        /// <summary>取出某家网盘**当前保存在配置里的凭证**（夸克/UC/移动/115网盘/天翼是 Cookie 串， 阿里是 refresh_token，迅雷是 pan_token，PikPak 是 refresh_token）。</summary>
        private string PanCredentialFor(PanKind kind)
        {
            // 账号库优先：主账号凭证即实际在用，免两套不一致。
            string fromRepo = AccountMirror.PrimarySecret(kind);
            if (!string.IsNullOrEmpty(fromRepo))
                return fromRepo;

            switch (kind)
            {
                case PanKind.Uc:
                    return _settings.UcCookie ?? "";
                case PanKind.Aliyun:
                    // 阿里存 refresh_token，access_token 兜底。
                    return !string.IsNullOrWhiteSpace(_settings.AliyunRefreshToken)
                        ? _settings.AliyunRefreshToken
                        : (_settings.AliyunAccessToken ?? "");
                case PanKind.Xunlei:
                    return _settings.XunleiPanToken ?? "";
                case PanKind.C139:
                    return _settings.C139Cookie ?? "";
                case PanKind.Pan115:
                    return _settings.Pan115Cookie ?? "";
                case PanKind.Tianyi:
                    return _settings.TianyiCookie ?? "";
                case PanKind.PikPak:
                    return _settings.PikPakRefreshToken ?? "";
                default:
                    // 2026-12-26：只认本家客户端（夸克/UC 同用 QuarkClient，激活的是 UC 时不能把 UC Cookie 当夸克用）。
                    return _panAccount.Client != null
                        && _panAccount.Client.Kind == kind
                        && !string.IsNullOrEmpty(_panAccount.Client.CookieStr)
                        ? _panAccount.Client.CookieStr
                        : (_settings.Cookie ?? "");
            }
        }

        /// <summary>为新四家（移动/115网盘/天翼/PikPak）建 provider：凭证取 PanCredentialFor （账号库主账号优先，其次 Settings 新字段），PikPak 另带设备指纹。</summary>
        private IPanProvider CreateExtendedPanProvider(PanKind kind)
        {
            string secret = PanCredentialFor(kind) ?? "";
            var cred = new PanCredential();
            switch (kind)
            {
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
                    cred.PikPakDeviceId = _settings.PikPakDeviceId ?? "";
                    break;
                default:
                    return null;
            }
            return PanProviderRegistry.Create(kind, cred);
        }

        /// <summary>给引擎的「最新 Cookie」回调（见 ）。</summary>
        private string LiveCookieFor(PanKind kind, string accountKey)
        {
            try
            {
                if (!string.IsNullOrEmpty(accountKey))
                {
                    string now = ComputeAccountTag((int)kind);
                    // 🚨🚨2026-12-04（T63）：仅同类身份判死（红线14）。
                    if (!string.IsNullOrEmpty(now)
                        && !string.Equals(now, accountKey, StringComparison.Ordinal)
                        && GeZi.Core.Support.AccountIdentity.Comparable(now, accountKey))
                    {
                        // 🚨账号切走≠无凭证（T67）。
                        string saved = TryCookieFromAccountStore(kind, accountKey);
                        if (!string.IsNullOrEmpty(saved))
                            return saved;
                        return null;
                    }
                }

                if (LinkRoutePolicy.ChannelOf(kind) == LinkChannel.QuarkLike)
                {
                    // 优先本家活会话（分享=ShareClient，自有=_panAccount.Client）。
                    var c = ClientForKind(kind);
                    if (c != null && !string.IsNullOrEmpty(c.CookieStr))
                        return c.CookieStr;

                    // 2026-12-26：账号库优先（凭证只在账号库时旧版返回 null，引擎拿不到 Cookie）。
                    string fallback = PanCredentialFor(kind);
                    return string.IsNullOrEmpty(fallback) ? null : fallback;
                }

                // 阿里/迅雷走 token，勿给 Cookie。
                return null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>按账号指纹（ 产出的 raw:/pus:/aid: 串） 从账号档案里取该账号自己的 Cookie；找不到返回 null。</summary>
        private string TryCookieFromAccountStore(PanKind kind, string accountTag)
        {
            if (string.IsNullOrEmpty(accountTag)) return null;
            try
            {
                foreach (var p in AccountStore.LoadAll(kind))
                {
                    if (p == null || string.IsNullOrEmpty(p.Cookie)) continue;
                    if (string.Equals(AccountStore.StableCookieFingerprint(p.Cookie), accountTag,
                            StringComparison.Ordinal))
                        return p.Cookie;
                }
            }
            catch (Exception ex)
            {
                LogDetail("按账号档案取 Cookie 失败(" + kind + "): " + ex.Message);
            }
            return null;
        }

        private bool HasPanCredential(PanKind kind)
        {
            // 2026-12-26：账号库优先（与 PanCredentialFor 一致）——凭证只在账号库、配置字段为空时，
            // 旧版这里返回 false 导致启动校验跳过、账号卡显示「凭证已保存」而不是「已登录」。
            try
            {
                if (!string.IsNullOrEmpty(AccountMirror.PrimarySecret(kind)))
                    return true;
            }
            catch
            {
                // 账号库不可用时回落配置字段。
            }
            switch (kind)
            {
                case PanKind.Uc:
                    return !string.IsNullOrWhiteSpace(_settings.UcCookie);
                case PanKind.Aliyun:
                    return !string.IsNullOrWhiteSpace(_settings.AliyunRefreshToken)
                        || !string.IsNullOrWhiteSpace(_settings.AliyunAccessToken);
                case PanKind.Xunlei:
                    // 迅雷三凭证（xlrec/网页 refresh/OAuth refresh）此处皆认，免判无凭证。
                    return !string.IsNullOrWhiteSpace(_settings.XunleiPanToken)
                        || !string.IsNullOrWhiteSpace(_settings.XunleiWebRefreshToken)
                        || !string.IsNullOrWhiteSpace(_settings.XunleiRefreshToken);
                case PanKind.C139:
                    return !string.IsNullOrWhiteSpace(_settings.C139Cookie);
                case PanKind.Pan115:
                    return !string.IsNullOrWhiteSpace(_settings.Pan115Cookie);
                case PanKind.Tianyi:
                    return !string.IsNullOrWhiteSpace(_settings.TianyiCookie);
                case PanKind.PikPak:
                    return !string.IsNullOrWhiteSpace(_settings.PikPakRefreshToken);
                default:
                    return !string.IsNullOrWhiteSpace(_settings.Cookie);
            }
        }

        /// <summary>这家网盘是否已实测可用（当前账号天然算可用）。</summary>
        private bool PanIsLive(PanKind kind)
        {
            if (IsLoggedInAny && _panAccount.ActiveKind == kind)
                return true;
            bool ok;
            return _panAccount.PanLive.TryGetValue(kind, out ok) && ok;
        }

        /// <summary>这家网盘**是不是登录着**（登录页四卡的「已登录」绿字用它）。</summary>
        private bool PanSignedIn(PanKind kind)
        {
            if (PanIsLive(kind)) return true;
            if (LinkRoutePolicy.ChannelOf(kind) == LinkChannel.QuarkLike)
            {
                QuarkClient c;
                return _panAccount.QuarkCache.TryGetValue(kind, out c) && c != null;
            }
            IPanProvider pr;
            return _panAccount.ProviderCache.TryGetValue(kind, out pr) && pr != null;
        }

        /// <summary>这家网盘「能不能用」的**唯一判据**（登录页四卡、网盘切换页签都调它）。</summary>
        private bool PanUsable(PanKind kind)
        {
            return HasPanCredential(kind) || PanIsLive(kind);
        }

        /// <summary>实测通过时拿到的昵称；没有就返回空串。</summary>
        private string PanLiveNick(PanKind kind)
        {
            string n;
            if (_panAccount.PanNick.TryGetValue(kind, out n) && !string.IsNullOrEmpty(n))
            {
                // 2026-12-30：不再用磁盘档案覆盖内存昵称。磁盘档案可能被串号污染
                // （夸克档案写成阿里昵称/头像），而 PanNick 来自本家登录/校验结果；
                // 档案只在内存为空时由 PanAccountName 回退，且会跳过明显串家的头像。
                string av;
                if (_panAccount.PanAvatar.TryGetValue(kind, out av)
                    && AccountStore.IsAvatarFromOtherPan(kind, av))
                    return "";
                if (AccountStore.IsNickFromOtherPan(kind, n))
                    return "";
                bool generic = string.Equals(n, FallbackNick, StringComparison.Ordinal)
                    || string.Equals(n, "UC网盘用户", StringComparison.Ordinal);
                if (!generic)
                    return n;
                // 接口没给昵称时，才允许回退到干净的磁盘档案；串家档案不采用。
                try
                {
                    var primary = AccountStore.GetPrimary((int)kind);
                    if (primary != null
                        && !AccountStore.IsAvatarFromOtherPan(kind, primary.AvatarUrl)
                        && !AccountStore.IsNickFromOtherPan(kind, primary.Nick)
                        && !string.IsNullOrEmpty(primary.DisplayName))
                        return primary.DisplayName;
                }
                catch
                {
                    // 档案读不到就保留通用昵称。
                }
                return n;
            }
            return "";
        }

        /// <summary>这家网盘已用字节数；未知返回 -1。</summary>
        private long PanUsedOf(PanKind kind)
        {
            long v;
            return _panAccount.PanUsed.TryGetValue(kind, out v) ? v : -1L;
        }

        /// <summary>这家网盘总字节数；未知返回 -1。</summary>
        private long PanTotalOf(PanKind kind)
        {
            long v;
            return _panAccount.PanTotal.TryGetValue(kind, out v) ? v : -1L;
        }

        /// <summary>顺手把这一家网盘的容量查回来，填进 _panAccount.PanUsed / _panAccount.PanTotal。</summary>
        private readonly Dictionary<PanKind, DateTime> _panCapacityAt = new Dictionary<PanKind, DateTime>();

        private async Task FillPanCapacityAsync(PanKind kind)
        {
            try
            {
                // 2026-12-22：5 分钟内查过就复用——登录/启动校验/容量刷新会重复调它，避免重复请求抢网络。
                DateTime lastAt;
                long cachedTotal;
                if (_panCapacityAt.TryGetValue(kind, out lastAt)
                    && (DateTime.UtcNow - lastAt) < TimeSpan.FromMinutes(5)
                    && _panAccount.PanTotal.TryGetValue(kind, out cachedTotal) && cachedTotal > 0)
                    return;
                long used;
                long total;

                if (LinkRoutePolicy.ChannelOf(kind) == LinkChannel.QuarkLike)
                {
                    QuarkClient c;
                    if (!_panAccount.QuarkCache.TryGetValue(kind, out c) || c == null)
                    {
                        // 🚨2026-11-14：ActivateCachedPanAsync
                        c = (IsLoggedInAny && _panAccount.ActiveKind == kind) ? _panAccount.Client : null;
                        if (c == null)
                            return;
                    }
                    var cap = await c.GetCapacityAsync().ConfigureAwait(true);
                    total = cap.total;
                    used = cap.used;
                }
                else
                {
                    IPanProvider p;
                    if (!_panAccount.ProviderCache.TryGetValue(kind, out p) || p == null)
                    {
                        // provider 在 OwnProvider。
                        p = (IsLoggedInAny && _panAccount.ActiveKind == kind) ? _panAccount.OwnProvider : null;
                        if (p == null)
                            return;
                    }
                    var sp = await p.GetSpaceAsync().ConfigureAwait(true);
                    if (sp == null)
                        return;
                    total = sp.Total;
                    used = sp.Used;
                }

                if (total > 0)
                {
                    _panAccount.PanUsed[kind] = used;
                    _panAccount.PanTotal[kind] = total;
                    _panCapacityAt[kind] = DateTime.UtcNow;
                }
                else
                {
                    // 🚨GetSpaceAsync 内部 catch。
                    LogDetail(PanUrlParser.DisplayNameOf(kind)
                        + " 容量查询返回 0（接口没给 limit / 凭证不含容量），这一行暂时不显示容量。");
                }
            }
            catch (OperationCanceledException)
            {
                // 切换/退出取消：非错误。
            }
            catch (Exception ex)
            {
                // 容量失败不影响登录，但须留痕（原空 catch）。
                LogDetail(PanUrlParser.DisplayNameOf(kind) + " 容量查询失败：" + ex.Message);
            }
        }

        /// <summary>启动预热（夸克 / UC）：把刚验证通过的客户端实例直接放进切换缓存。</summary>
        private void PrewarmQuarkClient(PanKind kind, QuarkClient client)
        {
            if (client == null)
                return;
            if (IsLoggedInAny && _panAccount.ActiveKind == kind)
            {
                // 本家已用，此实例仅验证，直接扔。
                try { client.Dispose(); } catch { }
                return;
            }
            QuarkClient old;
            if (_panAccount.QuarkCache.TryGetValue(kind, out old) && old != null && !ReferenceEquals(old, client))
            {
                try { old.Dispose(); } catch { /* 销毁的是被新实例替换掉的旧预热客户端，Dispose 失败只会留下一个已无人引用的对象，字典随后会被新实例覆盖。 */ }
            }
            _panAccount.QuarkCache[kind] = client;
        }

        /// <summary>启动预热（阿里 / 迅雷）：理由与 完全相同。</summary>
        private void PrewarmProvider(PanKind kind, IPanProvider provider)
        {
            if (provider == null)
                return;
            if (IsLoggedInAny && _panAccount.ActiveKind == kind)
            {
                try { provider.Dispose(); } catch { /* 这家已在用，手里这份临时验证实例必须扔掉；Dispose 失败不影响已经在用的 _panAccount.OwnProvider，临时对象交给 GC 兜底。 */ }
                return;
            }
            IPanProvider old;
            if (_panAccount.ProviderCache.TryGetValue(kind, out old) && old != null && !ReferenceEquals(old, provider))
            {
                try { old.Dispose(); } catch { /* 旧的缓存实例马上被新实例覆盖；Dispose 失败只会晚一点释放连接，_panAccount.ProviderCache 里已经不再引用它。 */ }
            }
            _panAccount.ProviderCache[kind] = provider;
        }

        /// <summary>逐家用**它自己保存的凭证**真发一次校验请求，把「能用」记下来。</summary>
        private async void ValidatePanSessionsAsync()
        {
            await ValidatePanSessionsAsync(null).ConfigureAwait(true);
        }

        /// <summary>只验指定的一家（或全部， 为 null 时）。</summary>
        private async Task ValidatePanSessionsAsync(PanKind? onlyKind)
        {
            // ⚠️SyncLoginPageState 或早于 _settings 初始化（实测 NRE）。
            if (_settings == null)
                return;
            if (_panAccount.PanLiveValidating)
            {
                // 2026-12-26：校验进行中又来请求 → 记一笔，本轮结束后补跑（旧版直接丢弃，界面就停在「凭证已保存」）。
                _panAccount.PanLiveRetryPending = true;
                return;
            }
            _panAccount.PanLiveValidating = true;
            _panAccount.PanLiveScheduled = false;
            // 启动预热：状态卡转圈，告知还在验证。
            SetPanStateBusy(true);
            try
            {
                // 2026-12-22：启动自动登录还在跑就先等它完成，避免和自动登录抢网络。
                // 2026-12-26：最多等 15 秒——自动登录网络慢/挂起时旧版会无限等，界面所有网盘停在「凭证已保存」。
                var startup = _panAccount.StartupLoginTask;
                if (startup != null && !startup.IsCompleted)
                {
                    try
                    {
                        await Task.WhenAny(startup, Task.Delay(15000)).ConfigureAwait(true);
                    }
                    catch { /* 自动登录失败不影响后面的逐家校验 */ }
                }

                var kinds = onlyKind.HasValue
                    ? new[] { onlyKind.Value }
                    : new[]
                    {
                        PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                        PanKind.C139, PanKind.Pan115, PanKind.Tianyi, PanKind.PikPak,
                    };
                // 2026-12-22：不再一次性全部并发（家数越多越互相抢网络/触发验证码）。
                // 已实测可用的家跳过；当前激活家、上次浏览家排前面；每批最多 3 家，家数任意都适用。
                var ordered = new List<PanKind>();
                foreach (var kind in kinds)
                {
                    if (!onlyKind.HasValue)
                    {
                        bool liveNow;
                        if (_panAccount.PanLive.TryGetValue(kind, out liveNow) && liveNow)
                            continue;
                        if (IsLoggedInAny && _panAccount.ActiveKind == kind)
                            continue;
                    }
                    ordered.Add(kind);
                }
                bool xunleiLast = false;
                if (!onlyKind.HasValue)
                {
                    // 迅雷验证码可能慢；单独放最后，避免它卡住其他家的批次与状态刷新。
                    if (ordered.Remove(PanKind.Xunlei))
                        xunleiLast = true;
                    PanKind active = _panAccount.ActiveKind;
                    int lastBrowse = _settings.LastBrowsePanKind;
                    ordered.Sort((a, b) =>
                    {
                        int pa = (a == active) ? 0 : ((int)a == lastBrowse ? 1 : 2);
                        int pb = (b == active) ? 0 : ((int)b == lastBrowse ? 1 : 2);
                        return pa.CompareTo(pb);
                    });
                }
                const int batchSize = 3;
                for (int i = 0; i < ordered.Count; i += batchSize)
                {
                    var tasks = new List<Task>();
                    for (int j = i; j < ordered.Count && j < i + batchSize; j++)
                        tasks.Add(ValidateOnePanAsync(ordered[j]));
                    await Task.WhenAll(tasks).ConfigureAwait(true);
                }
                if (xunleiLast)
                {
                    // 其他家先出结果；迅雷慢也不影响它们显示。
                    RefreshPanCards();
                    RefreshPanStateList(force: true);
                    await ValidateOnePanAsync(PanKind.Xunlei).ConfigureAwait(true);
                }
            }
            finally
            {
                _panAccount.PanLiveValidating = false;
                _panAccount.PanLiveDone = true;
                // 验证毕，收起提示。
                SetPanStateBusy(false);
            }
            RefreshPanCards();
            // 八卡验毕=登录态定，此帧须重建，勿被节流。
            RefreshPanStateList(force: true);
            // 2026-12-26：校验期间又来过请求 → 补跑一次（仅当本轮没有指定单家时）。
            if (_panAccount.PanLiveRetryPending && !onlyKind.HasValue)
            {
                _panAccount.PanLiveRetryPending = false;
                _ = Dispatcher.BeginInvoke(new Action(() => { var ignored = ValidatePanSessionsAsync(null); }));
            }
        }

        /// <summary>验证**一家**网盘的登录态（由 并发调用）。</summary>
        private async Task ValidateOnePanAsync(PanKind kind)
        {
                try
                {
                    if (!HasPanCredential(kind))
                        return;
                    bool ok = false;
                    string nick = "";
                    string avatar = "";
                    string accountKey = "";
                    PanLoginState lastState = null;
                    if (LinkRoutePolicy.ChannelOf(kind) == LinkChannel.QuarkLike)
                    {
                        // 2026-12-26：账号库优先（凭证只在账号库、配置字段为空时旧版拿空串校验必败）。
                        string cookie = PanCredentialFor(kind);
                        // 🚨勿using：实例留作预热（PrewarmQuarkClient）。
                        var c = new QuarkClient(cookie ?? "", kind);
                        try
                        {
                            var r = await c.ValidateAsync().ConfigureAwait(true);
                            ok = r.Item1;
                            nick = r.Item2;
                            avatar = c.AvatarUrl ?? "";
                            accountKey = c.AccountSig ?? "";
                            lastState = c.LoginState;
                        }
                        catch
                        {
                            try { c.Dispose(); } catch { /* 校验抛异常时先释放临时建的 QuarkClient 再原样 rethrow；Dispose 自身失败不能掩盖原始校验异常，该实例也没有进缓存。 */ }
                            throw;
                        }
                        if (ok)
                            PrewarmQuarkClient(kind, c);
                        else
                            try { c.Dispose(); } catch { /* 校验未通过的临时实例不会进预热缓存，必须在这里释放；Dispose 失败最多留下一个无引用客户端，不影响其它三家的结果。 */ }
                    }
                    else
                    {
                        // 同上，勿 using。阿里/迅雷走 CreateProviderFor；
                        // 新四家（移动/115网盘/天翼/PikPak）凭证在 Settings 新字段，用注册表直接建。
                        var p = (kind == PanKind.Aliyun || kind == PanKind.Xunlei)
                            ? CreateProviderFor(kind)
                            : CreateExtendedPanProvider(kind);
                        if (p == null || !p.IsLoggedIn)
                        {
                            // ⚠️AliyunClient.IsLoggedIn只判refresh_token。
                            if (p != null)
                                try { p.Dispose(); } catch { /* provider 为 null 或未登录时本来就不会入缓存，先释放再走自动续期；Dispose 失败不影响续期流程。 */ }
                            if (kind == PanKind.Aliyun)
                                TryAutoRenewAliyunCredential("缺少可续期的令牌");
                            // pan_token 空但有 refresh_token：交续期。
                            else if (kind == PanKind.Xunlei)
                                TryAutoRenewXunleiCredential("缺少可用的令牌");
                            return;
                        }
                        try
                        {
                            var r = await p.ValidateAsync().ConfigureAwait(true);
                            ok = r.Item1;
                            nick = r.Item2;
                            avatar = p.AvatarUrl ?? "";
                            accountKey = p.AccountId ?? "";
                            lastState = (p as IPanLoginStateSource)?.LoginState;
                        }
                        catch
                        {
                            try { p.Dispose(); } catch { /* provider 校验抛异常时先释放再 rethrow；Dispose 失败不能盖掉真正的网络或解析异常，该 provider 也没有被缓存。 */ }
                            throw;
                        }
                        if (ok)
                        {
                            PrewarmProvider(kind, p);
                            // 2026-12-26：校验会换 access_token，阿里 refresh_token 可能已轮换——必须写回，否则下次用旧值失效。
                            PersistProviderTokenFrom(p, kind);
                        }
                        else
                            try { p.Dispose(); } catch { /* 校验失败的 provider 不入预热缓存，这里释放；即使 Dispose 抛错，_panAccount.PanLive[kind] 仍会被下面置 false 并记 Detail。 */ }
                    }
                    if (ok)
                    {
                        _panAccount.PanLive[kind] = true;
                        _panAccount.PanNeedRenew.Remove(kind);
                        // 2026-12-31：账号状态持久化——实测通过即恢复 Ok。
                        try { AccountStore.MarkState((int)kind, PrimaryKeyOf(kind), AccountState.Ok); }
                        catch { /* 状态标记失败不影响登录态 */ }
                        // 通过⇒撤「已过期」红字（ShowLoginExpired）。
                        if (kind == _panAccount.ActiveKind)
                            _panAccount.LoginExpired = false;
                        if (AccountStore.IsNickFromOtherPan(kind, nick))
                            nick = "";
                        _panAccount.PanNick[kind] = nick ?? "";
                        _panAccount.PanAvatar[kind] = avatar ?? "";
                        _panAccount.PanAccountKey[kind] = accountKey ?? "";
                        // 2026-12-30：夸克也写回真实昵称/头像——旧版跳过夸克，导致被串号污染的
                        // 「夸克档案写成阿里昵称/头像」永远修不回来；兜底昵称不写，避免覆盖真实昵称。
                        try
                        {
                            if (!string.IsNullOrEmpty(nick)
                                && !string.Equals(nick, FallbackNick, StringComparison.Ordinal)
                                && !string.Equals(nick, "UC网盘用户", StringComparison.Ordinal))
                            {
                                // 2026-12-26：账号库优先（与校验用的凭证一致，配置字段为空时也能写回昵称）。
                                string plain = PanCredentialFor(kind);
                                AccountStore.UpdateNickByCookie((int)kind, plain, nick, avatar);
                            }
                        }
                        catch
                        {
                            // UpdateNickByCookie 已 catch；昵称上一行已写 PanNick，此处冗余。
                        }
                        // 顺手查本家容量，八行皆显。
                        await FillPanCapacityAsync(kind).ConfigureAwait(true);
                    }
                    else
                    {
                        // 🚨验证失败须撤在线标记。
                        _panAccount.PanLive[kind] = false;
                        // 2026-12-31：只有服务端明确判失效才持久化 NeedsRelogin；网络/风控/未知不标。
                        if (lastState != null && lastState.NeedsRelogin)
                        {
                            try { AccountStore.MarkState((int)kind, PrimaryKeyOf(kind), AccountState.NeedsRelogin); }
                            catch { /* 状态标记失败不影响后续续期 */ }
                        }
                        LogDetail(PanUrlParser.DisplayNameOf(kind)
                            + " 登录态实测未通过（凭证可能已过期，解析时会用保存的凭证现建客户端）。");

                        // 🚨2026-12-06：启动不再自动开内嵌续期。
                        // 有防重入 + 30 秒去重 + 10 分钟失败冷却；失败仍保持「需续期」等用户点。
                        _panAccount.PanNeedRenew.Add(kind);
                        LogDetail(PanUrlParser.DisplayNameOf(kind)
                            + " 凭证失效，已在「当前状态」标为需续期（点右侧「续期」即可）");
                        if (GeZi.Core.Accounts.CredentialPolicies.IsTokenKind(kind))
                        {
                            try
                            {
                                if (kind == PanKind.Xunlei)
                                    TryAutoRenewXunleiCredential("启动校验未通过");
                                else if (kind == PanKind.Aliyun)
                                    TryAutoRenewAliyunCredential("启动校验未通过");
                                // 其余令牌型（PikPak）：provider 内部自动 refresh，无外部续期入口。
                            }
                            catch (Exception renewEx)
                            {
                                LogDetail("启动自动续期触发失败（仍可手动点续期）：" + renewEx.Message);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    // 异常亦非在线。
                    _panAccount.PanLive[kind] = false;
                    LogDetail(PanUrlParser.DisplayNameOf(kind)
                        + " 登录态实测出错：" + ex.Message);
                }
        }

        /// <summary>凭证变了（重新登录 / 粘贴新值）→ 之前那次实测结果作废，下次重新验。</summary>
        private void InvalidatePanLive(PanKind? onlyKind = null)
        {
            if (onlyKind.HasValue)
            {
                _panAccount.PanLive.Remove(onlyKind.Value);
                _panAccount.PanNick.Remove(onlyKind.Value);
                _panAccount.PanAvatar.Remove(onlyKind.Value);
                _panAccount.PanAccountKey.Remove(onlyKind.Value);
                _panAccount.PanNeedRenew.Remove(onlyKind.Value);
                // 容量同废：换号不留旧值。
                _panAccount.PanUsed.Remove(onlyKind.Value);
                _panAccount.PanTotal.Remove(onlyKind.Value);
                // 仅废一家时勿置 PanLiveDone=false，否则触发全量重验。
                return;
            }
            _panAccount.PanLive.Clear();
            _panAccount.PanNick.Clear();
            _panAccount.PanAvatar.Clear();
            _panAccount.PanAccountKey.Clear();
            _panAccount.PanUsed.Clear();
            _panAccount.PanTotal.Clear();
            _panAccount.PanLiveDone = false;
        }

        /// <summary>八家网盘的品牌色（只用于状态列表左侧小色块）。</summary>
        private Brush PanTintBrush(PanKind kind)
        {
            Color c;
            switch (kind)
            {
                case PanKind.Uc: c = Color.FromRgb(0xF0, 0xA0, 0x20); break;
                case PanKind.Aliyun: c = Color.FromRgb(0xFF, 0x7A, 0x45); break;
                case PanKind.Xunlei: c = Color.FromRgb(0x2B, 0x7F, 0xFF); break;
                case PanKind.C139: c = Color.FromRgb(0x34, 0xC7, 0x59); break;
                case PanKind.Pan115: c = Color.FromRgb(0x00, 0xA0, 0xE9); break;
                case PanKind.Tianyi: c = Color.FromRgb(0x0A, 0x84, 0xFF); break;
                case PanKind.PikPak: c = Color.FromRgb(0xFF, 0x9F, 0x0A); break;
                default: c = Color.FromRgb(0x4F, 0x6B, 0xED); break;
            }
            return new SolidColorBrush(c);
        }

        /// <summary>色块里的短名（26px 宽塞不下「阿里云盘」）。</summary>
        private string PanShortName(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Uc: return "UC";
                case PanKind.Aliyun: return "阿";
                case PanKind.Xunlei: return "迅";
                case PanKind.C139: return "移";
                case PanKind.Pan115: return "115";
                case PanKind.Tianyi: return "天";
                case PanKind.PikPak: return "P";
                default: return "夸";
            }
        }

        /// <summary>同步两个列表的「空状态插画」可见性。</summary>
        private void UpdateEmptyStates()
        {
            try
            {
                if (_downloadPage.FileEmptyState != null)
                {
                    // 用筛选计数：筛后空也显空态；
                    int n = string.IsNullOrEmpty(_fileFilter)
                        ? _files.Count
                        : (_filesView != null ? _filesView.Cast<object>().Count() : _files.Count);
                    bool loading = _loadingDir && _files.Count == 0 && string.IsNullOrEmpty(_fileFilter);

                    if (_downloadPage.FileLoadingState != null)
                        _downloadPage.FileLoadingState.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;

                    _downloadPage.FileEmptyState.Visibility = (!loading && n == 0)
                        ? Visibility.Visible : Visibility.Collapsed;

                    // 空态文案按模式：分享「粘贴链接」，网盘「目录空」。
                    if (_downloadPage.FileEmptyText != null)
                        _downloadPage.FileEmptyText.Text = ShareMode ? "还没有内容" : "这个目录是空的";
                }
                if (_tasksPage.TaskEmptyState != null)
                {
                    // 2026-12-26：按筛选后的视图计数（与文件列表一致），切 Tab 后空态才跟得上。
                    int tn = _taskView != null ? _taskView.Cast<object>().Count() : _tasks.Count;
                    _tasksPage.TaskEmptyState.Visibility = tn == 0 ? Visibility.Visible : Visibility.Collapsed;
                }
            }
            catch
            {
                // 空态插画为 _files/_tasks 派生；失败仅短暂不准，下次重算。
            }
        }

        /// <summary>合并版 ：置个标记，攒到本轮 UI 空闲时才算一次。</summary>
        private void RequestUpdateEmptyStates()
        {
            if (_emptyStatePending) return;
            _emptyStatePending = true;
            try
            {
                // 🚨2026-12-05：BeginInvoke误传参数，抛TargetParameterCountException；空态从未刷新。
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                    new Action(() =>
                    {
                        _emptyStatePending = false;
                        UpdateEmptyStates();
                    }));
            }
            catch { _emptyStatePending = false; }
        }

        // ---- 风控参谋：结束采集 ----

        /// <summary>在任务终态帧调用一次，把 的最终观测写进 AdvisorStore。</summary>
        private void RecordAdvisorSample(TaskItem item, bool completed)
        {
            try
            {
                if (item == null || item.Job == null || item.Job.Pending == null) return;
                // 未跑起来的样本无价值。
                if (item.WorkerCount <= 0 && item.PeakBps <= 0) return;

                var sample = new AdvisorSample
                {
                    PanKind = item.Job.Pending.PanKind,
                    Threads = item.WorkerCount,
                    PeakBps = (long)item.PeakBps,
                    Stalled = item.StalledOnce,
                    Completed = completed,
                    TimeTicks = DateTime.UtcNow.Ticks,
                };
                AdvisorStore.RecordSample(sample);
                // 样本仅落盘；卡片/弹窗查看时再取。
            }
            catch
            {
                // AdvisorStore.Save 自 catch；RecordSample 不抛。
            }
        }
    }
}
