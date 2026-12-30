using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace GeZi
{
    /// <summary>「灵动岛」——加完下载任务后的轻提示条。</summary>
    public partial class MainWindow
    {
        /// <summary>灵动岛自动淡出的最短时长（秒）。</summary>
        private const int IslandAutoCloseSeconds = 2;

        /// <summary>2026-12-27：按文案长度算停留时间——短文案 2 秒，长文案按字数延长，最多 6 秒。</summary>
        private static int IslandAutoCloseSecondsFor(string text)
        {
            int len = string.IsNullOrEmpty(text) ? 0 : text.Length;
            if (len <= 10) return IslandAutoCloseSeconds;
            return Math.Min(6, IslandAutoCloseSeconds + (len - 10) / 10);
        }

        private int _islandJobs;
        private long _islandBytes;
        /// <summary>顺次取链进度：已入队文件数 / 本次要取的总文件数（0 = 不在取链中）。</summary>
        private int _islandChainQueued;
        private int _islandChainTotal;
        /// <summary>取链进度文案的动词。默认「正在准备直链」—— 「链」是内部概念，用户看不懂在等什么（2026-10-30 改）。</summary>
        private string _islandChainVerb = "正在准备直链";
        /// <summary>阶段文案（非空时优先于取链进度显示）。</summary>
        private string _islandStage;
        /// <summary>当前阶段文案是不是「一次性通知」（显示 2 秒后自动收起）。</summary>
        private bool _islandStageTransient;
        /// <summary>灵动岛上「已入队 N」的真实目标值（每批 30 个跳一次）。</summary>
        private int _islandTargetQueued;
        /// <summary>灵动岛上实际显示的数字（由 平滑推向目标值）。</summary>
        private int _islandShownQueued;
        /// <summary>把显示数字平滑推向目标值的 30ms 定时器。</summary>
        private System.Windows.Threading.DispatcherTimer _islandPumpTimer;
        private bool _islandOpen;
        private System.Windows.Threading.DispatcherTimer _islandTimer;
        private bool _islandHover;
        /// <summary>鼠标进出事件是否已挂过。</summary>
        private bool _islandHooked;
        /// <summary>2026-12-27：灵动岛「查看」按钮要打开的文件路径（更新包下载完成时设置）。</summary>
        private string _islandActionPath;
        /// <summary>「查看」按钮出现的时刻（20 秒后自动淡出，免一直挂着）。</summary>
        private DateTime _islandActionSetUtc;


        /// <summary>显示（或累加）灵动岛提示。</summary>
        /// <param name="jobs">本次新增的文件数</param>
        /// <param name="bytes">本次新增的总字节数（未知传 0）</param>
        private void ShowIsland(int jobs, long bytes)
        {
            if (Island == null) return;
            try
            {
                // 下载阶段开始时撤掉「正在统计文件…」阶段文案；其他灵动岛通知保留。
                if (!string.IsNullOrEmpty(_islandStage)
                    && _islandStage.StartsWith("正在统计文件", StringComparison.Ordinal))
                {
                    _islandStage = null;
                    _islandStageTransient = false;
                }
                // 已经在显示 → 累加，不重新弹（用户要求"合并成一条"）
                if (_islandOpen)
                {
                    _islandJobs += jobs;
                    if (bytes > 0) _islandBytes += bytes;
                }
                else
                {
                    _islandJobs = jobs;
                    _islandBytes = bytes > 0 ? bytes : 0;
                }

                UpdateIslandText();
                EnsureIslandVisible();

                // 每次（含累加）都重新计时：2 秒没动静就自动淡出；
                // 鼠标停在上面时不计时（用户要求「常驻」和「自动消失」都要）。
                RestartIslandTimer();
            }
            catch
            {
                // ShowIsland 是幂等入口：这次动画或文本更新抛了，下一次进度回调（每批 30 个）会整段重跑，HideIsland 与定时器各自兜底，不会卡在中间态。
            }
        }


        /// <summary>确保灵动岛处于可见状态（首次显示时从中间向两边展开 + 淡入，并挂鼠标进出）。</summary>
        private void EnsureIslandVisible()
        {
            if (Island == null || _islandOpen) return;
            _islandOpen = true;
            Island.Visibility = Visibility.Visible;

            // 从中间向两边展开：ScaleX 0→1（RenderTransformOrigin=0.5,0.5，GPU 合成不触发布局），
            // 同时整条淡入；不再单独给内容做第二层透明度动画，少一层合成更稳。
            if (IslandScale != null)
            {
                IslandScale.ScaleX = 0;
                var grow = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                IslandScale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            }

            var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140));
            Island.BeginAnimation(UIElement.OpacityProperty, fade);
            if (IslandContent != null)
                IslandContent.Opacity = 1;

            // 🚨 只能挂一次：以前这两行写在「首次显示」分支里，但分支条件失效时会
            if (!_islandHooked)
            {
                _islandHooked = true;
                Island.MouseEnter += (s2, e2) => { _islandHover = true; StopIslandTimer(); };
                Island.MouseLeave += (s2, e2) => { _islandHover = false; RestartIslandTimer(); };
            }
        }


        /// <summary>重启自动淡出计时（短文案 2 秒，长文案按字数延长，最多 6 秒）。</summary>
        private void RestartIslandTimer()
        {
            if (!_islandOpen)
            {
                StopIslandTimer();
                return;
            }
            // 2026-12-30：复用同一个 DispatcherTimer。旧版每次刷新文案都 new 一个再 Stop 旧的，
            // 下载进度/限速提示频繁刷新时制造大量定时器对象和 UI 线程抖动。
            if (_islandTimer == null)
            {
                _islandTimer = new System.Windows.Threading.DispatcherTimer();
                _islandTimer.Tick += OnIslandTimerTick;
            }
            _islandTimer.Stop();
            string shown = IslandText != null ? (IslandText.Text ?? "") : (_islandStage ?? "");
            _islandTimer.Interval = TimeSpan.FromSeconds(IslandAutoCloseSecondsFor(shown));
            _islandTimer.Start();
        }

        private void OnIslandTimerTick(object sender, EventArgs e)
        {
            StopIslandTimer();
            if (_islandHover) return;   // 鼠标还在上面 → 不关
            // 2026-12-27：一次性通知到点就撤掉——否则取链进行中弹的提示会一直挂着（Tick 看到取链未完成就重启定时器，但 _islandStage 还是那条提示）。
            if (_islandStageTransient)
            {
                _islandStage = null;
                _islandStageTransient = false;
                UpdateIslandText();
            }
            // 有**持续**阶段文案（正在检查文件…）→ 别收起来，继续显示
            if (!string.IsNullOrEmpty(_islandStage) && !_islandStageTransient)
            {
                // 2026-12-27：更新包下载完成带「查看」按钮——停留 20 秒后自动淡出，免一直挂着。
                if (!string.IsNullOrEmpty(_islandActionPath)
                    && (DateTime.UtcNow - _islandActionSetUtc) > TimeSpan.FromSeconds(20))
                {
                    HideIsland();
                    return;
                }
                RestartIslandTimer();
                return;
            }
            // 还在顺次取链 → 别收起来，继续显示「正在取链 X/Y」
            if (_islandChainTotal > 0 && _islandChainQueued < _islandChainTotal)
            {
                RestartIslandTimer();
                return;
            }
            HideIsland();
        }


        private void StopIslandTimer()
        {
            if (_islandTimer != null)
            {
                try { _islandTimer.Stop(); } catch { /* DispatcherTimer.Stop 失败没有可泄漏的资源；定时器对象保留复用，下一次 Show 会重新 Start。 */ }
            }
        }


        /// <summary>本次新增任务的总字节数（未知按 0 计）。</summary>
        private static long SumJobBytes(System.Collections.Generic.List<GeZi.DownloadEngine.DownloadJob> jobs)
        {
            if (jobs == null) return 0;
            long sum = 0;
            for (int i = 0; i < jobs.Count; i++)
            {
                var j = jobs[i];
                if (j != null && j.Pending != null && j.Pending.Size > 0) sum += j.Pending.Size;
            }
            return sum;
        }


        /// <summary>顺次取链时刷新灵动岛上的取链进度。</summary>
        private void SetIslandChainProgress(int queued, int total, string verb = null)
        {
            _islandChainQueued = queued;
            _islandChainTotal = total;
            if (verb != null) _islandChainVerb = verb;
            // 进入取链阶段 → 撤掉「正在检查文件…」这类阶段文案
            _islandStage = null;
            _islandStageTransient = false;
            if (Island == null) return;
            try
            {
                // 🚨 目标值一次跳 30，显示值由定时器平滑追上去（用户要求「一个一个涨」）
                _islandTargetQueued = queued;
                if (_islandShownQueued > _islandTargetQueued)
                    _islandShownQueued = _islandTargetQueued;   // 回退（取消/重来）直接对齐
                UpdateIslandText();
                EnsureIslandVisible();
                RestartIslandTimer();
                if (_islandShownQueued < _islandTargetQueued) StartIslandPump();
            }
            catch
            {
                // 目标值已经先写进 _islandTargetQueued；即使这次刷新抛了，30ms 的 PumpIslandQueued 定时器仍在推进并调用 UpdateIslandText。
            }
        }

        /// <summary>取链结束（完成或中断）→ 撤掉灵动岛上的取链进度，让它按常规 2 秒淡出。</summary>
        private void ClearIslandChainProgress()
        {
            _islandChainQueued = 0;
            _islandChainTotal = 0;
            _islandChainVerb = "正在准备直链";
            _islandStage = null;
            _islandStageTransient = false;
            _islandTargetQueued = 0;
            StopIslandPump();
            try
            {
                if (_islandJobs <= 0) HideIsland();
                else
                {
                    // 收尾时把显示数字一次补齐，别停在半路
                    _islandShownQueued = 0;
                    UpdateIslandText();
                    // 2026-12-27：定时器可能已停（上一次 Tick 已 StopIslandTimer）——不重启的话灵动岛会一直挂着。
                    RestartIslandTimer();
                }
            }
            catch
            {
                // 清进度只影响显示；_islandChainQueued/_islandTargetQueued 已在上面清零，HideIsland 与 2 秒定时器会按常规收起。
            }
        }

        private void UpdateIslandText()
        {
            if (IslandText == null) return;
            string text;
            if (!string.IsNullOrEmpty(_islandStage))
            {
                // 阶段文案优先（正在检查文件…）：此时还没有具体数字可报
                text = _islandStage;
            }
            else if (_islandChainTotal > 0 && _islandShownQueued < _islandChainTotal)
            {
                // 🚨 显示的是**平滑爬升后的** _islandShownQueued，不是真实值 _islandChainQueued。
                // 🚨 2026-10-30：已经有文件入队（说明前面的块真的开始下了）时必须双段表达。
                if (_islandJobs > 0)
                {
                    // 2026-11-01（用户反馈「文案不准确，同时执行取链和下载，却只写直链获取」）：
                    // 两个进度都要报 —— 左边是已入队下载的文件数，右边是取链进度。
                    text = "下载中 " + _islandJobs + " · 直链准备 "
                        + _islandShownQueued + "/" + _islandChainTotal;
                }
                else
                {
                    text = _islandChainVerb + "：" + _islandShownQueued + "/" + _islandChainTotal;
                }
            }
            else
            {
                text = "已加入下载队列：" + _islandJobs + " 个文件";
                if (_islandBytes > 0) text += " · " + Util.FormatSize(_islandBytes);
            }
            if (!string.Equals(IslandText.Text, text, StringComparison.Ordinal))
                IslandText.Text = text;
        }


        /// <summary>设置阶段文案（例如「正在检查文件…」）。</summary>
        private void SetIslandStage(string stage)
        {
            string next = string.IsNullOrEmpty(stage) ? null : stage;
            if (_islandOpen && !_islandStageTransient
                && string.Equals(_islandStage, next, StringComparison.Ordinal))
                return;
            _islandStage = next;
            // 走这条老入口的一律是持续阶段（「正在检查文件…」），保持原来的常驻语义。
            _islandStageTransient = false;
            if (Island == null) return;
            try
            {
                UpdateIslandText();
                EnsureIslandVisible();
                RestartIslandTimer();
            }
            catch
            {
                // 阶段文案已先写进 _islandStage，UpdateIslandText 每次 Tick/下次 Set 都会重读它；动画失败只影响这一次滑入。
            }
        }


        /// <summary>2026-12-27：更新包下载进度（持续显示，直到完成/失败/取消）。</summary>
        private void ShowIslandUpdateProgress(UpdateDownloadState s)
        {
            if (Island == null || s == null) return;
            try
            {
                int pct = 0;
                if (s.Total > 0)
                {
                    pct = (int)(s.Done * 100 / s.Total);
                    if (pct < 0) pct = 0;
                    if (pct > 100) pct = 100;
                }
                string text = s.Phase == "resolving"
                    ? "正在查找最新版本…"
                    : "正在下载更新 v" + s.Version + " · " + pct + "%"
                      + (s.Speed > 0 ? " · " + Util.FormatSize((long)s.Speed) + "/s" : "");
                _islandStage = text;
                _islandStageTransient = false;
                _islandActionPath = null;
                if (IslandActionBtn != null) IslandActionBtn.Visibility = Visibility.Collapsed;
                UpdateIslandText();
                EnsureIslandVisible();
                RestartIslandTimer();
            }
            catch
            {
                // 灵动岛进度只是附加显示；失败不影响下载本身。
            }
        }

        /// <summary>2026-12-27：更新包下载完成——显示「查看」按钮，点它定位文件。</summary>
        private void ShowIslandUpdateDone(string path)
        {
            if (Island == null) return;
            try
            {
                _islandStage = "更新包已下载完成";
                _islandStageTransient = false;
                _islandActionPath = path;
                _islandActionSetUtc = DateTime.UtcNow;
                if (IslandActionBtn != null) IslandActionBtn.Visibility = Visibility.Visible;
                UpdateIslandText();
                EnsureIslandVisible();
                RestartIslandTimer();
            }
            catch
            {
                // 灵动岛提示只是附加显示；失败不影响已下载的文件。
            }
        }

        private void OnIslandActionClick(object sender, RoutedEventArgs e)
        {
            string path = _islandActionPath;
            if (!string.IsNullOrEmpty(path))
            {
                try { ShellReveal.Reveal(path); } catch { /* 定位失败不影响已下载的文件。 */ }
            }
            HideIsland();
        }


        /// <summary>弹一条**一次性**轻提示（2 秒后自动淡出，鼠标悬停时暂停）。</summary>
        private void ShowIslandNotice(string notice)
        {
            string next = string.IsNullOrEmpty(notice) ? null : notice;
            if (_islandOpen && _islandStageTransient
                && string.Equals(_islandStage, next, StringComparison.Ordinal))
                return;
            _islandStage = next;
            _islandStageTransient = _islandStage != null;
            if (Island == null) return;
            try
            {
                UpdateIslandText();
                EnsureIslandVisible();
                RestartIslandTimer();
            }
            catch
            {
                // 一条 2 秒轻提示没显示出来不影响任何业务状态；_islandStage 已标 transient，下一次 Set/Show 会覆盖它，岛不会永久挂着。
            }
        }


        /// <summary>续期结果提示：只有失败/失效才提示；成功静默（2026-12-26 用户要求）。</summary>
        private void ShowRenewResultNotice(bool ok, string panName, string detail)
        {
            // 2026-12-26：用户要求——所有网盘续期成功都不给任何提示（灵动岛/软弹窗都不弹），只在失败和失效时提示。
            if (ok)
                return;
            string title = (panName ?? "") + "续期失败";
            string text = string.IsNullOrEmpty(detail) ? "请点「登录账号」重新登录。" : detail;
            RunOnUi(() =>
            {
                try { ShowIslandNotice(title + "：" + text); } catch { /* 灵动岛提示失败不影响续期结果。 */ }
                try { NotifyToast.Show(title, text, null); } catch { /* 软弹窗提示失败不影响续期结果。 */ }
            });
        }


        /// <summary>统一的「需要登录」轻提示（用户 m18669/m18688：所有需登录的提示都改走灵动岛， 不再弹模态框）。</summary>
        private void NoticeNeedLogin(string message, bool goToLogin = true)
        {
            RunOnUi(() =>
            {
                ShowIslandNotice(message);
                if (goToLogin) { try { Tabs.SelectedIndex = 3; } catch { /* 切到登录页只是把用户带过去；提示已在上一行 ShowIslandNotice 显示，页签同步失败不影响登录本身。 */ } }
            });
        }


        /// <summary>把灵动岛上的取链数字从当前显示值平滑推进到目标值。</summary>
        private void PumpIslandQueued()
        {
            if (_islandShownQueued >= _islandTargetQueued)
            {
                StopIslandPump();
                if (_islandShownQueued != _islandTargetQueued)
                {
                    _islandShownQueued = _islandTargetQueued;
                    UpdateIslandText();
                }
                return;
            }
            int gap = _islandTargetQueued - _islandShownQueued;
            // 差距越大步长越大，保证最多 ~6 拍追上（6 × 30ms = 180ms）
            int step = gap <= 2 ? 1 : Math.Max(1, gap / 6);
            _islandShownQueued = Math.Min(_islandTargetQueued, _islandShownQueued + step);
            UpdateIslandText();
            if (_islandShownQueued >= _islandTargetQueued)
                StopIslandPump();
        }


        private void StartIslandPump()
        {
            if (_islandPumpTimer != null) return;
            _islandPumpTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(30)
            };
            _islandPumpTimer.Tick += (s, e) => PumpIslandQueued();
            _islandPumpTimer.Start();
        }


        private void StopIslandPump()
        {
            if (_islandPumpTimer != null)
            {
                try { _islandPumpTimer.Stop(); } catch { /* 停止 30ms 泵定时器没有可泄漏资源；下一行无条件置空，StopIslandPump 可重复调用。 */ }
                _islandPumpTimer = null;
            }
        }


        private void OnIslandGoClick(object sender, RoutedEventArgs e)
        {
            try
            {
                // 双保险：NavList 与 Tabs 是双向同步的，但任一侧的判等分支
                Tabs.SelectedIndex = 1;
                if (NavList != null && NavList.SelectedIndex != 1)
                    NavList.SelectedIndex = 1;
            }
            catch
            {
                // 跳页失败只是没切到任务页；HideIsland 在下一行无条件执行，用户仍可从导航栏进入。
            }
            HideIsland();
        }


        private void OnIslandCloseClick(object sender, RoutedEventArgs e)
        {
            HideIsland();
        }


        private void HideIsland()
        {
            if (Island == null) return;
            try
            {
                _islandOpen = false;
                _islandJobs = 0;
                _islandBytes = 0;
                _islandChainQueued = 0;
                _islandChainTotal = 0;
                _islandStage = null;
                _islandStageTransient = false;
                _islandTargetQueued = 0;
                _islandShownQueued = 0;
                _islandActionPath = null;
                if (IslandActionBtn != null) IslandActionBtn.Visibility = Visibility.Collapsed;
                StopIslandPump();
                StopIslandTimer();

                // 向中间收起：ScaleX 1→0 + 淡出。
                if (IslandScale != null)
                {
                    var shrink = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(150))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
                    };
                    shrink.Completed += (s, e2) =>
                    {
                        try
                        {
                            if (!_islandOpen)
                            {
                                Island.Visibility = Visibility.Collapsed;
                                IslandScale.ScaleX = 1;
                            }
                        }
                        catch
                        {
                            // 淡出动画已把 Opacity 降到 0，即使 Collapsed/缩放没设上岛也不可见；状态字段已在上方清空，下一次 ShowIsland 会重新设 Visible。
                        }
                    };
                    IslandScale.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
                }

                var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(140));
                Island.BeginAnimation(UIElement.OpacityProperty, fade);
            }
            catch
            {
                // BeginAnimation 只在动画/属性非法时抛，这里都是常量；_islandOpen 已置 false，下一次 ShowIsland 会重新 EnsureIslandVisible，不会永久卡住。
            }
        }
    }
}
