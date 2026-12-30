// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// MainWindow partial（拆分自 MainWindow.Pending.cs）：断点续传恢复、取链与任务提交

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
        // ---------------- 任务管理 ----------------

        /// <summary>工具栏那个合并后的「暂停全部 / 恢复全部」按钮 —— 按当前任务状态决定做什么。</summary>
        /// <remarks>
        /// 用户反馈「暂停全部和恢复全部可以弄成一个按钮」。原来两个独立按钮
        /// 在任何时刻都只有一个是"有意义"的（没在下载时点「暂停全部」什么也不会发生），
        /// 合并成一个会自己换文案/图标的按钮更省地方也更清楚。
        /// </remarks>
        internal void OnPauseAllOrResume(object sender, RoutedEventArgs e)
        {
            bool anyRunning = _tasks.Any(t => t.State == JobState.Downloading || t.State == JobState.Queued);
            if (anyRunning)
            {
                foreach (var t in _tasks)
                {
                    if (t.State == JobState.Downloading || t.State == JobState.Queued)
                    {
                        t.Job.PauseJob();
                        // 与单个暂停同理：先置标志再改状态，否则进度上报会把 Paused 覆盖掉
                        t.PauseRequested = true;
                        t.State = JobState.Paused;
                    }
                }
            }
            else
            {
                foreach (var t in _tasks)
                {
                    if (t.State == JobState.Paused)
                    {
                        t.PauseRequested = false;
                        t.Job.ResumeJob();
                        t.State = JobState.Downloading;
                    }
                }
            }
            UpdatePauseAllButton(force: true);
        }

        private void OnTaskResume(object sender, RoutedEventArgs e)
        {
            foreach (var t in TasksFromMenu(sender)) ResumeTask(t);
        }

        /// <summary>恢复单个任务（右键菜单与行内按钮共用）。</summary>
        private void ResumeTask(TaskItem t)
        {
            if (t == null) return;
            if (t.State == JobState.Paused && string.IsNullOrEmpty(t.Error))
            {
                t.PauseRequested = false;   // 先清标志，否则会继续忽略核心的 Downloading
                t.Job.ResumeJob();
                t.State = JobState.Downloading;
                Log("已恢复: " + t.Name);
            }
            else if (t.State == JobState.Failed
                || (t.State == JobState.Paused && !string.IsNullOrEmpty(t.Error)))
            {
                // 2026-12-28：未完成/可继续任务重新排队，从断点接着下；不显示「失败」标签。
                RetryFailedTask(t);
            }
            else
            {
                Log("该任务当前状态不可恢复（" + t.StatusText + "）");
            }
        }

        /// <summary>把一条失败任务重新排队，从断点接着下。</summary>
        private void RetryFailedTask(TaskItem t, bool manual = true)
        {
            if (t?.Job == null) return;

            // 手动重试 = 用户亲自在盯这条任务，自动重试的轮数从头算
            // （否则「手动试过一次」会把自动重试的额度吃掉）。
            // 2026-12-26：自动重试（manual=false）不清零轮数，否则 MaxRounds 形同虚设 → 无限循环。
            t.FailedAtUtc = DateTime.MinValue;
            if (manual && t.Job.Dest != null)
                _autoRetryRoundsByDest.Remove(t.Job.Dest);
            string dest = t.Job.Dest;
            string name = t.Name;

            // 先从界面上摘掉旧的失败行：等一会儿新行会以「排队中」重新出现。
            // ⚠️ 必须在异步之前摘，否则用户会看到「失败」和「排队中」两行并存。
            RemoveTaskRow(t);

            List<PendingTask> all = null;
            try { all = HistoryStore.GetPending(); }
            catch
            {
                // GetPending 内部已降级为空表不会抛；target 为 null 时走 ResumeTaskByUrl，明确提示用户回浏览页重新点下载，不会静默不动。
            }
            PendingTask target = null;
            if (all != null && !string.IsNullOrEmpty(dest))
            {
                foreach (var p in all)
                {
                    if (p == null || string.IsNullOrEmpty(p.Dest)) continue;
                    if (string.Equals(p.Dest, dest, StringComparison.OrdinalIgnoreCase))
                    {
                        target = p;
                        break;
                    }
                }
            }

            if (target == null)
            {
                // 没有待续传记录 → 只能从头来。仍然给用户一个明确出路。
                Log("该任务没有可续传的进度记录，将重新下载：" + name);
                ResumeTaskByUrl(t);
                return;
            }

            Log("重试下载：" + name + "（从已下载的部分继续，不会重下）");
            // 走与「未完成」入口完全相同的续传链路。
            // ⚠️ 不 await：它内部有大量异步 I/O，UI 线程不能等；它自己会回主线程更新界面。
            _ = ResumePendingBatchAsync(new List<PendingTask> { target });
        }

        /// <summary>没有待续传记录时的兜底：明确告诉用户下一步怎么做。</summary>
        private void ResumeTaskByUrl(TaskItem t)
        {
            string name = t?.Name ?? "";
            Log("该任务没有可续传的进度记录，无法自动重试：" + name);
            AppDialog.Show(this,
                "这条任务没有留下可续传的进度记录（可能是旧版本创建的失败任务）。\n\n"
                + "请回到浏览页重新点一次「下载」，会从头开始。",
                "无法重试",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        /// <summary>清理**孤儿续传记录**（T24，2026-12-04）：目标文件对应的任务已经不存在、 且 30 天没有动过的 `.geziresume`。</summary>
        private void SweepOrphanResumeFiles()
        {
            string outDir;
            try { outDir = EffectiveOutDir(); }
            catch { return; }
            if (string.IsNullOrWhiteSpace(outDir)) return;

            // UI 线程先把「已知任务」快照下来，后台线程只读这份快照。
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var t in _tasks)
                {
                    string d = t?.Job?.Dest;
                    if (!string.IsNullOrEmpty(d)) known.Add(d);
                }
                var pending = HistoryStore.GetPending();
                if (pending != null)
                {
                    foreach (var p in pending)
                    {
                        if (p != null && !string.IsNullOrEmpty(p.Dest)) known.Add(p.Dest);
                    }
                }
            }
            catch
            {
                // 这里的快照构建不会因读盘失败抛（GetPending 内部降级为空表）；即便异常，清理还有「30 天未动 + 只扫顶层 + 移入回收站可还原」三重闸门。
            }

            var th = new Thread(() =>
            {
                try
                {
                    if (!Directory.Exists(outDir)) return;

                    var orphans = new List<string>();
                    foreach (string f in Directory.GetFiles(outDir, "*.geziresume"))
                    {
                        string dest = f.Substring(0, f.Length - ".geziresume".Length);
                        if (known.Contains(dest)) continue;

                        DateTime mtime;
                        try { mtime = File.GetLastWriteTimeUtc(f); } catch { continue; }
                        if ((DateTime.UtcNow - mtime).TotalDays < 30) continue;   // 30 天以内不碰

                        orphans.Add(f);
                    }

                    if (orphans.Count == 0) return;

                    LogFromWorker(string.Format(
                        "发现 {0} 个超过 30 天、且没有对应任务的续传记录，将移入回收站（可在回收站还原）：",
                        orphans.Count));
                    foreach (string f in orphans)
                        LogFromWorker("  - " + Path.GetFileName(f));

                    int moved = 0, failed = 0;
                    foreach (string f in orphans)
                    {
                        if (GeZi.Core.Support.RecycleBin.TryDelete(f)) moved++;
                        else failed++;
                    }

                    LogFromWorker(string.Format(
                        "续传记录清理完成：移入回收站 {0} 个{1}。",
                        moved,
                        failed > 0 ? "，失败 " + failed + " 个（被占用或权限不足，下次启动再试）" : ""));
                }
                catch (Exception ex)
                {
                    LogFromWorker("清理孤儿续传记录时出错：" + ex.Message);
                }
            });
            th.IsBackground = true;
            th.Name = "gezi-orphan-resume-sweep";
            th.Start();
        }

        /// <summary>批量续传：为每个任务重新取链并入队下载。</summary>
        /// <summary>等「启动时那次自动登录」跑完再弹续传框。</summary>
        private async Task WaitStartupLoginBeforePendingAsync()
        {
            var t = _panAccount.StartupLoginTask;
            if (t == null || t.IsCompleted)
                return;

            LogDetail("正在等登录态就绪，随后再询问未完成的任务…");
            try
            {
                // Task.WhenAny 而不是 await t：给一个硬上限，避免登录卡死时永远不弹框。
                // 用 ConfigureAwait(true)（默认）保证回到 UI 线程 —— 下面要弹模态框。
                var done = await Task.WhenAny(t, Task.Delay(StartupLoginWaitMs))
                                     .ConfigureAwait(true);
                if (ReferenceEquals(done, t))
                {
                    // 让登录里的异常不往上冒（登录自己已经记过日志了）。
                    try { await t.ConfigureAwait(true); } catch { }
                }
                else
                {
                    LogDetail("登录态校验超过 " + (StartupLoginWaitMs / 1000)
                        + " 秒仍未完成，先询问未完成的任务（稍后可在任务页重试续传）。");
                }
            }
            catch
            {
                // 登录任务自身的异常已在上面 await t 处单独吞掉；Task.Delay 无取消令牌不会抛，这里失败也不阻止调用方继续弹续传框。
            }
        }

        /// <summary>弹续传框前最多等登录多久（毫秒）。</summary>
        private const int StartupLoginWaitMs = 20000;

        /// <summary>续传前确保拿到一个可用的客户端。</summary>
        private async Task<QuarkClient> EnsureClientForResumeAsync()
        {
            // 分享用的是独立客户端（_share.Client）：当前账号不是夸克时 _panAccount.Client 可能是 null
            // 或者是 UC 的客户端，拿它去刷夸克分享的 stoken 会失败。
            if (_share.Client != null) return _share.Client;
            if (_panAccount.Client != null) return _panAccount.Client;

            LogDetail("续传需要登录态，正在等待自动登录完成…");
            var t = _panAccount.StartupLoginTask;
            if (t != null && !t.IsCompleted)
            {
                // 🚨 2026-11-01：原来这里是 WhenAny(t, Delay(15000)) —— 15 秒一到
                // 就**当作登录失败**往下走。可登录慢的时候（夸克要走 WAF 兜底、
                try { await t.ConfigureAwait(true); } catch { }
            }
            if (_panAccount.Client != null)
            {
                LogDetail("自动登录已完成，开始续传。");
                return _panAccount.Client;
            }

            // 兜底前先看一眼四家实例缓存：里面可能是 keepalive 过的**活**实例，
            // 比配置快照新得多（__puus 约 3 小时轮换，快照早晚过期 → 403）。
            var cachedLive = TryGetLiveQuarkClient(_panAccount.ActiveKind);
            if (cachedLive != null)
            {
                LogDetail("自动登录尚未完成，已复用缓存里的活客户端开始续传。");
                return cachedLive;
            }

            // 🚨 2026-11-02：兜底也走**探活版**，别直接拿配置快照。
            if (OwnIsQuarkLike)
            {
                var fresh = await EnsureLiveQuarkClientAsync(_panAccount.ActiveKind, CancellationToken.None)
                    .ConfigureAwait(true);
                if (fresh != null)
                {
                    LogDetail("自动登录尚未完成，已按保存的登录态探活后开始续传。");
                    return fresh;
                }
            }

            // 硬拿它建夸克客户端只会制造一个必然失败的请求。
            // 2026-12-26：账号库优先（凭证只在账号库、配置字段为空时旧版拿空串建客户端必败）。
            string savedCookie = OwnIsQuarkLike ? PanCredentialFor(_panAccount.ActiveKind) : "";
            if (!string.IsNullOrEmpty(savedCookie))
            {
                try
                {
                    LogDetail("自动登录尚未完成，已直接用保存的登录态开始续传。");
                    return new QuarkClient(savedCookie, _panAccount.ActiveKind);
                }
                catch (Exception ex)
                {
                    LogDetail("用保存的登录态续传失败: " + ex.Message);
                }
            }
            return null;
        }

        /// <summary>用**设置里保存的**夸克/UC 登录态现建一个客户端（续传兜底用）。</summary>
        /// <summary>按**指定网盘**建一个夸克系客户端（续传用）。</summary>
        private QuarkClient TryBuildQuarkClientFor(PanKind kind)
        {
            // 🚨🚨 2026-11-02 修「UC 续传必 403」的核心：
            // ⚠️ 调用方拿到的可能是**借来的**活实例，绝不能 Dispose
            var live = TryGetLiveQuarkClient(kind);
            if (live != null) return live;

            try
            {
                // 2026-12-26：账号库优先（凭证只在账号库、配置字段为空时旧版返回 null，同一账号无法续传）。
                string cookie = PanCredentialFor(kind);
                if (!string.IsNullOrEmpty(cookie))
                    return new QuarkClient(cookie, kind);
            }
            catch (Exception ex)
            {
                LogDetail("按网盘建客户端失败(" + kind + "): " + ex.Message);
            }
            return null;
        }

        /// <summary>取「这一家网盘的**活**夸克系客户端」—— 全局的或四家实例缓存里的。</summary>
        private QuarkClient TryGetLiveQuarkClient(PanKind kind)
        {
            if (kind != PanKind.Quark && kind != PanKind.Uc) return null;
            try
            {
                if (_panAccount.Client != null && _panAccount.Client.Kind == kind) return _panAccount.Client;
                if (_share.Client != null && _share.Client.Kind == kind) return _share.Client;
                QuarkClient cached;
                if (_panAccount.QuarkCache.TryGetValue(kind, out cached) && cached != null)
                    return cached;
            }
            catch (Exception ex)
            {
                LogDetail("取活客户端失败(" + kind + "): " + ex.Message);
            }
            return null;
        }

        /// <summary>续传前确保「这一家」有一个**能用的活客户端**；没有就现场建一个并塞进缓存。</summary>
        /// <summary>任务属于**另一个账号**时，用该账号档案里的 Cookie 建一个临时客户端。</summary>
        private QuarkClient TryBuildClientForAccount(PanKind kind, string accountTag)
        {
            if (string.IsNullOrEmpty(accountTag)) return null;
            if (kind != PanKind.Quark && kind != PanKind.Uc) return null;

            string now = ComputeAccountTag((int)kind);
            if (string.IsNullOrEmpty(now)) return null;
            if (string.Equals(now, accountTag, StringComparison.Ordinal)) return null;
            if (!GeZi.Core.Support.AccountIdentity.Comparable(now, accountTag)) return null;

            string cookie = TryCookieFromAccountStore(kind, accountTag);
            if (string.IsNullOrEmpty(cookie)) return null;

            try
            {
                LogDetail("续传取链：任务属于另一个 " + PanUrlParser.DisplayNameOf(kind)
                    + " 账号，改用该账号自己的凭据建临时客户端");
                return new QuarkClient(cookie, kind);
            }
            catch (Exception ex)
            {
                LogDetail("续传取链：按账号建临时客户端失败：" + ex.Message);
                return null;
            }
        }

        private async Task<QuarkClient> EnsureLiveQuarkClientAsync(PanKind kind, CancellationToken ct)
        {
            var live = TryGetLiveQuarkClient(kind);
            if (live != null) return live;

            // 2026-12-26：账号库优先（凭证只在账号库、配置字段为空时旧版返回 null，同一账号无法续传）。
            string cookie = PanCredentialFor(kind);
            if (string.IsNullOrWhiteSpace(cookie))
                return null;

            QuarkClient made = null;
            try
            {
                made = new QuarkClient(cookie, kind);
                // 探活：ValidateAsync 内部会在 401/412 时先 RefreshPuusAsync，
                // 这一趟正好把快照里过期的 __puus 换成服务端新签发的。
                try
                {
                    var r = await made.ValidateAsync().ConfigureAwait(false);
                    LogDetail("续传前探活 " + PanUrlParser.DisplayNameOf(kind)
                        + "：" + (r.Item1 ? "登录态有效" : "校验未通过（仍继续尝试取链）"));
                }
                catch (Exception ex)
                {
                    LogDetail("续传前探活 " + PanUrlParser.DisplayNameOf(kind)
                        + " 出错（仍继续尝试取链）：" + ex.Message);
                }
                // 放进缓存，同一批续传里的其它任务直接复用，不必每条都新建。
                if (!_panAccount.QuarkCache.ContainsKey(kind))
                    _panAccount.QuarkCache[kind] = made;
                return made;
            }
            catch (Exception ex)
            {
                LogDetail("按网盘建客户端失败(" + kind + "): " + ex.Message);
                if (made != null) { try { made.Dispose(); } catch { /* 建客户端中途失败时释放已建好的临时实例；Dispose 失败不影响返回 null，调用方会提示需要登录。 */ } }
                return null;
            }
        }

        /// <summary>这个夸克系客户端是不是「借来的」（全局/缓存里的活实例）。</summary>
        private bool IsBorrowedQuarkClient(QuarkClient c)
        {
            if (c == null) return false;
            if (ReferenceEquals(c, _panAccount.Client)) return true;
            if (ReferenceEquals(c, _share.Client)) return true;
            foreach (var kv in _panAccount.QuarkCache)
                if (ReferenceEquals(kv.Value, c)) return true;
            return false;
        }

        private QuarkClient TryBuildQuarkClientFromSettings()
        {
            try
            {
                // 优先当前账号那家（夸克/UC 各存各的 Cookie，不能混用）；2026-12-26 账号库优先。
                if (_panAccount.ActiveKind == PanKind.Uc || _panAccount.ActiveKind == PanKind.Quark)
                {
                    string own = PanCredentialFor(_panAccount.ActiveKind);
                    if (!string.IsNullOrEmpty(own))
                        return new QuarkClient(own, _panAccount.ActiveKind);
                }
                string quark = PanCredentialFor(PanKind.Quark);
                if (!string.IsNullOrEmpty(quark))
                    return new QuarkClient(quark, PanKind.Quark);
                string uc = PanCredentialFor(PanKind.Uc);
                if (!string.IsNullOrEmpty(uc))
                    return new QuarkClient(uc, PanKind.Uc);
            }
            catch (Exception ex)
            {
                LogDetail("用保存的登录态建客户端失败: " + ex.Message);
            }
            return null;
        }

        /// <summary>从 推导出「来源类型」（写进续传记录用）。</summary>
        private static PendingSource ResolvePendingSource(PendingInfo pi)
        {
            if (pi == null)
                return PendingSource.OwnDrive;

            return PendingSourceRules.From(pi.FromShare, pi.PanKind, pi.SavedFid);
        }

        // 2026-11-04：PendingSignature 已随「静音机制」一起删除。


        private async Task ResumePendingBatchAsync(List<PendingTask> tasks)
        {
            // 2026-12-05：整批用同一版策略（入口取一次）。续传要在后台跑几十秒，
            // 中途用户改设置时不能出现「这条按新值、下一条按旧值」。
            DownloadPolicy policy = UiPolicy;
            // 注意用的是**局部** client：自动登录完成时会换掉全局客户端，
            var clients = new ResumeClientRef(await EnsureClientForResumeAsync());
            // 🚨🚨 2026-11-04 补充说明（UC 续传 403 的现场）：
            // 所以 clients.Value 拿错不会直接导致失败 —— 但 PendingDownloadCookie(kind, clients.Value)
            if (clients.Value == null && !IsLoggedInAny)
            {
                NoticeNeedLogin("续传需要先登录，进度记录都在，登录后继续即可");
                return;
            }

            SetBusy(true);
            bool busy = true;
            // 🚨 2026-10-28：取链失败/超时/未登录这几种情况原来都是裸 continue，
            var skipped = new List<SkippedResume>();
            // 🚨🚨 2026-11-02 修「阿里云盘续传 2 个任务永远失败」：
            // 于是重启后必然取链失败，日志是一句没头没尾的「续传失败」。
            var needReparse = new List<string>();
            // 续传也走同一套“按网盘设置独立分配”，每个任务拿自己的上限；实际活跃流由自适应控制器调整。
            // 这只是**预估**：按"全部待续传任务"分配，但取链阶段会有一部分失败被跳过
            var alloc = AllocateThreadsByPan(
                tasks.Select(p => p.Size).ToList(),
                tasks.Select(p => (PanKind)p.PanKindValue).ToList());

            // 2026-11-02：取链时会拿到真实大小（DownloadLink.Size），记在这里，
            // 取链结束后用它**重新分配线程** —— 否则 Size=0 的记录永远只有 4 路。
            // 2026-12-28：续传也按「取链批次上限 = 同时下载任务数」动态补位，不再一次把全部待续传任务取完。
            var knownSizes = new System.Collections.Concurrent.ConcurrentDictionary<PendingTask, long>();
            var resultGate = new object();
            var chain = new ChainRun(tasks.Count, tasks.Count);
            TaskGroupRef resumeGroup = ResolveResumeGroup(tasks);
            Dictionary<string, TaskItem> resumePlaceholders = null;
            LogDetail("续传取链批次上限 = 同时下载任务数 " + Math.Max(1, CurrentConcurrentTasks()) + "（下到哪取到哪）。");
            try
            {
                try
                {
                    resumePlaceholders = await AddResumePlaceholdersAsync(tasks, resumeGroup);
                }
                catch
                {
                    // 占位行只影响显示，失败不阻止续传。
                }
                int pos = 0;
                while (pos < tasks.Count)
                {
                    int need = WatermarkNeed();
                    if (need <= 0)
                    {
                        await WaitForWatermarkAsync(CancellationToken.None).ConfigureAwait(true);
                        continue;
                    }

                    int take = Math.Min(need, tasks.Count - pos);
                    var batch = tasks.GetRange(pos, take);
                    int batchStart = pos;
                    pos += take;
                    var jobsByIndex = new DownloadJob[batch.Count];
                    int concurrency = Math.Min(6, Math.Max(1, batch.Count));
                    using (var gate = new System.Threading.SemaphoreSlim(concurrency, concurrency))
                    {
                        var workers = new List<Task>(batch.Count);
                        for (int i = 0; i < batch.Count; i++)
                        {
                            int localIdx = i;
                            int idx = batchStart + i;
                            var p = batch[localIdx];
                            int myAlloc = idx < alloc.Length ? alloc[idx] : ThreadsFor((PanKind)p.PanKindValue);
                            workers.Add(Task.Run(async () =>
                            {
                                await gate.WaitAsync().ConfigureAwait(false);
                                try
                                {
                                    // 这条任务这次取链失败时的**真实**原因（别再把一切都写成"需要登录"）。
                                    string failWhy = null;
                                    bool failLogin = false;
                                    // 账号疑似不同（只作提示用，见 CheckAccountMismatch）。
                                    // 单独存：取链失败的真实原因更重要，不能被这句话覆盖掉。
                                    string accHint = null;
                                    try
                                    {
                                        // 🚨🚨 2026-11-14 先校验账号：换账号续传会拿错凭证取链
                                        //   （取不到 / 取到别的账号里的同名文件）。老任务没有 AccountTag，放行。
                                        string accMismatch = CheckAccountMismatch(p);
                                        if (!string.IsNullOrEmpty(accMismatch))
                                        {
                                            // 真换了账号时取链必然失败，那时再拿这句话归因才准确。
                                            Log("[" + (p.Name ?? "?") + "] 提示：" + accMismatch);
                                            accHint = accMismatch;
                                        }
                                        // 🚨 2026-10-26：取链**必须有超时**。
                                        // 45 秒对正常取链绰绰有余（实测 <2s），超时只当这一条失败、继续下一条。
                                        using (var linkCts = new CancellationTokenSource(TimeSpan.FromSeconds(45)))
                                        {
                                            PanKind kind = (PanKind)p.PanKindValue;
                                            // 四路取链整体在 FetchResumeUrlAsync 里（Step 4b）；这里只处理三种结局。
                                            var fet = await FetchResumeUrlAsync(p, clients, knownSizes, linkCts.Token).ConfigureAwait(false);
                                            if (fet.Skip != null)
                                            {
                                                lock (resultGate) skipped.Add(fet.Skip);
                                                return;
                                            }
                                            if (fet.NeedsReparse)
                                            {
                                                lock (resultGate) needReparse.Add(fet.Name ?? "?");
                                                return;
                                            }
                                            string url = fet.Url;
                                            string guestCookie = fet.GuestCookie;
                                            int maxConn = fet.MaxConnections;
                                            failWhy = fet.FailWhy;
                                            failLogin = fet.FailLogin;

                                            // 快照兜底 + 建 job 全在 BuildResumeJob 里（同步、无 await，线程落点不变）。
                                            // 返回 null 的唯一语义：直链和存量快照都为空 —— 这时才算这条失败。
                                            DownloadJob job = BuildResumeJob(p, url, myAlloc, policy, clients.Value, kind, knownSizes, guestCookie, maxConn);
                                            if (job == null)
                                            {
                                                Log("[" + p.Name + "] 续传取链失败（可能分享已失效或需要重新解析）。");
                                                lock (resultGate)
                                                {
                                                    skipped.Add(new SkippedResume
                                                    {
                                                        Name = p.Name ?? "?",
                                                        Reason = ResumeBatchRules.SkipReasonForFetchFailure(failWhy, accHint),
                                                        NeedLogin = failLogin,
                                                        AccountMismatch = !string.IsNullOrEmpty(accHint),
                                                    });
                                                }
                                                return;
                                            }
                                            jobsByIndex[localIdx] = job;
                                        }
                                    }
                                    catch (OperationCanceledException)
                                    {
                                        Log("[" + (p.Name ?? "?") + "] 续传取链超时（45 秒无响应），已跳过这条。"
                                            + "可稍后重试，进度记录都在，不会重下。");
                                        lock (resultGate)
                                        {
                                            skipped.Add(new SkippedResume
                                            {
                                                Name = p.Name ?? "?",
                                                Reason = "取链超时（45 秒无响应）",
                                            });
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        Log("[" + (p.Name ?? "?") + "] 续传失败: " + ex.Message);
                                        lock (resultGate)
                                        {
                                            skipped.Add(new SkippedResume
                                            {
                                                Name = p.Name ?? "?",
                                                Reason = ErrorText.Describe(ex),
                                            });
                                        }
                                    }
                                }
                                finally
                                {
                                    gate.Release();
                                }
                            }));
                        }
                        await Task.WhenAll(workers).ConfigureAwait(true);
                    }

                    var batchJobs = new List<DownloadJob>(batch.Count);
                    for (int i = 0; i < jobsByIndex.Length; i++)
                    {
                        if (jobsByIndex[i] != null) batchJobs.Add(jobsByIndex[i]);
                    }
                    if (batchJobs.Count == 0)
                    {
                        MarkResumePlaceholdersSkipped(resumePlaceholders, batch, jobsByIndex);
                        chain.SkipChunk();
                        continue;
                    }
                    ReallocateResumeThreads(batchJobs, knownSizes, batch.Count);
                    CommitResumedJobs(batchJobs, alloc, chain, resumePlaceholders, resumeGroup);
                    MarkResumePlaceholdersSkipped(resumePlaceholders, batch, jobsByIndex);
                    if (busy)
                    {
                        busy = false;
                        RunOnUi(() => SetBusy(false));
                    }
                }

                ReportResumeSkips(skipped, needReparse);
                if (chain.AllJobs.Count == 0)
                {
                    ReportNothingResumed(skipped);
                    return;
                }
                if (chain.Seal())
                {
                    try { await FinishBatchAsync(chain.AllJobs).ConfigureAwait(true); }
                    catch (Exception ex) { Log("收尾异常: " + ex.Message); }
                }
            }
            finally
            {
                // 🚨🚨 2026-11-01 修复「续传后必须刷新界面才看到任务 / 等很久没速度 / 部分任务续传失败」。
                // 根因（startup-error.log 实锤，21:10 / 21:25 / 22:00 三次）：
                RunOnUi(() => CleanupResumePlaceholders(resumePlaceholders));
                if (busy) RunOnUi(() => SetBusy(false));
            }
        }

        /// <summary>给一条续传任务建 DownloadJob。</summary>
        private DownloadJob BuildResumeJob(PendingTask p, string url, int myAlloc,
            DownloadPolicy policy, QuarkClient client, PanKind kind,
            IDictionary<PendingTask, long> knownSizes, string guestCookie = null, int maxConnections = 0)
        {
            string cachedUrl = null, cachedCookie = null, cachedRef = null,
                cachedUa = null, cachedOrigin = null;
            if (string.IsNullOrEmpty(url))
            {
                string cu, cc, cr, cua, co;
                if (GeZi.Core.Support.LinkSnapshot.TryUnpack(p.LinkSnapshot,
                        out cu, out cc, out cr, out cua, out co)
                    && !string.IsNullOrEmpty(cu))
                {
                    cachedUrl = cu;
                    cachedCookie = cc;
                    cachedRef = cr;
                    cachedUa = cua;
                    cachedOrigin = co;
                    url = cu;
                    Log("[" + (p.Name ?? "?") + "] 取链失败，改用上次保存的直链继续"
                        + "（可能已过期，不行会如实报错）。");
                }
            }

            if (string.IsNullOrEmpty(url))
                return null;

            string dest = p.Dest;
            try { Directory.CreateDirectory(Path.GetDirectoryName(dest)); } catch { /* 建目录失败不阻止任务入队：下载引擎启动时还会 Directory.CreateDirectory，真建不出会以任务失败显示原因，不会静默丢任务。 */ }

            var job = new DownloadJob
            {
                Name = p.Name ?? Path.GetFileName(dest),
                Url = url,
                // 2026-12-22（issue #44）：续传任务也带上列表大小，收尾交叉比对。
                ExpectedSize = knownSizes.ContainsKey(p) && knownSizes[p] > 0 ? knownSizes[p] : p.Size,
                // 2026-12-21：限速/恢复提示走灵动岛。
                Notice = msg => RunOnUi(() => ShowIslandNotice(msg)),
                // 链龄起点：续传取链后可能还要排队，同样交给引擎判断是否先换链。
                UrlIssuedUtc = DateTime.UtcNow,
                // T71：续传同样按链自身剩余有效期判断，别拿固定 TTL 冤枉长寿命的链。
                UrlExpiresUnix = LinkQuality.ExpiresUnix(url),
                Dest = dest,
                // 降速自愈跟随「链接池换链加速下载」：关掉后只有直链失效才换链。
                EnableSpeedHeal = _settings.AltLinks > 1,
                // 🚨 续传也必须按「这条任务来自哪家网盘」带全套下载头。
                Cookie = !string.IsNullOrEmpty(guestCookie) ? guestCookie : (cachedCookie ?? PendingDownloadCookie(kind, client)),
                // 🚨 2026-11-22：续传任务同样要能跟着会话续期换 Cookie，
                // 否则长任务续传上去之后一样会卡在 401。
                CookieProvider = () => LiveCookieFor(kind, p.AccountTag),
                Referer = cachedRef ?? DownloadRefererFor(kind),
                UserAgent = cachedUa ?? DownloadUserAgentFor(kind),
                Origin = cachedOrigin ?? DownloadOriginFor(kind),
                MaxParallelCount = ThreadsFor((PanKind)p.PanKindValue),
                SlowFloorBps = SlowFloorFor((PanKind)p.PanKindValue),
                // 全场总速上限（0 = 不限）：续传也要跟随设置，否则「限速」只对新任务生效。
                MaxTotalSpeedBytes = TotalSpeedCapBytes,
                // 2026-11-05：续传也补齐客户端头（与新建任务同一份档案）。
                PanKind = p.PanKindValue,
                ExtraHeaders = DownloadExtraHeadersFor((PanKind)p.PanKindValue),
                Threads = CapThreadsByLink(myAlloc, maxConnections),
                MaxConnections = maxConnections,
                Md5 = p.Md5, Sha1 = p.Sha1, Sha256 = p.Sha256,
                // 2026-11-04：续传也必须带源文件指纹，且要用**刚取链拿到的真实大小**
                // （p.Size 可能是旧值或 0）。与新建任务用同一个方法拼，保证口径一致。
                SourceKey = BuildSourceKey(
                    knownSizes.ContainsKey(p) && knownSizes[p] > 0 ? knownSizes[p] : p.Size,
                    p.PanKindValue, p.Fid),
                PartsRoot = string.IsNullOrWhiteSpace(policy.PartsRoot) ? null : policy.PartsRoot,
                Pending = new PendingInfo
                {
                    PwdId = p.PwdId, Stoken = p.Stoken, Passcode = p.Passcode,
                    Fid = p.Fid, Token = p.Token, FromShare = p.FromShare,
                    RelDir = p.RelDir ?? "", Dest = dest, Size = p.Size,
                    Md5 = p.Md5, Sha1 = p.Sha1, Sha256 = p.Sha256,
                    // 自动重解析分享的上下文（stoken 过期自愈用）。
                    // 上面取链若触发过重解析，p.Stoken/p.Token 已是新值。
                    StartFid = p.StartFid, ShareRelDir = p.ShareRelDir,
                    // 保留来源网盘：否则续传一次就退化成"夸克任务"
                    PanKind = p.PanKindValue,
                    // 一并把账号指纹带进运行期任务：再次 SyncPending 时不会丢。
                    AccountTag = p.AccountTag,
                    // 2026-12-20：已转存的副本 id 必须跟着任务走 ——
                    // 否则续传后换链又当成新任务重新转存，网盘里多出一份 (1)。
                    SavedFid = p.SavedFid,
                },
            };
            var captured = job;
            job.LinkRefresher = ct => RefreshLinkAsyncForPending(captured, ct);
            // 免转存任务续传取不到新链（stoken 过期）→ 失败文案要说"需重新解析分享"
            job.ResumeCannotRefresh = p.FromShare && p.PanKindValue == 0;
            return job;
        }

        /// <summary>给一条续传任务取直链（四路分支：provider 分享 / provider 自有 / 夸克分享 / 夸克自有）。</summary>
        private async Task<ResumeFetchOutcome> FetchResumeUrlAsync(
            PendingTask p, ResumeClientRef clients,
            IDictionary<PendingTask, long> knownSizes, CancellationToken ct)
        {
            string failWhy = null;
            bool failLogin = false;
            PanKind kind = (PanKind)p.PanKindValue;

            string url = null;
            string guestCookie = null;
            int maxConn = 0;
            // 这条续传任务来自哪家网盘（记录里存的，不是当前登录账号）。

            // 🚨 2026-11-03：改用**明确的来源枚举**分流，不再靠 FromShare 猜。
            PendingSource src = p.ResolveSource();
            // 2026-12-05：分派判据收敛成纯函数（ResumeRoutePolicy，有断言）。
            // 原来是三层嵌套 if + 魔术条件，四个分支各自对应过一次真机事故。
            ResumeRoute route = ResumeRoutePolicy.Decide(src, p.PanKindValue);

            if (route == ResumeRoute.ProviderShare)
            {
                // 🚨🚨 2026-11-02 修「阿里/迅雷续传永远失败：分享 ID 为空」：
                if (string.IsNullOrEmpty(p.PwdId))
                {
                    string recovered = TryRecoverShareIdForPending(p);
                    if (!string.IsNullOrEmpty(recovered))
                    {
                        p.PwdId = recovered;
                        LogDetail("[" + (p.Name ?? "?") + "] 记录里缺分享 ID，已从分享历史恢复。");
                    }
                }
                // 🚨 2026-11-03：缺分享 ID 时**先试原始链接兜底**。
                if (string.IsNullOrEmpty(p.PwdId) && !string.IsNullOrEmpty(p.ShareUrl))
                {
                    LogDetail("[" + (p.Name ?? "?") + "] 记录里缺分享 ID，正用原始分享链接重新解析…");
                    try
                    {
                        var info = ShareUrlParser.Parse(p.ShareUrl);
                        if (info != null && !string.IsNullOrEmpty(info.PwdId))
                        {
                            p.PwdId = info.PwdId;
                            if (string.IsNullOrEmpty(p.Passcode))
                                p.Passcode = info.Passcode;
                            if (string.IsNullOrEmpty(p.StartFid))
                                p.StartFid = info.StartFid;
                            LogDetail("[" + (p.Name ?? "?") + "] 已从原始链接重新解析出分享 ID。");
                        }
                    }
                    catch (Exception ex)
                    {
                        LogDetail("[" + (p.Name ?? "?") + "] 重新解析分享链接失败: " + ex.Message);
                    }
                }

                if (string.IsNullOrEmpty(p.PwdId))
                {
                    // 链接也没有 → 这条确实没法自动恢复，如实告知并说清怎么办。
                    p.ResumeHint = "缺分享 ID 与原始分享链接，无法自动重取直链";
                    LogDetail("[" + (p.Name ?? "?") + "] 这条记录既没有分享 ID、也没有原始分享链接，"
                        + "无法自动恢复。回「下载」页重新解析这个分享即可接着下（不会重下）。");
                    return new ResumeFetchOutcome
                    { NeedsReparse = true, Name = p.Name };
                }
                // 原来每次都走 GetShareDownloadLinksAsync（阿里/迅雷必须转存），
                string urlFromSaved = null;
                if (!string.IsNullOrEmpty(p.SavedFid))
                {
                    try
                    {
                        var own = await OwnLinksForKindAsync(kind, new List<PanFileEntry>
                        {
                            new PanFileEntry { Fid = p.SavedFid, Token = "" },
                        }).ConfigureAwait(false);
                        var hitOwn = LinkPick.FirstUsable(own == null ? null : own.ToList());
                        if (hitOwn != null && !string.IsNullOrEmpty(hitOwn.DownloadUrl))
                        {
                            urlFromSaved = hitOwn.DownloadUrl;
                            guestCookie = hitOwn.GuestCookie;
                            maxConn = hitOwn.MaxConnections;
                            LogDetail("[" + (p.Name ?? "?") + "] 续传复用上次的转存副本（未重复转存）");
                        }
                    }
                    catch (Exception ownEx)
                    {
                        LogDetail("[" + (p.Name ?? "?") + "] 用已转存副本续传失败，改走重新转存："
                            + ownEx.Message);
                    }
                }

                if (!string.IsNullOrEmpty(urlFromSaved))
                {
                    url = urlFromSaved;
                }
                else
                {
                    var shr = await FetchShareLinkForPendingAsync((PanKind)p.PanKindValue,
                        p.PwdId, p.Passcode, p.StartFid, p.Fid, p.Token, ct, p.Name, p.Size)
                        .ConfigureAwait(false);
                    url = shr == null ? null : shr.Url;
                    if (shr != null && !string.IsNullOrEmpty(shr.GuestCookie))
                        guestCookie = shr.GuestCookie;
                    if (shr != null && shr.MaxConnections > 0)
                        maxConn = shr.MaxConnections;
                    if (shr != null)
                    {
                        if (!string.IsNullOrEmpty(shr.StoredId) || !string.IsNullOrEmpty(shr.StoredFileId))
                        {
                            p.SavedFid = LinkPick.SavedFidOf(shr.StoredFileId, shr.StoredId, shr.StoredIdIsFolder);
                            NoteStoredId((PanKind)p.PanKindValue, LinkPick.CleanupIdOf(shr.StoredId, shr.StoredFileId, shr.ReusedStoredId));
                        }
                        else if (!string.IsNullOrEmpty(shr.ReusedStoredId))
                        {
                            p.SavedFid = shr.ReusedStoredId;
                        }
                    }
                    if (string.IsNullOrEmpty(url) && shr != null)
                    {
                        failWhy = shr.Error;
                        failLogin = shr.NeedLogin;
                    }
                    // 同 RefreshedLink 注释：把真实大小带回来，否则这条永远只有 4 路。
                    if (shr != null && shr.Size > 0)
                    {
                        if (p.Size <= 0) p.Size = shr.Size;
                        knownSizes[p] = shr.Size;
                    }
                }
            }
            else if (route == ResumeRoute.ProviderOwn)
            {
                // 🚨🚨 2026-11-01 修复「续传总提示无法获取链接」（用户实测日志）：
                // → 必然失败（UC 41006「分享不存在」/ 迅雷 share_id can not be empty）。
                var own = await FetchOwnLinkForPendingAsync(
                    (PanKind)p.PanKindValue, p.Fid, p.Token, ct)
                    .ConfigureAwait(false);
                url = own == null ? null : own.Url;
                if (own != null && !string.IsNullOrEmpty(own.GuestCookie))
                    guestCookie = own.GuestCookie;
                if (own != null && own.MaxConnections > 0)
                    maxConn = own.MaxConnections;
                if (string.IsNullOrEmpty(url) && own != null)
                {
                    failWhy = own.Error;
                    failLogin = own.NeedLogin;
                }
                if (own != null && own.Size > 0)
                {
                    if (p.Size <= 0) p.Size = own.Size;
                    knownSizes[p] = own.Size;
                }
            }
            else if (route == ResumeRoute.QuarkShare)
            {
                // 分享续传必须要夸克登录态（换 stoken / 取直链都靠它）。
                // 全局客户端可能是 null（登录失败、或当前登录的是阿里/迅雷），
                if (clients.Value == null)
                    clients.Value = TryBuildQuarkClientFromSettings();
                if (clients.Value == null)
                {
                    Log("[" + p.Name + "] 这条是夸克分享，需要夸克登录态才能续传，已跳过。");
                    NoticeNeedLogin("这条是夸克分享，需要夸克登录态才能续传", false);
                    return new ResumeFetchOutcome
                    {
                        Skip = new SkippedResume
                        {
                            Name = p.Name ?? "?",
                            Reason = "需要夸克登录态",
                            NeedLogin = true,
                        },
                    };
                }
                // stoken 一般几小时~几天就过期，过期后这一路必失败。
                // 交给 GetShareLinkWithReResolveAsync：旧凭证失败就自动重解析分享
                url = await GetShareLinkWithReResolveAsync(
                    clients.Value, p.Fid, p.Token, p.PwdId, p.Stoken, p.Passcode,
                    p.StartFid, p.ShareRelDir,
                    (freshStoken, freshToken) =>
                    {
                        // 只在真正发生重解析时才打（旧 stoken 还有效时不会进这里）
                        Log("[" + p.Name + "] 分享凭证已过期，已自动重新解析分享。");
                        // 写回记录：下面构造 job.Pending 时 Stoken = p.Stoken 用的就是新值
                        p.Stoken = freshStoken;
                        p.Token = freshToken;
                    }, ct).ConfigureAwait(false);
            }
            else
            {
                // 拿错客户端请求会 401/403，症状同样是"取链失败"。
                if (clients.Value == null || clients.Value.Kind != kind)
                {
                    // 🚨 2026-11-02：这里必须用**异步探活版**。
                    // 🚨 2026-12-04（T67）：先看这条任务是不是属于**另一个账号**。
                    var byKind = TryBuildClientForAccount(kind, p.AccountTag)
                                 ?? await EnsureLiveQuarkClientAsync(kind, ct)
                                     .ConfigureAwait(false);
                    if (byKind != null)
                    {
                        // **绝不能** Dispose 全局 _panAccount.Client / _share.Client / 四家缓存 ——
                        // 所以判据必须是 IsBorrowedQuarkClient 而不是逐个 ReferenceEquals
                        var oldClient = clients.Value;
                        clients.Value = byKind;
                        if (oldClient != null && !IsBorrowedQuarkClient(oldClient))
                        {
                            try { oldClient.Dispose(); } catch { /* 换到按账号建的客户端后释放旧临时实例；Dispose 失败不影响 clients.Value 已指向 byKind，借来的实例另有 IsBorrowedQuarkClient 保护。 */ }
                        }
                    }
                }
                if (clients.Value == null)
                {
                    Log("[" + p.Name + "] 需要 " + PanUrlParser.DisplayNameOf(kind)
                        + " 登录态才能续传，已跳过。");
                    NoticeNeedLogin("需要 " + PanUrlParser.DisplayNameOf(kind) + " 登录态才能续传", false);
                    return new ResumeFetchOutcome
                    {
                        Skip = new SkippedResume
                        {
                            Name = p.Name ?? "?",
                            Reason = "需要 " + PanUrlParser.DisplayNameOf(kind) + " 登录态",
                            NeedLogin = true,
                        },
                    };
                }
                // 2026-12-04：把 45 秒预算真正传进去（以前没有 ct 参数，夸克会话
                // 又是无限超时，这条预算形同虚设 —— 单条任务最坏要等几分钟）。
                var ownTarget = new List<LinkTarget>
                {
                    new LinkTarget { Fid = p.Fid, Token = p.Token ?? "", Name = p.Name },
                };
                // ⚠️ 这里**不写** ConfigureAwait(false)：本方法后面还要读 _settings、
                //    写 p.Size、打界面日志，续体必须回到 UI 线程（与改造前一致）。
                var links = await LinkFetchGateway
                    .FetchQuarkOwnAsync(clients.Value, ownTarget, ct);
                var hit = LinkPick.FirstUsable(links);
                url = hit == null ? null : hit.DownloadUrl;

                // 🚨🚨 2026-11-02 修「Size=0 的任务永远只有 4 条线程」：
                // 根因：PendingTask.Size 是**下载时**从进度回调拿的，
                if (hit != null && hit.Size > 0)
                {
                    if (p.Size <= 0)
                    {
                        p.Size = hit.Size;
                        LogDetail("[" + (p.Name ?? "?") + "] 取链时拿到真实大小 "
                            + Util.FormatSize(hit.Size) + "，已补进记录。");
                    }
                    // 记到局部字典，供后面「按真实大小重新分配」使用
                    knownSizes[p] = hit.Size;
                }
            }
            return new ResumeFetchOutcome
            {
                Url = url,
                GuestCookie = guestCookie,
                MaxConnections = maxConn,
                FailWhy = failWhy,
                FailLogin = failLogin,
            };
        }

        /// <summary>续传「取链」这一步的三种结局（URL / 跳过 / 需重新解析分享）。</summary>
        private sealed class ResumeFetchOutcome
        {
            public string Url;
            public string GuestCookie;
            public int MaxConnections;
            public string FailWhy;
            public bool FailLogin;

            /// <summary>非空 = 这条要跳过（文案与 NeedLogin 已在里面）。</summary>
            public SkippedResume Skip;

            /// <summary>true = 缺分享信息，记进 needReparse 让用户回「下载」页重新解析。</summary>
            public bool NeedsReparse;

            public string Name;
        }

        /// <summary>续传批次收尾：把「跳过几条 / 哪些需要重新解析」说清楚（一条日志 + 一条通知条）。</summary>
        private void ReportResumeSkips(List<SkippedResume> skipped, List<string> needReparse)
        {
            // 统一汇总：跳过几条、分别叫什么，一条日志说清，别让用户猜。
            if (skipped.Count > 0)
            {
                Log(string.Format("有 {0} 个任务这次没能开始续传：{1}",
                    skipped.Count, string.Join("、", skipped.Select(s => s.Name).ToArray())));
            }
            // 🚨 2026-11-02：阿里/迅雷「缺分享信息」这一类**不是网络问题**，
            // 必须在界面上说清楚「怎么办」，而不是只留一句「续传失败」。
            if (needReparse.Count > 0)
            {
                Log(string.Format("有 {0} 个阿里/迅雷任务缺分享信息，需要重新解析：{1}",
                    needReparse.Count, string.Join("、", needReparse.ToArray())));
                int rn = needReparse.Count;
                // 用**非模态**通知条而不是模态弹窗：
                RunOnUi(() => NotifyToast.Show("需要重新解析分享",
                    string.Format("{0} 个旧任务缺分享信息，回「下载」页重新解析该链接即可接着下（不会重下）", rn),
                    null));
            }
        }

        /// <summary>续传一条都没成功时的收尾：说清原因、给出下一步（记录与进度都还在）。</summary>
        private void ReportNothingResumed(List<SkippedResume> skipped)
        {
            Log("没有任务成功取到直链。");
            // 有跳过项时说明记录还在，用户可以从「未完成 N」入口再试一次。
            if (skipped.Count > 0)
            {
                int n = skipped.Count;
                // 用户明明登着，被告知去登录，重登一遍当然还是失败。
                bool anyLogin = skipped.Any(s => s.NeedLogin);
                // 2026-12-26（issue #41）：账号不匹配与登录态失效是两种完全不同的失败，
                // 旧版统一说「需要登录对应网盘」，用户不知道该重新登录还是换回原账号。
                bool anyMismatch = skipped.Any(s => s.AccountMismatch);
                string why = ResumeBatchRules.JoinDistinctReasons(
                    skipped.Select(s => s.Reason), 3);
                if (anyLogin && anyMismatch)
                {
                    NoticeNeedLogin(string.Format(
                        "这 {0} 个任务没能续传：有的是登录态已失效（重新登录对应网盘后再试），"
                        + "有的是另一个账号或登录状态下载的（换回原账号再续传）。记录和进度都在", n));
                }
                else if (anyMismatch)
                {
                    RunOnUi(() => NotifyToast.Show("账号不匹配，没能续传",
                        string.Format("这 {0} 个任务是另一个账号或登录状态下载的，换回原来的账号再点「继续下载」即可，进度记录都在", n),
                        null));
                }
                else if (anyLogin)
                {
                    NoticeNeedLogin(string.Format(
                        "这 {0} 个任务需要登录对应网盘才能续传，记录和进度都在，登录后可再试一次", n));
                }
                else
                {
                    Log("重新取直链失败的原因：" + why);
                    RunOnUi(() => NotifyToast.Show("这次没能续传",
                        string.Format("这 {0} 个任务这次没重新取到直链：{1}。"
                            + "进度和记录都在，稍后再点「继续下载」就行；一直不行就回「下载」页"
                            + "重新解析这个分享，已下载的部分不会重下", n, why),
                        null));
                }
            }
            return;
    }

        /// <summary>用**实际成功的那批**重排线程：预分配是按全部任务算的，失败几条后会只剩 4 路； Size=0 的任务也要用取链时拿到的真实大小重算（否则永远 4 路）。</summary>
        private void ReallocateResumeThreads(List<DownloadJob> jobs,
            IDictionary<PendingTask, long> knownSizes, int taskCount)
        {
            // 根因是 alloc 在**取链之前**就按全部任务算好了。用户这次续传 4 个任务，
            // 其中 3 个阿里分享因缺分享 ID 失败被跳过，只剩 1 个夸克任务；
            if (ResumeBatchRules.ShouldReallocateThreads(jobs.Count, taskCount, knownSizes.Count))
            {
                // 用「取链拿到的真实大小」优先，没有就退回记录里的大小。
                var realSizes = new List<long>(jobs.Count);
                foreach (var j in jobs)
                {
                    long sz = 0;
                    if (j.Pending != null)
                    {
                        sz = j.Pending.Size;
                        // 若这条任务在 knownSizes 里有更准的值，用它
                        foreach (var kv in knownSizes)
                        {
                            if (kv.Key.Fid == j.Pending.Fid && kv.Value > 0)
                            {
                                sz = kv.Value;
                                break;
                            }
                        }
                    }
                    realSizes.Add(sz);
                }
                // 🚨 2026-11-07：续传批可能混合网盘，重分配也必须**按网盘分桶**
                //    （见 AllocateThreadsByPan）。整批用一个 cap 会把迅雷撑爆或把夸克饿死。
                var realAlloc = AllocateThreadsByPan(
                    realSizes,
                    jobs.Select(j => (PanKind)j.PanKind).ToList());
                for (int i = 0; i < jobs.Count; i++)
                {
                    if (i < realAlloc.Length && realAlloc[i] > 0)
                        jobs[i].Threads = CapThreadsByLink(realAlloc[i], jobs[i].MaxConnections);
                }
                LogDetail(string.Format(
                    "按实际成功续传的 {0} 个任务重新分配连接数：{1}（原预估值是按 {2} 个算的，含已失败的）",
                    jobs.Count,
                    string.Join(" / ", realAlloc.Select(x => x.ToString()).ToArray()),
                    taskCount));
            }
        }

        /// <summary>续传批次统一用一个任务组；当前会话已有同路径任务时沿用它的组。</summary>
        private TaskGroupRef ResolveResumeGroup(List<PendingTask> tasks)
        {
            var dests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (tasks != null)
            {
                foreach (var p in tasks)
                {
                    if (p != null && !string.IsNullOrEmpty(p.Dest)) dests.Add(p.Dest);
                }
            }
            if (dests.Count > 0)
            {
                foreach (var t in _tasks)
                {
                    if (t == null || t.Job == null || string.IsNullOrEmpty(t.Job.Dest)) continue;
                    if (t.State == JobState.Completed || t.State == JobState.Failed
                        || t.State == JobState.Cancelled || t.State == JobState.Skipped) continue;
                    if (!dests.Contains(t.Job.Dest)) continue;
                    return new TaskGroupRef { Id = t.TaskGroupId, Name = t.TaskGroupName };
                }
            }
            return NewTaskGroupRef();
        }

        private TaskItem CreateResumePlaceholder(PendingTask p, TaskGroupRef group)
        {
            string dest = p != null ? (p.Dest ?? "") : "";
            var job = new DownloadJob
            {
                Name = p != null && !string.IsNullOrEmpty(p.Name) ? p.Name : Path.GetFileName(dest),
                Url = "",
                Dest = dest,
                ExpectedSize = p != null ? p.Size : 0,
                PanKind = p != null ? p.PanKindValue : 0,
                Pending = new PendingInfo
                {
                    PwdId = p?.PwdId,
                    Stoken = p?.Stoken,
                    Passcode = p?.Passcode,
                    Fid = p?.Fid,
                    Token = p?.Token,
                    FromShare = p != null && p.FromShare,
                    RelDir = p?.RelDir ?? "",
                    Dest = dest,
                    Size = p != null ? p.Size : 0,
                    Md5 = p?.Md5,
                    Sha1 = p?.Sha1,
                    Sha256 = p?.Sha256,
                    StartFid = p?.StartFid,
                    ShareRelDir = p?.ShareRelDir,
                    PanKind = p != null ? p.PanKindValue : 0,
                    AccountTag = p?.AccountTag,
                    ShareUrl = p?.ShareUrl,
                    SavedFid = p?.SavedFid,
                },
            };
            var item = new TaskItem(job, job.Name,
                group != null ? group.Id : null,
                group != null ? group.Name : null);
            item.IsPlaceholder = true;
            item.State = JobState.WaitingLink;
            item.Total = job.ExpectedSize;
            item.Done = 0;
            item.Percent = 0;
            return item;
        }

        /// <summary>续传开始先把所有待续传任务铺成等待取链行，避免只看到正在下载的几条。</summary>
        private async Task<Dictionary<string, TaskItem>> AddResumePlaceholdersAsync(
            List<PendingTask> tasks, TaskGroupRef group)
        {
            var map = new Dictionary<string, TaskItem>(StringComparer.OrdinalIgnoreCase);
            var batch = new List<TaskItem>(PendingRowBatchSize);
            if (tasks == null) return map;

            var existingByDest = new Dictionary<string, TaskItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in _tasks)
            {
                if (t?.Job == null || string.IsNullOrEmpty(t.Job.Dest)) continue;
                existingByDest[t.Job.Dest] = t;
            }

            var seenDests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < tasks.Count; i++)
            {
                var p = tasks[i];
                if (p == null || string.IsNullOrEmpty(p.Dest)) continue;
                if (!seenDests.Add(p.Dest)) continue;

                TaskItem existing;
                if (existingByDest.TryGetValue(p.Dest, out existing) && existing != null)
                {
                    if (existing.State == JobState.WaitingLink)
                    {
                        map[p.Dest] = existing;
                        continue;
                    }
                    if (existing.State != JobState.Completed && existing.State != JobState.Failed
                        && existing.State != JobState.Cancelled && existing.State != JobState.Skipped)
                        continue;
                }

                var item = CreateResumePlaceholder(p, group);
                map[p.Dest] = item;
                batch.Add(item);
                if (batch.Count >= PendingRowBatchSize)
                {
                    AddTaskRows(batch);
                    batch.Clear();
                    await Dispatcher.Yield(DispatcherPriority.Background);
                }
            }
            if (batch.Count > 0) AddTaskRows(batch);
            return map;
        }

        private void MarkResumePlaceholdersSkipped(Dictionary<string, TaskItem> placeholders,
            List<PendingTask> batch, DownloadJob[] jobsByIndex)
        {
            if (placeholders == null || batch == null) return;
            bool changed = false;
            for (int i = 0; i < batch.Count; i++)
            {
                if (jobsByIndex != null && i < jobsByIndex.Length && jobsByIndex[i] != null) continue;
                var p = batch[i];
                if (p == null || string.IsNullOrEmpty(p.Dest)) continue;
                TaskItem row;
                if (!placeholders.TryGetValue(p.Dest, out row) || row == null) continue;
                placeholders.Remove(p.Dest);
                if (row.State != JobState.WaitingLink) continue;
                row.Phase = "";
                row.Error = "未取得直链";
                row.State = JobState.Skipped;
                changed = true;
            }
            if (changed) SyncTaskSideEffects();
        }

        private void CleanupResumePlaceholders(Dictionary<string, TaskItem> placeholders)
        {
            if (placeholders == null || placeholders.Count == 0) return;
            bool removed = false;
            foreach (var row in placeholders.Values)
            {
                if (row != null && row.State == JobState.WaitingLink)
                {
                    RemoveTaskRow(row);
                    removed = true;
                }
            }
            placeholders.Clear();
            if (removed) SyncTaskSideEffects();
        }

        /// <summary>续传批次提交：打印预分配、建行、一次性切回 UI 线程把任务加进去并启动。</summary>
        private void CommitResumedJobs(List<DownloadJob> jobs, int[] alloc, ChainRun chain = null,
            Dictionary<string, TaskItem> resumePlaceholders = null, TaskGroupRef resumeGroup = null)
        {
            LogAllocation(jobs.Select(j => j.Threads).ToArray());

            // 🚨 2026-11-01：这三步**全是 UI 操作**（改 _tasks 集合、刷日志框、
            // 「任务加进来了但一直排队、没速度」。必须整体切回主线程。
            RunOnUi(() =>
            {
                // 2026-12-22（PR #25 第 3 项）：同 Dest 已有活跃任务/本批重复 → 跳过，避免点一次继续任务翻倍。
                // 2026-12-29：WaitingLink 占位行不是活跃下载，续传时原地接回，不能当成「已有任务在跑」。
                var liveDests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var placeholderByDest = new Dictionary<string, TaskItem>(StringComparer.OrdinalIgnoreCase);
                if (resumePlaceholders != null)
                {
                    foreach (var kv in resumePlaceholders)
                    {
                        if (kv.Value != null && kv.Value.State == JobState.WaitingLink)
                            placeholderByDest[kv.Key] = kv.Value;
                    }
                }
                foreach (var t in _tasks)
                {
                    if (t == null || t.Job == null || string.IsNullOrEmpty(t.Job.Dest)) continue;
                    if (t.State == JobState.WaitingLink)
                    {
                        placeholderByDest[t.Job.Dest] = t;
                        continue;
                    }
                    if (t.State == JobState.Completed || t.State == JobState.Failed
                        || t.State == JobState.Cancelled || t.State == JobState.Skipped) continue;
                    liveDests.Add(t.Job.Dest);
                }

                // 一次性加：续传可能一次恢复几十上百条，逐条加会让分组视图反复重排
                var resumedRows = new List<TaskItem>(jobs.Count);
                var accepted = new List<DownloadJob>(jobs.Count);
                var group = resumeGroup ?? NewTaskGroupRef();
                foreach (var job in jobs)
                {
                    if (!string.IsNullOrEmpty(job.Dest) && !liveDests.Add(job.Dest))
                    {
                        Log("已跳过同名任务：" + job.Name + "（该路径已有任务在跑，不会再起第二条）");
                        continue;
                    }
                    accepted.Add(job);
                    TaskItem placeholder;
                    if (!string.IsNullOrEmpty(job.Dest)
                        && placeholderByDest.TryGetValue(job.Dest, out placeholder) && placeholder != null)
                    {
                        placeholderByDest.Remove(job.Dest);
                        if (resumePlaceholders != null) resumePlaceholders.Remove(job.Dest);
                        if (placeholder.Job != null) _taskByJob.Remove(placeholder.Job);
                        placeholder.AttachJob(job);
                        _taskByJob[job] = placeholder;
                        continue;
                    }
                    resumedRows.Add(new TaskItem(job, job.Name, group.Id, group.Name));
                }
                if (accepted.Count == 0)
                {
                    if (chain != null) chain.SkipChunk();
                    return;
                }

                if (resumedRows.Count > 0) AddTaskRows(resumedRows);
                else SyncTaskSideEffects();
                Log("已续传 " + accepted.Count + " 个任务。");
                if (chain != null)
                {
                    chain.AllJobs.AddRange(accepted);
                    chain.ChunkStarted();
                    _ = RunJobsCoreAsync(accepted, chain);
                }
                else
                {
                    RunJobs(accepted);
                }
            });
        }

        /// <summary>给"续传任务"用的重新取链回调（基于 Job 上的 Pending 上下文）。</summary>
        private async Task<string> RefreshLinkAsyncForPending(DownloadJob job, CancellationToken ct)
        {
            var p = job.Pending;
            if (p == null || string.IsNullOrEmpty(p.Fid))
                return null;
            // 2026-12-22：同一文件的换链串行化（多个分片同时失败会并发进来，避免并发重复转存）。
            SemaphoreSlim gate = AltLinkGateFor((p.Fid ?? "") + "|" + (p.Dest ?? ""));
            if (gate != null)
                await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // 🚨🚨 2026-11-02 修「UC 续传 HTTP 403」：
                // 请求 CDN 必然 403（日志：直链HTTP 403 签名过期/防盗链，重试 2 次后失败）。
                var route = LinkRoutePolicy.DecideRefresh(p.FromShare, p.PanKind);

                if (route == LinkRefreshRoute.ProviderOwn)
                {
                    if (p.PanKind == (int)PanKind.Pan115)
                    {
                        // 115 直链 CDN 需要取链响应头下发的 path 绑定 Cookie，换链后必须一起换。
                        var r115 = await FetchOwnLinkForPendingAsync(PanKind.Pan115, p.Fid, p.Token, ct)
                            .ConfigureAwait(false);
                        if (r115 != null && !string.IsNullOrEmpty(r115.GuestCookie))
                            job.Cookie = r115.GuestCookie;
                        return r115 == null ? null : r115.Url;
                    }
                    return await RefreshOwnLinkForPendingAsync(
                        (PanKind)p.PanKind, p.Fid, p.Token, ct).ConfigureAwait(false);
                }

                if (route == LinkRefreshRoute.PanProviderShare)
                {
                    if (p.PanKind == (int)PanKind.Pan115)
                    {
                        var r115s = await FetchShareLinkForPendingAsync(PanKind.Pan115,
                            p.PwdId, p.Passcode, p.StartFid, p.Fid, p.Token, ct,
                            System.IO.Path.GetFileName(p.Dest ?? ""), p.Size).ConfigureAwait(false);
                        if (r115s != null && !string.IsNullOrEmpty(r115s.GuestCookie))
                            job.Cookie = r115s.GuestCookie;
                        return r115s == null ? null : r115s.Url;
                    }
                    // 去请求别的网盘，必然失败。
                    return await RefreshOtherPanLinkForPendingAsync(p, ct).ConfigureAwait(false);
                }

                if (route == LinkRefreshRoute.QuarkShare)
                {
                    // 与续传入队同理：旧 stoken 过期就自动重解析分享换新凭证。
                    return await GetShareLinkWithReResolveAsync(
                        ShareClient, p.Fid, p.Token, p.PwdId, p.Stoken, p.Passcode,
                        p.StartFid, p.ShareRelDir,
                        (freshStoken, freshToken) =>
                        {
                            p.Stoken = freshStoken;
                            p.Token = freshToken;
                        }, ct).ConfigureAwait(false);
                }

                var ownFiles = new List<PanFileEntry>
                {
                    new PanFileEntry { Fid = p.Fid, Token = p.Token ?? "" },
                };

                // 🚨 2026-11-02：夸克/UC 的自有网盘任务，必须用**网盘类型匹配**的客户端取链。
                // 🚨🚨 2026-11-02 修「手动下载能成、续传 403」的真正根因：
                if (route == LinkRefreshRoute.QuarkOwn)
                {
                    var kind2 = (PanKind)p.PanKind;

                    // ① 优先复用全局客户端（令牌是活的，和手动下载同一条路）
                    var live = _panAccount.Client;
                    if (live != null && live.Kind == kind2)
                    {
                        try
                        {
                            var oneTarget = new List<LinkTarget>
                            {
                                new LinkTarget { Fid = p.Fid, Token = p.Token ?? "" },
                            };
                            var one = await LinkFetchGateway
                                .FetchQuarkOwnAsync(live, oneTarget)
                                .ConfigureAwait(false);
                            var pickedLive = LinkPick.FirstUsable(one);
                            var u = pickedLive == null ? null : pickedLive.DownloadUrl;
                            if (!string.IsNullOrEmpty(u))
                                return u;
                        }
                        catch (Exception ex)
                        {
                            LogDetail("[续传] 用当前客户端取链失败(" + PanUrlParser.DisplayNameOf(kind2) + "): " + ex.Message);
                        }
                    }

                    // ② 全局客户端网盘对不上（或取链失败）→ 用**按网盘探活后**的客户端。
                    // 🚨🚨🚨 2026-11-02 修两个叠加的严重问题：
                    var byKind = await EnsureLiveQuarkClientAsync(kind2, ct).ConfigureAwait(false);
                    if (byKind != null)
                    {
                        bool borrowed = IsBorrowedQuarkClient(byKind);
                        try
                        {
                            var oneTarget2 = new List<LinkTarget>
                            {
                                new LinkTarget { Fid = p.Fid, Token = p.Token ?? "" },
                            };
                            var one = await LinkFetchGateway
                                .FetchQuarkOwnAsync(byKind, oneTarget2)
                                .ConfigureAwait(false);
                            var picked = LinkPick.FirstUsable(one);
                            return picked == null ? null : picked.DownloadUrl;
                        }
                        finally
                        {
                            // 借来的（全局/缓存里的）**绝不能** Dispose。
                            if (!borrowed)
                            {
                                try { byKind.Dispose(); } catch { /* 借来的客户端不 Dispose；自己建的临时实例用完即弃，Dispose 失败只留下无引用对象，直链已经取到。 */ }
                            }
                        }
                    }
                }

                var ownLinksResult = await OwnLinksAsync(ownFiles).ConfigureAwait(false);
                var ownPicked = LinkPick.FirstUsable(ownLinksResult);
                return ownPicked == null ? null : ownPicked.DownloadUrl;
            }
            catch { return null; }
            finally
            {
                if (gate != null)
                    gate.Release();
            }
        }

        /// <summary>续传时给非夸克网盘的任务重新取直链。</summary>
        /// <summary>续传取链的统一结果：**直链 + 文件真实大小**。</summary>
        private sealed class RefreshedLink
        {
            public string Url;
            public string GuestCookie;
            public int MaxConnections;
            public long Size;
            /// <summary>失败时的**真实**原因（人话，直接能显示给用户）；成功时为空。</summary>
            public string Error;
            /// <summary>失败是不是因为「这家网盘没登录」。</summary>
            public bool NeedLogin;
            /// <summary>2026-12-22：本次新转存的副本 fid（要登记清理并写回 SavedFid）。</summary>
            public string StoredId;
            /// <summary>2026-12-30：转存副本的文件 fid；SavedFid 必须优先用它，不能用中转目录 id。</summary>
            public string StoredFileId;
            /// <summary>StoredId 是临时目录（阿里）：没有 StoredFileId 时不能把它当 SavedFid。</summary>
            public bool StoredIdIsFolder;
            /// <summary>2026-12-22：复用已有副本的 fid（不登记清理，只写回 SavedFid）。</summary>
            public string ReusedStoredId;
        }

        /// <summary>这次没能开始续传的一条，连同「为什么」与「是不是真的缺登录态」。</summary>
        /// <summary>续传批次持有的客户端引用：允许被换成「按网盘探活后的临时实例」， 并保留「借来的实例（全局/缓存里的）绝不 Dispose」这条规则 —— 它对应过「续传把全局会话弄死、用户必须重新登录」的事故。</summary>
        private sealed class ResumeClientRef
        {
            public QuarkClient Value;

            public ResumeClientRef(QuarkClient value)
            {
                Value = value;
            }
        }

        private sealed class SkippedResume
        {
            public string Name;
            public string Reason;
            public bool NeedLogin;
            /// <summary>2026-12-26（issue #41）：这条是「另一个账号/登录状态」下载的，不是登录态失效。</summary>
            public bool AccountMismatch;
        }

        private async Task<string> RefreshOtherPanLinkForPendingAsync(PanKind kind, string shareId,
            string passcode, string startFid, string fid, string token, CancellationToken ct,
            string name = null, long size = 0)
        {
            var r = await FetchShareLinkForPendingAsync(kind, shareId, passcode, startFid, fid, token, ct, name, size)
                .ConfigureAwait(false);
            return r == null ? null : r.Url;
        }

        /// <summary>PendingInfo 版本（下载中换链用）：先复用已转存副本，再带名字/大小取链（复用命中不重复转存）。</summary>
        private async Task<string> RefreshOtherPanLinkForPendingAsync(PendingInfo p, CancellationToken ct)
        {
            var kind = (PanKind)p.PanKind;
            string pname = System.IO.Path.GetFileName(p.Dest ?? "");
            if (!string.IsNullOrEmpty(p.SavedFid))
            {
                try
                {
                    var own = await OwnLinksForKindAsync(kind, new List<PanFileEntry>
                    {
                        new PanFileEntry { Fid = p.SavedFid, Token = "" },
                    }).ConfigureAwait(false);
                    var hitOwn = LinkPick.FirstUsable(own == null ? null : own.ToList());
                    if (hitOwn != null && !string.IsNullOrEmpty(hitOwn.DownloadUrl))
                    {
                        LogDetail("[续传] 换链：复用已转存副本重新取直链（未重复转存）：" + pname);
                        return hitOwn.DownloadUrl;
                    }
                }
                catch (Exception ex)
                {
                    LogDetail("[续传] 用已转存副本换链失败，改走重新取链：" + ex.Message);
                }
            }
            var r = await FetchShareLinkForPendingAsync(kind, p.PwdId, p.Passcode, p.StartFid, p.Fid, p.Token, ct, pname, p.Size)
                .ConfigureAwait(false);
            if (r != null)
            {
                if (!string.IsNullOrEmpty(r.StoredId) || !string.IsNullOrEmpty(r.StoredFileId))
                {
                    p.SavedFid = LinkPick.SavedFidOf(r.StoredFileId, r.StoredId, r.StoredIdIsFolder);
                    NoteStoredId(kind, LinkPick.CleanupIdOf(r.StoredId, r.StoredFileId, r.ReusedStoredId));
                }
                else if (!string.IsNullOrEmpty(r.ReusedStoredId))
                {
                    p.SavedFid = r.ReusedStoredId;
                }
            }
            return r == null ? null : r.Url;
        }

        private async Task<string> RefreshOtherPanLinkForPendingAsync(PendingTask p, CancellationToken ct)
        {
            var kind = (PanKind)p.PanKindValue;
            if (!string.IsNullOrEmpty(p.SavedFid))
            {
                try
                {
                    var own = await OwnLinksForKindAsync(kind, new List<PanFileEntry>
                    {
                        new PanFileEntry { Fid = p.SavedFid, Token = "" },
                    }).ConfigureAwait(false);
                    var hitOwn = LinkPick.FirstUsable(own == null ? null : own.ToList());
                    if (hitOwn != null && !string.IsNullOrEmpty(hitOwn.DownloadUrl))
                    {
                        LogDetail("[续传] 换链：复用已转存副本重新取直链（未重复转存）：" + p.Name);
                        return hitOwn.DownloadUrl;
                    }
                }
                catch (Exception ex)
                {
                    LogDetail("[续传] 用已转存副本换链失败，改走重新取链：" + ex.Message);
                }
            }
            var r = await FetchShareLinkForPendingAsync(kind, p.PwdId, p.Passcode, p.StartFid, p.Fid, p.Token, ct, p.Name, p.Size)
                .ConfigureAwait(false);
            if (r != null)
            {
                if (!string.IsNullOrEmpty(r.StoredId) || !string.IsNullOrEmpty(r.StoredFileId))
                {
                    p.SavedFid = LinkPick.SavedFidOf(r.StoredFileId, r.StoredId, r.StoredIdIsFolder);
                    NoteStoredId(kind, LinkPick.CleanupIdOf(r.StoredId, r.StoredFileId, r.ReusedStoredId));
                }
                else if (!string.IsNullOrEmpty(r.ReusedStoredId))
                {
                    p.SavedFid = r.ReusedStoredId;
                }
            }
            return r == null ? null : r.Url;
        }

        private async Task<RefreshedLink> FetchShareLinkForPendingAsync(PanKind kind, string shareId,
            string passcode, string startFid, string fid, string token, CancellationToken ct,
            string name = null, long size = 0)
        {
            IPanProvider provider = null;
            try
            {
                // 阿里/迅雷走 CreateProviderFor；新四家凭证在 Settings 新字段，用注册表直接建。
                provider = (kind == PanKind.Aliyun || kind == PanKind.Xunlei)
                    ? CreateProviderFor(kind)
                    : CreateExtendedPanProvider(kind);
                if (provider == null || !provider.IsLoggedIn)
                {
                    LogDetail(PanUrlParser.DisplayNameOf(kind)
                        + " 未配置凭证，无法为续传任务重新取链。请到设置里补上。");
                    return new RefreshedLink
                    {
                        NeedLogin = true,
                        Error = PanUrlParser.DisplayNameOf(kind) + " 没有登录态",
                    };
                }

                var shareRef = new PanShareRef
                {
                    Kind = kind,
                    ShareId = shareId ?? "",
                    Passcode = passcode ?? "",
                    StartFid = string.IsNullOrEmpty(startFid) ? "0" : startFid,
                };

                var one = new List<PanFileEntry>
                {
                    // 名字/大小要带上：迅雷转存前会按「同名同大小」复用中转文件夹里的旧副本，
                    // 不带就只能再转存一份（旧续传记录没有 SavedFid 时尤其明显）。
                    new PanFileEntry { Fid = fid, Token = token ?? "", Name = name ?? "", Size = size },
                };

                var links = await provider.GetShareDownloadLinksAsync(shareRef, one, ct)
                    .ConfigureAwait(false);

                var hit = links == null
                    ? null
                    : links.FirstOrDefault(l => !string.IsNullOrEmpty(l.DownloadUrl));
                if (hit == null)
                {
                    return new RefreshedLink
                    {
                        Error = string.IsNullOrEmpty(provider.LastError)
                            ? "服务端没返回直链"
                            : ErrorText.Describe(new QuarkApiException(provider.LastError)),
                    };
                }
                // 🚨 把 Size 一起带回去 —— 见 RefreshedLink 的注释。
                return new RefreshedLink
                {
                    Url = hit.DownloadUrl,
                    GuestCookie = hit.GuestCookie,
                    MaxConnections = hit.MaxConnections,
                    Size = hit.Size,
                    StoredId = hit.StoredId,
                    StoredFileId = hit.StoredFileId,
                    StoredIdIsFolder = hit.StoredIdIsFolder,
                    ReusedStoredId = hit.ReusedStoredId,
                };
            }
            catch (Exception ex)
            {
                LogDetail("续传取链失败（" + PanUrlParser.DisplayNameOf(kind) + "）: " + ex.Message);
                return new RefreshedLink { Error = ErrorText.Describe(ex) };
            }
            finally
            {
                if (provider != null)
                {
                    try { provider.Dispose(); } catch { /* 取链用的临时 provider 在 finally 里释放；Dispose 失败不影响已返回的 RefreshedLink（成功直链或错误原因）。 */ }
                }
            }
        }

        /// <summary>续传任务该带的下载 Cookie（按「这条任务来自哪家网盘」，不是当前登录账号）。</summary>
        private string PendingDownloadCookie(PanKind kind, QuarkClient quarkClient)
        {
            // provider 通道（阿里/迅雷/移动/115网盘/天翼/PikPak）：预签名直链不需要 Cookie，带了反而可能被判非法。
            if (LinkRoutePolicy.IsProviderKind(kind))
                return "";

            // 夸克 / UC：优先用**同一家**活客户端的新鲜 Cookie。
            if (quarkClient != null
                && quarkClient.Kind == kind
                && !string.IsNullOrEmpty(quarkClient.CookieStr))
            {
                return quarkClient.CookieStr;
            }

            // 兜底：账号库优先，其次配置快照（可能已过期，但总比空着强）。
            if (_settings == null) return "";
            return PanCredentialFor(kind);
        }

        /// <summary>算出「现在这一家网盘、当前登录的这个账号」的指纹。</summary>
        private string ComputeAccountTag(int panKind)
        {
            try
            {
                var kind = (PanKind)panKind;

                // 🚨 2026-11-22：令牌型（阿里/迅雷/PikPak）改用**真正的账号 id**（阿里 user_id / 迅雷 sub），
                // 不能因为算不出身份就把任务判死（红线 14）。
                if (GeZi.Core.Accounts.CredentialPolicies.IsTokenKind(kind))
                {
                    string aid = kind == PanKind.Aliyun
                        ? (_settings.AliyunUserId ?? "")
                        : kind == PanKind.Xunlei
                            ? (_settings.XunleiWebSub ?? "")
                            : "";   // PikPak 暂无可靠账号 id 字段：算不出就不判死
                    return string.IsNullOrEmpty(aid) ? "" : "aid:" + aid;
                }

                // 🚨 2026-11-22：必须取**这家网盘自己的**客户端（ClientForKind）。
                var ownClient = ClientForKind(kind);
                string cred = ownClient != null && !string.IsNullOrEmpty(ownClient.CookieStr)
                    ? ownClient.CookieStr
                    : PanCredentialFor(kind);
                return AccountStore.StableCookieFingerprint(cred);
            }
            catch { return ""; }
        }

        /// <summary>续传前校验账号是否匹配。</summary>
        private string CheckAccountMismatch(PendingTask p)
        {
            if (p == null) return "";
            // 老任务没有这个字段 → 不校验（不能把历史任务判死，这是兼容底线）
            if (string.IsNullOrEmpty(p.AccountTag)) return "";
            string now = ComputeAccountTag(p.PanKindValue);
            // 现在算不出指纹（没凭证/凭证残缺）→ 也不拦，交给后面的取链去报真实原因
            if (string.IsNullOrEmpty(now)) return "";
            if (string.Equals(now, p.AccountTag, StringComparison.Ordinal)) return "";
            // 🚨 2026-11-22：只有**同一类可靠身份**才比较。
            // 宁愿不说，也不许误判（红线 14）。
            if (!GeZi.Core.Support.AccountIdentity.Comparable(now, p.AccountTag)) return "";

            // 2026-12-06：原来只说「另一个账号」，可很多情况其实是同一个账号重新登录/换了设备，
            // 用户看到这句话只会觉得软件认错了。把两种可能都说清楚，并说明进度不会丢。
            string panName = PanUrlParser.DisplayNameOf((PanKind)p.PanKindValue);
            return "这条任务是「" + panName + "」的另一个登录状态下载的：可能是换了账号，"
                + "也可能是同一账号重新登录/换了设备。"
                + Environment.NewLine + Environment.NewLine
                + "进度记录都还在，不会从头下。换回原来的账号再试，或直接重新下载都会接着续。";
        }

        /// <summary>续传时给阿里/迅雷的**自有网盘**任务重新取直链。</summary>
        private async Task<string> RefreshOwnLinkForPendingAsync(PanKind kind, string fid,
            string token, CancellationToken ct)
        {
            var r = await FetchOwnLinkForPendingAsync(kind, fid, token, ct).ConfigureAwait(false);
            return r == null ? null : r.Url;
        }

        /// <summary>自有网盘取链的**带大小版本**（续传入队用）。</summary>
        private async Task<RefreshedLink> FetchOwnLinkForPendingAsync(PanKind kind, string fid,
            string token, CancellationToken ct)
        {
            IPanProvider provider = null;
            try
            {
                // 阿里/迅雷走 CreateProviderFor；新四家凭证在 Settings 新字段，用注册表直接建。
                provider = (kind == PanKind.Aliyun || kind == PanKind.Xunlei)
                    ? CreateProviderFor(kind)
                    : CreateExtendedPanProvider(kind);
                if (provider == null || !provider.IsLoggedIn)
                {
                    LogDetail(PanUrlParser.DisplayNameOf(kind)
                        + " 未配置凭证，无法为续传任务重新取链。请到设置里补上。");
                    return new RefreshedLink
                    {
                        NeedLogin = true,
                        Error = PanUrlParser.DisplayNameOf(kind) + " 没有登录态",
                    };
                }

                var one = new List<PanFileEntry>
                {
                    new PanFileEntry { Fid = fid, Token = token ?? "" },
                };

                var links = await provider.GetOwnDownloadLinksAsync(one, ct).ConfigureAwait(false);
                var hit = links == null
                    ? null
                    : links.FirstOrDefault(l => !string.IsNullOrEmpty(l.DownloadUrl));
                if (hit == null)
                {
                    return new RefreshedLink
                    {
                        Error = string.IsNullOrEmpty(provider.LastError)
                            ? "服务端没返回直链"
                            : ErrorText.Describe(new QuarkApiException(provider.LastError)),
                    };
                }
                return new RefreshedLink { Url = hit.DownloadUrl, Size = hit.Size, GuestCookie = hit.GuestCookie, MaxConnections = hit.MaxConnections };
            }
            catch (Exception ex)
            {
                LogDetail("续传取链失败（" + PanUrlParser.DisplayNameOf(kind) + "）: " + ex.Message);
                return new RefreshedLink { Error = ErrorText.Describe(ex) };
            }
            finally
            {
                if (provider != null)
                {
                    try { provider.Dispose(); } catch { /* 自有网盘的 provider 同样在 finally 释放；Dispose 失败不影响返回的直链或错误信息。 */ }
                }
            }
        }

        /// <summary>PendingTask 版本（重启后续传用）。</summary>
        /// <summary>为一条「缺分享 ID」的续传记录找回它所属的分享 ID。</summary>
        private string TryRecoverShareIdForPending(PendingTask p)
        {
            // 🚨🚨 2026-11-02 撤销上一轮的错误实现。
            // 猜错的代价（去请求一个别人的分享）比直接失败更糟。
            return null;
        }
    }
}
