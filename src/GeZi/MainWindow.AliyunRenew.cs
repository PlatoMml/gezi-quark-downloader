// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// ② **窗口必须"可见"但放到屏幕外**：WebView2 是 HwndHost，Hide / 最小化 / Opacity=0
// ③ **失败必须冷却**：内嵌浏览器里的会话也可能过期，那样怎么重开都抓不到令牌。

using System;
using System.Threading.Tasks;
using System.Windows;
using GeZi.Core.Api;
using GeZi.Core.Support;
using GeZi.Services;

namespace GeZi
{
    public partial class MainWindow
    {
        /// <summary>自动续期正在进行中（防重入）。</summary>
        private bool _aliyunAutoRenewing;

        /// <summary>手动登录/注册窗口是否正开着（统一互斥，阻止后台自动续期/取码再开 WebView2）。</summary>
        private bool _panWebLoginOpen;

        /// <summary>连续失败后的冷却截止时间。</summary>
        private DateTime _aliyunAutoRenewBlockedUntil = DateTime.MinValue;

        /// <summary>上次尝试时间（防抖：四卡校验与解析失败可能同时触发）。</summary>
        private DateTime _aliyunAutoRenewLastTry = DateTime.MinValue;

        /// <summary>失败后的冷却时长。</summary>
        private static readonly TimeSpan AliyunAutoRenewCooldown = TimeSpan.FromMinutes(10);

        /// <summary>两次自动尝试之间的最小间隔。</summary>
        private static readonly TimeSpan AliyunAutoRenewDebounce = TimeSpan.FromSeconds(30);

        /// <summary>单次自动续期的等待上限。</summary>
        private static readonly TimeSpan AliyunAutoRenewTimeout = TimeSpan.FromSeconds(50);


