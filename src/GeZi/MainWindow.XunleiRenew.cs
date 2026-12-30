// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// 所以换完**立即落盘**（成功失败都要），否则旧值随窗口消失 → 下次启动必然失效。
// ③ **失败必须冷却**：refresh_token 本身也可能过期，那样怎么换都拿不到新令牌。

using System;
using System.Threading.Tasks;
using System.Windows;
using GeZi.Core.Api;
using GeZi.Providers.Xunlei;

namespace GeZi
{
    public partial class MainWindow
    {
        /// <summary>自动续期正在进行中（防重入）。</summary>
        private bool _xunleiAutoRenewing;

        /// <summary>连续失败后的冷却截止时间。</summary>
        private DateTime _xunleiAutoRenewBlockedUntil = DateTime.MinValue;

        /// <summary>上次尝试时间（防抖：四卡校验与解析失败可能同时触发）。</summary>
        private DateTime _xunleiAutoRenewLastTry = DateTime.MinValue;

        /// <summary>失败后的冷却时长。</summary>
        private static readonly TimeSpan XunleiAutoRenewCooldown = TimeSpan.FromMinutes(10);

        /// <summary>两次自动尝试之间的最小间隔。</summary>
        private static readonly TimeSpan XunleiAutoRenewDebounce = TimeSpan.FromSeconds(30);


