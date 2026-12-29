// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// DownloadService partial（拆分自 DownloadService.cs）：分片调度、节流、抢占与尾部分片补切

using GeZi.DownloadEngine.Framework.Extensions.Helpers;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GeZi.DownloadEngine.Planning;
using GeZi.DownloadEngine.Resume;
using GeZi.DownloadEngine.Storage;
using GeZi.DownloadEngine.Validation;
using GeZi.DownloadEngine.Transport;
using GeZi.DownloadEngine.Media;

namespace GeZi.DownloadEngine.Framework;

public partial class DownloadService : AbstractDownloadService
{
    // ---- 抢切断片：改原片 End、后半段作新 Chunk 入队，但 Package.Chunks 为规划期数组 ⇒ 保存只读它则空洞 ⇒ ResumeState.IsUsable() 判不连续 ⇒ 整份续传丢弃（实测取消后无 .geziresume）。故单独登记、保存时合并。
    private readonly ConcurrentDictionary<string, Chunk> _splitChunks =
        new ConcurrentDictionary<string, Chunk>(StringComparer.Ordinal);

    /// <summary>上一次全量汇总 的时刻（Environment.TickCount，毫秒）。</summary>
    private int _extraRefreshedAtMs;

    /// <summary>尾巴分片汇总之最小间隔（毫秒）。</summary>
    private const int ExtraRefreshIntervalMs = 500;

    /// <summary>分片表读写的互斥锁（2026-11-01，续传可靠性方案 A）。</summary>
    private readonly object _chunkTableLock = new object();

    /// <summary>保存快照期间**暂停切分**（2026-11-01，续传可靠性方案 E）。</summary>
    private volatile bool _chunkSplitPaused;

    /// <summary>末段补片的串行闸门。 队列空时会有**多个 worker 同时**调 TryRefillTail，若不串行， 两个线程可能拿到同一个 victim 各切一刀 —— 第二次切分基于已被改小的 End， 区间计算就会错乱。</summary>
    private readonly object _tailRefillGate = new object();

    /// <summary>整体限速判定器：用本任务实测吞吐基线/方差，不按网盘写死 KB/s。</summary>
    private readonly AdaptiveThrottleDetector _throttleDetector = new AdaptiveThrottleDetector();

    /// <summary>限速模式临时压低的在飞上限（0 = 未限速）。</summary>
    private volatile int _climbCap;

    /// <summary>收尾期临时压低的在飞上限（0 = 未启用；与限速/自适应取小，互不覆盖）。</summary>
    private volatile int _endgameCap;

    /// <summary>自适应活跃流上限（0 = 尚未初始化）。</summary>
    private volatile int _adaptiveCap;

    /// <summary>自适应活跃流试探状态：按实测样本/基线判断，不写死 6 秒/5%。</summary>
    private bool _adaptiveTrialActive;
    private int _adaptiveTrialFromCap;
    private double _adaptiveTrialStartBps;
    private long _adaptiveTrialStartTicks;
    private int _adaptiveTrialSamples;
    private int _adaptiveFailureStreak;
    private long _adaptiveCooldownUntilTicks;
    private double _adaptiveBaselineBps;
    private double _adaptiveBaselineVariance;
    private long _adaptiveBaselineSamples;

    /// <summary>慢启动闸门引用：自适应加流时放行新 worker。</summary>
    private SlowStartGate _slowGate;

    /// <summary>当前真正生效的在飞上限：自适应上限与限速上限取小；0 = 不限。</summary>
    private int EffectiveClimbCap
    {
        get
        {
            int a = _adaptiveCap;
            int t = _climbCap;
            int e = _endgameCap;
            int cap = 0;
            if (a > 0) cap = a;
            if (t > 0 && (cap == 0 || t < cap)) cap = t;
            if (e > 0 && (cap == 0 || e < cap)) cap = e;
            return cap;
        }
    }

    /// <summary>本任务允许的最大活跃流：用户并发 × 多直链数，受全局上限夹取。</summary>
    private int MaxActiveStreams
    {
        get
        {
            int linkCount = (Options.AlternateUrls != null && Options.AlternateUrls.Count > 1)
                ? Options.AlternateUrls.Count : 1;
            int max = Options.ParallelCount * linkCount;
            if (max < 1) max = 1;
            if (max > ChunkSplitter.MaxRealConcurrency) max = ChunkSplitter.MaxRealConcurrency;
            return max;
        }
    }

    /// <summary>起始活跃流：多路复用通道用用户上限（由传输层按每连接容量逐步放开），单连接通道从最小单元起步。</summary>
    private int ComputeInitialAdaptiveCap(int max)
    {
        if (max < 1) max = 1;
        return AdaptiveTuning.InitialStreamTarget(Options.Transport is H2ChunkTransport, max);
    }

    /// <summary>把当前活跃流上限同步给 h1 连接池与 H2 目标流数。</summary>
    private void ApplyActiveStreamLimit(int cap)
    {
        if (cap < 1) cap = 1;
        Options.ActiveStreamLimit = cap;
        try
        {
            if (Options.Transport is H2ChunkTransport)
                H2ChunkTransport.SetTargetStreams(cap, Options.TaskId);
            else if (Options.Transport is HttpChunkTransport)
                HttpChunkTransport.SetTaskConnectionLimitAllHosts(Options.TaskId, cap);
        }
        catch
        {
            // 传输层同步失败不影响下载；新请求仍按 Options.ActiveStreamLimit 走。
        }
    }

    /// <summary>限速进入时取消未完成的自适应试探，避免两套降/升并发互相打架。</summary>
    private void CancelAdaptiveTrial()
    {
        if (!_adaptiveTrialActive) return;
        _adaptiveTrialActive = false;
        _adaptiveTrialSamples = 0;
        if (Options.Transport is H2ChunkTransport)
            H2ChunkTransport.SetStreamTrialActive(false, Options.TaskId);
        int back = _adaptiveTrialFromCap;
        if (back > 0)
        {
            _adaptiveCap = back;
            ApplyActiveStreamLimit(back);
        }
    }

