// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// ---- 本文件是 MainWindow 的 partial 之一（代码规范化拆分，2026-10-24） ----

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
using GeZi.DownloadEngine.Planning;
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
        /// <summary>🚨🚨 2026-11-07 修「下载途中右键删除并移除，未完成记录还在、续传文件没删掉」： 删除时任务行被 RemoveTaskRow 从 _tasks 移除，SyncPending 的第 ③ 段 「保留磁盘上有、但这…</summary>
        private static readonly Dictionary<string, DateTime> _deletedPendingDests =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        /// <summary>标记某条记录的 Dest 已被用户删除并移除，SyncPending 不再保留它。</summary>
        private static void MarkPendingDeleted(string dest)
        {
            if (string.IsNullOrEmpty(dest)) return;
            lock (_deletedPendingDests)
            {
                // 顺手清掉过期项，集合不会随使用时长无限增长。
                var now = DateTime.UtcNow;
                var expired = _deletedPendingDests
                    .Where(kv => (now - kv.Value).TotalSeconds > 60)
                    .Select(kv => kv.Key).ToList();
                foreach (var k in expired) _deletedPendingDests.Remove(k);
                _deletedPendingDests[dest] = now;
            }
        }

        /// <summary>判断某条磁盘记录是否属于「已被删除并移除」的任务。</summary>
        private static bool WasPendingDeleted(string dest)
        {
            if (string.IsNullOrEmpty(dest)) return false;
            lock (_deletedPendingDests)
            {
                DateTime at;
                if (!_deletedPendingDests.TryGetValue(dest, out at)) return false;
                // 超期后不再拦截：用户可能重新下载同一个路径，那是一条全新任务。
                return (DateTime.UtcNow - at).TotalSeconds <= 60;
            }
        }

        /// <summary>把当前"未完成"的任务（排队/下载/暂停）写进持久化记录， 已完成的从记录里移除。</summary>
        /// <remarks>
        /// 🚨 2026-10-28：这里**必须合并，不能整体覆盖**。
        /// <para>
        /// 原来只遍历 <c>_tasks</c> 就 <c>SetPending(list)</c>，而 <c>_tasks</c> 里**没有**
        /// 那些「启动时弹续传框、用户点了稍后再说」的任务 —— 它们只存在于磁盘记录里。
        /// 于是只要列表发生任何一次增删（<c>_tasks.CollectionChanged</c> 直接挂在这里），
        /// 整份记录就被只含当前可见任务的列表覆盖掉：未完成任务入口消失、
        /// 分片全部变成永远没人回收的孤儿。
        /// </para>
        /// <para>
        /// 现在的语义是「**以 _tasks 为准做增量**」：
        /// ① <c>_tasks</c> 里非终态的任务 → 写入/更新；
        /// ② <c>_tasks</c> 里已经到终态的任务 → 不再写入（等于从记录里删掉）；
        /// ③ 记录里存在、但 <c>_tasks</c> 里**根本没有对应行**的 → 原样保留。
        /// </para>
        /// <para>
        /// ③ 是这次修复的关键：没有对应行不代表任务没了，只代表它这一轮没被载入。
        /// 用 <c>Dest</c> 做键（下载路径由 <c>UniquePath</c> 保证唯一），
        /// 不用 Name —— 同名不同路径的任务是合法的。
        /// </para>
        /// <para>
        /// ⚠️ <c>Cancelling</c> 必须算「非终态」：用户点取消后引擎正在
        /// <c>ClearPartial</c> 清分片，此时强杀进程 → 记录被丢掉、分片却没清完 →
        /// 那几 GB 分片和半截目标文件从此没有任何入口能看到、也永远不会被回收。
        /// </para>
        /// </remarks>
        private void SyncPending()
        {
            // 2026-12-04：包一层计时。它是 UI 线程上最重的一段（遍历任务 + 读写 state.json），
            // 超过 150ms 会记 [慢操作]，卡顿时看门狗会把它带进 [卡顿] 那一行里。
            DiagProbe.Measure("SyncPending", SyncPendingCore);
        }

        /// <summary>批量入队/流式铺占位行期间强制落盘一次，让「未完成」入口立刻出现且可续传。</summary>
        private void FlushPendingNow()
        {
            _pendingSkipped = _pendingSkipLimit;
            _pendingLightSig = -1;
            SyncPending();
        }

        private void SyncPendingCore()
        {
            try
            {
                // 🚨 先算「状态分布」轻量指纹，没变就直接返回。
                int nQueued = 0, nDown = 0, nPaused = 0, nCancel = 0, nWaiting = 0, nPersist = 0;
                foreach (var t in _tasks)
                {
                    if (t == null || t.Job == null || t.Job.SkipPersist) continue;
                    nPersist++;
                    switch (t.State)
                    {
                        case JobState.Queued: nQueued++; break;
                        case JobState.WaitingLink: nWaiting++; break;
                        case JobState.Downloading: nDown++; break;
                        case JobState.Paused: nPaused++; break;
                        case JobState.Cancelling: nCancel++; break;
                    }
                }
                // 🚨 Queued 与 Downloading 合并计数：pending 记录里两者的**内容完全相同**
                long light = ((long)nPersist << 48) | ((long)(nQueued + nDown) << 32)
                    | ((long)nWaiting << 16) | ((long)nPaused << 8) | (long)nCancel;
                if (light == _pendingLightSig)
                    return;
                _pendingLightSig = light;

                // 🚨 顺次取链期间：每块 30 个入队都会让 _tasks.Count 变一次 →
                if (_pendingSuppress > 0 && ++_pendingSkipped < _pendingSkipLimit)
                    return;
                _pendingSkipped = 0;

                var sb = new StringBuilder();
                var list = new List<PendingTask>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // ⚠️ 必须在重建列表**之前**读：SyncPending 每轮都会 new PendingTask，
                List<PendingTask> existing = null;
                try { existing = HistoryStore.GetPending(); }
                catch
                {
                    // HistoryStore.GetPending 读失败会隔离坏文件并返回空表、不会抛；existing 为 null 时创建时间回退为「本次会话新建」，账号指纹由本轮扫描补。
                }
                var createdAtOf = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                // 同一 Dest 已记录的账号指纹（任务归属一经确定就不再变）
                var accountTagOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (existing != null)
                {
                    foreach (var old in existing)
                    {
                        if (old == null || string.IsNullOrEmpty(old.Dest)) continue;
                        if (old.CreatedAtTicks > 0 && !createdAtOf.ContainsKey(old.Dest))
                            createdAtOf[old.Dest] = old.CreatedAtTicks;
                        if (!string.IsNullOrEmpty(old.AccountTag) && !accountTagOf.ContainsKey(old.Dest))
                            accountTagOf[old.Dest] = old.AccountTag;
                    }
                }
                long nowTicks = DateTime.Now.Ticks;

                foreach (var t in _tasks)
                {
                    // 更新包下载不持久化：跨重启续传没有意义，且避免 Pending 信息残缺
                    if (t.Job.SkipPersist)
                        continue;
                    // 🚨🚨 2026-11-14 改：把 Failed 也纳入持久化。
                    // 原来只存 Queued/Downloading/Paused/Cancelling，失败任务**完全不入库**，
                    if (t.State == JobState.Queued || t.State == JobState.WaitingLink
                        || t.State == JobState.Downloading
                        || t.State == JobState.Paused || t.State == JobState.Cancelling
                        || t.State == JobState.Failed)
                    {
                        // 签名里带 Dest：原来只有 Name|State，导致同一任务换了落盘路径
                        sb.Append(t.Name).Append('|').Append(t.State)
                          .Append('|').Append(t.Job.Dest).Append(';');
                        var pi = t.Job.Pending;
                        list.Add(new PendingTask
                        {
                            Name = t.Name,
                            Dest = t.Job.Dest,
                            Url = t.Job.Url,
                            Fid = pi?.Fid,
                            Token = pi?.Token,
                            FromShare = pi?.FromShare ?? false,
                            // 🚨🚨 2026-11-02 修「重启后续传只有 4 条线程」的**真正根因**。
                            // 否则回落到 PendingInfo.Size（取链时拿到的真实大小）。
                            Size = t.Total > 0 ? t.Total : (pi != null ? pi.Size : 0),
                            StreamPlay = true,      // 共写模式已删除，恒可边下边播
                            StreamPlayMode = true,
                            Status = t.StatusText,
                            // 🚨 2026-11-22：失败原因也要落盘。
                            // 原来只写「失败」两个字，用户重开软件只能看到「这条不能续传」，
                            ResumeHint = (t.State == JobState.Failed
                                || (t.State == JobState.Paused && !string.IsNullOrEmpty(t.Error)))
                                ? (t.Error ?? "") : "",
                            // 直链 + 请求头（加密）：断网/取链失败时的兜底，见 LinkSnapshot 的注释。
                            LinkSnapshot = GeZi.Core.Support.LinkSnapshot.Pack(
                                t.Job.Url, t.Job.Cookie, t.Job.Referer,
                                t.Job.UserAgent, t.Job.Origin),
                            // ---- 续传所需（重启后重取链）----
                            PwdId = pi?.PwdId,
                            Stoken = pi?.Stoken,
                            Passcode = pi?.Passcode,
                            RelDir = pi?.RelDir,
                            // 自动重解析分享的上下文（stoken 过期自愈用）
                            StartFid = pi?.StartFid,
                            ShareRelDir = pi?.ShareRelDir,
                            Md5 = pi?.Md5,
                            Sha1 = pi?.Sha1,
                            Sha256 = pi?.Sha256,
                            // 来源网盘：0=夸克。续传时据此选客户端，不能丢。
                            PanKindValue = pi?.PanKind ?? 0,
                            // ==================== 2026-11-03：续传信息补全 ====================
                            Source = (int)ResolvePendingSource(pi),
                            ShareUrl = pi?.ShareUrl,
                            SavedFid = pi?.SavedFid,
                            // 2026-11-05：沿用磁盘上的原始创建时刻，只有全新任务才用现在。
                            // ⚠️ 不能用内联 out 声明（老语言版本不支持），先查再取。
                            CreatedAtTicks = CreatedAtFor(createdAtOf, t.Job.Dest, nowTicks),
                            // 同一个 Dest 已有旧记录时**沿用旧 Tag** —— 任务中途换账号不能改归属，
                            // 否则续传点还在、却已经认不出是谁的下载了。
                            AccountTag = AccountTagFor(accountTagOf, t.Job.Dest, pi),
                        });
                        if (!string.IsNullOrEmpty(t.Job.Dest))
                            seen.Add(t.Job.Dest);
                    }
                }

                // 🚨🚨 2026-11-06 修「全部下完了，右上角还挂着未完成 1」：
                // **Failed 绝不能排除**（2026-11-14 改）：失败任务现在会进 list 持久化，
                var terminalDests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in _tasks)
                {
                    if (t?.Job == null || string.IsNullOrEmpty(t.Job.Dest)) continue;
                    if (t.State == JobState.Completed || t.State == JobState.Cancelled
                        || t.State == JobState.Skipped)
                        terminalDests.Add(t.Job.Dest);
                }

                // ③ 保留磁盘上有、但这一轮没进 _tasks 的记录。
                if (existing != null)
                {
                    foreach (var old in existing)
                    {
                        if (old == null) continue;
                        if (string.IsNullOrEmpty(old.Dest)) continue;
                        if (seen.Contains(old.Dest)) continue;
                        // 用户明确「删除并移除」过 → 无论磁盘记录状态如何，一律不再捡回来。
                        // （2026-11-07 实测：删完又冒出「已暂停」，state.json 残留一条）
                        if (WasPendingDeleted(old.Dest)) continue;
                        // 对应任务已经终态 → 这条待续记录已无意义，丢弃。
                        if (terminalDests.Contains(old.Dest)) continue;
                        // 同一份记录里也不能出现两条相同 Dest（历史脏数据兜底）
                        if (!seen.Add(old.Dest)) continue;
                        list.Add(old);
                    }
                }

                string sig = sb.ToString();
                // 记录条数也要进签名：③ 那部分变化不会体现在 sb 里，
                // 不带上就会「保留了新记录但签名没变 → 不写盘」。
                if (existing != null && existing.Count != list.Count)
                    sig += "#" + list.Count;
                // 🚨 2026-11-06：有任务刚进入终态时，必须强制写一次盘。
                // 否则「本轮清空了非终态任务、但磁盘旧记录被 ③ 排除掉」这种变化
                if (terminalDests.Count > 0)
                    sig += "#T" + terminalDests.Count;
                if (sig == _pendingSig)
                    return;
                _pendingSig = sig;
                HistoryStore.SetPending(list);
                // 2026-11-04：静音机制已整体废弃（见 Settings.PendingReminderMuted 的注释），
                // 这里不再需要「指纹比对 → 清静音」那段逻辑，直接刷新入口即可。
                RefreshPendingEntry();
            }
            catch
            {
                // 不能静默（写盘失败已有 [state] Detail，但 _pendingSig 在写盘前就更新，同指纹会被早退吞掉、不再重试）：应让 SetPending 返回 bool 并仅在成功后更新 _pendingSig。
            }
        }

        /// <summary>查这条任务的原始创建时刻；磁盘上没有（= 本次会话新建）才用当前时间。</summary>
        private static long CreatedAtFor(Dictionary<string, long> map, string dest, long nowTicks)
        {
            long born;
            if (!string.IsNullOrEmpty(dest) && map.TryGetValue(dest, out born) && born > 0)
                return born;
            return nowTicks;
        }

        /// <summary>算出这条任务应当记录的「账号指纹」。</summary>
        private string AccountTagFor(Dictionary<string, string> oldTags, string dest, PendingInfo pi)
        {
            string tag;
            if (!string.IsNullOrEmpty(dest) && oldTags.TryGetValue(dest, out tag) && !string.IsNullOrEmpty(tag))
                return tag;
            if (pi != null && !string.IsNullOrEmpty(pi.AccountTag))
                return pi.AccountTag;
            try
            {
                // 这条任务来自哪家网盘就用哪家的凭证算指纹（不能一律用夸克 Cookie）。
                // 🚨 走 ComputeAccountTag 而不是直接 StableCookieFingerprint：
                PanKind kind = pi != null ? (PanKind)pi.PanKind : _panAccount.ActiveKind;
                return ComputeAccountTag((int)kind);
            }
            catch { return ""; }
        }

        private void ShowPendingOnStartup()
        {
            List<PendingTask> all;
            try { all = HistoryStore.GetPending(); }
            catch { return; }
            if (all == null || all.Count == 0)
                return;

            foreach (var p in all)
            {
                LogDetail("  - " + p.Name + "  [" + (p.Status ?? "") + "]"
                    + (string.IsNullOrEmpty(p.ResumeHint) ? "" : "  " + p.ResumeHint));
            }

            var resumable = all.Where(p => p != null && p.CanResume).ToList();
            var notResumable = all.Where(p => p == null || !p.CanResume).ToList();

            var dlg = new Window
            {
                Owner = this,
                Title = "未完成的任务",
                // 2026-12-06（用户要求彻底重构）：固定尺寸，高度按内容算。
                ResizeMode = ResizeMode.NoResize,
            };
            DialogChrome.StyleWindow(dlg, 520, 420);
            // 2026-12-26（用户：「未完成的任务窗口太丑，要大幅改好看」）：
            // 与「下载历史」同一套：整窗一色（DialogBg + 强描边），列表行是白底圆角卡片。
            DialogChrome.SetWindowSurface(dlg, "DialogBgBrush", "BorderBrushStrong");

            var root = DialogChrome.DialogRoot();
            // 四行：统计条 / 分隔线 / 列表(自适应，封顶可滚动) / 按钮区
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // 标题已画在自绘标题栏里（2026-10-26），内容区不再重复。

            // 统计条：把「共几个 / 可续传几个 / 已勾选几个」集中成一行小字。
            // 原来这些数字散落在说明文字里，用户勾选时看不出"我到底选了几个"。
            var statText = new TextBlock
            {
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };
            statText.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");

            // 全选改成无边框文字按钮：它是辅助操作，不该和主按钮抢重量，
            // 也不该在一个已经很紧的统计行里多一个描边盒子。
            var selAllTop = new Button
            {
                Content = "全选",
                FontSize = 12,
                Padding = new Thickness(10, 4, 10, 4),
                ToolTip = "勾上所有可续传的任务",
            };
            var ghostStyle = TryFindResource("GhostButton") as Style;
            if (ghostStyle != null) selAllTop.Style = ghostStyle;
            DockPanel.SetDock(selAllTop, Dock.Right);

            var statRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            statRow.Children.Add(selAllTop);
            statRow.Children.Add(statText);
            Grid.SetRow(statRow, 0);
            root.Children.Add(statRow);

            // 工具栏与列表之间的 1px 分隔线（与下载历史一致）。
            var topDivider = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 10) };
            topDivider.SetResourceReference(Border.BackgroundProperty, "BorderBrushSoft");
            Grid.SetRow(topDivider, 1);
            root.Children.Add(topDivider);

            // 「续传界面的文件前面有个对勾太误导人了，
            var wrappers = new List<PendingRow>();
            foreach (var p in all) wrappers.Add(new PendingRow(p));

            // 2026-11-05：按「今天 / 昨天 / 更早」分组。
            var sorted = wrappers
                .OrderBy(w => w.DateGroupOrder)
                .ThenByDescending(w => w.CreatedAtTicks)
                .ToList();
            // 只按「DateGroup」一层分组；组间顺序由 sorted 的顺序决定
            // （ListCollectionView 按首次出现的分组键排组，sorted 已按 DateGroupOrder 排好）。
            var groupedView = new ListCollectionView(sorted);
            groupedView.GroupDescriptions.Add(new PropertyGroupDescription("DateGroup"));

            // 「全选」已在统计条右侧（selAllTop），这里不再重复造一个。
            var selAll = selAllTop;
            var resumeBtn = DialogChrome.PrimaryButton("继续下载");
            var discardBtn = DialogChrome.SecondaryButton("丢弃这些任务");
            var closeBtn = DialogChrome.SecondaryButton("稍后再说");
            // 主按钮加宽、加重 —— 用户来这个窗口的唯一目的就是「继续下载」，
            // 它必须是视觉上最突出的那个（原来四个按钮等宽等重，主次全无）。
            resumeBtn.MinWidth = 120;
            resumeBtn.FontWeight = FontWeights.SemiBold;
            discardBtn.Foreground = TryFindResource("DangerBrush") as Brush;

            // 用 ListBox + 复选（ItemsSource 为包装对象，便于双向绑定 IsChecked）
            var box = new ListBox
            {
                SelectionMode = SelectionMode.Single,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(4),
                // 2026-12-26：不让 ListBox 自动把第一项同步成 CurrentItem（否则第一行一打开就是浅蓝选中底）。
                IsSynchronizedWithCurrentItem = false,
            };
            var plainStyle = TryFindResource("PlainListBox") as Style;
            if (plainStyle != null) box.Style = plainStyle;
            // 行容器换成卡片样式（圆角 + 悬停 + 选中主色淡底），
            // 不再用 WPF 默认的系统蓝矩形选中框。
            var rowStyle = TryFindResource("PendingListItem") as Style;
            if (rowStyle != null) box.ItemContainerStyle = rowStyle;
            box.Padding = new Thickness(2);
            box.Background = Brushes.Transparent;
            // 2026-12-06：列表高度封顶（约 6 行），超出自己滚动；
            // 配合窗口按内容取高，一条任务就是一个小弹窗，十条也不会撑成全屏。
            box.MaxHeight = 320;
            // ⚠️ **必须**给 ItemTemplate：ListBox 的项没有模板时会调 ToString()，
            box.ItemTemplate = BuildPendingRowTemplate();
            // ⚠️ 一旦设了 ItemsSource 就不能再往 box.Items 里 Add（会抛
            // 「使用 ItemsSource 时操作无效」），所以这里必须整体替换。
            box.ItemsSource = groupedView;

            // 分组标题样式：一行小字 + 向右延伸的细分隔线，不抢文件行的视觉重量。
            // GroupStyle 的 HeaderTemplate 里 Name 就是分组键（DateGroup）。
            var groupStyle = new GroupStyle();
            var headerTemplate = new DataTemplate();
            var headerPanel = new FrameworkElementFactory(typeof(DockPanel));
            headerPanel.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 10, 4, 6));
            var nameFactory = new FrameworkElementFactory(typeof(TextBlock));
            nameFactory.SetBinding(TextBlock.TextProperty, new Binding("Name"));
            nameFactory.SetValue(TextBlock.FontSizeProperty, 11.5);
            nameFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            nameFactory.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            nameFactory.SetValue(DockPanel.DockProperty, Dock.Left);
            headerPanel.AppendChild(nameFactory);
            var headerLine = new FrameworkElementFactory(typeof(Border));
            headerLine.SetValue(FrameworkElement.HeightProperty, 1.0);
            headerLine.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            headerLine.SetValue(FrameworkElement.MarginProperty, new Thickness(10, 0, 0, 0));
            headerLine.SetResourceReference(Border.BackgroundProperty, "BorderBrushSoft");
            headerPanel.AppendChild(headerLine);
            headerTemplate.VisualTree = headerPanel;
            groupStyle.HeaderTemplate = headerTemplate;
            box.GroupStyle.Add(groupStyle);

            // 2026-11-02 用户反馈「双击不能选中文件」：
            // 必须判 e.OriginalSource：点中复选框本身时不要重复翻转（会翻两次等于没翻）。
            box.PreviewMouseLeftButtonDown += (s2, e2) =>
            {
                try
                {
                    if (FindAncestorCheckBox(e2.OriginalSource as DependencyObject) != null)
                        return;

                    var row = ResolvePendingRow(box, e2.OriginalSource as DependencyObject);
                    if (row == null || !row.CanResume) return;

                    row.IsChecked = !row.IsChecked;
                    e2.Handled = true;
                }
                catch
                {
                    // 整行点击只是翻转内存里的 IsChecked；异常时保持原勾选，用户仍可点复选框本身，「继续下载」按钮会按当前勾选重新收集。
                }
            };

            // 2026-12-05 用户要求：不要「灰壳套白卡」，按下载历史那套来——
            // 整窗一色，列表直接铺在弹窗底色上，行自带圆角底与悬停/选中反馈。
            Grid.SetRow(box, 2);
            root.Children.Add(box);

            // 🚨 2026-11-01：「全选可续传」已经在统计条右侧（selAllTop），
            // **绝不能**再塞进按钮行 —— 同一个 WPF 元素不能有两个父容器，
            var btns = new Grid();
            btns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            btns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            btns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            btns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Grid.SetColumn(discardBtn, 0);
            btns.Children.Add(discardBtn);

            closeBtn.Margin = new Thickness(0, 0, 8, 0);
            Grid.SetColumn(closeBtn, 2);
            btns.Children.Add(closeBtn);

            Grid.SetColumn(resumeBtn, 3);
            btns.Children.Add(resumeBtn);

            var footer = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
            var divider = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 14) };
            divider.SetResourceReference(Border.BackgroundProperty, "BorderBrushSoft");
            footer.Children.Add(divider);
            footer.Children.Add(btns);
            Grid.SetRow(footer, 3);
            root.Children.Add(footer);

            dlg.Content = root;

            // 2026-12-06：窗口高度按内容算（一条任务就是一个小弹窗）。
            DialogChrome.FitToContent(dlg, root, 520);

            // 「没勾任何文件时『继续下载』是灰的，用不了」。
            Action syncResumeBtn = () =>
            {
                int picked = wrappers.Count(w => w.IsChecked && w.CanResume);
                resumeBtn.IsEnabled = picked > 0;
                // 按钮文案带上数量，用户一眼知道"我这一下会续几个"
                resumeBtn.Content = picked > 0 ? "继续下载 (" + picked + ")" : "继续下载";
                // 统计条：共 / 可续传 / 已勾选
                // 🚨 2026-11-03：不可续传的数量也点出来，用户一眼知道「有几条需要处理」。
                int total = wrappers.Count;
                int okCnt = wrappers.Count(w => w.CanResume);
                int badCnt = total - okCnt;
                statText.Text = badCnt > 0
                    ? string.Format("共 {0} 个任务 · 可续传 {1} 个 · 需处理 {2} 个 · 已勾选 {3} 个",
                        total, okCnt, badCnt, picked)
                    : string.Format("共 {0} 个任务 · 可续传 {1} 个 · 已勾选 {2} 个",
                        total, okCnt, picked);
            };
            foreach (var w in wrappers)
            {
                w.PropertyChanged += (s, e) =>
                {
                    if (e.PropertyName == nameof(PendingRow.IsChecked)) syncResumeBtn();
                };
            }
            syncResumeBtn();

            bool doResume = false;
            bool doDiscard = false;

            selAll.Click += (s, e) =>
            {
                foreach (var w in wrappers)
                    if (w.CanResume) w.IsChecked = true;
            };
            resumeBtn.Click += (s, e) => { doResume = true; dlg.DialogResult = true; };
            discardBtn.Click += (s, e) => { doDiscard = true; dlg.DialogResult = true; };
            closeBtn.Click += (s, e) => { dlg.DialogResult = false; };

            // 默认**一个都不勾**（原来是"全部设 false"，效果一样，但写在这里容易被
            // 误读成"有默认勾选"）。勾选完全交给用户，按钮状态跟着走。
            syncResumeBtn();

            dlg.ShowDialog();

            // 弹窗关掉后立刻刷新「未完成」入口：用户选了续传/丢弃，计数要跟着变；
            // 点了「稍后再说」则入口继续留着，随时能再打开（见 OnOpenPendingEntry）。
            RefreshPendingEntry();

            if (doDiscard)
            {
                // 2026-12-26：丢弃前先取消并移除正在续传的任务——旧版只删文件+清记录，
                // 任务还在 _tasks 里继续跑：文件被占用删不掉，且 SyncPending 会把记录重新写回（用户反馈「丢弃没成功」）。
                var discardDests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in all)
                {
                    if (p != null && !string.IsNullOrEmpty(p.Dest))
                        discardDests.Add(p.Dest);
                }
                var liveRows = new List<TaskItem>();
                foreach (var t in _tasks)
                {
                    if (t?.Job == null || string.IsNullOrEmpty(t.Job.Dest)) continue;
                    if (!discardDests.Contains(t.Job.Dest)) continue;
                    liveRows.Add(t);
                }
                foreach (var t in liveRows)
                {
                    MarkPendingDeleted(t.Job.Dest);
                    try { t.Job.CancelJob(); } catch { /* 取消失败仍移除任务行并清记录，残留由下次启动清扫兜底 */ }
                    RemoveTaskRow(t);
                }
                // 等下载器释放文件句柄（取消是异步的）。
                if (liveRows.Count > 0)
                {
                    try { Thread.Sleep(600); } catch { /* 等待句柄释放，休眠被中断不影响后续清理 */ }
                }

                // 于是"删失败"和"删成功"在日志里长得一模一样 —— 用户报的正是
                // "删没删不知道"。现在分开统计成功/失败，并把失败情况写进日志。
                int n = 0, failed = 0;
                long freed = 0;
                var roots = AllPartsRoots();
                foreach (var p in all)
                {
                    if (p == null) continue;
                    bool anyFail = false;
                    try
                    {
                        // 🚨 2026-10-28：先看有没有分片残留，再决定要不要动目标文件。
                        bool hasParts = false;
                        var partials = new List<string>();
                        foreach (string path in PartsPaths.EnumeratePartialPaths(p.Dest, roots))
                        {
                            if (!Directory.Exists(path) && !File.Exists(path)) continue;
                            hasParts = true;
                            partials.Add(path);
                        }

                        // 2026-12-26：取消后句柄释放有延迟，删不掉就重试几次（最多约 2 秒）。
                        for (int attempt = 0; attempt < 8; attempt++)
                        {
                            anyFail = false;
                            foreach (string path in partials)
                            {
                                if (attempt == 0) freed += PathSizeSafe(path);
                                TryDeletePath(path);
                                if (Directory.Exists(path) || File.Exists(path)) anyFail = true;
                            }

                            // 目标文件本身（仅当确认为半成品时才删）
                            if (!string.IsNullOrEmpty(p.Dest) && File.Exists(p.Dest))
                            {
                                if (hasParts)
                                {
                                    if (attempt == 0) freed += PathSizeSafe(p.Dest);
                                    try { File.Delete(p.Dest); } catch { /* 删除失败由紧随其后的 File.Exists 复核计入 anyFail，最终汇总提示用户哪些没删掉，这里不重复处理。 */ }
                                    if (File.Exists(p.Dest)) anyFail = true;
                                }
                                else
                                {
                                    LogDetail("[" + (p.Name ?? "?") + "] 没有未完成的下载记录，目标文件可能是已下完的成品，保留不动："
                                        + p.Dest);
                                }
                            }
                            if (!anyFail) break;
                            try { Thread.Sleep(250); } catch { break; }
                        }
                    }
                    catch { anyFail = true; }

                    if (anyFail) failed++;
                    else n++;
                }
                HistoryStore.ClearPending();
                _pendingSig = null;
                _pendingLightSig = -1;   // 同时作废轻量指纹，否则下次 SyncPending 会误判「没变化」
                Log(failed == 0
                    ? string.Format("已丢弃 {0} 个未完成任务，本地残留已清理（释放 {1}），网盘文件保留。",
                        n, Util.FormatSize(freed))
                    : string.Format("已丢弃 {0} 个未完成任务（释放 {1}）；其中 {2} 个有文件正被占用未能删除，"
                        + "下次启动的自动清扫会兜底回收。网盘文件保留。",
                        n + failed, Util.FormatSize(freed), failed));
                // 🚨🚨 2026-11-04 修「点了丢弃，未完成图标还在」：
                // ⇒ 清空记录之后必须**立刻再刷一次**。
                RefreshPendingEntry();
                return;
            }

            if (!doResume)
            {
                // 2026-11-04（用户明确要求）：用户选了「稍后再说」/右上角 × ——
                Log("未完成的任务已保留，随时可点右上角「未完成」继续（进度记录在，会自然续传）。");
                RefreshPendingEntry();
                return;
            }

            var chosen = wrappers.Where(w => w.IsChecked && w.CanResume)
                                 .Select(w => w.Task).ToList();
            if (chosen.Count == 0)
            {
                Log("没有勾选任何可续传的任务。");
                return;
            }

            if (chosen.Count > ConfirmThreshold)
            {
                var ans = AppDialog.Show(this,
                    string.Format("将续传 {0} 个任务，会一次性发出相应数量的取链请求。\n\n确认继续吗？",
                        chosen.Count),
                    "确认续传", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
                if (ans != MessageBoxResult.Yes)
                {
                    Log("已取消批量续传。");
                    return;
                }
            }

            Log(string.Format("开始续传 {0} 个任务…", chosen.Count));
            Tabs.SelectedIndex = 1;
            _ = ResumePendingBatchAsync(chosen);
        }

        /// <summary>刷新任务页右上角的「未完成 N」入口。</summary>
        private void RefreshPendingEntry()
        {
            // 2026-12-26：任务页延迟创建——启动时自动弹窗还没建任务页，旧版这里直接 NRE（日志「未完成任务提示打开失败」）。
            if (_tasksPage == null || _tasksPage.PendingEntryBtn == null)
                return;
            // SyncPending 也可能从后台线程进来，UI 更新统一回主线程。
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(RefreshPendingEntry));
                return;
            }

            int count = 0;
            try
            {
                var all = HistoryStore.GetPending();
                if (all != null) count = all.Count;
            }
            catch { count = 0; }

            // 🚨🚨 2026-11-04（用户第二次报同一问题后彻底改正）：
            // ⇒ 正确语义：**「稍后再说」只是这次先不续，入口必须留着**，随时能点回去。
            if (count <= 0)
            {
                _tasksPage.PendingEntryBtn.Visibility = Visibility.Collapsed;
                // 红点角标一起收起 —— 没任务时不该还挂着一个红点。
                if (_tasksPage.PendingBadge != null) _tasksPage.PendingBadge.Visibility = Visibility.Collapsed;
                return;
            }

            // 2026-11-01：文案固定「未完成」，数量进右上角红点角标（更醒目、更紧凑）。
            // PendingEntryText 保留（XAML 里已改成固定文字），这里不再拼数字。
            _tasksPage.PendingEntryBtn.Visibility = Visibility.Visible;

            if (_tasksPage.PendingBadge != null)
            {
                _tasksPage.PendingBadge.Visibility = Visibility.Visible;
                if (_tasksPage.PendingBadgeText != null)
                    _tasksPage.PendingBadgeText.Text = count > 99 ? "99+" : count.ToString();
            }
        }

        /// <summary>点「未完成 N」重新打开续传界面（与启动时那个弹窗是同一个）。</summary>
        internal void OnOpenPendingEntry(object sender, RoutedEventArgs e)
        {
            ShowPendingOnStartup();
        }

        /// <summary>续传列表的行模板：复选框 + 文件名/副标题（两行）+ 右侧状态圆点。</summary>
        private DataTemplate BuildPendingRowTemplate()
        {
            // 2026-12-26（用户：「未完成的任务窗口太丑，要大幅改好看」）：
            // 参照「下载历史」的行：左复选框 / 中两行文字（文件名 + 大小·上次失败）/ 右状态圆点 + 文字。
            var root = new FrameworkElementFactory(typeof(DockPanel));
            root.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 0, 0));

            // ① 复选框（自绘圆角方框 + 主色勾）
            var cb = new FrameworkElementFactory(typeof(CheckBox));
            var st = TryFindResource("PendingCheckBox") as Style;
            if (st != null) cb.SetValue(FrameworkElement.StyleProperty, st);
            else
            {
                var fallback = TryFindResource("AppCheckBox") as Style;
                if (fallback != null) cb.SetValue(FrameworkElement.StyleProperty, fallback);
            }
            cb.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            cb.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 12, 0));
            cb.SetBinding(UIElement.IsEnabledProperty,
                new Binding("CanResume") { Mode = BindingMode.OneWay });
            cb.SetBinding(ToggleButton.IsCheckedProperty,
                new Binding("IsChecked")
                {
                    Mode = BindingMode.TwoWay,
                    UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
                });
            cb.SetValue(DockPanel.DockProperty, Dock.Left);
            root.AppendChild(cb);

            // ② 右侧状态：圆点 + 文字（可续传 = 绿点，需处理 = 橙点 + 原因）
            var status = new FrameworkElementFactory(typeof(StackPanel));
            status.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
            status.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            status.SetValue(FrameworkElement.MarginProperty, new Thickness(12, 0, 0, 0));
            status.SetValue(DockPanel.DockProperty, Dock.Right);

            var dot = new FrameworkElementFactory(typeof(System.Windows.Shapes.Ellipse));
            dot.SetValue(FrameworkElement.WidthProperty, 6.0);
            dot.SetValue(FrameworkElement.HeightProperty, 6.0);
            dot.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            dot.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 6, 0));
            dot.SetBinding(System.Windows.Shapes.Shape.FillProperty, new Binding("StatusBrush"));
            status.AppendChild(dot);

            var statusTb = new FrameworkElementFactory(typeof(TextBlock));
            statusTb.SetValue(TextBlock.FontSizeProperty, 11.5);
            statusTb.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            statusTb.SetBinding(TextBlock.TextProperty, new Binding("StatusText"));
            statusTb.SetBinding(TextBlock.ForegroundProperty, new Binding("StatusBrush"));
            status.AppendChild(statusTb);

            root.AppendChild(status);

            // ③ 中间：文件名（主）+ 大小 · 上次失败（次）
            var text = new FrameworkElementFactory(typeof(StackPanel));
            text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);

            var nameTb = new FrameworkElementFactory(typeof(TextBlock));
            nameTb.SetValue(TextBlock.FontSizeProperty, 13.0);
            nameTb.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
            nameTb.SetValue(TextBlock.TextWrappingProperty, TextWrapping.NoWrap);
            nameTb.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            nameTb.SetBinding(TextBlock.TextProperty, new Binding("FileName"));
            nameTb.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            text.AppendChild(nameTb);

            var subTb = new FrameworkElementFactory(typeof(TextBlock));
            subTb.SetValue(TextBlock.FontSizeProperty, 12.0);
            subTb.SetValue(TextBlock.MarginProperty, new Thickness(0, 3, 0, 0));
            subTb.SetValue(TextBlock.TextWrappingProperty, TextWrapping.NoWrap);
            subTb.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            subTb.SetBinding(TextBlock.TextProperty, new Binding("SubText"));
            subTb.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
            text.AppendChild(subTb);

            root.AppendChild(text);

            // 整行挂 ToolTip：完整原因 + 下一步（行内放不下长文案）
            root.SetBinding(FrameworkElement.ToolTipProperty, new Binding("TipText"));

            return new DataTemplate { VisualTree = root };
        }

        /// <summary>把一段 UI 操作切回主线程执行（已在主线程则直接执行）。</summary>
        /// <summary>从点击源往上找最近的 CheckBox（判断这次点击是不是点在复选框上）。</summary>
        private static System.Windows.Controls.CheckBox FindAncestorCheckBox(DependencyObject node)
        {
            while (node != null)
            {
                var cb = node as System.Windows.Controls.CheckBox;
                if (cb != null) return cb;
                node = System.Windows.Media.VisualTreeHelper.GetParent(node);
            }
            return null;
        }

        /// <summary>从点击源解析出它所在的那一行（PendingRow）。</summary>
        private static PendingRow ResolvePendingRow(ListBox box, DependencyObject src)
        {
            if (box == null || src == null) return null;

            // ① 先看点击源自己的 DataContext（最常见的路径：点到 TextBlock / Border）
            var fe = src as FrameworkElement;
            if (fe != null && fe.DataContext is PendingRow)
                return fe.DataContext as PendingRow;

            // ② 再往上找 ListBoxItem 容器
            try
            {
                var item = ItemsControl.ContainerFromElement(box, src) as ListBoxItem;
                if (item != null) return item.DataContext as PendingRow;
            }
            catch
            {
                // ContainerFromElement 拿不到容器时，下面 ③ 还会沿可视树逐层找 DataContext；三条路径都不命中才返回 null，行点击不会因此误判。
            }

            // ③ 最后沿可视树向上逐层试 DataContext
            var node = src;
            while (node != null)
            {
                var el = node as FrameworkElement;
                if (el != null && el.DataContext is PendingRow)
                    return el.DataContext as PendingRow;
                node = System.Windows.Media.VisualTreeHelper.GetParent(node);
            }
            return null;
        }

        private void RunOnUi(Action action)
        {
            if (action == null) return;
            try
            {
                if (Dispatcher.CheckAccess())
                {
                    action();
                }
                else
                {
                    Dispatcher.Invoke(action);
                }
            }
            catch
            {
                // UI 更新失败不能反过来打断续传主流程
            }
        }

    }
}
