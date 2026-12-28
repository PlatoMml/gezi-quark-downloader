// GOAWAY 关掉整条连接，那条连接上所有分片同时失败（实测日志里那句

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Support;
using GeZi.DownloadEngine.Framework;

namespace GeZi.DownloadEngine.Transport
{
    /// <summary>基于 的 HTTP/2 取流实现。</summary>
    public sealed class H2ChunkTransport : IChunkTransport
    {
        /// <summary>共享单例。</summary>
        public static readonly H2ChunkTransport Instance = new H2ChunkTransport();

        /// <summary>池子的**兜底**初建条数（回调 时用不到它了）。</summary>
        public const int InitialConnections = 8;

        /// <summary>每个 host 最多开几条 h2 连接（默认 48，够 48×96=4608 路流）。</summary>
        public static int MaxConnections
        {
            get { return _maxConnections; }
            set { _maxConnections = value < 2 ? 2 : (value > 64 ? 64 : value); }
        }

        private static int _maxConnections = 64;   // 2026-12-13：48 → 64，让 1024 档位能铺满

        /// <summary>2026-12-28：每任务独立状态（目标流数/AIMD/每连接上限/退役抑制/日志节流），任务间不覆盖。</summary>
        private sealed class TaskState
        {
            public int TargetStreams = 512;
            public bool AimdOn;
            public long AimdTargetBps;
            public int LimitPerConn = MaxStreamsPerConnection;
            public long AimdBytes;
            public long AimdLastTicks;
            public long LastStepDownTicks;
            public int SuccessSinceRetire;
            public int SuppressRetire;
            public long LastPoolReportTicks;
        }

        private static readonly ConcurrentDictionary<string, TaskState> _taskStates =
            new ConcurrentDictionary<string, TaskState>(StringComparer.Ordinal);

        private static TaskState StateOf(string taskId)
        {
            return _taskStates.GetOrAdd(taskId ?? "", _ => new TaskState());
        }

        /// <summary>兼容旧调用：全局是否有限速中的任务。</summary>
        public static bool SuppressRetire
        {
            get
            {
                foreach (var kv in _taskStates)
                    if (Volatile.Read(ref kv.Value.SuppressRetire) > 0) return true;
                return false;
            }
        }

        /// <summary>进入/退出限速模式时调用（按任务独立计数）。</summary>
        public static void AddSuppressRetire(bool on, string taskId = "")
        {
            TaskState st = StateOf(taskId);
            if (on) Interlocked.Increment(ref st.SuppressRetire);
            else Interlocked.Decrement(ref st.SuppressRetire);
        }

        /// <summary>固定连接数（0 = 用下面的公式）。</summary>
        public static int ForcedConnections = 0;

        /// <summary>这条连接最多承载多少条流 —— **按并发档位**决定，不再固定 96。</summary>
        private static int StreamsPerConnectionFor(int streams)
        {
            if (streams >= 1024) return 16;
            if (streams >= 512) return 24;
            if (streams >= 256) return 32;
            return MaxStreamsPerConnection;
        }

        /// <summary>单条连接允许的在途流数，96 = 服务端上限（128）的 75%。</summary>
        public const int MaxStreamsPerConnection = 96;

        /// <summary>给定「总路数」和「连接数」，每条连接最多分到几条流（纯函数，自检钉住）。</summary>
        internal static int StreamsPerConnectionCeiling(int streams, int connections)
        {
            if (streams < 1) streams = 1;
            if (connections < 1) connections = 1;
            int perConn = (streams + connections - 1) / connections;
            if (perConn > MaxStreamsPerConnection) perConn = MaxStreamsPerConnection;
            if (perConn < 1) perConn = 1;
            return perConn;
        }

        /// <summary>当前这次分派实际允许的「每连接在途流数」= 均摊配额，再与 AIMD 的刹车上限取小。</summary>
        private static int StreamsPerConnectionNow(string taskId)
        {
            TaskState st = StateOf(taskId);
            int perConn = StreamsPerConnectionCeiling(
                Volatile.Read(ref st.TargetStreams), DesiredConnections(taskId));
            int brake = Volatile.Read(ref st.LimitPerConn);
            return perConn < brake ? perConn : brake;
        }