    private void UpdateAdaptiveBaseline(double bps)
    {
        if (bps <= 0) return;
        _adaptiveBaselineSamples++;
        double delta = bps - _adaptiveBaselineBps;
        _adaptiveBaselineBps += delta / _adaptiveBaselineSamples;
        if (_adaptiveBaselineSamples > 1)
        {
            double delta2 = bps - _adaptiveBaselineBps;
            _adaptiveBaselineVariance = ((_adaptiveBaselineVariance * (_adaptiveBaselineSamples - 1))
                + delta * delta2) / _adaptiveBaselineSamples;
            if (_adaptiveBaselineVariance < 0) _adaptiveBaselineVariance = 0;
        }
        else
        {
            _adaptiveBaselineVariance = 0;
        }
    }

    /// <summary>每轮由 PreemptRound 调用：按实测基线/方差判断试探，不写死 6 秒/5%/60 秒。</summary>
    private void UpdateAdaptiveStreamCap(double totalBpsNow, int activeCount, int queueCount)
    {
        int max = MaxActiveStreams;
        int cap = _adaptiveCap;
        if (cap <= 0)
        {
            cap = ComputeInitialAdaptiveCap(max);
            _adaptiveCap = cap;
            ApplyActiveStreamLimit(cap);
        }

        // H2 的流/连接容量由传输层按每连接实测容量逐步放开；这里只负责限速/恢复的流目标。
        if (Options.Transport is H2ChunkTransport)
            return;

        long now = DateTime.UtcNow.Ticks;
        if (_adaptiveTrialActive)
        {
            _adaptiveTrialSamples++;
            if (_adaptiveTrialSamples < 2) return;
            double std = Math.Sqrt(Math.Max(0, _adaptiveBaselineVariance));
            bool improved = totalBpsNow > _adaptiveTrialStartBps
                && AdaptiveTuning.Improved(totalBpsNow, _adaptiveBaselineBps, std);
            if (improved)
            {
                _adaptiveTrialActive = false;
                _adaptiveTrialSamples = 0;
                _adaptiveFailureStreak = 0;
                _adaptiveCooldownUntilTicks = 0;
                UpdateAdaptiveBaseline(totalBpsNow);
                _logger?.LogInfo("自适应活跃流：" + _adaptiveTrialFromCap + "→" + cap + " 有效（"
                    + (_adaptiveTrialStartBps / 1048576.0).ToString("0.0") + "→"
                    + (totalBpsNow / 1048576.0).ToString("0.0") + " MB/s）");
            }
            else
            {
                int back = _adaptiveTrialFromCap;
                _adaptiveTrialActive = false;
                _adaptiveTrialSamples = 0;
                _adaptiveCap = back;
                ApplyActiveStreamLimit(back);
                _adaptiveFailureStreak++;
                long baseTicks = Math.Max(TimeSpan.TicksPerSecond, now - _adaptiveTrialStartTicks);
                _adaptiveCooldownUntilTicks = now
                    + AdaptiveTuning.BackoffTicks(_adaptiveFailureStreak, baseTicks);
                _logger?.LogInfo("自适应活跃流：" + _adaptiveTrialFromCap + "→" + cap + " 无提升，回退到 "
                    + back + "（" + (totalBpsNow / 1048576.0).ToString("0.0") + " MB/s）");
            }
            return;
        }

        if (cap >= max) return;
        if (now < _adaptiveCooldownUntilTicks) return;
        if (totalBpsNow <= 0 || queueCount <= 0) return;
        if (activeCount < cap) return;
        if (_climbCap > 0 || _endgameCap > 0 || _throttleDetector.Active) return;

        int next = AdaptiveTuning.DoubleUp(cap, max);
        if (next <= cap) return;
        _adaptiveTrialActive = true;
        _adaptiveTrialFromCap = cap;
        _adaptiveTrialStartBps = totalBpsNow;
        _adaptiveTrialStartTicks = now;
        _adaptiveTrialSamples = 0;
        _adaptiveCap = next;
        if (Options.Transport is H2ChunkTransport
            && !H2ChunkTransport.TryBeginStreamTrial(Options.TaskId))
        {
            _adaptiveTrialActive = false;
            _adaptiveCap = cap;
            return;
        }
        ApplyActiveStreamLimit(next);
        try { _slowGate?.OpenAll(); } catch { /* 慢启动闸门放行失败不影响自适应上限；worker 仍按 EffectiveClimbCap 放行。 */ }
        _logger?.LogInfo("自适应活跃流：试探 " + cap + "→" + next + "（当前 "
            + (totalBpsNow / 1048576.0).ToString("0.0") + " MB/s，队列 " + queueCount + "）");
    }

    /// <summary>「未下满被回队」观测日志的上一次输出时刻（）。</summary>
    private long _lastPartialRequeueLogTicks;

    /// <summary>当前在飞分片（由 ParallelDownloadWithPreemption 维护）。</summary>
    private ConcurrentDictionary<string, Chunk> _activeChunks;

    /// <summary>收尾期**主动降并发**（2026-11-08 新增，取代已关闭的连接数爬山）。</summary>
    private void UpdateEndgameCap(ChunkQueue queue, ConcurrentDictionary<string, Chunk> active)
    {
        // 同 workerCount：多链并发按链放大，免收尾 512→256 丢优势。
        int target = MaxActiveStreams;

        // 可领片数=在跑+排队（能喂几路）
        long afford = (long)active.Count + queue.Count;
        long cap = afford + RefillProbeHeadroom;
        if (cap > target) cap = target;
        if (cap < EndgameMinCap) cap = EndgameMinCap;

        int newCap = cap > int.MaxValue ? int.MaxValue : (int)cap;
        if (newCap == _endgameCap)
            return;

        int old = _endgameCap;
        _endgameCap = newCap;

        // 仅真降目标下记一条：开局 cap=目标属常态；收尾只降不涨。
        if (newCap < target && (old == 0 || newCap < old))
        {
            _logger?.LogInfo(string.Format(
                "收尾期降并发：可领片数 {0}（在跑 {1} + 排队 {2}），目标 {3} 路，已把在飞上限压到 {4} 路以免空转抢锁。",
                afford, active.Count, queue.Count, target, newCap));
        }
    }