        /// <summary>察觉到阿里令牌失效时调用：在后台重开一次内嵌登录，抓新令牌并落盘。</summary>
        /// <param name="reason">失效原因（写进日志，便于事后判断是真过期还是网络问题）。</param>
        /// <param name="manual">用户手动点了「续期」：跳过失败冷却与防抖，并给出明确反馈。</param>
        private bool TryAutoRenewAliyunCredential(string reason, bool manual = false)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => TryAutoRenewAliyunCredential(reason, manual)));
                return false;
            }

            // 启动早期 _settings 可能还是 null（LoadSettingsToUi 之前）
            if (_settings == null)
                return false;
            if (_aliyunAutoRenewing || _panWebLoginOpen)
            {
                if (manual)
                    ShowIslandNotice(_aliyunAutoRenewing
                        ? "阿里云盘续期中…"
                        : "请先完成当前登录窗口");
                return false;
            }

            // 从没登录过就不该偷偷去登：首次登录必须用户主动（否则等于替用户登录）。
            // 2026-12-26：账号库优先（凭证只在账号库时旧版判成没登录过，自动续期不触发）。
            if (string.IsNullOrWhiteSpace(PanCredentialFor(PanKind.Aliyun)))
            {
                if (manual)
                    ShowIslandNotice("阿里云盘凭证已失效，请重新登录");
                return false;
            }

            DateTime now = DateTime.UtcNow;
            if (manual)
            {
                // 手动续期必须立即生效：清掉自动续期留下的冷却标记，不再被 10 分钟冷却 / 30 秒防抖挡住。
                _aliyunAutoRenewBlockedUntil = DateTime.MinValue;
                try { _settings.AliyunRenewFailedTicks = 0; } catch { /* 清冷却标记失败只影响下次自动续期是否立刻重试，不影响本次续期。 */ }
            }
            else
            {
                if (now < _aliyunAutoRenewBlockedUntil)
                    return false;
                // 🚨 2026-11-07：冷却期跨重启持久化。
                // 上次失败还在 10 分钟冷却内就别再启动了；用户可随时点阿里卡「登录账号」手动重试。
                try
                {
                    long failedTicks = _settings.AliyunRenewFailedTicks;
                    if (failedTicks > 0)
                    {
                        var failedAt = new DateTime(failedTicks, DateTimeKind.Utc);
                        if (now - failedAt < AliyunAutoRenewCooldown)
                            return false;
                    }
                }
                catch
                {
                    // 持久化冷却读失败只影响跨重启的那 10 分钟，同一次运行里下一行仍用 _aliyunAutoRenewLastTry 做 30 秒去重，不会连开两个续期窗口。
                }
                if (now - _aliyunAutoRenewLastTry < AliyunAutoRenewDebounce)
                    return false;
            }

            _aliyunAutoRenewing = true;
            _aliyunAutoRenewLastTry = now;

            Log("阿里云盘令牌已失效（"
                + (string.IsNullOrEmpty(reason) ? "校验未通过" : reason)
                + "），正在后台自动续期…");
            var ignored = RunAliyunAutoRenewAsync();
            return true;
        }


        /// <summary>真正干活的那一半：开一个屏幕外的内嵌登录窗口，等它自己抓到并校验通过令牌。</summary>
        private async Task RunAliyunAutoRenewAsync()
        {
            bool captured = false;
            bool capturedFromWeb = false;
            string capturedToken = null;
            WebLoginWindow win = null;

            try
            {
                // 2026-12-20：先走纯 HTTP —— refresh_token 直接换 access_token。
                // 2026-12-26：账号库优先（凭证只在账号库、配置字段为空时旧版跳过静默续期）。
                string aliyunCred = PanCredentialFor(PanKind.Aliyun) ?? "";
                string aliyunRt = aliyunCred.StartsWith("at:", StringComparison.Ordinal)
                    ? ""
                    : (aliyunCred.StartsWith("rt:", StringComparison.Ordinal) ? aliyunCred.Substring(3) : aliyunCred);
                if (!string.IsNullOrEmpty(aliyunRt))
                {
                    try
                    {
                        using (var probe = new GeZi.Providers.Aliyun.AliyunClient(aliyunRt, null, null, null,
                            _settings.AliyunDeviceId, _settings.AliyunDevicePrivateKey))
                        {
                            if (await probe.TrySilentRefreshAsync().ConfigureAwait(true)
                                && !string.IsNullOrEmpty(probe.AccessToken))
                            {
                                // refresh_token 单次有效会轮换：必须把新的存下来，否则下一次就作废。
                                string renewed = string.IsNullOrEmpty(probe.RefreshToken)
                                    ? aliyunRt
                                    : probe.RefreshToken;
                                _settings.AliyunRefreshToken = renewed;
                                try { SettingsStore.Save(_settings); } catch { /* 下面 ApplyProviderLoginAsync 落地时还会再存一次；这里失败不影响本次续期 */ }
                                capturedToken = "rt:" + renewed;
                                captured = true;
                                LogDetail("阿里令牌已用 refresh_token 静默续期（未打开网页）");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        LogDetail("阿里静默续期失败，改用网页续期：" + ex.Message);
                    }
                }

                // refresh_token 也换不到才开网页（静默续期不依赖 WebView2，只有开网页才需要）。
                if (!captured && !WebView2Runtime.IsInstalled)
                    Log("未检测到 WebView2 运行时，无法打开网页续期。");
                if (!captured && WebView2Runtime.IsInstalled)
                {
                // 2026-12-22：优先用该账号自己的 WebView2 profile（登录时建立），避免共享 profile 抓到别的账号令牌。
                string renewProfileKey = null;
                try
                {
                    string uid = _settings.AliyunUserId ?? "";
                    if (!string.IsNullOrEmpty(uid))
                        WebView2Runtime.TryGetAccountProfile("aliyun", uid, out renewProfileKey);
                }
                catch { renewProfileKey = null; }
                // WebLoginWindow 内部会：加载 https://www.alipan.com/drive（profile 已登录）
                win = new WebLoginWindow(PanKind.Aliyun,
                    capture =>
                    {
                        captured = true;
                        capturedFromWeb = true;
                        capturedToken = capture.Credential;
                    },
                    msg => LogDetail(msg),
                    // 🚨🚨🚨 这里**必须**是 false，绝对不能传 true！
                    clearSessionOnStart: false,
                    profileKey: renewProfileKey,
                    aliyunDeviceId: _settings.AliyunDeviceId,
                    aliyunDevicePrivateKey: _settings.AliyunDevicePrivateKey);

                // ⚠️ 必须放到虚拟屏幕之外，不能 Hide / 最小化 / 设 Opacity：
                //    WebView2 是 HwndHost，窗口不可见时它不渲染、也不执行脚本。
                // 2026-12-26：网页续期需要用户扫码时窗口必须在屏幕内，否则用户看不到、50 秒超时后只能重登（又新增设备）。
                win.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                win.Topmost = true;
                win.ShowInTaskbar = true;
                win.Show();

                DateTime deadline = DateTime.UtcNow + AliyunAutoRenewTimeout;
                while (!captured && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(400).ConfigureAwait(true);
                    // 窗口被关掉（用户强行关 / 内部出错）就没必要再等
                    if (win != null && !win.IsVisible)
                        break;
                }
                }
            }
            catch (Exception ex)
            {
                Log("阿里自动续期出错：" + ex.Message);
            }
            finally
            {
                try
                {
                    if (win != null && win.IsVisible)
                        win.Close();
                }
                catch
                {
                    // finally 里关的是屏幕外的登录窗口；Close 抛了也只是这个隐藏窗晚一点随进程销毁，状态机由下一行 _aliyunAutoRenewing = false 复位，不会卡住下次续期。
                }
                _aliyunAutoRenewing = false;
            }

            if (captured && capturedFromWeb && !string.IsNullOrWhiteSpace(capturedToken))
            {
                // 2026-12-22：网页续期从内嵌浏览器抓到的令牌必须属于当前主账号，否则可能是另一个阿里账号的令牌（共享 profile 串号）。
                // 静默续期用的是已保存的 refresh_token（本身就是当前账号的），不做这次额外校验，避免多换一次 token。
                if (!await AliyunCapturedTokenBelongsToCurrentAsync(capturedToken).ConfigureAwait(true))
                {
                    Log("阿里续期抓到的令牌不属于当前账号（内嵌浏览器里登录的是另一个阿里账号），已放弃；请点「登录账号」重新登录。");
                    ShowRenewResultNotice(false, "阿里云盘", "内嵌浏览器里是另一个阿里账号，请重新登录。");
                    captured = false;
                    capturedToken = null;
                }
            }

            if (captured && !string.IsNullOrWhiteSpace(capturedToken))
            {
                Log("阿里自动续期成功，正在应用新令牌…");
                ShowRenewResultNotice(true, "阿里云盘", "");
                try
                {
                    if (_panAccount.ActiveKind == PanKind.Aliyun)
                    {
                        // 当前账号就是阿里 → 走完整落地：重建 provider、刷新容量与列表
                        await ApplyProviderLoginAsync(PanKind.Aliyun, capturedToken, false)
                            .ConfigureAwait(true);
                    }
                    else
                    {
                        // 当前账号是别家 → 只静默存下新令牌，**绝不切换当前账号**
                        SaveAliyunCredentialQuietly(capturedToken);
                    }

                    // 令牌是 WebLoginWindow 真校验通过才回调的，这里直接记成"已登录"，
                    // 不必再打一次网络（四卡实测那轮可能正好还在跑，重验会被它挡掉）。
                    _panAccount.PanLive[PanKind.Aliyun] = true;
                    _panAccount.PanNeedRenew.Remove(PanKind.Aliyun);
                    if (!_panAccount.PanNick.ContainsKey(PanKind.Aliyun))
                        _panAccount.PanNick[PanKind.Aliyun] = "";
                    // 🚨 2026-11-07：续期成功 → 清掉跨重启冷却标记。
                    try { _settings.AliyunRenewFailedTicks = 0; SettingsStore.Save(_settings); } catch { }
                    RefreshPanCards();
                    RefreshPanStateList(force: true);
                }
                catch (Exception ex)
                {
                    Log("阿里自动续期应用失败：" + ex.Message);
                }
            }
            else
            {
                _aliyunAutoRenewBlockedUntil = DateTime.UtcNow + AliyunAutoRenewCooldown;
                // 🚨 2026-11-07：失败时刻落盘，重启后仍在冷却期内直接跳过，不再白开 WebView2。
                try { _settings.AliyunRenewFailedTicks = DateTime.UtcNow.Ticks; SettingsStore.Save(_settings); } catch { }
                Log("阿里自动续期未成功（内嵌浏览器里的登录态可能也已过期），"
                    + (int)AliyunAutoRenewCooldown.TotalMinutes
                    + " 分钟内不再自动尝试；需要时点阿里卡的「登录账号」重新登录。");
                ShowRenewResultNotice(false, "阿里云盘", "请点「登录账号」重新登录。");
                RefreshPanCards();
                RefreshPanStateList(force: true);
            }
        }



        /// <summary>网页续期抓到的令牌是否属于当前主账号（用 user_id 比对；没有可比 ID 时放行）。</summary>
        private async Task<bool> AliyunCapturedTokenBelongsToCurrentAsync(string token)
        {
            string expected = _settings == null ? "" : (_settings.AliyunUserId ?? "");
            if (string.IsNullOrEmpty(expected))
                return true;
            string raw = token ?? "";
            string rt = raw.StartsWith("rt:", StringComparison.Ordinal) ? raw.Substring(3) : "";
            string at = raw.StartsWith("at:", StringComparison.Ordinal) ? raw.Substring(3) : "";
            if (rt.Length == 0 && at.Length == 0)
                rt = raw;
            try
            {
                using (var probe = new GeZi.Providers.Aliyun.AliyunClient(
                    rt.Length > 0 ? rt : null, null, null, at.Length > 0 ? at : null,
                    _settings.AliyunDeviceId, _settings.AliyunDevicePrivateKey))
                {
                    var r = await probe.ValidateAsync().ConfigureAwait(true);
                    if (!r.Item1)
                        return false;
                    string uid = probe.UserId ?? "";
                    return uid.Length == 0 || string.Equals(uid, expected, StringComparison.Ordinal);
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>只把新令牌写进配置并落盘，**不改当前账号**。</summary>
        private void SaveAliyunCredentialQuietly(string credential)
        {
            string raw = credential ?? "";
            string at = "";
            string rt = "";
            if (raw.StartsWith("at:", StringComparison.Ordinal))
                at = raw.Substring(3);
            else if (raw.StartsWith("rt:", StringComparison.Ordinal))
                rt = raw.Substring(3);
            else
                rt = raw;   // 手动粘贴 / 旧配置没有前缀，按 refresh_token 处理

            if (!string.IsNullOrEmpty(at))
                _settings.AliyunAccessToken = at;
            if (!string.IsNullOrEmpty(rt))
                _settings.AliyunRefreshToken = rt;

            SettingsStore.Save(_settings);

            // 同步写回账号库：续期是后台行为，不能只改配置——否则账号列表里
            // 切回这个账号时用的还是旧令牌（旧代码的真实故障点）。
            string stored = !string.IsNullOrEmpty(at) ? "at:" + at : "rt:" + rt;
            AccountMirror.MirrorSecret(PanKind.Aliyun, _settings.CurrentAccountKey,
                GeZi.Core.Support.AccountIdentity.Fingerprint(stored, _settings.AliyunUserId),
                stored);

            Log("阿里云盘新令牌已保存（当前账号保持不变）。");
        }
    }
}