        /// <summary>连续失败几次就判定这条连接坏了、换一条新建的。</summary>
        private const int FailuresBeforeRetire = 3;

        /// <summary>刹车下限：再低就吃不满带宽了。</summary>
        private const int MinStreamsPerConnection = 24;

        /// <summary>升档判据：连续成功打开这么多个请求且期间没有连接退役，就升一档。</summary>
        private const int SuccessesPerStepUp = 400;

        /// <summary>诊断日志出口（由 FusionDownloader 注入）。</summary>
        public static Action<string> Log;

        /// <summary>探测式回升的间隔：每这么长时间无条件试升一档。</summary>
        private const int ProbeUpMs = 10_000;

        /// <summary>每 20 秒打一次「在途分布」。</summary>
        private static void MaybeReportPool(string host, List<Conn> pool, string taskId, bool force = false)
        {
            TaskState st = StateOf(taskId);
            long now = DateTime.UtcNow.Ticks;
            long last = Interlocked.Read(ref st.LastPoolReportTicks);
            if (!force && last != 0 && now - last < 20 * TimeSpan.TicksPerMillisecond * 1000) return;
            Interlocked.Exchange(ref st.LastPoolReportTicks, now);

            int retired = 0;
            // 枚举副本：ReviveAll 会在 _gate 内替换池元素，直接枚举原 List
            // 会抛「集合已修改」—— 连打日志都可能把下载炸掉。
            List<Conn> snapshot;
            try { lock (Instance._gate) snapshot = new List<Conn>(pool); }
            catch { return; }
            var parts = new List<string>(snapshot.Count);
            foreach (var c in snapshot)
            {
                if (c.Retired) { retired++; parts.Add("退"); continue; }
                parts.Add(Volatile.Read(ref c.InFlight).ToString());
            }
            WriteLog("[h2] " + (string.IsNullOrEmpty(taskId) ? "" : "[" + taskId + "] ") + host
                + " 连接数=" + pool.Count + " 在途分布 " + string.Join("/", parts)
                + " 上限=" + Volatile.Read(ref st.LimitPerConn) + " 退役=" + retired);
        }

        private static void WriteLog(string msg)
        {
            var h = Log;
            if (h == null) return;
            try { h(msg); } catch { /* 日志回调是外部注入的：写日志失败不能反过来打断连接池或请求。 */ }
        }

        /// <summary>连接因故障退役时的钩子。</summary>
        private static void StepDown(string taskId)
        {
            TaskState st = StateOf(taskId);
            Interlocked.Exchange(ref st.SuccessSinceRetire, 0);
            Interlocked.Exchange(ref st.LastStepDownTicks, DateTime.UtcNow.Ticks);
        }

        // 所以"开多少路"没有固定正确答案，必须闭环去追：
        // 速度低于目标 → 加并发（试探服务端还能不能给更多）

        private static long _lastReviveTicks;

        /// <summary>开关 AIMD（按任务独立；目标速度 &gt; 0 时才真正生效）。</summary>
        public static void EnableAimd(bool on, long targetBps = 0, string taskId = "")
        {
            TaskState st = StateOf(taskId);
            st.AimdOn = on;
            st.AimdTargetBps = targetBps > 0 ? targetBps : 0;
        }

        /// <summary>设置本次任务的并发档位（分片流总数），决定了池子该开几条连接。</summary>
        public static void SetTargetStreams(int streams, string taskId = "")
        {
            if (streams < 1) streams = 1;
            if (streams > GeZi.DownloadEngine.Planning.ChunkSplitter.MaxRealConcurrency)
                streams = GeZi.DownloadEngine.Planning.ChunkSplitter.MaxRealConcurrency;
            StateOf(taskId).TargetStreams = streams;
        }

        /// <summary>按当前任务目标流数算出该开几条连接。</summary>
        private static int DesiredConnections(string taskId)
        {
            return ConnectionsFor(StateOf(taskId).TargetStreams);
        }

