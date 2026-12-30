// GeZi 鸽子下载器 — 多网盘下载器

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GeZi.DownloadEngine.Framework;
using GeZi.DownloadEngine.Planning;
using GeZi.DownloadEngine.Resume;
using GeZi.DownloadEngine.Storage;
using GeZi.DownloadEngine.Transport;
using GeZi.DownloadEngine.Validation;

namespace GeZi.DownloadEngine
{
    /// <summary>融合引擎入口 —— 用 bezzad 的调度框架 + 我们自己的四个零件跑一个下载任务。</summary>
    public static class FusionDownloader
    {
        /// <summary>h2 通道下的慢速绝对下限（字节/秒）。</summary>
        public const long H2SlowFloorBps = 0;

        /// <summary>2026-12-28：单任务降速自愈上限，避免无限换链。</summary>
        private const int MaxSelfHealPerTask = 12;

        /// <summary>未指定线程数时的默认并发。</summary>
        public const int DefaultThreads = 16;

        /// <summary>跑一个下载任务。由 调用。</summary>
        /// <param name="job">任务描述（URL / 目标路径 / Cookie / UA / Referer / Origin / 哈希）。</param>
        /// <param name="threads">并发数；0 表示用 。</param>
        /// <param name="progress">进度回调。</param>
        /// <param name="cancel">取消令牌。</param>
        /// <param name="pause">暂停令牌。</param>
        /// <param name="storageMode">落盘策略。</param>
        /// <param name="sequentialWindowBytes">顺序落盘的重排窗口；0 = 默认 32 MB。</param>
        /// <param name="expectedMd5">期望 MD5（取链接口有就给）。</param>
        /// <param name="expectedSha1">期望 SHA-1。</param>
        /// <param name="expectedSha256">期望 SHA-256。</param>
        /// <param name="log">诊断日志（可为 null）。</param>
        /// <param name="onServiceReady">服务实例创建后回调一次，调用方可借它调用 实现「边下边看」的播放优先级。</param>
        /// <param name="diagnostics">结构化诊断快照（约每 2 秒一次），驱动任务行的「连接车道」。</param>
        public static async Task<DownloadResult> DownloadAsync(
            DownloadJob job,
            int threads,
            IProgress<DownloadProgress> progress,
            CancellationToken cancel,
            PauseToken pause,
            StorageMode storageMode = StorageMode.Shared,
            long sequentialWindowBytes = 0,
            string expectedMd5 = null,
            string expectedSha1 = null,
            string expectedSha256 = null,
            Action<string> log = null,
            Action<DownloadService> onServiceReady = null,
            Action<DiagnosticsSnapshot> diagnostics = null)
        {
            if (job == null)
            {
                return new DownloadResult { Ok = false, Message = "任务为空" };
            }

            if (string.IsNullOrWhiteSpace(job.Url))
            {
                return new DownloadResult { Ok = false, Message = "下载地址为空" };
            }

            if (string.IsNullOrWhiteSpace(job.Dest))
            {
                return new DownloadResult { Ok = false, Message = "目标路径为空" };
            }

            // 2026-12-03：开跑查链龄，久排换新链免 401/403；须前置 PreflightProbe
            string agedUrl = await RefreshAgedLinkAsync(job, cancel, log).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(agedUrl))
            {
                job.Url = agedUrl;
            }

            // 预检 DNS：256 连接同步，抖动 1 秒全灭、异常上界面⇒改多等几百毫秒（PreflightProbe）
            string preflight = await PreflightProbe
                .CheckAsync(job.Url, cancel, log)
                .ConfigureAwait(false);
            if (preflight != null)
            {
                if (log != null)
                {
                    log("下载前预检失败：" + preflight);
                }
                return new DownloadResult { Ok = false, Message = preflight };
            }

            int eff = threads > 0 ? threads : DefaultThreads;
            if (eff > ChunkSplitter.MaxRealConcurrency)
            {
                eff = ChunkSplitter.MaxRealConcurrency;
            }
            if (eff < 1)
            {
                eff = 1;
            }
            // 2026-12-28：小文件按最小分片反推「有用并发」，避免 11MB 也开 512 路空转；
            // 大文件不降，速度优先。
            int useful = ChunkSplitter.UsefulConcurrency(job.ExpectedSize, eff);
            if (useful < eff)
            {
                log?.Invoke("[并发] 文件较小（" + job.ExpectedSize + " 字节），并发从 " + eff + " 降到 " + useful + "（避免空转）");
                eff = useful;
            }

            // 直链自愈（2026-10-28）：签名直链，夸克/UC TTL 300 秒；9.5GB 26MB/s 必过期
            int maxRefreshes = MaxLinkRefreshes;
            bool maxRefreshesSized = false;
            int refreshes = 0;
            int quickFailStreak = 0;
            // 停滞换链单列：一次 6 分钟，不与 4xx 共用 400 次，免干等小时。
            bool stallRefreshUsed = false;
            string currentUrl = job.Url;
            long expectedTotal = 0;
            Exception finalFailure = null;
            bool wasCancelled = false;
            var sw = Stopwatch.StartNew();

            // ---- 降速自愈 ----
            int selfHealCount = 0;
            int selfHealNeeded = 0;
            long healRecoverSinceTicks = 0;
            // 跨轮全局峰值只增不减，判本轮有无希望。
            // 原 5 分钟冷却太钝；改看：①开局仍近全局峰值 ②现速<本轮峰值 40% 且续 6 秒。
            double globalPeakBps = 0;

            // ---- 直链池（轮换）：2026-11-21 实测新链突发窗口 20~40 秒（40.55 MB/s 20 秒落 4.15）；夸克 23018 按取链频率风控⇒取链/换链解耦：取 N 条入池轮换，取链降 1/N。
            var linkPool = new System.Collections.Generic.List<string>();
            int linkPoolCursor = 0;
            // 取链与重建同动这两字段⇒加锁互斥。
            var linkPoolGate = new object();
            if (job.AlternateUrls != null)
            {
                foreach (string u in job.AlternateUrls)
                {
                    if (!string.IsNullOrEmpty(u)) linkPool.Add(u);
                }
            }
            if (linkPool.Count > 0)
            {
                currentUrl = linkPool[0];
                linkPoolCursor = 1;
                // 清多链：轮换只跑一链，否则分片按模摊 N 链、同耗一窗。
                job.AlternateUrls = null;
            }

            /// <summary>池里还剩几条没消费（日志用）。</summary>
            int PoolLeft()
            {
                lock (linkPoolGate) return Math.Max(0, linkPool.Count - linkPoolCursor);
            }

            // 换链后采样窗口：跳前 5 秒（重连初速冲高，计入平均则永判有效，15:13 连环换链之因）。
            string sampleUrl = currentUrl;
            long sampleStartTicks = Environment.TickCount;
            double sampleSumBps = 0;
            int sampleCount = 0;
            const long SampleSkipMs = 5000;