    /// <summary>收尾期降并发的下限：再怎么收尾也不压到 64 路以下。</summary>
    private const int EndgameMinCap = 64;

    /// <summary>降并发时给「补片探针」留的余量：始终允许少量空闲 worker 越过上限去调 ，否则降并发会把「切大片救收尾」这条路一起锁死。</summary>
    private const int RefillProbeHeadroom = 8;

    /// <summary>上次扫到的「第一个没下完的分片下标」。</summary>
    private int _allDoneScanHint;

    /// <summary>2026-12-28：全片完成缓存。capNow 让出 worker 每 200ms 查一次，不能每次全表遍历。</summary>
    private volatile bool _allDoneCached;

    /// <summary>分片表的「进展签名」：和 + 异或 + 片数，几微秒就能算完 4096 片。</summary>
    internal static long ProgressSignatureOf(IList<Chunk> chunks)
    {
        if (chunks == null || chunks.Count == 0)
            return 0;

        long sig = chunks.Count * 1000003L;
        for (int i = 0; i < chunks.Count; i++)
        {
            Chunk c = chunks[i];
            if (c == null) continue;
            long pos = Interlocked.Read(ref c.PositionRaw);
            sig = unchecked(sig * 31 + pos);
            sig ^= unchecked((c.Start << 3) ^ (c.End << 1) ^ (c.Length & 0xFFFF));
        }

        return sig == 0 ? 1 : sig;   // 0 保留给「还没存过」
    }

    /// <summary>是否所有分片都已下完。</summary>
    private bool AllChunksDone()
    {
        if (_allDoneCached) return true;
        int index;
        if (TryFindUnfinishedChunk(Package.Chunks, _allDoneScanHint, out index))
        {
            _allDoneScanHint = index;
            return false;
        }

        // 2026-11-07 修「前快后慢/卡 99% 永等」：抢占与末段补片把片切两半 —— 原片 End 改小、后半段登记 _splitChunks，原片 IsDownloadCompleted() 立变 true；只看 Package.Chunks 则尾片未完就判完成，worker 全退（终被 VerifyChunkCoverage 拦下）。故须算上 _splitChunks。
        foreach (var kv in _splitChunks)
        {
            Chunk extra = kv.Value;
            if (extra != null && !extra.IsDownloadCompleted())
                return false;
        }

        _allDoneCached = true;
        return true;
    }

    /// <summary>从 开始绕一圈找第一个未完成的分片（见 ）。</summary>
    internal static bool TryFindUnfinishedChunk(Chunk[] chunks, int start, out int index)
    {
        index = -1;
        if (chunks == null || chunks.Length == 0)
            return false;

        if (start < 0 || start >= chunks.Length)
            start = 0;

        for (int step = 0; step < chunks.Length; step++)
        {
            int i = start + step;
            if (i >= chunks.Length)
                i -= chunks.Length;

            Chunk c = chunks[i];
            if (c != null && !c.IsDownloadCompleted())
            {
                index = i;
                return true;
            }
        }

        return false;
    }

    /// <summary>是否处于「服务端限速」自适应模式（降并发 + 暂停退役 + 暂停重连）。</summary>
    private volatile bool _throttleMode;

    /// <summary>进入限速模式的时刻（用于按实测试探窗口推导退避）。</summary>
    private long _throttleStartTicks;

    /// <summary>降并发前的总速度（字节/秒），用来判断「降了之后是变快还是变慢」。</summary>
    private double _throttleBaselineBps;

    /// <summary>限速后观察样本数/最好速度；按样本响应决定恢复、继续降或判定每连接限速。</summary>
    private int _throttleSamples;
    private int _throttleFailureStreak;
    private long _throttleCooldownUntilTicks;
    private long _throttleIneffectiveUntilTicks;
    private int _preThrottleAdaptiveCap;

    /// <summary>进入限速自适应：流与 TCP 同步降，冻结所有加码，保存限速前状态。</summary>
    private void EnterThrottleMode(double baselineBps)
    {
        if (_throttleMode) return;
        long now = DateTime.UtcNow.Ticks;
        if (now < _throttleCooldownUntilTicks) return;
        if (now < _throttleIneffectiveUntilTicks) return;

        _throttleMode = true;
        _throttleStartTicks = now;
        _throttleBaselineBps = baselineBps;
        _throttleSamples = 0;
        Options.SuppressRetire = true;

        CancelAdaptiveTrial();
        int user = Options.UserParallelCount > 0 ? Options.UserParallelCount : Options.ParallelCount;
        int current = EffectiveClimbCap;
        if (current <= 0) current = user;
        _preThrottleAdaptiveCap = _adaptiveCap > 0 ? _adaptiveCap : current;

        int reduced = AdaptiveTuning.HalveDown(current);
        _climbCap = reduced;
        if (Options.Transport is H2ChunkTransport)
            H2ChunkTransport.BeginThrottle(reduced, Options.TaskId);
        else
            ApplyActiveStreamLimit(reduced);

        if (reduced < current)
            Notify("限速：并发 " + current + "→" + reduced + "（按本任务实测自适应）");
    }

    /// <summary>限速期间继续小步下调：流与 TCP 同步降，不触发任何试探。</summary>
    private void ApplyThrottleLimit(int cap)
    {
        if (cap < 1) cap = 1;
        _climbCap = cap;
        if (Options.Transport is H2ChunkTransport)
            H2ChunkTransport.UpdateThrottleTarget(cap, Options.TaskId);
        else
            ApplyActiveStreamLimit(cap);
    }