        /// <summary>给定分片流总数，该开几条 h2 连接（纯函数，T56 用自检钉住）。</summary>
        public static int ConnectionsFor(int streams)
        {
            if (ForcedConnections > 0)
            {
                int forced = ForcedConnections;
                // 线程数比固定值还低时，连接数按线程数走（不可能需要比线程还多的连接）。
                if (streams < 1) streams = 1;
                if (streams < forced) forced = streams;
                if (forced < 2) forced = 2;
                if (forced > MaxConnections) forced = MaxConnections;
                return forced;
            }

            if (streams < 1) streams = 1;

            // 按档位决定「每条连接几条流」，再算需要几条连接。
            int perConn = StreamsPerConnectionFor(streams);
            int need = (streams + perConn - 1) / perConn + 1;
            if (need < 2) need = 2;
            if (need > MaxConnections) need = MaxConnections;
            return need;
        }

        /// <summary>每秒最多一次，把所有「退役且无在途」的连接重建回池子。</summary>
        private static void MaybeReviveAll()
        {
            long now = DateTime.UtcNow.Ticks;
            long last = Interlocked.Read(ref _lastReviveTicks);
            if (now - last < TimeSpan.TicksPerSecond) return;
            if (Interlocked.CompareExchange(ref _lastReviveTicks, now, last) != last) return;
            WatchConnectionThroughput();
            ReviveAll();
        }

        private static void AddSample(string taskId, int bytes)
        {
            TaskState st = StateOf(taskId);
            if (st.AimdOn) Interlocked.Add(ref st.AimdBytes, bytes);
        }

        /// <summary>每秒评估一次：速度与目标差多少，就调一档并发（按任务独立）。</summary>
        private static void AimdTick(string taskId)
        {
            TaskState st = StateOf(taskId);
            if (!st.AimdOn) return;
            long target = st.AimdTargetBps;
            if (target <= 0)
            {
                try { target = GlobalRateLimiter.Instance.Rate; } catch { target = 0; }
            }
            if (target <= 0) return;

            long now = DateTime.UtcNow.Ticks;
            long last = Interlocked.Read(ref st.AimdLastTicks);
            if (last != 0 && now - last < TimeSpan.TicksPerSecond) return;
            long bytes = Interlocked.Exchange(ref st.AimdBytes, 0);
            Interlocked.Exchange(ref st.AimdLastTicks, now);
            if (last == 0) return;

            double speed = bytes;
            if (speed < target * 0.9)
            {
                int cur = Volatile.Read(ref st.LimitPerConn);
                if (cur < MaxStreamsPerConnection)
                {
                    int next = cur + 4;
                    if (next > MaxStreamsPerConnection) next = MaxStreamsPerConnection;
                    Volatile.Write(ref st.LimitPerConn, next);
                    WriteLog("[h2] AIMD 加并发 → " + next + " 流/连接（实测 "
                        + (bytes / 1024) + " KB/s，目标 " + (target / 1024) + " KB/s）");
                }
                Interlocked.Exchange(ref st.AimdLastTicks, now);
            }
            else if (speed > target * 1.05)
            {
                int cur = Volatile.Read(ref st.LimitPerConn);
                int next = cur * 7 / 8;
                if (next < MinStreamsPerConnection) next = MinStreamsPerConnection;
                if (next < cur)
                {
                    Volatile.Write(ref st.LimitPerConn, next);
                    WriteLog("[h2] AIMD 收一档 → " + next + " 流/连接（实测 "
                        + (bytes / 1024) + " KB/s，目标 " + (target / 1024) + " KB/s）");
                }
            }
        }

        /// <summary>探测式回升：降档之后每隔一段时间无条件试升一档。</summary>
        private static void MaybeProbeUp(string taskId)
        {
            TaskState st = StateOf(taskId);
            int cur = Volatile.Read(ref st.LimitPerConn);
            if (cur >= MaxStreamsPerConnection) return;
            long last = Interlocked.Read(ref st.LastStepDownTicks);
            if (last == 0) return;
            if (DateTime.UtcNow.Ticks - last < ProbeUpMs * TimeSpan.TicksPerMillisecond) return;
            Interlocked.Exchange(ref st.LastStepDownTicks, DateTime.UtcNow.Ticks);
            int next = cur + 8;
            if (next > MaxStreamsPerConnection) next = MaxStreamsPerConnection;
            Volatile.Write(ref st.LimitPerConn, next);
            WriteLog("[h2] 探测回升，在途上限升到 " + next + " 流/连接");
        }

