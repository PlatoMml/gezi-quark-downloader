// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Support;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.DownloadEngine.Framework;
using GeZi.DownloadEngine.Storage;

namespace GeZi.DownloadEngine
{
    public enum JobState
    {
        Queued,

        /// <summary>已进入任务列表，但还没轮到取直链（等待并发槽位）。</summary>
        WaitingLink,

        Downloading,
        Paused,
        Completed,
        Failed,
        Cancelled,

        /// <summary>任务被**主动跳过**，不是失败。</summary>
        Skipped,

        /// <summary>「已请求取消，但下载器还没真正退出」的中间态。</summary>
        Cancelling,
    }

    /// <summary>任务状态/进度更新事件。</summary>
    public class JobUpdate
    {
        public DownloadJob Job { get; set; }
        public JobState State { get; set; }
        public DownloadProgress Progress { get; set; }
        public string Error { get; set; }
    }

    /// <summary>批量下载调度器：限制并发任务数，每个任务内部再用融合引擎分片下载。</summary>
    public class DownloadScheduler : IDisposable
    {
        private readonly SemaphoreSlim _sem;

        /// <summary>同时下载任务数上限（构造时固定）。</summary>
        private readonly int _maxConcurrent;

        /// <summary>网盘数量（自检钉死必须等于 PanConnBudget.PanCount）。</summary>
        public static int PanLeaseCount
        {
            get { return GeZi.Core.Support.PanConnBudget.PanCount; }
        }

        /// <summary>每个**磁盘**当前正在跑的任务数（用于机械盘并发按盘聚合）。</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> DiskRunning =
            new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>登记一个任务进入某块盘（返回进入后的在跑数）。</summary>
        private static int EnterDisk(string path)
        {
            string key = GeZi.Core.Support.DiskConnBudget.DriveKey(path);
            return DiskRunning.AddOrUpdate(key, 1, (k, v) => v + 1);
        }

        /// <summary>撤销登记（&lt; 0 时归零，绝不出现负数导致份额算错）。</summary>
        private static void LeaveDisk(string path)
        {
            string key = GeZi.Core.Support.DiskConnBudget.DriveKey(path);
            try
            {
                DiskRunning.AddOrUpdate(key, 0, (k, v) => v > 1 ? v - 1 : 0);
            }
            catch
            {
                // 计数器异常勿拖垮下载
            }
        }

        /// <summary>该盘上当前在跑的任务数（&lt; 1 时返回 1，避免除零）。</summary>
        private static int RunningOnDisk(string path)
        {
            string key = GeZi.Core.Support.DiskConnBudget.DriveKey(path);
            int n;
            if (DiskRunning.TryGetValue(key, out n) && n > 0) return n;
            return 1;
        }

        /// <summary>2026-12-28：全局限速由宿主统一注入；任务不再各自 SetRate 覆盖。</summary>
        public static long GlobalRateLimitBytes { get; set; }

        /// <summary>诊断日志出口（转给融合引擎）。</summary>
        public Action<string> Log { get; set; }

        /// <summary>结构化诊断出口。由 UI 层的诊断面板挂上，转发自融合引擎的进度事件。</summary>
        public Action<DiagnosticsSnapshot> Diagnostics { get; set; }

        /// <summary>融合引擎的落盘策略。 null = 自动（默认）：按目标磁盘介质挑 —— 固态盘用随机写（无合并阶段，写完即完），机械盘用顺序写（全程顺序 I/O）。</summary>
        public GeZi.DownloadEngine.Storage.StorageMode? FusionStorageMode { get; set; }

        /// <summary>融合引擎顺序落盘的重排窗口；0 = 默认 32 MB。</summary>
        public long FusionSequentialWindowBytes { get; set; }

        /// <summary>目标在机械盘时的并发上限。</summary>
        public int HddMaxConcurrency { get; set; } = 128;

        // ==== 同路径互斥 ====
        private static readonly ConcurrentDictionary<string, DownloadJob> _activeDests =
            new ConcurrentDictionary<string, DownloadJob>(StringComparer.OrdinalIgnoreCase);