    /// <summary>限速缓解：流、TCP、每连接上限一起恢复，清掉恢复阻塞冷却，允许重新试探升回。</summary>
    private void ExitThrottleMode()
    {
        if (!_throttleMode) return;
        long now = DateTime.UtcNow.Ticks;
        _throttleMode = false;
        _throttleSamples = 0;
        long baseTicks = Math.Max(TimeSpan.TicksPerSecond, now - _throttleStartTicks);
        _throttleCooldownUntilTicks = now
            + AdaptiveTuning.BackoffTicks(Math.Max(1, _throttleFailureStreak), baseTicks);
        Options.SuppressRetire = false;

        int user = Options.UserParallelCount > 0 ? Options.UserParallelCount : Options.ParallelCount;
        int restore = _preThrottleAdaptiveCap > 0
            ? _preThrottleAdaptiveCap
            : (_adaptiveCap > 0 ? _adaptiveCap : user);
        _climbCap = 0;
        _adaptiveCap = restore;
        _adaptiveTrialActive = false;
        _adaptiveTrialSamples = 0;
        _adaptiveFailureStreak = 0;
        _adaptiveCooldownUntilTicks = 0;

        if (Options.Transport is H2ChunkTransport)
            H2ChunkTransport.EndThrottle(restore, Options.TaskId);
        else
            ApplyActiveStreamLimit(restore);
        Notify("限速解除：并发 " + restore);
    }

    /// <summary>给用户一条提示（日志 + 宿主回调），限速/恢复这类状态变化必须让人看见。</summary>
    private void Notify(string message)
    {
        _logger?.LogInfo(message);
        try
        {
            Action<string> notice = Options.Notice;
            if (notice != null)
                notice(message);
        }
        catch
        {
            // 提示失败不影响下载本身。
        }
    }