        /// <summary>成功打开一个请求后调用；攒够就升一档（按任务独立）。</summary>
        private static void NoteSuccess(string taskId)
        {
            TaskState st = StateOf(taskId);
            if (Interlocked.Increment(ref st.SuccessSinceRetire) < SuccessesPerStepUp) return;
            Interlocked.Exchange(ref st.SuccessSinceRetire, 0);
            int cur = Volatile.Read(ref st.LimitPerConn);
            int next = cur + 8;
            if (next > MaxStreamsPerConnection) next = MaxStreamsPerConnection;
            if (next > cur) Volatile.Write(ref st.LimitPerConn, next);
        }

        /// <summary>一条 h2 连接，带在途计数、槽位和健康状态。</summary>
        private sealed class Conn
        {
            public HttpClient Client;
            public string Host;
            public string TaskId;
            public readonly SemaphoreSlim Slots = new SemaphoreSlim(MaxStreamsPerConnection, MaxStreamsPerConnection);
            public int InFlight;
            public int Failures;
            public volatile bool Retired;

            /// <summary>本秒内这条连接收到的字节数（看门狗采样，每秒清零）。</summary>
            public long BytesIn;

            /// <summary>连续多少秒吞吐低于该连接应得的量。</summary>
            public int LowSec;

            /// <summary>真正释放。**只能在在途请求归零之后调用**。</summary>
            public void Dispose()
            {
                try { Client.Dispose(); } catch { /* 连接退役时才走到这里：HttpClient 释放失败没有补救动作（句柄交给 GC），Dispose 不应抛。 */ }
            }
        }

        private readonly object _gate = new object();
        private readonly Dictionary<string, List<Conn>> _pools =
            new Dictionary<string, List<Conn>>(StringComparer.OrdinalIgnoreCase);

        /// <inheritdoc />
        public string Name
        {
            get { return "h2"; }
        }

        /// <summary>把所有「已退役且无在途」的连接原地重建。</summary>
        private static void ReviveAll()
        {
            var inst = Instance;
            lock (inst._gate)
            {
                foreach (var kv in inst._pools)
                {
                    List<Conn> pool = kv.Value;
                    if (pool.Count == 0) continue;
                    string host = pool[0].Host;
                    string taskId = pool[0].TaskId;
                    for (int i = 0; i < pool.Count; i++)
                    {
                        Conn old = pool[i];
                        if (!old.Retired) continue;
                        if (Volatile.Read(ref old.InFlight) > 0) continue;
                        pool[i] = Create(host, taskId);
                        old.Dispose();
                    }

                    TrimIdle(pool, taskId);
                }
            }
        }

        /// <summary>收缩：把用不上的空闲连接还回去。</summary>
        /// <summary>连接级慢判定：一条 TCP 的**总吞吐**低于它那几路应得的量，才认为这条连接落了坏节点。</summary>
        private static void WatchConnectionThroughput()
        {
            var inst = Instance;
            lock (inst._gate)
            {
                foreach (var kv in inst._pools)
                {
                    List<Conn> pool = kv.Value;
                    for (int i = 0; i < pool.Count; i++)
                    {
                        Conn c = pool[i];
                        long got = Interlocked.Exchange(ref c.BytesIn, 0);
                        if (c.Retired) { c.LowSec = 0; continue; }

                        int inflight = Volatile.Read(ref c.InFlight);
                        if (inflight <= 0) { c.LowSec = 0; continue; }

                        long expect = (long)inflight * 8L * 1024;
                        if (expect < 64L * 1024) expect = 64L * 1024;

                        if (StateOf(c.TaskId).SuppressRetire > 0)
                        {
                            c.LowSec = 0;
                            continue;
                        }

                        if (got < expect)
                        {
                            c.LowSec++;
                            if (c.LowSec >= 10)
                            {
                                c.Retired = true;
                                c.LowSec = 0;
                                WriteLog("[h2] 连接吞吐长期偏低（" + (got / 1024) + " KB/s，"
                                    + inflight + " 路，期望 " + (expect / 1024) + " KB/s），退役重建");
                            }
                        }
                        else
                        {
                            c.LowSec = 0;
                        }
                    }
                }
            }
        }