        /// <summary>把目标路径规范成互斥用的 key（取绝对路径，失败则退回原串）。</summary>
        private static string DestKey(string dest)
        {
            try { return Path.GetFullPath(dest); }
            catch { return dest; }
        }

        public DownloadScheduler(int maxConcurrent = 3, int connBudget = ThreadAllocator.DefaultBudget)
        {
            _maxConcurrent = Math.Max(1, maxConcurrent);
            _sem = new SemaphoreSlim(_maxConcurrent);
            NetworkConfig.Apply(connBudget);
        }

        /// <summary>全局连接预算上限。仅供诊断/日志。</summary>
        public int ConnectionBudget => ThreadAllocator.DefaultBudget;

        /// <summary>当前调度器实际允许的同时下载任务数（取链水位按它算，避免设置改动后与信号量不一致）。</summary>
        public int MaxConcurrent => _maxConcurrent;

        /// <summary>2026-12-28：多任务各自独立并发，不再有共享租约；保留属性供诊断/自检兼容。</summary>
        public int LeasedConnections
        {
            get { return 0; }
        }

        public async Task RunAllAsync(IReadOnlyList<DownloadJob> jobs, IProgress<JobUpdate> progress, CancellationToken globalCancel)
        {
            // 2026-12-28：全局限速只由宿主设置一次，任务不再各自覆盖。
            GlobalRateLimiter.Instance.SetRate(GlobalRateLimitBytes);
            // 份额分母用批次规模：sem.CurrentCount 先到先读，三任务各算 256/256/170 超预算。
            // 2026-11-07：单文件分母按 1（否则 512/3≈170 吃不满，实测在飞 163~177）；≥2 仍均分。
            int planned = GeZi.Core.Support.DownloadSizing.PlannedConcurrency(jobs.Count, _maxConcurrent);
            var tasks = jobs.Select(job => RunOneAsync(job, _sem, planned, progress, globalCancel)).ToArray();
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        public void Dispose() => _sem.Dispose();

        /// <summary>决定这次任务用哪种落盘策略。</summary>
        private StorageMode ResolveStorageMode(DownloadJob job)
        {
            DiskMediaKind kind = DiskMedia.DetectForPath(job.Dest);
            // 探测只供日志与 HddMaxConcurrency。
            bool usb = DiskMedia.IsUsbAttached(job.Dest);

            // 2026-11-22 顺序写下架，恒共写；恢复时改 DiskMedia.StorageModeForPath 并加回分支。
            StorageMode mode = DiskMedia.StorageModeForPath(job.Dest);

            // UI 用（TaskItem.CanPlay）；恒 1（共写），播放不受限。
            job.ResolvedStorageMode = (int)mode;

            char drive;
            if (DiskMedia.TryConsumeFirstProbeForPath(job.Dest, out drive))
            {
                Log?.Invoke("[落盘] " + drive + ": 判定为 " + DiskMedia.Describe(kind)
                    + (usb ? "，走 USB 总线" : "")
                    + "，本次走共写（预分配 + 写合并，可边下边看）");
            }
            return mode;
        }

        /// <summary>正在下载的融合引擎服务实例，按目标路径索引。</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DownloadService> _activeServices =
            new System.Collections.Concurrent.ConcurrentDictionary<string, DownloadService>(StringComparer.OrdinalIgnoreCase);

        /// <summary>还没开始下载就点了「边下边看」的文件：记下播放位置，等服务创建后补设窗口。</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _playbackHints =
            new System.Collections.Concurrent.ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        /// <summary>设置某个文件的播放优先级窗口（边下边看）。</summary>
        public bool SetPlaybackPriority(string destPath, long offset, long length)
        {
            if (string.IsNullOrEmpty(destPath))
                return false;

            DownloadService svc;
            if (!_activeServices.TryGetValue(destPath, out svc) || svc == null)
            {
                // 未开下：记位置，服务实例创建后补设。
                _playbackHints[destPath] = offset;
                return false;
            }

            svc.SetPriorityWindow(offset, length);
            return true;
        }

        /// <summary>这个文件「从 0 开始已经连续下完」多少字节；不在下载中返回 false。</summary>
        public bool TryGetContiguousPrefix(string destPath, out long prefix)
        {
            prefix = 0;
            if (string.IsNullOrEmpty(destPath))
                return false;
            DownloadService svc;
            if (!_activeServices.TryGetValue(destPath, out svc) || svc == null)
                return false;
            prefix = svc.ContiguousDownloadedPrefix();
            return true;
        }

    /// <summary>边下边看（本地代理）：[from, to] 能不能读。</summary>
    public bool IsRangeDownloaded(string destPath, long from, long to)
    {
        if (string.IsNullOrEmpty(destPath))
            return false;
        DownloadService svc;
        if (!_activeServices.TryGetValue(destPath, out svc) || svc == null)
            return false;
        return svc.IsRangeDownloaded(from, to);
    }

    // / <summary>
    public long ReadableEndFrom(string destPath, long from, long limit)
    {
        // 任务不在下载（完成/取消/未建服务）＝文件完整，返 MaxValue 放行。
        // 返 from-1 会被当「零字节」，挡住能播的文件。
        if (string.IsNullOrEmpty(destPath))
            return long.MaxValue;
        DownloadService svc;
        if (!_activeServices.TryGetValue(destPath, out svc) || svc == null)
            return long.MaxValue;
        return svc.ReadableEndFrom(from, limit);
    }

    /// <summary>边下边看：播放器正在读 ，把那一片提到队首。</summary>
    public void PointPlaybackAt(string destPath, long offset)
    {
        if (string.IsNullOrEmpty(destPath))
            return;
        DownloadService svc;
        if (!_activeServices.TryGetValue(destPath, out svc) || svc == null)
            return;
        svc.PointPlaybackAt(offset);
    }

        /// <summary>边下边看：播放器已经读走 [from, to]，记进消费账本（回看时优先补齐）。</summary>
        public void MarkPlaybackConsumed(string destPath, long from, long to)
        {
            if (string.IsNullOrEmpty(destPath))
                return;
            DownloadService svc;
            if (!_activeServices.TryGetValue(destPath, out svc) || svc == null)
                return;
            svc.MarkPlaybackConsumed(from, to);
        }

        /// <summary>边下边看：播放器卡在 ，给那一片换一条直链。</summary>
        public void NudgeChunkAt(string destPath, long offset)
        {
            if (string.IsNullOrEmpty(destPath))
                return;
            DownloadService svc;
            if (!_activeServices.TryGetValue(destPath, out svc) || svc == null)
                return;
            svc.NudgeChunkAt(offset);
        }

        /// <summary>边下边看：索引区（尾部/探测）优先登记；不挪播放锚点（2026-12-20 起播优化）。</summary>
        public void PointIndexAt(string destPath, long from, long to)
        {
            if (string.IsNullOrEmpty(destPath))
                return;
            DownloadService svc;
            if (!_activeServices.TryGetValue(destPath, out svc) || svc == null)
                return;
            svc.PointIndexAt(from, to);
        }

        /// <summary>边下边看救援：播放器卡在索引/探测小区间时并行补齐这一小段（2026-12-20）。</summary>
        public void RescueRange(string destPath, long from, long to)
        {
            if (string.IsNullOrEmpty(destPath))
                return;
            DownloadService svc;
            if (!_activeServices.TryGetValue(destPath, out svc) || svc == null)
                return;
            svc.RescueRange(from, to);
        }

        /// <summary>边下边看：让正在写这个文件的服务把内存里的数据刷到盘上，播放器才读得到。</summary>
        public bool FlushForPlayback(string destPath, int timeoutMs)
        {
            if (string.IsNullOrEmpty(destPath))
                return false;
            DownloadService svc;
            if (!_activeServices.TryGetValue(destPath, out svc) || svc == null)
                return false;
            return svc.FlushForPlayback(timeoutMs);
        }

        /// <summary>边下边看：打开「跟随第一个空洞」模式（点播放时调用）。</summary>
        public bool SetPlaybackFollow(string destPath, long anchor)
        {
            if (string.IsNullOrEmpty(destPath))
                return false;
            DownloadService svc;
            if (!_activeServices.TryGetValue(destPath, out svc) || svc == null)
                return false;
            svc.SetPlaybackFollow(anchor);
            return true;
        }

        /// <summary>2026-12-28：运行中改内存写缓冲后，把新上限同步到当前活跃任务。</summary>
        public void UpdateMemoryBufferLimits()
        {
            try
            {
                foreach (var kv in _activeServices)
                {
                    DownloadService svc = kv.Value;
                    if (svc == null) continue;
                    bool hdd = DiskMedia.TreatsAsHdd(kv.Key);
                    long bytes = GeZi.Core.Support.DownloadSizing.MemoryBufferBytes(hdd);
                    svc.SetMemoryBufferBytes(bytes);
                }
            }
            catch
            {
                // 运行中更新失败不影响下载；新任务仍会读取新预算。
            }
        }

        /// <summary>取消某个文件的播放优先级（恢复纯 FIFO）。</summary>
        public void ClearPlaybackPriority(string destPath)
        {
            DownloadService svc;
            if (!string.IsNullOrEmpty(destPath) && _activeServices.TryGetValue(destPath, out svc) && svc != null)
            {
                svc.SetPriorityWindow(-1, 0);
                svc.ClearPlaybackFollow();
            }
        }

        private async Task RunOneAsync(DownloadJob job, SemaphoreSlim sem, int plannedConcurrency, IProgress<JobUpdate> progress, CancellationToken globalCancel)
        {
            // 2026-11-22：排队等槽须可被取消打断，否则删第 5 位要等前 4 个跑完。
            Task waitSlot = sem.WaitAsync(globalCancel);
            bool cancelledWhileQueued = false;
            using (var slotWatch = CancellationTokenSource.CreateLinkedTokenSource(job.Cancel.Token))
            {
                Task cancelSignal = Task.Delay(Timeout.Infinite, slotWatch.Token);
                cancelledWhileQueued = await Task.WhenAny(waitSlot, cancelSignal).ConfigureAwait(false) != waitSlot;

                // 拆无限等待定时器，观察 TaskCanceledException
                slotWatch.Cancel();
                try { await cancelSignal.ConfigureAwait(false); } catch { /* 这是我们自己取消的无限等待定时器，TaskCanceledException 是预期结果，只需 observe 掉避免未观察异常。 */ }
            }

            if (cancelledWhileQueued)
            {
                // 槽位后到也须归还，否则永久泄漏、后续任务排不进。
                _ = waitSlot.ContinueWith(
                    t => { if (t.Status == TaskStatus.RanToCompletion) sem.Release(); },
                    TaskScheduler.Default);
                Report(progress, job, JobState.Cancelled, "已取消（尚未开始下载）");
                return;
            }

            await waitSlot.ConfigureAwait(false);

            // 同路径互斥抢不到则跳过；仅 owned 可 finally 移除，否则删别人的锁。
            string destKey = DestKey(job.Dest);
            bool owned = false;
            int leased = 0;
            // 活跃任务计数成对标记；多任务不再共享连接预算。
            bool activeEntered = false;
            // 磁盘在跑数成对标记（同 panEntered）：
            // 仅在登记成功后才在 finally 减，免减别人的计数。
            bool diskEntered = false;
            try
            {
                if (!_activeDests.TryAdd(destKey, job))
                {
                    // 删后重下须放行，勿报「同一文件正在下载」。
                    DownloadJob holder;
                    bool stale = _activeDests.TryGetValue(destKey, out holder)
                                 && holder != null && holder.DeleteAndRemoveRequested;
                    if (!stale || !_activeDests.TryUpdate(destKey, job, holder))
                    {
                        Report(progress, job, JobState.Skipped, "同一文件正在下载中");
                        return;
                    }
                    Log?.Invoke("[互斥] 旧任务已被删除（收尾中），新任务接手同一目标路径：「" + job.Dest + "」");
                }
                owned = true;

                // 登记活跃任务数，供内存写缓冲按实际活跃任务切分。
                System.Threading.Interlocked.Increment(ref GeZi.Core.Support.DownloadSizing.ActiveTasks);
                activeEntered = true;

                // 磁盘软上限前登记在跑数，否则 3 任务同盘各拿满 128 路。
                EnterDisk(job.Dest);
                diskEntered = true;

                // 网盘连接租约：额度不足等释放，免三任务各开 256 顶穿账号。
                int want = job.Threads > 0 ? job.Threads : QuarkConstants.DownloadThreads;
                // 先夹网盘天花板（夸克512/UC256/阿里64/迅雷16），
                // 否则迅雷要 100 会到 MaxParallelCount 才夹，日志假申请。
                int panCap = GeZi.Core.Support.PanConnBudget.BudgetFor(job.PanKind);
                if (want > panCap) want = panCap;
                if (want > ThreadAllocator.DefaultBudget) want = ThreadAllocator.DefaultBudget;
                // 2026-12-28：小文件按最小分片反推有用并发，少占租约、少空转；大文件不降。
                int usefulWant = GeZi.DownloadEngine.Planning.ChunkSplitter.UsefulConcurrency(job.ExpectedSize, want);
                if (usefulWant < want)
                {
                    Log?.Invoke("[并发] 文件较小（" + job.ExpectedSize + " 字节），本任务并发从 "
                        + want + " 降到 " + usefulWant + "（避免空转）");
                    want = usefulWant;
                }

                // 机械盘按盘聚合：HDD 随机写受寻道限（512 并发约 6 MB/s、32 并发约 60 MB/s）。
                if (DiskMedia.TreatsAsHdd(job.Dest))
                {
                    int diskCap = GeZi.Core.Support.DiskConnBudget.DiskCapFor(true, HddMaxConcurrency);
                    int diskRunning = RunningOnDisk(job.Dest);
                    int diskSoft = GeZi.Core.Support.DiskConnBudget.SoftCap(diskCap, diskRunning);
                    int before = want;
                    want = GeZi.Core.Support.DiskConnBudget.Apply(want, diskSoft);
                    if (want < before)
                    {
                        Log?.Invoke("[落盘] 目标在机械盘，本盘同时 " + diskRunning + " 个任务共享 "
                            + diskCap + " 条连接，本任务并发从 " + before + " 降到 " + want
                            + "（HDD 随机写受寻道限制，并发越低越快）");
                    }
                }

                // 2026-10-25 网盘封顶：迅雷单 IP 16 路（137 片全开 503，退避后 1 MB/s；16 路实测 12.98 MB/s）；
                // 阿里单 IP 约 2.5 MB/s，64 路足；夸克/UC 不限，256 跑满。
                if (job.MaxParallelCount > 0 && want > job.MaxParallelCount)
                {
                    Log?.Invoke("[并发] 该网盘上限 " + job.MaxParallelCount + " 条连接，本任务 "
                        + want + " -> " + job.MaxParallelCount
                        + "（服务端按单 IP 限流，并发过高会被 503 拒绝、反而更慢）");
                    want = job.MaxParallelCount;
                }

                // 2026-12-28：多任务各自独立，不再共享 2048 预算/租约/全局池。
                // 每个任务按自己的网盘设置吃满（最高 2048/任务）；机械盘/小文件/服务端上限仍按本任务夹取。
                leased = want;
                if (Log != null)
                    Log("[并发] 本任务独立并发：" + leased
                        + "（设置 " + job.Threads + "，网盘上限 " + panCap
                        + "，同批计划 " + plannedConcurrency + " 个任务；多任务不共享）");

                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(globalCancel, job.Cancel.Token))
                {
                    Report(progress, job, JobState.Downloading);

                    var perFile = new JobProgressAdapter(job, progress);
                    DownloadResult res;

                    // 融合引擎：bezzad 调度+自有分片/传输/落盘/校验；
                    // 它自管并发，不走 using。
                    StorageMode resolvedMode = ResolveStorageMode(job);
                    string nameForLog = job.Name;

                    // 2026-11-14 任务级重试（用户：任何文件不可轻言失败）：网络抖动勿判死。
                    // 重试 3 次（3s/8s），IsRetryableFailure 判无意义即止；从 .geziresume 续传。
                    const int MaxAttempts = 3;
                    int attempt = 0;
                    for (attempt = 1; ; attempt++)
                    {
                        res = await FusionDownloader.DownloadAsync(
                            job, leased, perFile, linked.Token, job.Pause,
                            resolvedMode, FusionSequentialWindowBytes,
                            job.Md5, job.Sha1, job.Sha256, Log,
                            svc =>
                            {
                                // 登记到表，UI 可随时调优先级。
                                _activeServices[destKey] = svc;
                                // 先点播放再下载的，这里补设窗口。
                                long ps, pl;
                                if (_playbackHints.TryGetValue(destKey, out ps))
                                {
                                    _playbackHints.TryRemove(destKey, out pl);
                                    svc.SetPriorityWindow(ps, 64L * 1024 * 1024);
                                }
                            },
                            Diagnostics).ConfigureAwait(false);

                        if (res.Ok)
                            break;
                        // 取消/暂停→取消：立刻收手，勿重试。
                        if (linked.IsCancellationRequested)
                            break;
                        // 已经试满 3 次。
                        if (attempt >= MaxAttempts)
                            break;
                        // 此类失败重试无用（校验不符/磁盘满/无权限/文件不存在）。
                        if (!IsRetryableFailure(res.Message))
                            break;

                        int delayMs = attempt == 1 ? 3000 : 8000;
                        if (Log != null)
                            Log("[重试] " + nameForLog + " 第 " + attempt + "/" + MaxAttempts
                                + " 次失败（" + res.Message + "），"
                                + (delayMs / 1000) + " 秒后自动重试，已下载部分会接着用，不会重下。");
                        try
                        {
                            await Task.Delay(delayMs, linked.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }

                    if (res.Ok)
                        // 校验结果带到 UI：完成≠已验证，须见「校验通过」或「未校验（无哈希）」。
                        Report(progress, job, JobState.Completed, res.Message);
                    else if (linked.IsCancellationRequested)
                        Report(progress, job, JobState.Cancelled, res.Message);
                    else
                    {
                        // 2026-12-28：永不判失败。保留文件/进度，转为「可继续/可重试」的中性状态。
                        string failMsg = res.Message ?? "";
                        failMsg = failMsg.Replace("失败", "未完成");
                        if (attempt > 1 && failMsg.IndexOf("进度已保留", StringComparison.Ordinal) < 0)
                        {
                            failMsg += "（已自动重试 " + (attempt - 1) + " 次，进度已保留）";
                        }
                        if (string.IsNullOrEmpty(failMsg))
                            failMsg = "未完成，进度已保留，可继续/重试";
                        else if (failMsg.IndexOf("可继续", StringComparison.Ordinal) < 0
                            && failMsg.IndexOf("进度已保留", StringComparison.Ordinal) < 0)
                            failMsg = "未完成，进度已保留，可继续/重试：" + failMsg;
                        Report(progress, job, JobState.Paused, failMsg);
                    }
                }
            }
            finally
            {
                // 2026-12-28：任务结束释放 H2 按任务连接池/状态与重连窗口，避免跨任务累积。
                try
                {
                    string taskKey = job.Dest ?? job.Name ?? "";
                    GeZi.DownloadEngine.Transport.H2ChunkTransport.ForgetTask(taskKey);
                    GeZi.DownloadEngine.Framework.SpeedReconnectGovernor.Forget(taskKey);
                }
                catch
                {
                    // 清理失败不影响任务收尾；连接/窗口由后续任务或进程退出回收。
                }
                // 多任务不共享租约；这里只维护活跃任务计数。
                if (activeEntered)
                {
                    System.Threading.Interlocked.Decrement(ref GeZi.Core.Support.DownloadSizing.ActiveTasks);
                }
                // 退出本盘在跑数，同样在归还后。
                if (diskEntered)
                    LeaveDisk(job.Dest);
                // 下载结束必到此，释放目标路径供「删除后重下」。
                if (owned)
                {
                    // 只移自己那份：占位或已被重下任务接手，
                    // 按 key 删会删新任务的锁，互斥失效。
                    DownloadJob held;
                    if (_activeDests.TryGetValue(destKey, out held) && ReferenceEquals(held, job))
                    {
                        DownloadJob _;
                        _activeDests.TryRemove(destKey, out _);
                    }
                }
                // 须摘服务实例，否则续传/重下拿到旧实例
                {
                    DownloadService dead;
                    _activeServices.TryRemove(destKey, out dead);
                }
                sem.Release();
            }
        }

        /// <summary>判断这次失败值不值得自动重试。</summary>
        /// <summary>这次失败值不值得自动重试。</summary>
        private static bool IsRetryableFailure(string message)
        {
            return GeZi.Core.Support.RetryPolicy.IsRetryableFailure(message);
        }


        private static void Report(IProgress<JobUpdate> progress, DownloadJob job, JobState state, string error = "")
        {
            progress?.Report(new JobUpdate { Job = job, State = state, Error = error });
        }

        private sealed class JobProgressAdapter : IProgress<DownloadProgress>
        {
            /// <summary>进度帧的合并窗口（毫秒）。</summary>
            /// <remarks>
            /// 🚨 2026-11-22：引擎每读一个 64KB 就抛一次进度，25 MB/s 下是每秒 400 帧、
            /// 多任务叠加轻松破千。原来这里原样转给 <see cref="IProgress{T}"/>，
            /// 而这个 <c>Progress&lt;JobUpdate&gt;</c> 会逐帧 Dispatcher 投递到 UI 线程，
            /// 每一帧还要走 <c>FindTaskRow</c> + 十几次属性变更 —— 用户实测
            /// 「下载时整个窗口点不动、CPU 80%」（issue #31/#32）就是这个原因。
            /// 同文件里 diagnostics 那条路反而有 2 秒节流，UI 这条当初漏了。
            /// </remarks>
            private const int ReportIntervalMs = 100;

            private readonly DownloadJob _job;
            private readonly IProgress<JobUpdate> _outer;

            private long _lastReportTicks;
            private string _lastPhase;
            private long _lastTotal;

            public JobProgressAdapter(DownloadJob job, IProgress<JobUpdate> outer)
            {
                _job = job;
                _outer = outer;
            }

            public void Report(DownloadProgress value)
            {
                if (value == null)
                {
                    return;
                }

                // 两类帧须原样透传，合并会毁修复：① 阶段变化（「正在合并分片」是保活唯一兜底，吞了会释放保活、电脑睡）；
                // ② 总长 0→正（OnJobUpdate 据此落盘 Size，吞了重启大小未知）。已下字节可由 Done 带出（10 帧/秒）。
                bool mustPass = !string.Equals(value.Phase ?? "", _lastPhase ?? "", StringComparison.Ordinal)
                    || (_lastTotal <= 0 && value.Total > 0);

                long now = Environment.TickCount;
                if (!mustPass && now - _lastReportTicks < ReportIntervalMs)
                {
                    return;
                }

                _lastPhase = value.Phase;
                _lastTotal = value.Total;
                _lastReportTicks = now;

                _outer?.Report(new JobUpdate { Job = _job, State = JobState.Downloading, Progress = value });
            }
        }
    }
}