    private void PreemptRound(ConcurrentDictionary<string, Chunk> active,
        ChunkQueue queue,
        Dictionary<string, long> lastPos, Dictionary<string, int> lastTick,
        CancellationToken cancel)
    {
        if (active.Count == 0)
            return;

        // 2026-11-08 第三次修正：**关闭「收尾期主动降并发」**（用户实测此乃尾部骤降真凶）。日志：157→165（6.28MB/s）、70→78（712KB/s）、100% 时 98.53KB/s 仍在下。服务端按 IP 限速、总带宽 ≈8MB/s，「可领片数→降并发」把 1024 路压到 78，尾部从 6MB/s 掉到 98KB/s。关闭后 worker 全开，末段补片 TryRefillTail 与空闲退避 idleRounds 互补。回退：取消下面这行注释。
        // UpdateEndgameCap(queue, active);

        int now = Environment.TickCount;

        // 1) 采样：各活跃片本轮速度（字节/秒）
        var speeds = new List<KeyValuePair<string, double>>();
        foreach (var kv in active)
        {
            Chunk c = kv.Value;
            long pos = Interlocked.Read(ref c.PositionRaw);

            long prevPos;
            int prevTick;
            if (lastPos.TryGetValue(kv.Key, out prevPos) && lastTick.TryGetValue(kv.Key, out prevTick))
            {
                int dt = now - prevTick;
                if (dt > 200)
                {
                    double bps = (pos - prevPos) * 1000.0 / dt;
                    if (bps < 0) bps = 0;
                    speeds.Add(new KeyValuePair<string, double>(kv.Key, bps));
                }
            }
            lastPos[kv.Key] = pos;
            lastTick[kv.Key] = now;
        }

        // 2026-11-07 修「前快后慢」最后分叉：原 `if (speeds.Count < 2) return;`，收尾只剩 1 路时整轮抢占返回、无人被换 —— 而收尾恰最需抢占。现非收尾要 ≥2 样本；收尾允许 1 个，改**绝对下限**。
        // 2026-12-27：收尾门槛按文件大小自适应（剩余 ≤ clamp(总长/100, 1MB, 256MB)），
        // 不再固定「在飞 ≤ 3」——大文件最后几十 MB 也能享受收尾期 8 次换连接额度。
        long totalRemain = 0;
        foreach (var kv in active)
        {
            Chunk rc = kv.Value;
            if (rc != null) totalRemain += RemainingOf(rc);
        }
        long endgameBytes = EndgameBytesFor(Package != null ? Package.TotalFileSize : 0);
        bool endgameNow = active.Count <= Options.PreemptEndgameInflight
            || (queue.Count == 0 && totalRemain <= endgameBytes);
        // 2026-11-08 第三次修正：关闭「收尾放缓慢重连」。原 EndgameNow 同步给 ChunkDownloader，重连 1000→5000ms；实测尾部靠「快速换连接+多路并行」，放慢反钉死末几片。关闭后 ReconnectCostMs=1000ms，由 ShouldReconnect 自判；endgameNow 仍用于「收尾允许 1 样本抢占」早退。回退：取消下面这行注释。
        // Options.EndgameNow = endgameNow;

        // 2026-11-21：收尾期每片可换连接 3→8。剩余片已切到最小（16KB），每片带宽即其流全部分配；aria2 issue #1950 结论「最后一块由最慢链决定」，解法即断开重连。非收尾保持原值。
        Options.MaxSpeedReconnects = endgameNow ? 8 : 3;

        if (speeds.Count < 2 && !(endgameNow && speeds.Count == 1))
            return;

        // 2) 中位数（每连接）—— **非平均值**。2026-11-07 改：原用平均，被少数快连接拉高后判慢线抬高、大批正常连接被判慢 —— 实测「170/254 路低于 12.0KB/s（平均 33.0KB/s）」，判慢线 16.5，170 路全线下→全重连。中位数代表「典型同伴」，且**不做平滑**（GeZi.Core.Support.SlowWatchdog.Median，有自检）。
        var speedValues = new List<double>(speeds.Count);
        foreach (var s in speeds) speedValues.Add(s.Value);
        double median = GeZi.Core.Support.SlowWatchdog.Median(speedValues);
        // 2026-12-27：全员 0 B/s 不再直接 return —— 继续走整体限速判定与 0 B/s 强制换连接。
        if (median < 0)
            median = 0;

        // 中位数写进动态阈值供 ChunkDownloader 看门狗：全部相对本任务实测分布，不写死 KB/s。
        double ratio = Options.DynamicSlowRatio;
        if (ratio <= 0) ratio = 0.5;
        Options.DynamicSlowThresholdBps = GeZi.Core.Support.SlowWatchdog.DynamicFloorFromMedian(median, ratio);
        Options.SlowDeathFloorBps = (long)(median * 0.25);
        Options.LowestSpeedLimit = (long)(median * 0.25);

        // 3) 慢阈值 = 中位数×比例；不再用按网盘写死的绝对下限。
        double preemptRatio = Options.PreemptSpeedRatio;
        if (preemptRatio <= 0) preemptRatio = 0.5;
        double threshold = median * preemptRatio;

        // 4) 整体限速（见 AdaptiveThrottleDetector，收尾豁免）
        double totalBpsNow = 0;
        foreach (var s0 in speeds) totalBpsNow += s0.Value;
        int slowCount = 0;
        if (totalBpsNow <= 0)
        {
            slowCount = speeds.Count;
        }
        else if (threshold > 0)
        {
            foreach (var s in speeds)
            {
                if (s.Value < threshold) slowCount++;
            }
        }

        if (!_throttleMode && !_throttleDetector.Active && !_adaptiveTrialActive && totalBpsNow > 0)
            UpdateAdaptiveBaseline(totalBpsNow);

        // 活跃流自适应（H2 由传输层按每连接容量放开；单连接通道按实测基线加倍/回退）。
        UpdateAdaptiveStreamCap(totalBpsNow, active.Count, queue.Count);

        // 限速期间按实测响应决定：恢复、继续二分下调、或判定每连接限速后恢复；不写死 30/60 秒/25%。
        if (_throttleMode)
        {
            _throttleSamples++;
            double noise = _adaptiveBaselineSamples >= 2
                ? Math.Sqrt(Math.Max(0, _adaptiveBaselineVariance)) : 0;
            bool improved = _throttleSamples >= 3 && totalBpsNow > _throttleBaselineBps + noise;
            bool worse = _throttleSamples >= 3 && totalBpsNow < _throttleBaselineBps - noise;
            if (improved)
            {
                _throttleFailureStreak = 0;
                ExitThrottleMode();
            }
            else if (worse)
            {
                _throttleFailureStreak++;
                long baseTicks = Math.Max(TimeSpan.TicksPerSecond,
                    DateTime.UtcNow.Ticks - _throttleStartTicks);
                _throttleIneffectiveUntilTicks = DateTime.UtcNow.Ticks
                    + AdaptiveTuning.BackoffTicks(_throttleFailureStreak, baseTicks);
                ExitThrottleMode();
                Notify("限速：降并发无效，已恢复；稍后会再试");
            }
            else if (_throttleSamples >= 4)
            {
                if (_climbCap > 1)
                {
                    int next = AdaptiveTuning.HalveDown(_climbCap);
                    if (next < _climbCap)
                    {
                        ApplyThrottleLimit(next);
                        _throttleBaselineBps = totalBpsNow;
                        _throttleSamples = 0;
                        _throttleStartTicks = DateTime.UtcNow.Ticks;
                        Notify("限速：继续小步降到 " + next + "（按本任务实测自适应）");
                    }
                    else
                    {
                        ExitThrottleMode();
                    }
                }
                else
                {
                    ExitThrottleMode();
                }
            }
        }

        // 降并发期间把活跃大分片切到 1MB：15MB 的片在限速下要跑 2 小时，
        // 不切小，超额 worker 永远等不到「片完成」那一刻。
        if (_throttleMode)
        {
            int throttleSplits = 0;
            foreach (var kv in active)
            {
                if (throttleSplits >= 8)
                    break;
                Chunk big = kv.Value;
                if (big == null || big.IsDownloadCompleted())
                    continue;
                long bigPos = Interlocked.Read(ref big.PositionRaw);
                long bigRemain = big.End - (big.Start + bigPos) + 1;
                if (bigRemain > 2L * 1024 * 1024 && TrySplitChunkTail(big, queue, 1024 * 1024))
                    throttleSplits++;
            }
        }

        bool newlyLogged;
        int holdMs = Math.Max(1000, Options.PreemptIntervalMs * 3);
        bool skip = _throttleDetector.Evaluate(
            totalBpsNow, speeds.Count, slowCount, active.Count,
            DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond,
            holdMs, out newlyLogged);

        if (newlyLogged)
        {
            // 打出「目标并发/当前在飞」（纯日志）—— ① 在飞≈目标但全员慢 ⇒ 服务端 IP 配额低；② 在飞≪目标 ⇒ 客户端没开出来，查慢启动/闸门。
            int targetConn = EffectiveClimbCap;
            if (targetConn <= 0) targetConn = Options.ParallelCount;
            if (targetConn < 1) targetConn = 1;
            _logger?.LogInfo(string.Format(
                "整体限速中：{0}/{1} 路都低于阈值 {2}/s（本轮实测单连接中位数 {3}/s）；"
                + "目标并发 {4} 路，当前在飞 {5} 路。这属于服务端整体配额低、"
                + "而非个别慢节点，已暂停抢占以免无谓重连。",
                slowCount, speeds.Count, FmtBps(threshold), FmtBps(median),
                targetConn, active.Count));
        }

        if (skip)
        {
            Options.OverallSlowActive = _throttleDetector.Active || _throttleMode;
            Options.SuppressSlowReconnect = _throttleDetector.Active || _throttleMode;

            // 整体限速时流与 TCP 同步降；全员 0 B/s 不降并发（0 B/s 是卡住，不是限速）。
            if (_throttleDetector.Active && totalBpsNow > 0)
                EnterThrottleMode(totalBpsNow);

            // 全员 0 B/s 时对 0 B/s 的片请求强制换连接（每轮最多 PreemptMaxPerRound 个）。
            if (totalBpsNow <= 0 && speeds.Count >= 2)
            {
                int zeroDone = 0;
                foreach (var s in speeds)
                {
                    if (zeroDone >= Options.PreemptMaxPerRound)
                        break;
                    if (s.Value > 0)
                        continue;
                    Chunk zc;
                    if (!active.TryGetValue(s.Key, out zc) || zc == null)
                        continue;
                    if (zc.SpeedReconnectCount >= Options.MaxSpeedReconnects)
                        continue;
                    zc.RequestZeroSpeedReconnect();
                    zeroDone++;
                }
            }
            return;
        }

        if (_throttleDetector.ClearLogged())
        {
            _logger?.LogInfo("整体限速已缓解，恢复慢连接抢占。");
            ExitThrottleMode();
        }
        Options.OverallSlowActive = false;
        Options.SuppressSlowReconnect = false;

        // 2.5) 播放器卡住的那片：已换链、额度用尽，只剩切片。用 64KB 下限（正常 512KB），否则 1MB 片剩 700KB 切不动。
        long playbackStall = Interlocked.Read(ref _playbackSplitOffset);
        if (playbackStall >= 0)
        {
            Chunk stuck = FindChunkCovering(playbackStall, active);
            if (stuck != null && !stuck.IsDownloadCompleted())
            {
                // R2（2026-12-21）：先强制换链再切片。慢链是 CDN 按 Range 限速，
                // 换到别的节点可能立刻变快；切片则把剩余区间摊给别的连接并行抢。
                stuck.RequestForcedReconnect();

                long minBytes = Options.PreemptMinBytes < PlaybackSplitMinBytes
                    ? Options.PreemptMinBytes
                    : PlaybackSplitMinBytes;
                if (TrySplitChunk(stuck, queue, cancel, minBytes))
                {
                    Interlocked.Exchange(ref _playbackSplitOffset, -1);
                    _logger?.LogInfo("边下边看：播放器卡在 " + playbackStall
                        + "，该分片换链额度已用完，已把剩余区间切给别的连接。");
                }
            }
        }

        // 2.55) 播放消费账本（2026-12-21）：回看时这些区间必须能直接命中。
        // 每轮最多补一段（1MB 上限），避免把带宽全占满。
        if (!_consumedRanges.IsEmpty)
        {
            long[] consumed;
            if (_consumedRanges.TryDequeue(out consumed))
            {
                long rescueTo = consumed[1];
                long cap = consumed[0] + 1024 * 1024 - 1;
                if (rescueTo > cap)
                    rescueTo = cap;
                RescueRange(consumed[0], rescueTo);
            }
        }

        // 2.6) 起播期头部细切（R3，2026-12-21）：播放器从头读，头部洞越小越容易被并行补上。
        if (_playbackFollow && (DateTime.UtcNow - _playbackFollowUtc).TotalSeconds < 90)
        {
            long headEnd = 32L * 1024 * 1024;
            var headChunks = Package?.Chunks;
            if (headChunks != null)
            {
                int splits = 0;
                for (int i = 0; i < headChunks.Length && splits < 8; i++)
                {
                    Chunk c = headChunks[i];
                    if (c == null || c.IsDownloadCompleted())
                        continue;
                    if (c.Start >= headEnd)
                        break;

                    long pos = Interlocked.Read(ref c.PositionRaw);
                    long remain = c.End - (c.Start + pos) + 1;
                    if (remain > 1024 * 1024 && TrySplitChunkTail(c, queue, 512 * 1024))
                        splits++;
                }
            }
        }

        // 3) 挑最慢分片：**先请求换连接，换不动才切片**。2026-11-05 改（refs/YunX preemptSlowChunks）：原只有切片，本质是**把同一慢连接的工作分给更多连接**，若慢因是「TCP 落在慢节点」治标不治本。顺序反转：① 先换连接（一次 TCP+TLS，200~600ms）；② SpeedReconnectCount 达上限 → 才切片。
        speeds.Sort((a, b) => a.Value.CompareTo(b.Value));
        int done = 0;
        foreach (var s in speeds)
        {
            if (done >= Options.PreemptMaxPerRound)
                break;
            if (s.Value > threshold)
                break;   // 已按速度升序，后面的都不慢

            Chunk c;
            if (!active.TryGetValue(s.Key, out c))
                continue;

            // ① 优先换连接：片有额度就让它自己重连 —— worker 在 ReadStream 每轮开头读标志主动断流；用 >= 而非 >：达上限不再请求。
            // 2026-12-27：加 ShouldReconnect 判据 —— 剩余太小（1 秒能下完）不换连接，避免收尾期反而变慢。
            if (c.SpeedReconnectCount < Options.MaxSpeedReconnects
                && GeZi.Core.Support.SlowWatchdog.ShouldReconnect(
                    s.Value, RemainingOf(c), GeZi.Core.Support.SlowWatchdog.ReconnectCostMs))
            {
                c.RequestExternalReconnect();
                done++;
                continue;
            }

            // ② 换链额度尽→退化切片（剩余区间摊给别 worker）。保守下限 512KB，免正常期切碎。
            if (!TrySplitChunk(c, queue, cancel, Options.PreemptMinBytes))
                continue;
            done++;
        }
    }