        private static void TrimIdle(List<Conn> pool, string taskId)
        {
            // 2026-11-21：下限改成「当前并发档位需要的条数」，不再是固定 8 条。
            // 否则 1024 路跑完切回 128 路时，10 条空连接一直挂着占服务端连接名额。
            int floor = DesiredConnections(taskId);
            if (pool.Count <= floor) return;

            int idle = 0;
            for (int i = 0; i < pool.Count; i++)
            {
                Conn c = pool[i];
                if (!c.Retired && Volatile.Read(ref c.InFlight) == 0) idle++;
            }
            // 只保留 3 条空闲做余量，其余收回。
            while (idle > 3 && pool.Count > floor)
            {
                int victim = -1;
                for (int i = pool.Count - 1; i >= 0; i--)
                {
                    Conn c = pool[i];
                    if (c.Retired || Volatile.Read(ref c.InFlight) > 0) continue;
                    victim = i;
                    break;
                }
                if (victim < 0) break;
                Conn dead = pool[victim];
                pool.RemoveAt(victim);
                try { dead.Dispose(); } catch { /* TrimIdle 收回空闲连接：对象已从池里移除，释放失败不影响池的正确性。 */ }
                idle--;
            }
        }

        private List<Conn> PoolOf(string host, string taskId)
        {
            string key = (taskId ?? "") + "|" + host;
            lock (_gate)
            {
                List<Conn> pool;
                if (!_pools.TryGetValue(key, out pool))
                {
                    pool = new List<Conn>(MaxConnections);
                    int initial = DesiredConnections(taskId);
                    for (int i = 0; i < initial; i++)
                        pool.Add(Create(host, taskId));
                    _pools[key] = pool;
                }
                return pool;
            }
        }

        private static Conn Create(string host, string taskId)
        {
            var handler = new WinHttpHandler();
            // 2026-12-26：跟随系统代理开关对 h2 通道也要生效。
            // 原来 WinHttpHandler 默认走 WinHTTP 自动代理，不受 NetworkOptions.UseSystemProxy 控制。
            // 2026-12-27：PikPak 域名始终走系统代理（与 NetworkOptions.RouteProxy 一致），不受开关影响。
            try
            {
                bool pikPak = false;
                if (!string.IsNullOrEmpty(host))
                {
                    try { pikPak = NetworkOptions.IsPikPakHost(new Uri("https://" + host)); }
                    catch { /* host 不是合法 URI 时按非 PikPak 处理，走开关判断。 */ }
                }
                handler.WindowsProxyUsePolicy = (pikPak || NetworkOptions.UseSystemProxy)
                    ? WindowsProxyUsePolicy.UseWinInetProxy
                    : WindowsProxyUsePolicy.DoNotUseProxy;
            }
            catch
            {
                // 代理策略设置失败时保持默认，不影响下载
            }
            // 不解压：量的是原始载荷，与 h1 通道行为一致。
            handler.AutomaticDecompression = DecompressionMethods.None;
            handler.SendTimeout = TimeSpan.FromSeconds(30);
            handler.ReceiveHeadersTimeout = TimeSpan.FromSeconds(30);
            // 注意这是"两次数据到达之间"的超时，不是"读完一片"的超时：
            handler.ReceiveDataTimeout = TimeSpan.FromSeconds(60);

            var client = new HttpClient(handler);
            // 请求级超时交给 handler 的四个超时；HttpClient 自己的超时会把
            // 长时间传输的请求整体掐掉。
            client.Timeout = Timeout.InfiniteTimeSpan;

            return new Conn { Client = client, Host = host, TaskId = taskId ?? "" };
        }