        /// <summary>察觉到迅雷令牌失效时调用：用 refresh_token 静默换一张新的并落盘。</summary>
        /// <param name="reason">失效原因（写进日志，便于事后判断是真过期还是网络问题）。</param>
        /// <param name="manual">用户手动点了「续期」：跳过失败冷却与防抖，并给出明确反馈。</param>
        private bool TryAutoRenewXunleiCredential(string reason, bool manual = false)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => TryAutoRenewXunleiCredential(reason, manual)));
                return false;
            }

            // 启动早期 _settings 可能还是 null（LoadSettingsToUi 之前）
            if (_settings == null)
                return false;
            if (_xunleiAutoRenewing || _panWebLoginOpen)
            {
                if (manual)
                    ShowIslandNotice(_xunleiAutoRenewing
                        ? "迅雷云盘正在续期，请稍候…"
                        : "请先完成当前登录窗口");
                return false;
            }

            // 2026-12-30：settings 两套 refresh_token 都空时，账号库可能还留着 xlrec 记录；
            // 先把它拆回 settings，避免「账号库有凭证但续期说没有」。
            if (string.IsNullOrWhiteSpace(_settings.XunleiRefreshToken)
                && string.IsNullOrWhiteSpace(_settings.XunleiWebRefreshToken))
            {
                string saved = PanCredentialFor(PanKind.Xunlei) ?? "";
                string at, rt, sub, dev, cap;
                if (XunleiProtocol.TryParseRecord(saved, out at, out rt, out sub, out dev, out cap)
                    && !string.IsNullOrWhiteSpace(rt))
                {
                    _settings.XunleiWebRefreshToken = rt;
                    if (!string.IsNullOrWhiteSpace(dev)) _settings.XunleiWebDeviceId = dev;
                    if (!string.IsNullOrWhiteSpace(sub)) _settings.XunleiWebSub = sub;
                    if (!string.IsNullOrWhiteSpace(cap)) _settings.XunleiCaptchaToken = cap;
                }
            }

            // 从没登录过就不该偷偷去登：首次登录必须用户主动（否则等于替用户登录）。
            if (string.IsNullOrWhiteSpace(_settings.XunleiRefreshToken)
                && string.IsNullOrWhiteSpace(_settings.XunleiWebRefreshToken))
            {
                if (manual)
                    ShowIslandNotice("没有可续期的迅雷云盘凭证，请点「登录账号」重新登录");
                return false;
            }

            DateTime now = DateTime.UtcNow;
            if (manual)
            {
                // 手动续期必须立即生效：清掉自动续期留下的冷却标记，不再被冷却 / 防抖挡住。
                _xunleiAutoRenewBlockedUntil = DateTime.MinValue;
                try { _settings.XunleiRenewFailedTicks = 0; } catch { /* 清冷却标记失败只影响下次自动续期是否立刻重试，不影响本次续期。 */ }
                // 2026-12-27：同时清掉网页验证码取用器的进程内冷却（旧版手动续期被 60 秒冷却挡住，点了也白点）。
                try { XunleiCaptchaFetcher.ResetCooldown(); } catch { /* 清冷却失败只影响本次是否立刻重取验证码。 */ }
            }
            else
            {
                if (now < _xunleiAutoRenewBlockedUntil)
                    return false;
                // 🚨 冷却期跨重启持久化（对标阿里 AliyunRenewFailedTicks）：
                //   迅雷 refresh_token 单次有效，失败后必须冷却，否则每次启动都白耗一次。
                try
                {
                    long failedTicks = _settings.XunleiRenewFailedTicks;
                    if (failedTicks > 0)
                    {
                        var failedAt = new DateTime(failedTicks, DateTimeKind.Utc);
                        if (now - failedAt < XunleiAutoRenewCooldown)
                            return false;
                    }
                }
                catch
                {
                    // 持久化冷却读失败只影响跨重启的那 10 分钟，同一次运行里下一行仍用 _xunleiAutoRenewLastTry 做 30 秒去重，不会连着换两次 token。
                }
                if (now - _xunleiAutoRenewLastTry < XunleiAutoRenewDebounce)
                    return false;
            }

            _xunleiAutoRenewing = true;
            _xunleiAutoRenewLastTry = now;

            Log("迅雷云盘令牌已失效（"
                + (string.IsNullOrEmpty(reason) ? "校验未通过" : reason)
                + "），正在后台自动续期…");
            var ignored = RunXunleiAutoRenewAsync();
            return true;
        }


        /// <summary>真正干活的那一半：拿 refresh_token 换新 access_token，再真校验一次才落地。</summary>
        private async Task RunXunleiAutoRenewAsync()
        {
            bool renewed = false;
            bool fromWeb = false;
            string newToken = null;
            string newNick = "";

            try
            {
                // 两套 refresh_token 属于两套 OAuth 客户端，刷新方式不同，依次尝试：
                using (var refresher = new XunleiLoginService(_settings.XunleiDeviceId))
                {
                    XunleiLoginResult r = null;

                    if (!string.IsNullOrEmpty(_settings.XunleiRefreshToken))
                    {
                        r = await refresher.RefreshAsync(_settings.XunleiRefreshToken)
                            .ConfigureAwait(true);
                        if (r != null && r.Ok)
                        {
                            if (!string.IsNullOrEmpty(refresher.DeviceId))
                                _settings.XunleiDeviceId = refresher.DeviceId;
                            if (!string.IsNullOrEmpty(r.RefreshToken))
                                _settings.XunleiRefreshToken = r.RefreshToken;
                            newToken = r.AccessToken;
                        }
                        else
                        {
                            Log("账号登录刷新令牌续期失败：" + refresher.LastError);
                        }
                    }

                    if (newToken == null && !string.IsNullOrEmpty(_settings.XunleiWebRefreshToken))
                    {
                        r = await refresher.RefreshWebAsync(
                            _settings.XunleiWebRefreshToken, _settings.XunleiWebDeviceId)
                            .ConfigureAwait(true);
                        if (r != null && r.Ok)
                        {
                            if (!string.IsNullOrEmpty(r.RefreshToken))
                                _settings.XunleiWebRefreshToken = r.RefreshToken;
                            newToken = r.AccessToken;
                            fromWeb = true;
                        }
                        else
                        {
                            Log("网页登录刷新令牌续期失败：" + refresher.LastError);
                        }
                    }

                    // 🚨 刷新令牌单次有效、用一次就轮换：无论成功失败都可能已作废旧值，
                    //    这里立刻落盘，否则下次启动拿到的还是已作废的旧 refresh_token。
                    try { SettingsStore.Save(_settings); } catch { }
                }

                if (newToken != null)
                {
                    _settings.XunleiPanToken = newToken;

                    // 设备标识必须跟着 token 一起用（迅雷把登录态和设备绑定，用错字段 = 400 captcha_required）。
                    // 账号 refresh_token 用账号设备号，网页 refresh_token 用网页设备号；不能一律优先网页。
                    string deviceId = fromWeb
                        ? (!string.IsNullOrEmpty(_settings.XunleiWebDeviceId)
                            ? _settings.XunleiWebDeviceId
                            : _settings.XunleiDeviceId)
                        : _settings.XunleiDeviceId;
                    var probe = AttachXunleiCaptcha(
                        new XunleiClient(newToken, _settings.XunleiCaptchaToken, null, deviceId,
                            null, null, null, EnsureXunleiAppDeviceId()));

                    var again = await probe.ValidateAsync().ConfigureAwait(true);
                    bool valid = again.Item1;
                    newNick = again.Item2 ?? "";

                    if (valid)
                    {
                        bool landed = true;
                        if (_panAccount.ActiveKind == PanKind.Xunlei)
                        {
                            // 当前账号就是迅雷 → 走完整落地：重建 provider、刷新容量与列表。
                            // probe 只是用来验证新令牌，落地会另建一个 provider，这里弃掉。
                            try { probe.Dispose(); } catch { }
                            // 验证码取用器可能在 probe 期间回写了新的网页设备号，落地时重新取一次。
                            string landingDevice = fromWeb
                                ? (!string.IsNullOrEmpty(_settings.XunleiWebDeviceId)
                                    ? _settings.XunleiWebDeviceId
                                    : _settings.XunleiDeviceId)
                                : _settings.XunleiDeviceId;
                            landed = await ApplyProviderLoginAsync(PanKind.Xunlei, newToken, false,
                                null, false, landingDevice).ConfigureAwait(true);
                        }
                        else
                        {
                            // 当前账号是别家 → 只静默重建缓存 provider，**绝不切换当前账号**。
                            PrewarmProvider(PanKind.Xunlei, probe);
                        }

                        if (landed)
                        {
                            renewed = true;
                            _panAccount.PanLive[PanKind.Xunlei] = true;
                            _panAccount.PanNeedRenew.Remove(PanKind.Xunlei);
                            _panAccount.PanNick[PanKind.Xunlei] = newNick;
                            // 续期成功 → 清掉跨重启冷却标记。
                            try { _settings.XunleiRenewFailedTicks = 0; SettingsStore.Save(_settings); } catch { }
                            Log("迅雷云盘令牌自动续期成功。");
                            ShowRenewResultNotice(true, "迅雷云盘", "");
                        }
                        else
                        {
                            Log("迅雷云盘令牌续期后落地失败。");
                        }
                    }
                    else
                    {
                        try { probe.Dispose(); } catch { /* 续期后仍无效的分支在退出前释放临时 provider；Dispose 失败只是晚到 GC，没有状态需要回滚。 */ }
                        Log("迅雷云盘令牌续期后仍无效：" + probe.LastError);
                    }
                }
            }
            catch (Exception ex)
            {
                Log("迅雷自动续期异常：" + ex.Message);
            }
            finally
            {
                _xunleiAutoRenewing = false;
            }

            if (!renewed)
            {
                _xunleiAutoRenewBlockedUntil = DateTime.UtcNow + XunleiAutoRenewCooldown;
                // 失败时刻落盘，重启后仍在冷却期内直接跳过，不再白耗 refresh_token。
                try { _settings.XunleiRenewFailedTicks = DateTime.UtcNow.Ticks; SettingsStore.Save(_settings); } catch { }
                _panAccount.PanLive[PanKind.Xunlei] = false;
                Log("迅雷云盘自动续期未成功，"
                    + (int)XunleiAutoRenewCooldown.TotalMinutes
                    + " 分钟内不再自动尝试；需要时在设置里重新登录迅雷。");
                ShowRenewResultNotice(false, "迅雷云盘", "请点「登录账号」重新登录。");
            }

            RefreshPanCards();
            RefreshPanStateList(force: true);
        }
    }
}