    /// <summary>汇总分片进度时，把「抢占切出来的尾巴分片」也计入已下载字节。</summary>
    /// <remarks>
    /// <see cref="TrySplitChunk"/> 会把原分片的 <c>End</c> 改小、另建一个 tail 分片塞进
    /// <see cref="_splitChunks"/>，而 <c>Package.Chunks</c> 数组里仍是那个被缩短的原对象。
    /// 基类按 <c>Package.Chunks</c> 求和，于是所有尾巴分片的进度**永久漏算** ——
    /// 实测 79.mp4 下完后进度条停在 96.8%（差 2 MB，正好是被切走的部分）。
    /// </remarks>
    protected override void OnChunkDownloadProgressChanged(object sender, DownloadProgressChangedEventArgs e)
    {
        RefreshExtraReceivedBytes();
        base.OnChunkDownloadProgressChanged(sender, e);
    }

    /// <summary>把 里各尾巴分片的已写字节汇总进 。</summary>
    /// <param name="force">true = 跳过 500ms 节流立刻汇总。</param>
    private void RefreshExtraReceivedBytes(bool force = false)
    {
        if (_splitChunks.Count == 0)
        {
            return;
        }

        // 2026-11-14：按 500ms 节流。尾片 64KB 后末段可能上千片，本法由**每次分片进度回调**（每 64KB 一次）触发 ⇒ 每次全量遍历。只写 Package.ExtraReceivedBytes，纯显示、不参与判定，节流等价。
        if (!force)
        {
            int now = Environment.TickCount;
            int last = Volatile.Read(ref _extraRefreshedAtMs);
            if (unchecked(now - last) < ExtraRefreshIntervalMs)
            {
                return;
            }
            Volatile.Write(ref _extraRefreshedAtMs, now);
        }

        long extra = 0;
        foreach (var kv in _splitChunks)
        {
            extra += Interlocked.Read(ref kv.Value.PositionRaw);
        }
        Package.ExtraReceivedBytes = extra;
    }