        /// <summary>取一条连接并占用一个流槽。</summary>
        private async Task<Conn> AcquireAsync(string host, string taskId, CancellationToken cancel)
        {
            List<Conn> pool = PoolOf(host, taskId);

            while (true)
            {
                MaybeProbeUp(taskId);
                MaybeReviveAll();
                AimdTick(taskId);
                MaybeReportPool(host, pool, taskId);
                int limit = StreamsPerConnectionNow(taskId);
                // 枚举副本：ReviveAll 会在 _gate 内替换池元素，直接枚举原 List
                // 会抛「集合已修改」。
                List<Conn> scan;
                lock (_gate) scan = new List<Conn>(pool);

                // 填满优先：从第一条开始，谁还有槽就塞谁，塞满再往后。
                Conn pick = null;
                int bestInFlight = int.MaxValue;
                foreach (var c in scan)
                {
                    if (c.Retired) continue;
                    // 超过当前自适应上限的连接不再分派（刹车就是在这里生效的）。
                    if (Volatile.Read(ref c.InFlight) >= limit) continue;
                    // 有空槽就立刻用，不跨连接均衡。
                    if (c.Slots.Wait(0))
                    {
                        Interlocked.Increment(ref c.InFlight);
                        return c;
                    }
                    int n = Volatile.Read(ref c.InFlight);
                    if (n < bestInFlight)
                    {
                        bestInFlight = n;
                        pick = c;
                    }
                }

                // 🚨🚨 2026-11-21：槽全满时**先扩连接，再谈排队**。
                if (pick != null)
                {
                    int desired = DesiredConnections(taskId);
                    bool grown = false;
                    lock (_gate)
                    {
                        while (pool.Count < desired && pool.Count < MaxConnections)
                        {
                            pool.Add(Create(host, taskId));
                            grown = true;
                        }
                    }
                    if (grown)
                    {
                        MaybeReportPool(host, pool, taskId, true);
                        continue;   // 重新扫描：新连接还有空槽，直接领
                    }
                }

                if (pick == null)
                {
                    // 全都被标记退役：重建一条顶上，别让下载卡死。
                    lock (_gate) pick = ReviveOne(pool, host, taskId);
                    if (pick == null)
                    {
                        if (Grow(pool, host, taskId)) continue;

                        TaskState st = StateOf(taskId);
                        if (Volatile.Read(ref st.LimitPerConn) < MaxStreamsPerConnection)
                        {
                            Volatile.Write(ref st.LimitPerConn, MaxStreamsPerConnection);
                            WriteLog("[h2] 池已满，在途上限兜底顶回 " + MaxStreamsPerConnection + " 流/连接");
                            continue;
                        }

                        // 抛异常会让整个任务以「写盘失败」收场，用户看到的是下载失败；
                        Conn fallback = null;
                        int fewest = int.MaxValue;
                        foreach (var c in scan)
                        {
                            if (c.Retired) continue;
                            int n = Volatile.Read(ref c.InFlight);
                            if (n < fewest) { fewest = n; fallback = c; }
                        }
                        if (fallback != null)
                        {
                            await fallback.Slots.WaitAsync(cancel).ConfigureAwait(false);
                            Interlocked.Increment(ref fallback.InFlight);
                            return fallback;
                        }
                        throw new IOException("h2 连接池已满且全部占用");
                    }
                    continue;
                }

                await pick.Slots.WaitAsync(cancel).ConfigureAwait(false);
                Interlocked.Increment(ref pick.InFlight);
                return pick;
            }
        }

        private static Conn ReviveOne(List<Conn> pool, string host, string taskId)
        {
            for (int i = 0; i < pool.Count; i++)
            {
                Conn old = pool[i];
                if (!old.Retired) continue;
                if (Volatile.Read(ref old.InFlight) > 0) continue;
                Conn fresh = Create(host, taskId);
                pool[i] = fresh;
                old.Dispose();
                return fresh;
            }
            return null;
        }

        /// <summary>池子不够用（并发大于现有连接能承载的流数）时扩容一条，返回是否成功。</summary>
        private bool Grow(List<Conn> pool, string host, string taskId)
        {
            lock (_gate)
            {
                if (pool.Count >= MaxConnections) return false;
                pool.Add(Create(host, taskId));
                MaybeReportPool(host, pool, taskId, true);
                return true;
            }
        }

