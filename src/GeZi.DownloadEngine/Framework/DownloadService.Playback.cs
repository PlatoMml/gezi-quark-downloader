// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// DownloadService partial（拆分自 DownloadService.cs）：边下边看优先级、跟随空洞与救援通道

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
    // ===== 播放优先级（边下边看） =====

    /// <summary>播放窗口起点（字节偏移）。</summary>
    private long _priorityStart = -1;

    /// <summary>播放窗口长度（字节）。0 表示未设置。</summary>
    private long _priorityLength;

    /// <summary>设置「播放优先级窗口」：告诉下载器从现在开始优先下 [start, start+length) 这段数据。</summary>
    /// <summary>边下边看「跟随空洞」是否开启（点播放时打开）。</summary>
    private volatile bool _playbackFollow;

        /// <summary>跟随起点（播放位置；0 = 从头播）。</summary>
        private long _playbackFollowAnchor;

        /// <summary>索引区优先（独立于播放锚点）：探测/尾部请求登记的区间。</summary>
        private long _playbackIndexStart = -1;

        private long _playbackIndexEnd = -1;

        private DateTime _playbackIndexUtc = DateTime.MinValue;

        /// <summary>索引区优先最多保留这么久（播放器反复探测不该把队列长期钉在尾部）。</summary>
        private const int PlaybackIndexMaxSeconds = 300;

        /// <summary>救援通道：一次只救一段、预算 15 秒、最小分块 16KB（2026-12-20 起播优化）。</summary>
        private int _rescueRunning;

        private long _rescueLastOffset = -1;

        private DateTime _rescueLastUtc = DateTime.MinValue;

        private const int RescueBudgetMs = 15000;

        private const long RescueMinPieceBytes = 16L * 1024;

        /// <summary>播放相关调试日志的节流（2026-12-20：逐条记录刷屏，改为首条 + 汇总）。</summary>
        private int _nudgeLogCount;

        private long _followLogTicks;

        private long _indexLogTicks;

    /// <summary>「已连续下完的前缀」缓存（秒级），给本地播放代理用。</summary>
    private long _prefixCacheBytes;

    private long _prefixCacheAtTicks;

    /// <summary>开启跟随的时刻（UTC）。</summary>
    private DateTime _playbackFollowUtc;

    /// <summary>播放窗口（字节）。 🚨 2026-12-13（D 方案）：第一版给了 64MB 且永不过期，等于把「播放区」变成整个任务的 调度中心 —— 大量 worker 被吸进小窗口，全局分散并发退化成近似顺序， 实测速度从 1…</summary>
    private const long PlaybackWindowBytes = 24L * 1024 * 1024;

    /// <summary>播放窗口最多占用多少个分片（防止 256KB/64KB 的尾巴片把上百片吸进窗口）。</summary>
    private const int PlaybackWindowMaxChunks = 16;

    /// <summary>播放器卡住时的切分下限（64KB）。</summary>
    private const long PlaybackSplitMinBytes = 64L * 1024;

    /// <summary>播放器卡住、且该分片换链额度已用完的偏移（-1 = 没有）。</summary>
    private long _playbackSplitOffset = -1;

    /// <summary>播放器卡住时「重置换链额度」的次数（每次开播清零，最多 2 轮）。</summary>
    private int _playbackReconnectResets;

    /// <summary>开播多久后降级成「只保第一个洞」的小窗口（秒）。</summary>
    private const int PlaybackFollowFullSeconds = 120;

    /// <summary>降级后的窗口（字节）：只够播放器再读几秒，几乎不影响全局调度。</summary>
    private const long PlaybackWindowDegradedBytes = 4L * 1024 * 1024;

    /// <summary>一轮抢占：找出进度明显落后的分片，把它剩余区间从中间切开， 后半段作为新分片塞回队列。</summary>
    /// <summary>播放消费账本（2026-12-21）：播放器已经读走的区间。</summary>
    private readonly System.Collections.Concurrent.ConcurrentQueue<long[]> _consumedRanges =
        new System.Collections.Concurrent.ConcurrentQueue<long[]>();

    /// <summary>从偏移 0 开始、已经连续下完的字节数（第一个未完成分片的起点）。</summary>
    public long ContiguousDownloadedPrefix()
    {
        long now = Environment.TickCount;
        if (now - Interlocked.Read(ref _prefixCacheAtTicks) < 1000)
            return Interlocked.Read(ref _prefixCacheBytes);

        long prefix = 0;
        var chunks = Package?.Chunks;
        if (chunks != null)
        {
            for (int i = 0; i < chunks.Length; i++)
            {
                Chunk c = chunks[i];
                if (c == null || !c.IsDownloadCompleted())
                    break;
                prefix = c.End + 1;
            }
        }

        Interlocked.Exchange(ref _prefixCacheBytes, prefix);
        Interlocked.Exchange(ref _prefixCacheAtTicks, now);
        return prefix;
    }

    /// <summary>边下边看（本地代理）：[from, to] 这段字节现在能不能读。</summary>
    public bool IsRangeDownloaded(long from, long to)
    {
        if (to < from)
            return true;
        if (from < 0)
            from = 0;

        long covered = from;

        // ① 顺序写：文件自 0 连续增长，Storage.Length=已连续刷盘偏移，其前字节必在盘上 —— 不必等整片。
        if (Package != null
            && Package.Storage is SequentialFileStorage
            && to < Package.FlushedBytes)
            return true;

        var chunks = Package?.Chunks;
        if (chunks != null)
        {
            for (int i = 0; i < chunks.Length; i++)
            {
                Chunk c = chunks[i];
                if (c == null || c.End < covered)
                    continue;
                if (c.Start > covered)
                    break;                 // 片表按 Start 升序：出现空洞，后面只会更晚
                if (!c.IsDownloadCompleted())
                    return IsPartiallyDownloaded(covered, to);
                covered = c.End + 1;
                if (covered > to)
                    return true;
            }
        }

        // 抢断子分片不在 Package.Chunks，用它补剩余段。
        if (covered <= to && _splitChunks.Count > 0)
        {
            var pending = new List<Chunk>();
            foreach (var kv in _splitChunks)
            {
                Chunk c = kv.Value;
                if (c != null && c.End >= covered && c.Start <= to)
                    pending.Add(c);
            }
            if (pending.Count > 0)
            {
                pending.Sort((x, y) => x.Start.CompareTo(y.Start));
                for (int i = 0; i < pending.Count; i++)
                {
                    Chunk c = pending[i];
                    if (c.End < covered)
                        continue;
                    if (c.Start > covered)
                        return false;
                    if (!c.IsDownloadCompleted())
                        return IsPartiallyDownloaded(covered, to);
                    covered = c.End + 1;
                    if (covered > to)
                        return true;
                }
            }
        }

        return covered > to;
    }

    // / <summary>
    public long ReadableEndFrom(long from, long limit)
    {
        if (from < 0)
            from = 0;

        // 代理把 from-1 当「零字节」→ 等超时 → 断连
        long total = Package != null ? Package.TotalFileSize : 0;
        if (total <= 0)
            return long.MaxValue;

        long maxEnd = Math.Min(from + Math.Max(limit, 0), total - 1);
        if (maxEnd < from)
            return long.MaxValue;

        long lo = from;
        long hi = maxEnd;
        long best = from - 1;
        while (lo <= hi)
        {
            long mid = lo + ((hi - lo) >> 1);
            bool ok;
            try
            {
                ok = IsRangeDownloaded(from, mid);
            }
            catch
            {
                ok = false;
            }

            if (ok)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return best;
    }

    /// <summary>分片还没收满时的兜底判据：[from, to] 这段字节有没有真的交给过落盘层。</summary>
    private bool IsPartiallyDownloaded(long from, long to)
    {
        IChunkStorage storage = Package?.Storage;
        if (storage == null)
            return false;

        SharedFileStorage shared = storage as SharedFileStorage;
        if (shared != null)
            return shared.Ledger.Covers(from, to);

        try
        {
            return to < storage.Length;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>打开「边下边看跟随」：下载期间持续把**播放位置之后的第一个空洞**提到队列最前， 空洞补齐后窗口自动往后推进。</summary>
    public void SetPlaybackFollow(long anchor)
    {
        Interlocked.Exchange(ref _playbackReconnectResets, 0);
        Interlocked.Exchange(ref _playbackFollowAnchor, anchor < 0 ? 0 : anchor);
        _playbackFollowUtc = DateTime.UtcNow;
        _playbackFollow = true;
        _logger?.LogDebug("边下边看：开始跟随第一个空洞（起点 " + anchor + "）");
    }

    /// <summary>播放器正在读的位置：把这个偏移所在的分片提到队列最前。</summary>
        public void PointPlaybackAt(long anchor)
        {
            Interlocked.Exchange(ref _playbackFollowAnchor, anchor < 0 ? 0 : anchor);
            if (_playbackFollow)
                return;
            _playbackFollowUtc = DateTime.UtcNow;
            _playbackFollow = true;
        }

    /// <summary>播放器在 等了好久还没数据：给覆盖这里的分片换一条直链。</summary>
    public void NudgeChunkAt(long offset)
    {
        Chunk target = null;

        var chunks = Package?.Chunks;
        if (chunks != null)
        {
            for (int i = 0; i < chunks.Length; i++)
            {
                Chunk c = chunks[i];
                if (c == null || c.End < offset)
                    continue;
                if (c.Start > offset)
                    break;
                if (!c.IsDownloadCompleted())
                    target = c;
                break;
            }
        }

        if (target == null && _splitChunks.Count > 0)
        {
            foreach (var kv in _splitChunks)
            {
                Chunk c = kv.Value;
                if (c == null || c.Start > offset || c.End < offset)
                    continue;
                if (!c.IsDownloadCompleted())
                    target = c;
                break;
            }
        }

        if (target == null)
            return;

            target.RequestForcedReconnect();

            // 2026-12-20（起播优化）：播放器主动 Nudge（代理每 2 秒一次）时就登记切片，
            long remaining = target.End - Interlocked.Read(ref target.PositionRaw);
            if (remaining > PlaybackSplitMinBytes * 2)
                Interlocked.Exchange(ref _playbackSplitOffset, offset);

            // 换链额度尽（此 Range 被限速，换哪条都慢）：登记「请切片」，让 PreemptRound 以更小下限摊剩余区间。
            if (target.SpeedReconnectCount >= Options.MaxSpeedReconnects)
            {
                // 🚨 2026-12-20：播放器等的是「这一片」，额度用完就干等是错的 ——
                // 🚨 2026-12-21：重置不能无上限（用户担心风控，握手本身也耗带宽）：
                if (Interlocked.Increment(ref _playbackReconnectResets) <= 2)
                    target.SpeedReconnectCount = 0;
                Interlocked.Exchange(ref _playbackSplitOffset, offset);
            }

            // 2026-12-20：换链每 2 秒一次，逐条记会刷屏 —— 首条记信息级，之后每 20 次记一条汇总。
            int nudgeNo = Interlocked.Increment(ref _nudgeLogCount);
            if (nudgeNo == 1)
                _logger?.LogInfo("边下边看：播放器卡住，开始为该分片换链（后续换链不再逐条记录）");
            else if (nudgeNo % 20 == 0)
                _logger?.LogDebug("边下边看：已为卡住的分片换链 " + nudgeNo + " 次");
    }

    /// <summary>找出覆盖 且还没下完的分片：活跃表 → 主片表 → 抢占尾巴片。</summary>
    private Chunk FindChunkCovering(long offset, ConcurrentDictionary<string, Chunk> active)
    {
        if (active != null)
        {
            foreach (var kv in active)
            {
                Chunk c = kv.Value;
                if (c != null && !c.IsDownloadCompleted() && c.Start <= offset && offset <= c.End)
                    return c;
            }
        }

        var chunks = Package?.Chunks;
        if (chunks != null)
        {
            for (int i = 0; i < chunks.Length; i++)
            {
                Chunk c = chunks[i];
                if (c == null || c.End < offset)
                    continue;
                if (c.Start > offset)
                    break;
                if (!c.IsDownloadCompleted())
                    return c;
                break;
            }
        }

        if (_splitChunks.Count > 0)
        {
            foreach (var kv in _splitChunks)
            {
                Chunk c = kv.Value;
                if (c != null && !c.IsDownloadCompleted() && c.Start <= offset && offset <= c.End)
                    return c;
            }
        }

        return null;
    }

    /// <summary>关闭「边下边看跟随」（恢复纯 FIFO / 普通优先级窗口）。</summary>
    public void ClearPlaybackFollow()
    {
        if (!_playbackFollow)
            return;
        _playbackFollow = false;
        _logger?.LogDebug("边下边看：停止跟随空洞");
    }

    /// <summary>播放起点之后「第一个没下完的分片」；全下完返回 null。</summary>
    private Chunk FirstIncompleteChunk(long anchor)
    {
        Chunk best = null;
        var chunks = Package?.Chunks;
        if (chunks != null)
        {
            for (int i = 0; i < chunks.Length; i++)
            {
                Chunk c = chunks[i];
                if (c == null || c.IsDownloadCompleted())
                    continue;
                if (c.End < anchor)
                    continue;
                if (best == null || c.Start < best.Start)
                    best = c;
            }
        }
        foreach (var kv in _splitChunks)
        {
            Chunk c = kv.Value;
            if (c == null || c.IsDownloadCompleted())
                continue;
            if (c.End < anchor)
                continue;
            if (best == null || c.Start < best.Start)
                best = c;
        }
        return best;
    }

    public void SetPriorityWindow(long start, long length)
    {
        if (start < 0 || length <= 0)
        {
            Interlocked.Exchange(ref _priorityStart, -1L);
            Interlocked.Exchange(ref _priorityLength, 0L);
            return;
        }
        Interlocked.Exchange(ref _priorityLength, length);
        // 先写长度再写起点：读到起点非 -1 时长度必已新。
        Interlocked.Exchange(ref _priorityStart, start);
        _logger?.LogDebug($"已设置播放优先区间：[{start}, {start + length})");
    }

    /// <summary>边下边看：把「已入队但还留在内存写缓冲里」的数据刷到盘上。</summary>
    public bool FlushForPlayback(int timeoutMs)
    {
        var storage = Package?.Storage;
        if (storage == null)
            return false;
        try
        {
            var task = storage.FlushAsync(force: true);
            if (task == null)
                return false;
            if (!task.Wait(timeoutMs))
            {
                // 超时：盘慢或等下一位数据，让播放器先开，数据继续刷。
                _logger?.LogDebug("边下边看刷盘超过 " + timeoutMs + " ms，先放行播放");
                return false;
            }
            return task.Result;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug("边下边看刷盘失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>当前播放窗口；未设置时返回 false。</summary>
    public bool TryGetPriorityWindow(out long start, out long end)
    {
        long s0 = Interlocked.Read(ref _priorityStart);
        long l0 = Interlocked.Read(ref _priorityLength);
        if (s0 < 0 || l0 <= 0)
        {
            start = 0;
            end = -1;
            return false;
        }
        start = s0;
        end = s0 + l0 - 1;
        return true;
    }

    /// <summary>按当前播放窗口重排队列。</summary>
    private void ApplyPriorityWindowToQueue(ChunkQueue queue)
    {
        bool sequential = Package?.Storage != null
            && Options.StorageMode == Storage.StorageMode.Sequential;

        long start, end;
        bool hasWindow = TryGetPriorityWindow(out start, out end);

        if (sequential)
        {
            // 2026-11-05：顺序写「边下边看」+ 消除队头卡住。顺序写只在连续前缀推进 _flushed：第 0 片未到，后 200 条快连接数据堆内存窗口，满则全员背压 ⇒「下几兆突然卡死」。解法：默认把**紧接已刷盘偏移的头部区间**提到队首，令 _flushed 持续前进；配合 moov 优先（EnsureLength+WriteBypass）也能边看。**仅 Sequential**，共写零改动。
            long flushed = Package.Storage.Length;
            long headEnd = Math.Min(Package.TotalFileSize,
                flushed + SequentialHeadPriorityBytes) - 1;

            if (hasWindow)
            {
                // 用户拖进度：以用户窗口为准，但起点不退到已刷盘前。
                if (start < flushed) start = flushed;
                if (start > end) return;
            }
            else
            {
                start = flushed;
                end = headEnd;
            }

            if (end < start) return;
            int moved = queue.Reorder(start, end);
            if (moved > 0)
                _logger?.LogDebug($"顺序写头部优先 [{start}, {end}]：提前 {moved} 片");
            return;
        }

        // 2026-12-13：边下边看「跟随空洞」（仅共写/预分配）。播放器从头顺序读，卡在首个未下区间；每轮提到最前，补上后窗口推进到下一洞。
        // 优先于普通播放窗口（后者起点是「已下载字节数」，对从头播无意义）。
        if (_playbackFollow)
        {
            Chunk gapChunk = FirstIncompleteChunk(Interlocked.Read(ref _playbackFollowAnchor));
            if (gapChunk == null)
                return;                       // 播放点之后已经全下完了，不用重排

            long gap = gapChunk.Start;

            // 开播两分钟内给完整窗口，之后降级小窗口 —— 缓存已够，占大队列只拖慢整体。
            long windowBytes = (DateTime.UtcNow - _playbackFollowUtc).TotalSeconds < PlaybackFollowFullSeconds
                ? PlaybackWindowBytes
                : PlaybackWindowDegradedBytes;

            // 片数封顶：小片场景（尾片 256KB/64KB）不能吸上百片进窗口。
            if (gapChunk.Length > 0)
            {
                long byCount = gapChunk.Length * PlaybackWindowMaxChunks;
                if (byCount < windowBytes)
                    windowBytes = byCount;
            }

            long followEnd = gap + windowBytes - 1;
            if (Package != null && Package.TotalFileSize > 0 && followEnd > Package.TotalFileSize - 1)
                followEnd = Package.TotalFileSize - 1;

            int movedFollow = queue.Reorder(gap, followEnd);
            if (movedFollow > 0 && ShouldLogPlayback(ref _followLogTicks))
                _logger?.LogDebug("边下边看跟随：补齐 [" + gap + ", " + followEnd + "]，提前 " + movedFollow + " 片");
            ApplyIndexPriorityToQueue(queue);
            return;
        }

        if (!hasWindow)
        {
            ApplyIndexPriorityToQueue(queue);
            return;
        }

        if (Package != null && Package.TotalFileSize > 0 && start >= Package.TotalFileSize)
        {
            // 随机写+预分配：文件长度已总长，按「当前长度」算的起点落在末尾外，窗口无待下片；退化为从头 —— 播放器多从头播，保开头可读。
            start = 0;
        }

        int movedShared = queue.Reorder(start, end);
        if (movedShared > 0)
            _logger?.LogDebug($"播放优先区间 [{start}, {end}]：提前 {movedShared} 片");
        ApplyIndexPriorityToQueue(queue);
    }

    /// <summary>索引区优先：把登记的尾部/探测区间也提到队首（独立于播放锚点，5 分钟后自动失效）。</summary>
    private void ApplyIndexPriorityToQueue(ChunkQueue queue)
    {
        long s = Interlocked.Read(ref _playbackIndexStart);
        long e = Interlocked.Read(ref _playbackIndexEnd);
        if (s < 0 || e < s)
            return;
        if ((DateTime.UtcNow - _playbackIndexUtc).TotalSeconds > PlaybackIndexMaxSeconds)
            return;
        if (Package != null && Package.TotalFileSize > 0)
        {
            if (s > Package.TotalFileSize - 1)
                return;
            if (e > Package.TotalFileSize - 1)
                e = Package.TotalFileSize - 1;
        }
        int moved = queue.Reorder(s, e);
        if (moved > 0 && ShouldLogPlayback(ref _indexLogTicks))
            _logger?.LogDebug("边下边看索引区优先 [" + s + ", " + e + "]：提前 " + moved + " 片");
    }

    /// <summary>播放相关调试日志 5 秒节流（2026-12-20：逐条记录刷屏）。</summary>
    private static bool ShouldLogPlayback(ref long lastTicks)
    {
        long now = Environment.TickCount;
        long last = Interlocked.Read(ref lastTicks);
        if (now >= last && now - last < 5000)
            return false;
        Interlocked.Exchange(ref lastTicks, now);
        return true;
    }

    /// <summary>记一段播放器已经读走的数据（线程安全，可从代理线程调用）。</summary>
    public void MarkPlaybackConsumed(long from, long to)
    {
        if (to < from)
            return;
        _consumedRanges.Enqueue(new[] { from, to });
        while (_consumedRanges.Count > 64)
        {
            long[] drop;
            _consumedRanges.TryDequeue(out drop);
        }
    }
}