    /// <summary>末段补片：队列已空、但仍有大片没下完时，主动把**最大的剩余分片**再切一刀， 让空闲 worker 有活可干。</summary>
    /// <summary>2026-11-05 新增：按**实测速度**算末段补片的目标块大小（对齐 refs/YunX 的 ElasticAllocator）。</summary>
    private long AdaptiveTailSliceBytes()
    {
        try
        {
            // 用「动态慢阈值/比例」反推平均单连接速：DynamicSlowThresholdBps = avgPerConn × DynamicSlowRatio ⇒ avgPerConn = 阈值/比例 —— 不必另维护速度采样，免两处口径漂移。
            double ratio = Options.DynamicSlowRatio;
            long floor = Options.DynamicSlowThresholdBps;
            if (ratio <= 0 || floor <= 0)
                return 0;

            double avgPerConn = floor / ratio;
            if (avgPerConn <= 0)
                return 0;

            // 🚨 2026-11-06：算式抽到 Core 纯计算类，算式与常量逐字不变，只为让自检断言边界，行为零变化。
            return GeZi.Core.Support.DownloadSizing.AdaptiveSliceBytes(avgPerConn, Options.TailRefillMinBytes);
        }
        catch
        {
            return 0;
        }
    }

    private bool TryRefillTail(ChunkQueue queue, ConcurrentDictionary<string, Chunk> active)
    {
        // 队列已有活（别的 worker 刚塞），不必再切
        if (queue.Count > 0)
            return true;

        lock (_tailRefillGate)
        {
            // 二次检查：等锁期别的 worker 或已补片
            if (queue.Count > 0)
                return true;

            // 找剩余最大的活跃片，只切最大一刀，免切太碎
            Chunk victim = null;
            long bestRemain = 0;
            foreach (var kv in active)
            {
                Chunk c = kv.Value;
                if (c == null)
                    continue;
                long pos = Interlocked.Read(ref c.PositionRaw);
                long remain = c.End - (c.Start + pos) + 1;
                if (remain > bestRemain)
                {
                    bestRemain = remain;
                    victim = c;
                }
            }

            if (victim == null)
                return false;

            // 只在真有空闲 worker 时补 —— 否则正常并发每轮都切，片极碎、每片重握手，反更慢（YunX 同坑）。
            int live = Volatile.Read(ref _liveWorkers);
            // 不能拿 Package.Chunks.Length 夹 target（2026-11-01）：原始片数正是「末段片少」那个数，其上缺口恒 0。9.5GB/16 起 128 片、末段剩 3 片，target 夹成 3 → live=3>=3 直接 return、一片不补，即「末段只用极少线程」。
            // 上限只看 MaxRealConcurrency（与 workerCount 一致）。
            int target = Options.ParallelCount;
            if (target < 1) target = 1;
            if (target > ChunkSplitter.MaxRealConcurrency)
                target = ChunkSplitter.MaxRealConcurrency;
            if (live >= target)
                return false;

            // 关键：**按缺口数切**，非每次一刀。逐个切则每 worker 发现空队列都「加锁→找最大→切一刀」，16 路迅雷要 15 刀、每刀重握手。此处一次补满 target-live，从最大片起直到够所有空闲 worker。
            int deficit = target - live;
            if (deficit <= 0)
                return false;

            // 核心：把**所有活跃片剩余总量**按缺口均分，非单片二分。二分末段无效（2026-11-01）：剩 2~3 大片（768KB、448KB），再切 <2×256KB 门槛 ⇒ 只多 1 片，14 worker 无活（539 次补片）。正解（refs/YunX ElasticAllocator「尾部收缩」）：算 remainTotal，均分 deficit 份，≥TailRefillMinBytes 即从最大片按「份」切。**先算总量再决定切否**。
            long remainTotal = 0;
            long maxRemain = 0;
            var candidates = new List<Chunk>(active.Count);
            foreach (var kv in active)
            {
                Chunk c = kv.Value;
                if (c == null)
                    continue;
                long rem = RemainingOf(c);
                if (rem <= 0)
                    continue;
                remainTotal += rem;
                if (rem > maxRemain)
                    maxRemain = rem;
                candidates.Add(c);
            }

            if (remainTotal <= 0 || maxRemain <= 0)
                return false;

            // 按剩余降序：先切最大片，小片留最后。
            candidates.Sort((a, b) => RemainingOf(b).CompareTo(RemainingOf(a)));

            // TailShrink：剩余≤workers×baseSlice 才收缩成 remaining/workers（夹 [minBytes,baseSlice]），否则 baseSlice；baseSlice=单连接 5 秒量，测不到则 TailRefillMinBytes。
            long effMinBytes = Options.TailRefillMinBytes;
            if (remainTotal <= 32L * 1024 * 1024 && effMinBytes > 16L * 1024)
                effMinBytes = 16L * 1024;
            if (remainTotal <= 4L * 1024 * 1024 && effMinBytes > 8L * 1024)
                effMinBytes = 8L * 1024;
            if (maxRemain < effMinBytes * 2)
                return false;

            long baseSlice = AdaptiveTailSliceBytes();
            if (baseSlice < effMinBytes)
                baseSlice = effMinBytes;

            long sliceBytes = GeZi.Core.Support.DownloadSizing.TailShrink(remainTotal, target, baseSlice, effMinBytes);
            if (sliceBytes <= 0)
                sliceBytes = effMinBytes;

            // 按「份」切：从剩余最大片起，每片切 sliceBytes 塞回队列。2026-11-14 修两问题：① 原每刀重扫 active 找最大（一轮几十万次遍历）—— 改用循环外排序的 candidates；② 原「切不动最大片」即 break（TrySplitChunkTail 失败未必因太小），现只有「剩余真不够」才收工。
            int produced = 0;
            int budget = deficit < target ? deficit : target;
            // 8KB 微片只在 ≤4MB 收尾用，最多 64 片（防一次切太碎）。
            if (remainTotal <= 4L * 1024 * 1024 && budget > 64)
                budget = 64;
            foreach (Chunk c in candidates)
            {
                if (produced >= budget)
                    break;

                // candidates 已按剩余降序：此片不够切，后面更小⇒真收工。
                if (RemainingOf(c) < sliceBytes + effMinBytes)
                    break;

                // 从尾部切 sliceBytes（非切半）。切失败换下一个，不整体退。
                if (TrySplitChunkTail(c, queue, sliceBytes))
                    produced++;
            }

            return produced > 0;
        }
    }