        private static void Release(Conn conn)
        {
            if (conn == null) return;
            Interlocked.Decrement(ref conn.InFlight);
            try { conn.Slots.Release(); } catch (ObjectDisposedException) { /* Slots 按设计从不 Dispose（见上面 Conn.Dispose 的说明），这里只是防将来加了 Dispose 后 Release 抛；正常路径不会进。 */ }
        }

        /// <summary>请求成功：清掉失败计数，让这条连接继续服役。</summary>
        private static void MarkGood(Conn conn)
        {
            if (conn == null || conn.Retired) return;
            Interlocked.Exchange(ref conn.Failures, 0);
        }

        /// <summary>请求失败：累计到阈值就把这条连接退役。</summary>
        private static void MarkBad(Conn conn)
        {
            if (conn == null || conn.Retired) return;
            // 只做「软退役」：标记之后不再分派新分片，在途的继续跑完。
            // 真正 Dispose 交给 ReviveOne —— 那里确认在途为 0 才动手。
            if (Interlocked.Increment(ref conn.Failures) >= FailuresBeforeRetire)
            {
                conn.Retired = true;
                StepDown(conn.TaskId);
            }
        }

        /// <inheritdoc />
        public async Task<ChunkResponse> OpenAsync(ChunkRequest request, CancellationToken cancel)
        {
            if (request == null) throw new ArgumentNullException("request");

            // 多直链按链分池；2026-12-28：池 key 再加任务标识，任务间连接池隔离。
            string taskId = request.TaskId ?? "";
            string poolKey = string.IsNullOrEmpty(request.PoolKey) ? request.Host : request.PoolKey;
            Conn conn = await AcquireAsync(poolKey, taskId, cancel).ConfigureAwait(false);
            HttpResponseMessage resp = null;
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Get, request.Url);
                // 只有显式要 2.0，WinHTTP 才会去谈 ALPN；服务端不支持时它会自动退 1.1。
                req.Version = new Version(2, 0);

                if (request.End >= request.Start)
                    req.Headers.TryAddWithoutValidation("Range", "bytes=" + request.Start + "-" + request.End);
                else if (request.Start > 0)
                    req.Headers.TryAddWithoutValidation("Range", "bytes=" + request.Start + "-");

                if (!string.IsNullOrEmpty(request.UserAgent))
                    req.Headers.TryAddWithoutValidation("User-Agent", request.UserAgent);
                if (!string.IsNullOrEmpty(request.Referer))
                    req.Headers.TryAddWithoutValidation("Referer", request.Referer);
                if (!string.IsNullOrEmpty(request.Origin))
                    req.Headers.TryAddWithoutValidation("Origin", request.Origin);
                if (!string.IsNullOrEmpty(request.Cookie))
                    req.Headers.TryAddWithoutValidation("Cookie", request.Cookie);
                if (!string.IsNullOrEmpty(request.IfRange))
                    req.Headers.TryAddWithoutValidation("If-Range", request.IfRange);

                // h1 通道由 HttpWebRequest 补这个头，h2 这边要自己写。
                req.Headers.TryAddWithoutValidation("Accept", "*/*");

                if (request.ExtraHeaders != null)
                {
                    foreach (var kv in request.ExtraHeaders)
                    {
                        if (string.IsNullOrEmpty(kv.Key)) continue;
                        if (string.Equals(kv.Key, "Cookie", StringComparison.OrdinalIgnoreCase)) continue;
                        if (string.Equals(kv.Key, "Host", StringComparison.OrdinalIgnoreCase)) continue;
                        if (string.Equals(kv.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                        if (string.Equals(kv.Key, "Range", StringComparison.OrdinalIgnoreCase)) continue;
                        if (string.Equals(kv.Key, "If-Range", StringComparison.OrdinalIgnoreCase)) continue;
                        if (string.Equals(kv.Key, "Accept", StringComparison.OrdinalIgnoreCase)) continue;
                        if (string.Equals(kv.Key, "User-Agent", StringComparison.OrdinalIgnoreCase)) continue;
                        if (string.Equals(kv.Key, "Referer", StringComparison.OrdinalIgnoreCase)) continue;
                        if (string.Equals(kv.Key, "Origin", StringComparison.OrdinalIgnoreCase)) continue;
                        req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                    }
                }

                resp = await conn.Client
                    .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancel)
                    .ConfigureAwait(false);

                Stream body = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);