            // 取下一条链：池内轮换，池空才打接口。
            async System.Threading.Tasks.Task<(string Url, bool FromPool)> ResolveNextLinkAsync()
            {
                lock (linkPoolGate)
                {
                    while (linkPoolCursor < linkPool.Count)
                    {
                        string pooled = linkPool[linkPoolCursor];
                        linkPoolCursor++;
                        if (!string.IsNullOrEmpty(pooled)
                            && !string.Equals(pooled, currentUrl, StringComparison.Ordinal))
                        {
                            return (pooled, true);
                        }
                    }
                }

                // 池空再取 N 条（降 1/N）。
                if (job.AlternateUrlsRefresher != null)
                {
                    try
                    {
                        System.Collections.Generic.IList<string> fresh =
                            await job.AlternateUrlsRefresher(cancel).ConfigureAwait(false);
                        if (fresh != null && fresh.Count > 0)
                        {
                            lock (linkPoolGate)
                            {
                                linkPool.Clear();
                                foreach (string u in fresh)
                                {
                                    if (!string.IsNullOrEmpty(u)) linkPool.Add(u);
                                }
                                linkPoolCursor = 0;
                                while (linkPoolCursor < linkPool.Count)
                                {
                                    string pooled = linkPool[linkPoolCursor];
                                    linkPoolCursor++;
                                    if (!string.IsNullOrEmpty(pooled)
                                        && !string.Equals(pooled, currentUrl, StringComparison.Ordinal))
                                    {
                                        return (pooled, true);
                                    }
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { log?.Invoke("降速自愈重取多链失败：" + ex.Message); }
                }

                if (job.LinkRefresher != null)
                {
                    try
                    {
                        string one = await job.LinkRefresher(cancel).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(one))
                        {
                            lock (linkPoolGate) linkPool.Add(one);
                            return (one, false);
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { log?.Invoke("降速自愈重新取链失败：" + ex.Message); }
                }

                return (null, false);
            }

            // 分链速度：计数跨轮存活，每 2 秒差分随进度报 UI。
            int linkSlots = 0;
            if (job.AlternateUrls != null && job.AlternateUrls.Count > 1)
                linkSlots = job.AlternateUrls.Count;
            var linkCounter = linkSlots > 0 ? new LinkByteCounter() : null;
            var linkPrevBytes = new long[LinkByteCounter.MaxLinks];
            var linkSpeeds = new double[LinkByteCounter.MaxLinks];
            long linkPrevTicks = 0;

            // 取链连败数：多则拉窗免空转。
            int healFailStreak = 0;
            // 连续「换链后仍不到 9 MB/s」次数：拉窗，免死配额无限重连。
            int healFutileStreak = 0;
            // 2026-11-22：限速期 5 分钟一试、无提速再 5 分钟；冷却内只记，到点真换一次。
            DateTime nextHealAllowedUtc = DateTime.MinValue;

            // 上轮包释放。2026-11-22：Service.Dispose() 不清 Storage（AbstractDownloadService.Clear）攥着 FileStream；
            // 掉线重试各留句柄，FileStream.Finalize→FlushWrite 抛「卷被外部更改」⇒直杀
            DownloadPackage pendingPackage = null;

            while (true)
            {
                DisposePackageQuietly(pendingPackage);
                pendingPackage = null;

                Exception failure = null;
                bool cancelled = false;

                // 存活时长，辨 TTL 到期/一刷即挂
                var attemptSw = Stopwatch.StartNew();

                DownloadConfiguration options = BuildOptions(
                    job, eff, storageMode, sequentialWindowBytes, expectedMd5, expectedSha1, expectedSha256,
                    linkCounter);

                // 每轮重算峰值：比上轮必误判
                double peakBps = 0;
                // 平滑峰值单记：换链渐爬，爬升期平滑≪瞬时，以瞬时作证必误判。
                double peakSmoothBps = 0;
                int lowStreak = 0;
                long lastEvalTicks = 0;
                long roundStartTicks = Environment.TickCount;

                // 2026-11-22：夸克多链同 CDN、UC/阿里按 IP 限速⇒换链空转（30→4.4）；唯迅雷跨节点
                // 2026-12-13：关「链接池换链加速」则自愈同关（DownloadJob.EnableSpeedHeal）。
                GeZi.Core.Support.SlowHealAction healAction =
                    GeZi.Core.Support.PanHealPolicy.ActionFor(job.PanKind, job.EnableSpeedHeal);

                var service = new DownloadService(options);
                if (onServiceReady != null)
                {
                    // 交实例⇒UI 调播放优先级。
                    try { onServiceReady(service); }
                    catch { /* 回调异常不能影响下载本身 */ }
                }
                if (log != null)
                {
                    // 框架分级日志接回调：续传/校验/抢占等静默分支靠它可查。
                    service.AddLogger(new ActionLogger(log));

                    // h2 在途上限升降同报，否则 4MB/s 不回升
                    H2ChunkTransport.Log = log;
                }

                service.DownloadFileCompleted += (sender, e) =>
                {
                    if (e == null)
                    {
                        return;
                    }
                    if (e.Error != null)
                    {
                        failure = e.Error;
                    }
                    if (e.Cancelled)
                    {
                        cancelled = true;
                    }
                };

            if (progress != null || diagnostics != null)
            {
                // 节流：分片完成即报（256 并发），车道需 2 秒粒度。
                var diagClock = Stopwatch.StartNew();
                int workerCount = options.ParallelCount;
                // 上次上报 ms，初值大负⇒首事件即报；数十毫秒小文件，等 2 秒快照 0
                long lastDiagMs = long.MinValue / 2;
                service.DownloadProgressChanged += (sender, e) =>
                {
                    if (e == null)
                    {
                        return;
                    }
                    // 采样 10 秒一评，连 3 次低于峰值半才动。
                    try
                    {
                        double bpsNow = e.BytesPerSecondSpeed;
                        // 判定用平滑（日志同）：瞬时判则「日志 11.9 MB/s 却换链」。
                        double smoothNow = e.DisplaySpeed > 0 ? e.DisplaySpeed : bpsNow;
                        if (bpsNow > peakBps) peakBps = bpsNow;
                        if (smoothNow > peakSmoothBps) peakSmoothBps = smoothNow;
                        if (bpsNow > globalPeakBps) globalPeakBps = bpsNow;

                        // 2 秒×3=6 秒确认
                        long nowTicks = Environment.TickCount;
                        // 2026-12-28：稳定恢复 60 秒后重置自愈次数，避免 12 次后永久不再自愈。
                        if (selfHealCount > 0 && globalPeakBps > 0 && smoothNow >= globalPeakBps * 0.8)
                        {
                            if (healRecoverSinceTicks == 0) healRecoverSinceTicks = nowTicks;
                            else if (nowTicks - healRecoverSinceTicks >= 60000)
                            {
                                selfHealCount = 0;
                                healRecoverSinceTicks = 0;
                                log?.Invoke("[诊断] 降速自愈：已稳定恢复，重置自愈次数");
                            }
                        }
                        else
                        {
                            healRecoverSinceTicks = 0;
                        }
                        if (nowTicks - lastEvalTicks >= 2000)
                        {
                            lastEvalTicks = nowTicks;

                            // 分链 2 秒差分
                            if (linkCounter != null)
                            {
                                if (linkPrevTicks > 0)
                                {
                                    double secs = (nowTicks - linkPrevTicks) / 1000.0;
                                    if (secs >= 0.25)
                                    {
                                        var snap = new long[LinkByteCounter.MaxLinks];
                                        linkCounter.Sample(snap);
                                        for (int i = 0; i < linkSpeeds.Length; i++)
                                            linkSpeeds[i] = Math.Max(0.0, (snap[i] - linkPrevBytes[i]) / secs);
                                        Array.Copy(snap, linkPrevBytes, snap.Length);
                                        linkPrevTicks = nowTicks;
                                    }
                                }
                                else
                                {
                                    linkCounter.Sample(linkPrevBytes);
                                    linkPrevTicks = nowTicks;
                                }
                            }

                            // 跳前 5 秒，累平滑速，换链结均值
                            if (!string.IsNullOrEmpty(sampleUrl)
                                && nowTicks - sampleStartTicks > SampleSkipMs)
                            {
                                sampleSumBps += smoothNow;
                                sampleCount++;
                            }

                            // 判据一：平滑速跌破 5 MB/s。2026-11-21 由 9 降 5：高速 12~18，完蛋 2~4，4~9 半速仍跑；换链代价（归零 3~5 秒，14 次空转吃 8% 时长）⇒半速不触发。
                            // 仅本轮平滑峰值摸到 5 兆后启用（换链从 0 爬，判则无限换链卡死）；2026-11-22 分线：迅雷 16 路 0.6~1.5、阿里 2.5，5 永不触发。
                            double AbsoluteFloorBps = GeZi.Core.Support.PanHealPolicy.FloorBpsFor(job.PanKind);
                            // 2026-11-22 三：资格用全局峰值——本轮峰值每换链清零，未爬过线即永不判、卡死；全局存活，不自锁。
                            bool absArmed = globalPeakBps >= AbsoluteFloorBps;
                            bool lowAbs = absArmed && smoothNow < AbsoluteFloorBps;

                            // 判据二：瞬时<本轮峰值 30%。2026-11-21 由 40% 降 30%：峰值 16.6 时 40%=6.64>5，抢先触发；30% 线 4.98 与 5 一致；峰值 27 时 8.1。
                            bool lowRel = peakBps > 0 && bpsNow < peakBps * 0.3;

                            // 爬升豁免：换链后 12 秒不判（连接新建、分片排队）。
                            bool inRampUp = (nowTicks - roundStartTicks) < 12000;

                            bool low = !inRampUp && (lowAbs || lowRel);
                            lowStreak = low ? lowStreak + 1 : 0;

                            // 有无希望：平滑峰值须摸过 9 兆（曾瞬时 14/平滑 8）；不比全局峰值（历史 40→0.6 门槛），要本轮掉速即换。
                            bool worthHealing = globalPeakBps >= AbsoluteFloorBps;

                            // 换链不限次（2026-11-21）；连败或连续不到 9 兆则拉窗。
                            int neededStreak = 3;
                            if (healFailStreak >= 3 || healFutileStreak >= 3) neededStreak = 15;
                            else if (healFutileStreak >= 1) neededStreak = 8;

                            bool healCooledDown = DateTime.UtcNow >= nextHealAllowedUtc;
                            if (lowStreak >= neededStreak
                                && worthHealing
                                && healCooledDown
                                && selfHealCount < MaxSelfHealPerTask
                                && Interlocked.CompareExchange(ref selfHealNeeded, 1, 0) == 0)
                            {
                                if (healAction == GeZi.Core.Support.SlowHealAction.None)
                                {
                                    // 无效：只记不动，等配额自回；[诊断]进 GeZi.log。
                                    log?.Invoke("[诊断] 降速观察：" + string.Format(
                                        "平滑 {0:0.0} MB/s（本轮峰值 {1:0.0}）持续 {2:0} 秒，{3}，"
                                        + "不做换链，继续等待服务端配额。",
                                        smoothNow / 1048576.0, peakSmoothBps / 1048576.0, neededStreak * 2,
                                        GeZi.Core.Support.PanHealPolicy.ReasonFor(job.PanKind)));
                                    lowStreak = 0;
                                    Interlocked.Exchange(ref selfHealNeeded, 0);
                                }
                                else
                                {
                                log?.Invoke(string.Format(
                                    "降速自愈：{0}，平滑 {1:0.0} MB/s（本轮峰值 {2:0.0}，全局 {3:0.0}），"
                                    + "持续 {4:0} 秒，热切换直链（第 {5} 次，上限 {6} 次）…",
                                    lowAbs
                                        ? ("跌破 " + (AbsoluteFloorBps / 1048576.0).ToString("0.0") + " MB/s")
                                        : "跌破本轮峰值 30%",
                                    smoothNow / 1048576.0, peakBps / 1048576.0, globalPeakBps / 1048576.0,
                                    neededStreak * 2, selfHealCount + 1, MaxSelfHealPerTask));

                                // 2026-11-22 换链不再断本轮。原 CancelAsync 判死 DownloadService、外层 new，四层代价并发：
                                var healService = service;
                                int healAttempt = selfHealCount + 1;
                                _ = System.Threading.Tasks.Task.Run(async () =>
                                {
                                    try
                                    {
                                        var picked = await ResolveNextLinkAsync().ConfigureAwait(false);
                                        string healed = picked.Url;
                                        bool fromPool = picked.FromPool;

                                        // 2026-12-28：同主机换链只是换签名，服务端按主机/IP 限速时无效；跳过并冷却，不再空转。
                                        string newHost = HostOf(healed);
                                        bool sameHost = !string.IsNullOrEmpty(newHost)
                                            && string.Equals(newHost, HostOf(currentUrl), StringComparison.OrdinalIgnoreCase);
                                        if (sameHost)
                                        {
                                            log?.Invoke("[诊断] 降速观察：新链与当前链同一主机（" + newHost
                                                + "），跳过换链，等待服务端配额。");
                                            lowStreak = 0;
                                            Interlocked.Exchange(ref selfHealNeeded, 0);
                                            nextHealAllowedUtc = DateTime.UtcNow.AddSeconds(60);
                                            return;
                                        }

                                        if (!string.IsNullOrEmpty(healed) && healService.HotSwitchLink(healed))
                                        {
                                            // 2026-11-22 四：结算上条链用平均非峰值（初速冲高 12.18/16.11，峰值恒判有效⇒6 秒连环换，15:13 连换 7 次）。
                                            double linkAvgBps = sampleCount > 0 ? sampleSumBps / sampleCount : 0;

                                            currentUrl = healed;
                                            sampleUrl = healed;
                                            sampleStartTicks = Environment.TickCount;
                                            sampleSumBps = 0;
                                            sampleCount = 0;
                                            Interlocked.Increment(ref selfHealCount);

                                            // 2026-11-22 修「热切换后永卡低速」：原清零 peakSmoothBps，而自愈前提 worthHealing = peakSmoothBps >= 掉速线⇒新速仅 4.4 MB/s、永不自愈。
                                            int reconnect = healService.RequestReconnectUnfinished();

                                            roundStartTicks = Environment.TickCount;
                                            // 峰值清零：新链从 0 算，peakBeforeReset 判有效；门槛改 globalPeakBps。
                                            peakBps = 0;
                                            peakSmoothBps = 0;
                                            lowStreak = 0;
                                            lastEvalTicks = 0;
                                            double healSuccessLine = AbsoluteFloorBps > 0
                                                ? AbsoluteFloorBps
                                                : Math.Max(1.0, globalPeakBps * 0.6);
                                            if (linkAvgBps >= healSuccessLine)
                                            {
                                                // 有效：隔 60 秒再议，否则清零后 6 秒再触（三分钟 12 次）。
                                                healFutileStreak = 0;
                                                nextHealAllowedUtc = DateTime.UtcNow.AddSeconds(MinHealIntervalSeconds);
                                            }
                                            else
                                            {
                                                healFutileStreak++;
                                                // 5 分钟一试；2026-12-10 退避 300→600→1200→1800。
                                                int backoff = LimitCooldownSeconds;
                                                int steps = healFutileStreak - 1;
                                                if (steps > 2) steps = 2;
                                                for (int i = 0; i < steps; i++) backoff *= 2;
                                                if (backoff > MaxLimitCooldownSeconds) backoff = MaxLimitCooldownSeconds;
                                                nextHealAllowedUtc = DateTime.UtcNow.AddSeconds(backoff);
                                                log?.Invoke("[诊断] 确认限速期：上一条均速 "
                                                    + (linkAvgBps / 1048576.0).ToString("0.0")
                                                    + " MB/s 没回到 " + (healSuccessLine / 1048576.0).ToString("0.0")
                                                    + " MB/s，" + (LimitCooldownSeconds / 60) + " 分钟后再试一次换链"
                                                    + (sameHost ? "（新链与当前链同一主机）" : "") + "。");
                                            }
                                            healFailStreak = 0;
                                            Interlocked.Exchange(ref selfHealNeeded, 0);

                                            log?.Invoke(string.Format(
                                                "降速自愈：{0}，{1} 个分片同时断流、用新链重连"
                                                + "（第 {2} 次；上一条均速 {3:0.0} MB/s；池内 {4} 条）",
                                                fromPool ? "已切池内下一条直链" : "已换新直链",
                                                reconnect, healAttempt, linkAvgBps / 1048576.0,
                                                PoolLeft()));
                                            if (sameHost)
                                            {
                                                log?.Invoke("[诊断] 新链与当前链同一主机（" + newHost
                                                    + "），服务端按 IP 限的总量换签名绕不过去。");
                                            }
                                        }
                                        else
                                        {
                                            // 无链⇒整轮重建（有退避）。
                                            log?.Invoke("降速自愈：没拿到新直链，退回重建本轮。");
                                            try { healService.CancelAsync(); } catch { /* 取不到新链就退回整轮重建：取消辅助服务时的回调异常不能改变这个决定。 */ }
                                        }
                                    }
                                    catch
                                    {
                                        try { healService.CancelAsync(); } catch { /* 降速自愈本身失败时同样退回重建，取消辅助服务再抛一次只会盖住原错误。 */ }
                                    }
                                });
                                }
                            }
                        }
                    }
                    catch
                    {
                        // 采样无碍
                    }

                    if (progress != null)
                    {
                        try
                        {
                            progress.Report(new DownloadProgress
                            {
                                Done = e.ReceivedBytesSize,
                                Total = e.TotalBytesToReceive,
                                Speed = e.BytesPerSecondSpeed,
                                // 2026-11-07 显示平滑，调度 Speed
                                DisplaySpeed = e.DisplaySpeed > 0 ? e.DisplaySpeed : e.BytesPerSecondSpeed,
                                // 校验期无流量⇒速度 0；带 Phase 显「正在校验…」。
                                Phase = e.Phase,
                                // 分链明细（单链 null）
                                LinkSpeeds = linkCounter != null ? (double[])linkSpeeds.Clone() : null,
                                LinkCount = linkSlots,
                            });
                        }
                        catch
                        {
                            // 异常勿碍下载
                        }
                    }
                    if (diagnostics != null)
                    {
                        long nowMs = diagClock.ElapsedMilliseconds;
                        if (nowMs - lastDiagMs < 2000)
                        {
                            return;
                        }
                        lastDiagMs = nowMs;
                        try
                        {
                            diagnostics(new DiagnosticsSnapshot
                            {
                                Name = Path.GetFileName(job.Dest),
                                Dest = job.Dest,
                                Speed = e.BytesPerSecondSpeed,
                                ActiveConnections = e.ActiveChunks,
                                WorkerCount = workerCount,
                                DoneBytes = e.ReceivedBytesSize,
                                TotalBytes = e.TotalBytesToReceive,
                                MergeMode = false,
                                Timestamp = DateTime.Now,
                            });
                        }
                        catch
                        {
                            // 上报无碍
                        }
                    }
                };
            }

            // 取消→CancelAsync；Dispose，否则 DownloadService 被令牌长持
            CancellationTokenRegistration cancelReg = default(CancellationTokenRegistration);
            if (cancel.CanBeCanceled)
            {
                cancelReg = cancel.Register(() =>
                {
                    try
                    {
                        service.CancelAsync();
                    }
                    catch
                    {
                        // 已结束时 CancelAsync 可能抛，忽略。
                    }
                });
            }

            // 暂停→轮询 PauseToken 映射 Pause/Resume（无事件，100ms 可忽略）。
            var pauseWatchCts = new CancellationTokenSource();
            Task pauseWatch = WatchPauseAsync(service, pause, pauseWatchCts.Token);

                var package = new DownloadPackage { FileName = job.Dest };
                pendingPackage = package;
                try
                {
                    await service.DownloadFileTaskAsync(package, currentUrl, cancel).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
                catch (Exception ex)
                {
                    if (failure == null)
                    {
                        failure = ex;
                    }
                }
                finally
                {
                    try
                    {
                        pauseWatchCts.Cancel();
                    }
                    catch
                    {
                        // 略
                    }
                    try
                    {
                        await pauseWatch.ConfigureAwait(false);
                    }
                    catch
                    {
                        // 属正常
                    }
                    cancelReg.Dispose();
                    try
                    {
                        service.Dispose();
                    }
                    catch
                    {
                        // 略
                    }
                    pauseWatchCts.Dispose();
                }

                if (cancel.IsCancellationRequested)
                {
                    wasCancelled = true;
                    break;
                }

                // 自愈中断：非用户取消，续跑。
                if (Interlocked.Exchange(ref selfHealNeeded, 0) == 1)
                {
                    selfHealCount++;

                    // 2026-11-22：与热切换同套取链。
                    var pickedOuter = await ResolveNextLinkAsync().ConfigureAwait(false);
                    string healed = pickedOuter.Url;
                    bool fromPool = pickedOuter.FromPool;

                    if (!string.IsNullOrEmpty(healed))
                    {
                        currentUrl = healed;
                        // 轮换恒单链：清多链，免按模摊 N 链烧一窗。
                        job.AlternateUrls = null;
                        cancelled = false;
                        healFailStreak = 0;
                        // 换链前平滑峰值摸过 5 兆⇒有效清零，否则退避。
                        // ⚠️5 须同 AbsoluteFloorBps：用 9 判则误判、neededStreak 8/15。
                        if (peakSmoothBps >= 5.0 * 1024 * 1024) healFutileStreak = 0;
                        else healFutileStreak++;
                        log?.Invoke(string.Format(
                            "降速自愈：{0}，继续续传（第 {1} 次，上限 {2} 次；池内 {3} 条）",
                            fromPool ? "已切池内下一条直链" : "已换新直链",
                            selfHealCount, MaxSelfHealPerTask,
                            PoolLeft()));
                        continue;
                    }

                    // 无链 3 次⇒窗 6→30 秒
                    healFailStreak++;
                    log?.Invoke("降速自愈：没拿到新直链，保持原链继续。");
                    cancelled = false;
                }

                if (cancelled)
                {
                    wasCancelled = true;
                    break;
                }

                if (failure == null)
                {
                    // 2026-12-30：区分「文件确实不存在」和「权限/IO 读不到」。
                    FileLengthProbe lengthProbe = ProbeFileLengthStable(job.Dest);
                    long actualLen = lengthProbe.State == FileLengthState.Ok ? lengthProbe.Length : -1;
                    // 2026-11-06（S0）：收尾记应有/实长，纯日志零行为，判定未动。
                    if (log != null && package.TotalFileSize > 0)
                    {
                        log(string.Format(
                            "收尾长度核对：应有 {0} 字节，实际 {1} 字节{2}",
                            package.TotalFileSize, actualLen,
                            actualLen < 0 ? "（读不到长度）"
                            : actualLen == package.TotalFileSize ? "（一致）" : "（不一致，走长度硬校验）"));
                    }
                    // 2026-12-04（T45）：共写无合并、预分配令长度首秒即总长⇒长度核对失明（漏写仍相等）
                    // 加写入区间并集审计，只记不判：账本证「接受」非「落盘」，误判即无限重下
                    if (log != null && package.TotalFileSize > 0)
                    {
                        try
                        {
                            CompletionAuditResult audit = null;
                            var sharedStorage = package.Storage as SharedFileStorage;
                            if (sharedStorage != null)
                            {
                                audit = sharedStorage.BuildCompletionAudit(package.TotalFileSize);
                            }
                            else
                            {
                                var seqStorage = package.Storage as SequentialFileStorage;
                                if (seqStorage != null)
                                {
                                    audit = seqStorage.BuildCompletionAudit(package.TotalFileSize);
                                }
                            }
                            if (audit != null && !audit.IsComplete)
                            {
                                log("落盘覆盖审计（不判失败）：" + audit.Reason);
                            }
                        }
                        catch (Exception ex)
                        {
                            log("落盘覆盖审计失败（不影响结果）：" + ex.Message);
                        }
                    }
                    // 2026-12-30：区分「文件确实不存在」和「权限/IO 读不到」。
                    // 读不到时保留文件、按完成处理并提示，绝不触发整份重下。
                    if (package.TotalFileSize > 0 && lengthProbe.State == FileLengthState.Missing)
                    {
                        failure = new LinkLengthMismatchException(
                            "下载完成但目标文件不存在（可能被移动/删除，或磁盘已离线）。");
                    }
                    else if (package.TotalFileSize > 0 && lengthProbe.State == FileLengthState.Unreadable)
                    {
                        string unreadable = "无法读取目标文件长度（可能被占用/权限不足/杀软扫描），已保留文件，未做补救。";
                        log?.Invoke("收尾长度读不到（不重试，按完成处理）：" + unreadable
                            + (string.IsNullOrEmpty(lengthProbe.Error) ? "" : "（" + lengthProbe.Error + "）"));
                        try { job.Notice?.Invoke(unreadable); } catch { /* 提示失败不影响下载结果。 */ }
                        expectedTotal = 0;
                        break;
                    }
                    else if (package.TotalFileSize > 0 && actualLen != package.TotalFileSize)
                    {
                        // 2026-12-26：长度不符不重试、不判失败——文件已下完，重试纯属浪费时间；保留文件 + 提示。
                        string mismatch = string.Format(
                            "文件大小不符（期望 {0} 字节，实际 {1} 字节），已保留文件，未做补救。",
                            package.TotalFileSize, actualLen);
                        log?.Invoke("收尾长度不符（不重试，按完成处理）：" + mismatch);
                        try { job.Notice?.Invoke(mismatch); } catch { /* 提示失败不影响下载结果。 */ }
                        expectedTotal = package.TotalFileSize;
                        break;
                    }
                    // 2026-12-22（issue #44）：直链长度明显小于网盘列表大小 → 多半是预览流/截断内容，
                    // 不能静默当「100% 完成」。
                    else if (job.ExpectedSize > 0 && package.TotalFileSize > 0
                        && package.TotalFileSize < job.ExpectedSize
                        && job.ExpectedSize - package.TotalFileSize > 1024 * 1024)
                    {
                        // 2026-12-26：直链小于列表大小（疑似预览流/截断）同样不重试、不判失败——保留文件 + 提示。
                        string mismatch = string.Format(
                            "文件大小不符（直链 {0} 字节 < 网盘列表 {1} 字节，疑似预览流/截断），已保留文件，未做补救。",
                            package.TotalFileSize, job.ExpectedSize);
                        log?.Invoke("直链长度小于网盘列表大小（不重试，按完成处理）：" + mismatch);
                        try { job.Notice?.Invoke(mismatch); } catch { /* 提示失败不影响下载结果。 */ }
                        expectedTotal = package.TotalFileSize;
                        break;
                    }
                    else
                    {
                        // 成功：记总长，跳出重试。
                        expectedTotal = package.TotalFileSize;
                        break;
                    }
                }

                // ──自愈判定：仅签名/授权过期可重取，DNS/写盘/校验错无用；首败方知总长（DownloadJob 无字段），估上限
                if (!maxRefreshesSized)
                {
                    maxRefreshesSized = true;
                    maxRefreshes = ComputeMaxLinkRefreshes(package.TotalFileSize, 0);
                }
                else
                {
                    // 2026-10-30 按实测速重算：固定 2 MB/s 令大文件耗尽刷新
                    double elapsedSecs = sw.Elapsed.TotalSeconds;
                    long doneBytes = TryFileLength(job.Dest);
                    if (elapsedSecs > 5.0 && doneBytes > 0)
                    {
                        maxRefreshes = ComputeMaxLinkRefreshes(
                            package.TotalFileSize, doneBytes / elapsedSecs);
                    }
                }

                // 几秒又挂=非 TTL 到期
                if (attemptSw.Elapsed.TotalSeconds < QuickFailWindowSeconds)
                {
                    quickFailStreak++;
                }
                else
                {
                    quickFailStreak = 0;
                }

                LinkRefreshReason reason = ClassifyLinkError(failure);

                // 停滞仅一次换链（6 分钟）；二次即失败出口，文案「进度已保留，点重试接着下」。
                bool stallFailure = failure is LinkStalledException;
                bool stallExhausted = stallFailure && stallRefreshUsed;

                if (reason != LinkRefreshReason.None
                    && job.LinkRefresher != null
                    && quickFailStreak < MaxQuickFailStreak
                    && refreshes < maxRefreshes
                    && !stallExhausted)
                {
                    refreshes++;
                    if (stallFailure)
                    {
                        stallRefreshUsed = true;
                    }
                    if (log != null)
                    {
                        log(string.Format(
                            "直链{0}，正在重新取链（第 {1}/{2} 次）…",
                            DescribeRefreshReason(reason), refreshes, maxRefreshes));
                    }

                    string fresh = null;
                    try
                    {
                        fresh = await job.LinkRefresher(cancel).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        wasCancelled = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (log != null)
                        {
                            log("重新取链失败：" + ex.Message);
                        }
                    }

                    if (!string.IsNullOrEmpty(fresh))
                    {
                        currentUrl = fresh;
                        // 签名错⇒整批过期，清池免下轮切到失效链。
                        lock (linkPoolGate)
                        {
                            linkPool.Clear();
                            linkPoolCursor = 0;
                        }
                        // 不清 package，进度在 .geziresume
                        continue;
                    }

                    if (log != null)
                    {
                        log("重新取链没有拿到新地址，放弃自愈。");
                    }
                }

                finalFailure = failure;
                break;
            }

            // 末轮包兜底：Storage 已由 OnDownloadFileCompleted 释放
            DisposePackageQuietly(pendingPackage);
            pendingPackage = null;

            sw.Stop();

            if (wasCancelled)
            {
                return new DownloadResult { Ok = false, Message = "已取消" };
            }

            if (finalFailure != null)
            {
                log?.Invoke("融合引擎未完成：" + finalFailure.Message);
                return new DownloadResult { Ok = false, Message = DescribeFailure(finalFailure) };
            }

            // 收尾硬校验：哈希 IfRangeValidator 已做（无则 Skip），长度须再核——verify1017：片长涨、目标长不对看不出
            long expect = expectedTotal;
            long actual = -1;
            try
            {
                var fi = new FileInfo(job.Dest);
                if (fi.Exists)
                {
                    actual = fi.Length;
                }
            }
            catch (Exception ex)
            {
                log?.Invoke("融合引擎长度校验读文件失败：" + ex.Message);
            }

            if (expect > 0 && actual != expect)
            {
                // 2026-12-26：长度不符不重试、不判失败——文件已下完，重试纯属浪费时间；保留文件 + 提示。
                string mismatch = string.Format(
                    "文件大小不符（期望 {0} 字节，实际 {1} 字节），已保留文件，未做补救。",
                    expect, actual < 0 ? 0 : actual);
                log?.Invoke("融合引擎长度不符（不重试，按完成处理）：期望 " + expect + "，实际 " + actual);
                try { job.Notice?.Invoke(mismatch); } catch { /* 提示失败不影响下载结果。 */ }
            }

            double secs = sw.Elapsed.TotalSeconds;
            // 2026-11-01：不带「完成」。Message→DownloadScheduler.Report(…, JobState.Completed)→JobUpdate.Error→TaskItem.Error。
            string speedText = secs > 0.1 && actual > 0
                ? string.Format("平均 {0:0.00} MB/s", actual / 1048576.0 / secs)
                : "";
            return new DownloadResult { Ok = true, Message = speedText };
        }

        /// <summary>把 翻译成 bezzad 的配置对象。</summary>
        private static DownloadConfiguration BuildOptions(
            DownloadJob job,
            int eff,
            StorageMode storageMode,
            long sequentialWindowBytes,
            string expectedMd5,
            string expectedSha1,
            string expectedSha256,
            LinkByteCounter linkCounter)
        {
            // 2026-12-28：全局限速由宿主/调度器统一设置，任务不再各自 SetRate 覆盖。
            // H2 目标流数/AIMD 按任务隔离，任务间不互相覆盖。
            string h2TaskId = job.Dest ?? job.Name ?? "";
            H2ChunkTransport.EnableAimd(job.MaxTotalSpeedBytes > 0,
                job.MaxTotalSpeedBytes, h2TaskId);
            H2ChunkTransport.SetTargetStreams(eff, h2TaskId);

            var request = new RequestConfiguration();
            if (!string.IsNullOrEmpty(job.UserAgent))
            {
                request.UserAgent = job.UserAgent;
            }
            if (!string.IsNullOrEmpty(job.Referer))
            {
                request.Referer = job.Referer;
            }
            // Cookie/Origin 入 Headers：BuildChunkRequest 读，CookieContainer 按域匹配
            // 2026-11-22 向宿主取最新 Cookie（__puus）；null=账号已换⇒用快照。
            string cookie = job.Cookie;
            if (job.CookieProvider != null)
            {
                try
                {
                    string fresh = job.CookieProvider();
                    if (!string.IsNullOrEmpty(fresh))
                        cookie = fresh;
                }
                catch
                {
                    // 异常用快照续
                }
            }
            if (!string.IsNullOrEmpty(cookie))
            {
                request.Headers["Cookie"] = cookie;
            }
            if (!string.IsNullOrEmpty(job.Origin))
            {
                request.Headers["Origin"] = job.Origin;
            }
            // Accept 系 WebHeaderCollection 受限头，须强类型属性，直赋抛。
            request.Accept = "*/*";

            // 2026-11-05：网盘额外头经 ExtraHeaders 原样发出（原仅 UA/Referer/Origin/Cookie）。
            if (job.ExtraHeaders != null)
            {
                foreach (var kv in job.ExtraHeaders)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    if (string.Equals(kv.Key, "Cookie", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(kv.Key, "User-Agent", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(kv.Key, "Referer", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(kv.Key, "Origin", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(kv.Key, "Accept", StringComparison.OrdinalIgnoreCase)) continue;
                    request.Headers[kv.Key] = kv.Value;
                }
            }
            request.Timeout = 15000;

            // 2026-11-05：顺序写重排窗口随并发自适应——32 MB 在 256/512 路过小（两轮塞满、头片慢则背压），放大到 ≥并发×512 KB（上限 128 MB）。
            // ⚠️仅顺序写且未显式指定（0）；共写不走 SequentialWindowBytes。
            long effWindow = sequentialWindowBytes;
            if (storageMode == StorageMode.Sequential && effWindow <= 0)
            {
                // 2026-11-22 DownloadSizing
                effWindow = GeZi.Core.Support.DownloadSizing.SequentialWindowBytes(eff);
                // 上限按并发分档（128/256/384 MB），公式在同名纯函数。
            }

            // 2026-11-21：改用 TreatsAsHdd（探测失败亦大批次）
            bool hdd = DiskMedia.TreatsAsHdd(job.Dest);

            // 2026-11-14 写缓冲设上限背压。原 MaximumMemoryBufferBytes=0⇒ConcurrentPacketBuffer.BufferSize=long.MaxValue⇒StopAddingIfLimitationExceeded 不触发：
            long memBufferBytes = GeZi.Core.Support.DownloadSizing.MemoryBufferBytes(hdd);

            return new DownloadConfiguration
            {
                ParallelDownload = true,
                ChunkCount = eff,
                ParallelCount = eff,
                // 2026-12-21：限速自适应按网盘分家 + 用户并发值（恢复用）+ UI 提示回调。
                PanKind = job.PanKind,
                TaskId = job.Dest ?? job.Name ?? "",
                UserParallelCount = eff,
                ActiveStreamLimit = eff,
                Notice = job.Notice,
                MaximumMemoryBufferBytes = memBufferBytes,
                // 0=不限（setter 归 long.MaxValue）；全局限速压出口
                MaximumBytesPerSecond = job.MaxTotalSpeedBytes,
                // 64 KB 读缓冲：实测各档无差，取中减小包。
                BufferBlockSize = 64 * 1024,
                // 必设：bezzad 1000ms
                Timeout = 15000,
                RequestConfiguration = request,
                Planner = AdaptiveChunkPlanner.Instance,
                Transport = H2ChunkTransport.Instance,
                StorageMode = storageMode,
                SequentialWindowBytes = effWindow,
                // 必须预分配（2026-10-24 真 bug）：不预分配则长度=已写最大偏移，读不到末尾 moov 索引，
                // 30% 点播即报「无法播放」；预分配后首秒即完整，代价磁盘立占满
                ReserveStorageSpaceBeforeStartingDownload = true,
                EnableSlowChunkPreemption = true,
                // 走队列（EnablePlaybackPriority）
                EnablePlaybackPriority = true,
                // ★末段补片粒度（2026-11-01，解「收尾掉速、只用极少线程」）：与 PreemptMinBytes 分开，尾块须更细才填满 worker
                TailRefillMinBytes = 64L * 1024,
                // 慢连接看门狗：绝对下限由 PreemptRound 按本任务实测中位数动态写入，不再按网盘写死 KB/s。
                LowestSpeedLimit = 0,
                LowestSpeedLimitSeconds = 10,
                // 2026-12-21：h2（夸克/UC）三条直链同主机，换连接只是重新握手，额度降到 2。
                MaxSpeedReconnects = 2,
                // 2026-12-28：零退避会形成重连风暴；至少 50ms 让出 CPU/握手，仍远快于 1.5 秒。
                SlowReconnectDelayMs = 50,
                // 整体限速：多数同低⇒IP 配额低，抢占无用；判定用本任务实测基线/方差。
                OverallSlowMinSamples = 2,
                PreemptEndgameInflight = 3,
                // 抢占下限由 PreemptRound 按本任务实测中位数动态写入，不再按网盘写死。
                PreemptMinBps = 0,
                PreemptSpeedRatio = 0.5,
                DynamicSlowRatio = 0.5,
                ResumeStore = FileResumeStore.Instance,
                Validator = IfRangeValidator.Instance,
                // 2026-11-04：指纹写 .geziresume 的 sourcekey 行，续传比对：不一致即换源整份重下；空串⇒按 TotalBytes。
                TrustExpectedHash = GeZi.Core.Support.DownloadSizing.TrustsExpectedHash(job.PanKind),
                // 快速校验：QuickVerify=true⇒仅「分片覆盖+长度」；false⇒UC/阿里/迅雷全量。
                QuickVerify = !job.StrictVerify,
                SourceKey = job.SourceKey ?? "",
                ExpectedMd5 = expectedMd5 ?? job.Md5,
                ExpectedSha1 = expectedSha1 ?? job.Sha1,
                ExpectedSha256 = expectedSha256 ?? job.Sha256,
                // 机械盘 512 包/64 MB；固态 0=64/16 MB。2026-11-07 改读 Core 常量，自检钉死。
                BatchMaxCount = hdd ? GeZi.Core.Support.DownloadSizing.HddBatchMaxCount : 0,
                BatchMaxBytes = hdd ? GeZi.Core.Support.DownloadSizing.HddBatchMaxBytes : 0,
                // 2026-11-07 注入「删除并移除」意图，取消分支不写快照；默认 false。
                IsDeleteRemoveRequested = () => job.DeleteAndRemoveRequested,
                // 2026-11-07：每任务一闸门，不跨任务；RangeDowngradeGate：≤3 次重试，超则致命。
                RangeDowngrade = new GeZi.Core.Support.RangeDowngradeGate(),
                // 多链分流：起点取模分链。
                AlternateUrls = job.AlternateUrls,
                // 分链统计：窗差分。
                LinkCounter = linkCounter,
                // 2026-11-22：宿主取链回调交引擎——撞 401/403/412 就地换链，不整轮重建。
                LinkRefresher = job.LinkRefresher,
            };
        }

        /// <summary>把 bezzad 的 PauseToken 状态映射到服务的 Pause()/Resume()。</summary>
        private static async Task WatchPauseAsync(
            DownloadService service, PauseToken pause, CancellationToken stop)
        {
            if (pause == null)
            {
                return;
            }

            bool applied = false;
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    bool wantPause = pause.IsPaused;
                    if (wantPause != applied)
                    {
                        try
                        {
                            if (wantPause)
                            {
                                service.Pause();
                            }
                            else
                            {
                                service.Resume();
                            }
                            applied = wantPause;
                        }
                        catch
                        {
                            // 已结束时 Pause/Resume 可能抛，忽略。
                        }
                    }
                    // 2026-10-28：轮询 100→25ms，解「点暂停没反应」三段之一：①最多等一周期；
                    await Task.Delay(25, stop).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // 正常退出
            }
        }

        /// <summary>直链失效原因分类。只有「签名/授权类」才值得重新取链。</summary>
        private enum LinkRefreshReason
        {
            None = 0,
            /// <summary>401 未授权。</summary>
            Unauthorized,
            /// <summary>403 签名过期 / 防盗链。</summary>
            Forbidden,
            /// <summary>410 已失效：服务端判定该链作废（过期链常见返回）。</summary>
            Gone,
            /// <summary>412 前置条件失败（夸克常用它表示签名校验不过）。</summary>
            PreconditionFailed,
            /// <summary>HTTP 200 但内容不对：服务端返回了错误页，表现为长度与源大小不符。</summary>
            LengthMismatch,
            /// <summary>产物级停滞：一个字节都不进来了，全程没有任何状态码可判。</summary>
            Stalled,
        }

        /// <summary>「HTTP 200 但内容不是文件」。</summary>
        private sealed class LinkLengthMismatchException : Exception
        {
            public LinkLengthMismatchException(string message) : base(message) { }
        }

        /// <summary>从异常里判出「是不是签名过期」。</summary>
        private static LinkRefreshReason ClassifyLinkError(Exception ex)
        {
            if (ex == null)
            {
                return LinkRefreshReason.None;
            }

            // 「200+错误页」无状态码，直接认
            if (ex is LinkLengthMismatchException)
            {
                // 2026-12-26：长度不符不重取链（文件已下完，重试浪费时间）。
                return LinkRefreshReason.None;
            }

            // 停滞看门狗：无状态码，等价「这条链取不动」⇒归可重取链。
            if (ex is LinkStalledException)
            {
                return LinkRefreshReason.Stalled;
            }

            int code = 0;
            var we = ex as System.Net.WebException;
            if (we != null && we.Response != null)
            {
                var resp = we.Response as System.Net.HttpWebResponse;
                if (resp != null)
                {
                    code = (int)resp.StatusCode;
                }
            }

            if (code == 0)
            {
                // 框架偶把状态码拼进消息，退回解析。
                var m = Regex.Match(ex.Message ?? "", @"HTTP\s+(\d{3})");
                if (m.Success)
                {
                    int.TryParse(m.Groups[1].Value, out code);
                }
            }

            switch (code)
            {
                case 401: return LinkRefreshReason.Unauthorized;
                case 403: return LinkRefreshReason.Forbidden;
                case 410: return LinkRefreshReason.Gone;
                case 412: return LinkRefreshReason.PreconditionFailed;
                default: return LinkRefreshReason.None;
            }
        }

        private static string DescribeRefreshReason(LinkRefreshReason reason)
        {
            switch (reason)
            {
                case LinkRefreshReason.Unauthorized: return "HTTP 401 未授权";
                case LinkRefreshReason.Forbidden: return "HTTP 403 签名过期/防盗链";
                case LinkRefreshReason.Gone: return "HTTP 410 直链已失效";
                case LinkRefreshReason.PreconditionFailed: return "HTTP 412 前置条件失败";
                case LinkRefreshReason.LengthMismatch: return "返回内容不是文件（疑似错误页）";
                case LinkRefreshReason.Stalled: return "长时间没有任何数据（直链疑似已失效）";
                default: return "非签名类错误";
            }
        }

        /// <summary>取主机名（解析失败给空串）。</summary>
        private static string HostOf(string url)
        {
            if (string.IsNullOrEmpty(url))
            {
                return "";
            }
            try
            {
                return new Uri(url).Host ?? "";
            }
            catch
            {
                return "";
            }
        }

        /// <summary>本次任务的所有直链是否都在同一个主机上。</summary>
        /// <remarks>
        /// 🚨 2026-11-22：夸克一次取 3 条链，日志里全是「分布在 1 个主机
        /// （dl-pc-zb.drive.quark.cn）」—— 分片按起点取模分流是名义上的，
        /// 服务端按 IP 限的总量一条都绕不过去。这个事实用在两处：
        /// 慢连接重连要退避、降速自愈换链要跳过。
        /// </remarks>
        private static bool AllLinksOneHost(DownloadJob job)
        {
            if (job == null)
            {
                return false;
            }
            string host = HostOf(job.Url);
            if (string.IsNullOrEmpty(host))
            {
                return false;
            }
            if (job.AlternateUrls != null)
            {
                foreach (string u in job.AlternateUrls)
                {
                    string h = HostOf(u);
                    if (!string.IsNullOrEmpty(h) && h != host)
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        /// <summary>重新取链次数的默认值（小文件）。</summary>
        private const int MaxLinkRefreshes = 5;

        /// <summary>确认进入限速期后，隔多久允许再试一次换链（秒）。</summary>
        /// <remarks>
        /// 🚨 2026-11-22 用户定的节奏：5 分钟后再试一次，没提速就再等 5 分钟。
        /// 换链每次都要「未完成分片同时断流、用新链重连」，实测一轮 3 分钟换来 12 次、
        /// 速度从没回升 —— 5 分钟一次既保留「配额回来了能抓住」的机会，又不再自伤。
        /// </remarks>
        private const int LimitCooldownSeconds = 300;

        /// <summary>限速期冷却的封顶（秒）。</summary>
        private const int MaxLimitCooldownSeconds = 1800;

        /// <summary>换链有效之后，距离下一次允许换链的最小间隔（秒）。</summary>
        private const int MinHealIntervalSeconds = 60;

        /// <summary>重新取链次数的硬上限（防死循环）。</summary>
        private const int MaxLinkRefreshesCap = 400;

        /// <summary>直链 TTL（秒）。取自 ，全局唯一来源。</summary>
        private const int LinkTtlSeconds = GeZi.Core.Support.LinkLifetime.ServerSeconds;

        /// <summary>链龄是否已到「该先换一张」的程度（纯判据，便于自检）。</summary>
        /// <param name="issuedUtc">取到这条直链的时刻（UTC）；default 表示未知 → 不换。</param>
        /// <param name="nowUtc">当前时刻（UTC）。</param>
        /// <param name="ttlSeconds">直链有效期；0 表示用全局默认值。</param>
        /// <param name="urlExpiresUnix">直链 URL 里声明的过期时刻（Unix 秒）；有值时按**真实剩余**判断，忽略 。</param>
        public static bool NeedsLinkRefresh(
            DateTime issuedUtc, DateTime nowUtc, int ttlSeconds = 0, long? urlExpiresUnix = null)
        {
            if (issuedUtc == default(DateTime)) return false;

            double age = (nowUtc - issuedUtc).TotalSeconds;
            if (age <= 0) return false;    // 时钟回拨/未来时间：不擅自换链

            if (urlExpiresUnix.HasValue)
            {
                long nowSec = new DateTimeOffset(nowUtc, TimeSpan.Zero).ToUnixTimeSeconds();
                long issuedSec = new DateTimeOffset(issuedUtc, TimeSpan.Zero).ToUnixTimeSeconds();
                long remaining = urlExpiresUnix.Value - nowSec;
                if (remaining <= 60) return true;                       // 只剩 1 分钟：必换
                long total = urlExpiresUnix.Value - issuedSec;
                if (total > 120 && remaining < total * 0.25) return true;   // 剩余不足总寿命的 1/4
                return false;
            }

            if (ttlSeconds <= 0) ttlSeconds = GeZi.Core.Support.LinkLifetime.ServerSeconds;
            return age > ttlSeconds * 0.75;
        }

        /// <summary>开跑前按链龄预换（2026-12-03，P1-5）。</summary>
        /// <returns>换到的新主链；null 表示不用换 / 换不到（继续用原链）。</returns>
        private static async Task<string> RefreshAgedLinkAsync(
            DownloadJob job, CancellationToken cancel, Action<string> log)
        {
            if (job == null || cancel.IsCancellationRequested) return null;

            DateTime now = DateTime.UtcNow;
            if (!NeedsLinkRefresh(job.UrlIssuedUtc, now, LinkTtlSeconds, job.UrlExpiresUnix)) return null;

            double age = (now - job.UrlIssuedUtc).TotalSeconds;
            string reason;
            if (job.UrlExpiresUnix.HasValue)
            {
                long remaining = job.UrlExpiresUnix.Value - new DateTimeOffset(now, TimeSpan.Zero).ToUnixTimeSeconds();
                reason = string.Format(
                    "链龄 {0} 秒，直链只剩 {1} 秒有效期，开跑前先换链", (int)age, remaining);
            }
            else
            {
                reason = string.Format(
                    "链龄 {0} 秒已超过直链有效期（{1} 秒）的 75%，开跑前先换链",
                    (int)age, LinkTtlSeconds);
            }

            var batch = job.AlternateUrlsRefresher;
            if (batch != null)
            {
                try
                {
                    IList<string> all = await batch(cancel).ConfigureAwait(false);
                    if (all != null && all.Count > 0 && !string.IsNullOrWhiteSpace(all[0]))
                    {
                        job.AlternateUrls = all;
                        log?.Invoke(reason + "（整批 " + all.Count + " 条）");
                        return all[0];
                    }
                }
                catch (Exception ex)
                {
                    log?.Invoke("链龄超限，整批换链失败：" + ex.Message);
                }
            }

            var single = job.LinkRefresher;
            if (single == null) return null;

            try
            {
                string fresh = await single(cancel).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(fresh))
                {
                    log?.Invoke(reason);
                    return fresh;
                }
                log?.Invoke("链龄超限，但重新取链没拿到新地址，继续用原链");
            }
            catch (Exception ex)
            {
                log?.Invoke("链龄超限，换链失败：" + ex.Message + "，继续用原链");
            }

            return null;
        }

        /// <summary>拿不到实测速度时的保守假设（字节/秒）。</summary>
        private const double AssumedBytesPerSecond = 2.0 * 1024 * 1024;

        /// <summary>连续多少次「刷新后很快又失败」就放弃。</summary>
        private const int MaxQuickFailStreak = 3;

        /// <summary>低于这个时长就失败 = 「快速失败」，不算 TTL 到期。</summary>
        private const double QuickFailWindowSeconds = 30.0;

        /// <summary>按文件大小与实测速度估算需要多少次重取链。</summary>
        private static int ComputeMaxLinkRefreshes(long totalBytes, double bytesPerSecond)
        {
            if (totalBytes <= 0)
            {
                return MaxLinkRefreshes;
            }

            // 刷新按 TTL 75%，留 25% 余量
            double speed = bytesPerSecond > 0 ? bytesPerSecond : AssumedBytesPerSecond;
            double bytesPerRefresh = speed * (LinkTtlSeconds * 0.75);
            if (bytesPerRefresh < 1.0)
            {
                bytesPerRefresh = 1.0;
            }

            long need = (long)(totalBytes / bytesPerRefresh) + 1;
            if (need < MaxLinkRefreshes)
            {
                need = MaxLinkRefreshes;
            }
            if (need > MaxLinkRefreshesCap)
            {
                need = MaxLinkRefreshesCap;
            }
            return (int)need;
        }

        /// <summary>读目标文件当前长度；读不到返回 -1。</summary>
        private static long TryFileLength(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                return fi.Exists ? fi.Length : -1;
            }
            catch
            {
                return -1;
            }
        }

        internal enum FileLengthState
        {
            Ok = 0,
            Missing = 1,
            Unreadable = 2,
        }

        internal struct FileLengthProbe
        {
            public FileLengthState State;
            public long Length;
            public string Error;
        }

        /// <summary>收尾读文件长度：区分「确实不存在」和「权限/IO 读不到」，读不到时短暂重试。</summary>
        internal static FileLengthProbe ProbeFileLengthStable(string path)
        {
            FileLengthProbe last = new FileLengthProbe
            {
                State = FileLengthState.Unreadable,
                Length = -1,
                Error = "无法读取文件长度",
            };
            for (int i = 0; i < 4; i++)
            {
                try
                {
                    var fi = new FileInfo(path);
                    if (fi.Exists)
                    {
                        return new FileLengthProbe
                        {
                            State = FileLengthState.Ok,
                            Length = fi.Length,
                        };
                    }

                    // Exists=false 可能是真不存在，也可能是无权限/路径不可达；用 GetAttributes 区分。
                    try
                    {
                        FileAttributes attrs = File.GetAttributes(path);
                        if ((attrs & FileAttributes.Directory) != 0)
                        {
                            last = new FileLengthProbe
                            {
                                State = FileLengthState.Missing,
                                Length = -1,
                                Error = "目标路径是目录",
                            };
                        }
                        else
                        {
                            last = new FileLengthProbe
                            {
                                State = FileLengthState.Unreadable,
                                Length = -1,
                                Error = "文件存在但无法读取长度",
                            };
                        }
                    }
                    catch (FileNotFoundException)
                    {
                        last = new FileLengthProbe
                        {
                            State = FileLengthState.Missing,
                            Length = -1,
                            Error = "文件不存在",
                        };
                    }
                    catch (DirectoryNotFoundException)
                    {
                        last = new FileLengthProbe
                        {
                            State = FileLengthState.Missing,
                            Length = -1,
                            Error = "目录不存在",
                        };
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        last = new FileLengthProbe
                        {
                            State = FileLengthState.Unreadable,
                            Length = -1,
                            Error = ex.Message,
                        };
                    }
                    catch (IOException ex)
                    {
                        last = new FileLengthProbe
                        {
                            State = FileLengthState.Unreadable,
                            Length = -1,
                            Error = ex.Message,
                        };
                    }
                }
                catch (FileNotFoundException)
                {
                    last = new FileLengthProbe
                    {
                        State = FileLengthState.Missing,
                        Length = -1,
                        Error = "文件不存在",
                    };
                }
                catch (DirectoryNotFoundException)
                {
                    last = new FileLengthProbe
                    {
                        State = FileLengthState.Missing,
                        Length = -1,
                        Error = "目录不存在",
                    };
                }
                catch (UnauthorizedAccessException ex)
                {
                    last = new FileLengthProbe
                    {
                        State = FileLengthState.Unreadable,
                        Length = -1,
                        Error = ex.Message,
                    };
                }
                catch (IOException ex)
                {
                    last = new FileLengthProbe
                    {
                        State = FileLengthState.Unreadable,
                        Length = -1,
                        Error = ex.Message,
                    };
                }
                catch (Exception ex)
                {
                    last = new FileLengthProbe
                    {
                        State = FileLengthState.Unreadable,
                        Length = -1,
                        Error = ex.Message,
                    };
                }

                if (i < 3)
                {
                    System.Threading.Thread.Sleep(120);
                }
            }
            return last;
        }

        /// <summary>释放一次尝试留下的下载包，异常一律吞掉。</summary>
        private static void DisposePackageQuietly(DownloadPackage package)
        {
            if (package == null)
            {
                return;
            }

            try
            {
                package.Dispose();
            }
            catch
            {
                // 不改定局
            }
        }

        /// <summary>判断一个 是不是「网络传输层断开」而不是「磁盘写坏了」。</summary>
        /// <summary>异常是不是「传输层断开」而不是磁盘问题。</summary>
        private static bool IsTransportIoError(Exception ex)
        {
            return GeZi.Core.Support.RetryPolicy.IsTransportIo(ex);
        }

        /// <summary>把异常翻译成用户看得懂的一句话（避免把英文堆栈丢到界面上）。</summary>
        private static string DescribeFailure(Exception ex)
        {            var we = ex as System.Net.WebException;
            if (we != null)
            {
                if (we.Response != null)
                {
                    var resp = we.Response as System.Net.HttpWebResponse;
                    if (resp != null)
                    {
                        int code = (int)resp.StatusCode;
                        if (code == 401 || code == 403)
                        {
                            return string.Format("HTTP {0}：直链已失效或没有权限，请重新取链。", code);
                        }
                        if (code == 404 || code == 410)
                        {
                            return string.Format("HTTP {0}：文件在服务器上已不存在。", code);
                        }
                        return string.Format("HTTP {0}：{1}", code, resp.StatusDescription);
                    }
                }

                // 无 HTTP 响应=未连上（DNS/TCP/TLS/超时）。原漏此分支，落 ex.Message
                // WebException 继承 InvalidOperationException（非 IOException）不入「写盘失败」
                switch (we.Status)
                {
                    case System.Net.WebExceptionStatus.NameResolutionFailure:
                    case System.Net.WebExceptionStatus.ProxyNameResolutionFailure:
                        return "域名解析失败，请检查网络或代理设置。";
                    case System.Net.WebExceptionStatus.ConnectFailure:
                        return "无法连接下载服务器，请检查网络或代理设置。";
                    case System.Net.WebExceptionStatus.Timeout:
                        return "连接下载服务器超时，请稍后重试。";
                    case System.Net.WebExceptionStatus.TrustFailure:
                        return "HTTPS 证书校验失败，网络可能被劫持。";
                    case System.Net.WebExceptionStatus.SecureChannelFailure:
                        return "TLS 握手失败，请检查系统时间或代理设置。";
                }

                if (we.InnerException != null && !string.IsNullOrEmpty(we.InnerException.Message))
                {
                    return "下载未完成：" + we.InnerException.Message;
                }
                return "下载未完成：" + (string.IsNullOrEmpty(we.Message) ? "网络错误" : we.Message);
            }

            if (ex is InvalidDataException)
            {
                return "内容校验未完成：" + ex.Message;
            }

            // 2026-11-21：程序集加载失败须先判——缺 DLL 抛 FileNotFoundException/FileLoadException，继承 IOException、贴「写盘失败」，
            // 报「写盘失败：未能加载…」；真因是安装包不完整。
            if (ex is FileNotFoundException || ex is FileLoadException
                || ex is BadImageFormatException || ex is TypeLoadException)
            {
                return "缺少运行库文件：" + ex.Message + "（安装包可能不完整，请重新解压后重试）";
            }

            if (ex is IOException)
            {
                // 2026-11-14 修 issue #18：原无条件写「写盘失败：」，但 ConnectStream 读响应体抛的亦 IOException，
                // 那是断网；现仅真磁盘错说写盘失败。
                if (IsTransportIoError(ex))
                {
                    return "下载中断：网络连接被服务端或中间设备断开（" + ex.Message
                        + "）。已下载部分会保留，可直接重试续传。";
                }
                return "写盘失败：" + ex.Message;
            }

            string msg = ex.Message;
            if (string.IsNullOrEmpty(msg))
            {
                return "下载未完成（无错误信息）";
            }
            return msg;
        }
    }
}