    /// <summary>2026-12-27：收尾门槛（剩余字节）按文件大小自适应：总长 1%，夹在 1MB~256MB。</summary>
    internal static long EndgameBytesFor(long totalFileSize)
    {
        if (totalFileSize <= 0) return 1024L * 1024;
        long v = totalFileSize / 100;
        if (v < 1024L * 1024) v = 1024L * 1024;
        if (v > 256L * 1024 * 1024) v = 256L * 1024 * 1024;
        return v;
    }

    /// <summary>取一个分片「还没下到的字节数」（闭区间，正数才有意义）。</summary>
    private static long RemainingOf(Chunk chunk)
    {
        if (chunk == null)
            return 0;
        long pos = Interlocked.Read(ref chunk.PositionRaw);
        long remain = chunk.End - (chunk.Start + pos) + 1;
        return remain > 0 ? remain : 0;
    }

    /// <summary>从分片**尾部**切出指定大小的一段，作为新分片入队（末段补片专用）。</summary>
    /// <param name="chunk">要切的原分片。</param>
    /// <param name="queue">新分片入队处。</param>
    /// <param name="tailBytes">要切出的尾巴大小（字节）。</param>
    private bool TrySplitChunkTail(Chunk chunk, ChunkQueue queue, long tailBytes)
    {
        // 保存快照期间不切分（方案 E）：可下次再切，跳一轮无感。
        if (_chunkSplitPaused) return false;

        // 2026-11-08「进度 100% 却仍在下载」真根因：锁外读 Position/End，worker 在读写间推进 Position → 原片越过新 End 多算、尾片从 0 少算，恰好抵平总长；尾片未满则 AllChunksDone 恒 false。
        // 修法：读全进锁，ChunkSplitAccounting 把越界字节转记尾片，进度与完成同源。
        lock (_chunkTableLock)
        {
            long start = chunk.Start;
            long pos = Interlocked.Read(ref chunk.PositionRaw);
            long curEnd = chunk.End;

            long remain = curEnd - (start + pos) + 1;
            // 切完尾巴后原片剩余也须够跑一小段。
            if (remain <= tailBytes)
                return false;

            long tailStart = curEnd - tailBytes + 1;
            long newEnd = tailStart - 1;

            // 对账：原片已写但越新 End 的字节转记尾片。
            long newPos, carried;
            GeZi.Core.Support.ChunkSplitAccounting.Reconcile(start, pos, newEnd, out newPos, out carried);

            chunk.End = newEnd;
            chunk.Position = newPos;   // 夹回新 Length，避免「Position 越过 End」虚高

            var tail = new Chunk(tailStart, curEnd)
            {
                Id = chunk.Id + "t_" + Guid.NewGuid().ToString("N").Substring(0, 6),
                MaxTryAgainOnFailover = chunk.MaxTryAgainOnFailover,
                Timeout = chunk.Timeout
            };
            tail.Position = carried;   // 尾片继承原片已写进它区间的字节，不多算也不少算

            _allDoneCached = false;
            queue.Enqueue(tail);
            _splitChunks[tail.Id] = tail;
            _logger?.LogDebug($"末段补片：分片 {chunk.Id} 切出尾部 {tail.Id}（{tailBytes} 字节，{tailStart}-{curEnd}，转记 {carried} 字节）");
        }
        return true;
    }

    /// <summary>把一个分片的剩余区间切成两半，后半段作为新分片入队。</summary>
    /// <param name="minBytes">切分下限（切完每半至少要这么大）。</param>
    private bool TrySplitChunk(Chunk chunk, ChunkQueue queue, CancellationToken cancel, long minBytes)
    {
        // 保存快照期间不切分（方案 E）。
        if (_chunkSplitPaused) return false;

        // 2026-11-08：同 TrySplitChunkTail 竞态 —— 锁外读 Position、锁内改 End，并发推进会漏算；改锁内读+ChunkSplitAccounting 对账。
        lock (_chunkTableLock)
        {
            long start = chunk.Start;
            long pos = Interlocked.Read(ref chunk.PositionRaw);
            long curEnd = chunk.End;

            long remain = curEnd - (start + pos) + 1;
            if (remain < minBytes * 2)
                return false;   // 切完两半都太小，没意义

            long mid = start + pos + remain / 2 - 1;

            // 对账：原片越新 End 的字节转记尾片。
            long newPos, carried;
            GeZi.Core.Support.ChunkSplitAccounting.Reconcile(start, pos, mid, out newPos, out carried);

            chunk.End = mid;
            chunk.Position = newPos;

            var tail = new Chunk(mid + 1, curEnd)
            {
                Id = chunk.Id + "_" + Guid.NewGuid().ToString("N").Substring(0, 6),
                MaxTryAgainOnFailover = chunk.MaxTryAgainOnFailover,
                Timeout = chunk.Timeout
            };
            tail.Position = carried;

            _allDoneCached = false;
            queue.Enqueue(tail);
            _splitChunks[tail.Id] = tail;
            _logger?.LogDebug($"抢占分片 {chunk.Id}：在 {mid} 处切开，尾部 {tail.Id}（{curEnd - mid} 字节，转记 {carried} 字节）");
        }
        return true;
    }
}