                // 头必须在把 resp 交给 H2BodyStream 之前读出来。
                string etag = HeaderOrNull(resp, "ETag");
                string lastModified = HeaderOrNull(resp, "Last-Modified");
                string range = HeaderOrNull(resp, "Content-Range");

                var result = new ChunkResponse();
                result.StatusCode = (int)resp.StatusCode;
                result.Stream = new H2BodyStream(resp, body, conn);
                // 交出去了，下面的 catch 不要再动 resp
                resp = null;

                result.ETag = etag;
                result.LastModified = lastModified;

                if (!string.IsNullOrEmpty(range))
                {
                    // bytes 0-1023/186678707
                    int slash = range.IndexOf('/');
                    int dash = range.IndexOf('-');
                    if (dash > 0)
                    {
                        string startTxt = range.Substring(0, dash).Trim();
                        int sp = startTxt.IndexOf(' ');
                        if (sp >= 0) startTxt = startTxt.Substring(sp + 1).Trim();
                        long v;
                        if (long.TryParse(startTxt, out v)) result.ContentRangeStart = v;
                    }
                    if (slash > 0 && slash + 1 < range.Length)
                    {
                        long v;
                        if (long.TryParse(range.Substring(slash + 1).Trim(), out v))
                            result.ContentRangeTotal = v;
                    }
                }

                MarkGood(conn);
                NoteSuccess(taskId);
                ConnectionCounter.OnOpened();
                result.Counted = true;
                return result;
            }
            catch
            {
                // 交给 H2BodyStream 之前失败，属于「这条连接自己出了问题」，
                // 累计到阈值就退役，下次换一条新的。
                MarkBad(conn);
                if (resp != null) { try { resp.Dispose(); } catch { /* 响应还没交给调用方就失败：先释放再原样抛出，释放失败不能盖住真正的错误。 */ } }
                Release(conn);
                throw;
            }
        }

        private static string HeaderOrNull(HttpResponseMessage resp, string name)
        {
            IEnumerable<string> values;
            if (resp.Headers.TryGetValues(name, out values))
            {
                foreach (var v in values) return v;
            }
            return null;
        }

        /// <summary>给 上报读取字节数（AIMD 采样 + 连接级看门狗）。</summary>
        internal static void NoteRead(object conn, int bytes)
        {
            var c = conn as Conn;
            if (c != null)
            {
                AddSample(c.TaskId, bytes);
                Interlocked.Add(ref c.BytesIn, bytes);
            }
        }

        /// <summary>给 归还流槽用（响应体释放时调用）。</summary>
        internal static void ReleaseSlot(object conn)
        {
            var c = conn as Conn;
            if (c != null) Release(c);
        }
    }

    /// <summary>把 h2 响应体包一层，保证 Dispose 时连响应和流槽一起放掉。</summary>
    internal sealed class H2BodyStream : Stream
    {
        private readonly HttpResponseMessage _resp;
        private readonly Stream _inner;
        private readonly object _conn;
        private int _disposed;

        public H2BodyStream(HttpResponseMessage resp, Stream inner, object conn)
        {
            _resp = resp;
            _inner = inner;
            _conn = conn;
        }

        public HttpResponseMessage Response
        {
            get { return _resp; }
        }

        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position
        {
            get { throw new NotSupportedException(); }
            set { throw new NotSupportedException(); }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = _inner.Read(buffer, offset, count);
            if (n > 0) H2ChunkTransport.NoteRead(_conn, n);
            return n;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            int n = await _inner.ReadAsync(buffer, offset, count, ct).ConfigureAwait(false);
            if (n > 0) H2ChunkTransport.NoteRead(_conn, n);
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try { _inner.Dispose(); } catch { /* H2BodyStream 释放：底层流释放失败无法再报告（已在 Dispose 路径），槽位归还必须继续执行。 */ }
                try { _resp.Dispose(); } catch { /* 同上：响应对象释放失败无补救。 */ }
                // 归还流槽：漏掉一次，这条连接就永久少一个槽。
                H2ChunkTransport.ReleaseSlot(_conn);
            }
            base.Dispose(disposing);
        }
    }
}
