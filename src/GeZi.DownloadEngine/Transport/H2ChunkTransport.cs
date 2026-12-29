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

        /// <summary>每个 host 最多开几条 h2 连接（默认 64，可配到 128；实际由任务自适应控制器决定）。</summary>
        public static int MaxConnections
        {
            get { return _maxConnections; }
            set { _maxConnections = value < 2 ? 2 : (value > 128 ? 128 : value); }
        }

        private static int _maxConnections = 64;

        /// <summary>2026-12-28：每任务独立状态（目标流数/连接自适应/AIMD/每连接上限/退役抑制/日志节流）。</summary>
        private sealed class TaskState
        {
            /// <summary>2026-12-28：同一任务的多个 AcquireAsync/SetTargetStreams 并发读写，统一用此锁保护。</summary>
            public readonly object Sync = new object();
            public int TargetStreams = 1;
            public int PoolCount = 1;
            public int MaxConnectionsForTask;
            public int DesiredConnections = 1;
            public bool TrialActive;
            public bool TrialForBandwidth;
            public bool StreamTrialActive;
            public int TrialFromConnections;
            public long TrialBytes;
            public double TrialStartBps;
            public long TrialStartTicks;
            public int TrialSamples;
            public long GrowthCooldownUntilTicks;
            public int GrowthFailureStreak;
            public double BaselineBps;
            public double BaselineVariance;
            public long BaselineSamples;
            public double PeakBps;
            public long LastTuneTicks;
            public long WireBytes;
            public bool AimdOn;
            public long AimdTargetBps;
            public int LimitPerConn = 1;
            public bool PerConnInitialized;
            public int PerConnCeiling;
            public int TcpScaleCeiling;
            public int TcpScaleFailures;
            public long TcpScaleCooldownUntilTicks;
            public long AimdBytes;
            public long AimdLastTicks;
            public long LastStepDownTicks;
            public int SuccessSinceRetire;
            public int SuppressRetire;
            public bool ThrottleActive;
            public int PreThrottleStreams;
            public int PreThrottleDesiredConnections;
            public int PreThrottleLimitPerConn;
            public long LastPoolReportTicks;
            public long LastAcquireTickTicks;
        }

        private static readonly ConcurrentDictionary<string, TaskState> _taskStates =
            new ConcurrentDictionary<string, TaskState>(StringComparer.Ordinal);

        private static TaskState StateOf(string taskId)
        {
            return _taskStates.GetOrAdd(taskId ?? "", _ => new TaskState());
        }

        /// <summary>2026-12-28：连接试探是否进行中（供下载服务避免与流试探同时加码）。</summary>
        public static bool IsConnectionTrialActive(string taskId)
        {
            TaskState st = StateOf(taskId);
            lock (st.Sync) return st.TrialActive;
        }

        /// <summary>2026-12-28：下载服务流试探进行中时，连接试探让路，避免两套试探同时加码导致误判。</summary>
        public static void SetStreamTrialActive(bool on, string taskId = "")
        {
            TaskState st = StateOf(taskId);
            lock (st.Sync) st.StreamTrialActive = on;
        }

        /// <summary>原子地开始流试探：若连接试探正在进行则返回 false，避免两套试探重叠。</summary>
        public static bool TryBeginStreamTrial(string taskId)
        {
            TaskState st = StateOf(taskId);
            lock (st.Sync)
            {
                if (st.TrialActive) return false;
                st.StreamTrialActive = true;
                return true;
            }
        }

        /// <summary>兼容旧调用：全局是否有限速中的任务。</summary>
        public static bool SuppressRetire
        {
            get
            {
                foreach (var kv in _taskStates)
                {
                    TaskState st = kv.Value;
                    lock (st.Sync)
                    {
                        if (st.SuppressRetire > 0) return true;
                    }
                }
                return false;
            }
        }

        private static bool IsSuppressRetire(string taskId)
        {
            TaskState st = StateOf(taskId);
            lock (st.Sync) return st.SuppressRetire > 0;
        }

        /// <summary>进入/退出限速模式时调用（按任务独立计数）。</summary>
        public static void AddSuppressRetire(bool on, string taskId = "")
        {
            TaskState st = StateOf(taskId);
            lock (st.Sync)
            {
                if (on) st.SuppressRetire++;
                else if (st.SuppressRetire > 0) st.SuppressRetire--;
            }
        }

        /// <summary>多直链并发分链时，任务总 TCP 目标按活跃 pool 数分摊，避免 N 条链 = N 倍 TCP。</summary>
        public static void SetPoolCount(int pools, string taskId = "")
        {
            if (pools < 1) pools = 1;
            if (pools > GeZi.DownloadEngine.Planning.ChunkSplitter.MaxRealConcurrency)
                pools = GeZi.DownloadEngine.Planning.ChunkSplitter.MaxRealConcurrency;
            TaskState st = StateOf(taskId);
            lock (st.Sync) st.PoolCount = pools;
            EnforceTarget(taskId);
        }

        /// <summary>进入限速：保存限速前流/TCP/每连接上限，流与 TCP 同步收缩，冻结所有加码。</summary>
        public static void BeginThrottle(int streamCap, string taskId = "")
        {
            TaskState st = StateOf(taskId);
            lock (st.Sync)
            {
                if (!st.ThrottleActive)
                {
                    st.ThrottleActive = true;
                    st.SuppressRetire++;
                    st.PreThrottleStreams = st.TargetStreams;
                    st.PreThrottleDesiredConnections = DesiredConnectionsLocked(st);
                    st.PreThrottleLimitPerConn = st.LimitPerConn;
                }
                if (st.TrialActive)
                {
                    st.DesiredConnections = st.TrialFromConnections;
                    st.TrialActive = false;
                    st.TrialForBandwidth = false;
                    st.TrialBytes = 0;
                    st.TrialSamples = 0;
                }
                int cap = AdaptiveTuning.Clamp(streamCap, 1,
                    GeZi.DownloadEngine.Planning.ChunkSplitter.MaxRealConcurrency);
                st.TargetStreams = cap;
                int maxConn = MaxConnectionsForTaskLocked(st);
                st.DesiredConnections = AdaptiveTuning.ScaledTcpTarget(
                    st.PreThrottleDesiredConnections, st.PreThrottleStreams, cap, maxConn);
            }
            EnforceTarget(taskId);
        }

        /// <summary>限速期间继续小步下调：流与 TCP 按比例同步降，不触发任何试探。</summary>
        public static void UpdateThrottleTarget(int streamCap, string taskId = "")
        {
            TaskState st = StateOf(taskId);
            lock (st.Sync)
            {
                if (!st.ThrottleActive) return;
                int cap = AdaptiveTuning.Clamp(streamCap, 1,
                    GeZi.DownloadEngine.Planning.ChunkSplitter.MaxRealConcurrency);
                st.TargetStreams = cap;
                int maxConn = MaxConnectionsForTaskLocked(st);
                st.DesiredConnections = AdaptiveTuning.ScaledTcpTarget(
                    st.PreThrottleDesiredConnections, st.PreThrottleStreams, cap, maxConn);
                st.TrialActive = false;
                st.TrialForBandwidth = false;
                st.TrialBytes = 0;
                st.TrialSamples = 0;
            }
            EnforceTarget(taskId);
        }

        /// <summary>退出限速：流、TCP、每连接上限一起恢复，清掉恢复阻塞冷却，允许重新试探升回。</summary>
        public static void EndThrottle(int restoreStreamCap, string taskId = "")
        {
            TaskState st = StateOf(taskId);
            lock (st.Sync)
            {
                if (!st.ThrottleActive) return;
                st.ThrottleActive = false;
                if (st.SuppressRetire > 0) st.SuppressRetire--;
                int cap = restoreStreamCap > 0 ? restoreStreamCap : st.PreThrottleStreams;
                cap = AdaptiveTuning.Clamp(cap, 1,
                    GeZi.DownloadEngine.Planning.ChunkSplitter.MaxRealConcurrency);
                st.TargetStreams = cap;
                int maxConn = MaxConnectionsForTaskLocked(st);
                int restoreTcp = st.PreThrottleDesiredConnections > 0
                    ? st.PreThrottleDesiredConnections : 1;
                st.DesiredConnections = AdaptiveTuning.Clamp(restoreTcp, 1, maxConn);
                int restoreLimit = st.PreThrottleLimitPerConn > 0 ? st.PreThrottleLimitPerConn : 1;
                if (st.PerConnCeiling > 0 && restoreLimit > st.PerConnCeiling)
                    restoreLimit = st.PerConnCeiling;
                st.LimitPerConn = AdaptiveTuning.Clamp(restoreLimit, 1, cap);
                st.TrialActive = false;
                st.TrialForBandwidth = false;
                st.TrialBytes = 0;
                st.TrialSamples = 0;
                st.LastTuneTicks = 0;
                st.LastStepDownTicks = 0;
                st.SuccessSinceRetire = 0;
            }
            EnforceTarget(taskId);
        }

        /// <summary>当前任务总 TCP 目标（诊断/自检用）。</summary>
        public static int GetDesiredConnections(string taskId = "")
        {
            return DesiredConnections(taskId);
        }

        /// <summary>当前任务实际可用连接数（不含退役/收缩中，诊断/自检用）。</summary>
        public static int GetActiveConnections(string taskId = "")
        {
            var inst = Instance;
            int n = 0;
            lock (inst._gate)
            {
                string prefix = (taskId ?? "") + "|";
                foreach (var kv in inst._pools)
                {
                    if (!kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    List<Conn> pool = kv.Value;
                    for (int i = 0; i < pool.Count; i++)
                    {
                        Conn c = pool[i];
                        if (!c.Retired && !c.Draining) n++;
                    }
                }
            }
            return n;
        }

        /// <summary>任务结束：释放该任务的全部连接与状态，避免按任务分池后跨任务累积。</summary>
        public static void ForgetTask(string taskId)
        {
            if (string.IsNullOrEmpty(taskId)) return;
            var inst = Instance;
            List<Conn> dead = new List<Conn>();
            lock (inst._gate)
            {
                string prefix = taskId + "|";
                List<string> keys = new List<string>();
                foreach (var kv in inst._pools)
                {
                    if (kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        keys.Add(kv.Key);
                }
                for (int i = 0; i < keys.Count; i++)
                {
                    List<Conn> pool;
                    if (inst._pools.TryGetValue(keys[i], out pool))
                    {
                        dead.AddRange(pool);
                        inst._pools.Remove(keys[i]);
                    }
                }
            }
            for (int i = 0; i < dead.Count; i++)
            {
                try { dead[i].Dispose(); } catch { /* 任务已结束，连接释放失败交给 GC；不能影响任务收尾。 */ }
            }
            TaskState _;
            _taskStates.TryRemove(taskId, out _);
        }

        /// <summary>固定连接数（0 = 用自适应公式）。</summary>
        public static int ForcedConnections = 0;

        /// <summary>旧自检兼容常量；运行时每连接流上限由 InitialPerConnLimit + 错误反馈学习决定，不再使用此固定值。</summary>
        public const int MaxStreamsPerConnection = 96;

        /// <summary>目标每连接流数：留出 25% 余量，避免一条 TCP 被流打满后队头阻塞。</summary>
        public const int SafeStreamsPerConnection = 64;

        /// <summary>每 TCP 限速时允许把流压到的最低值；连接数由它反推上限（至少 2 流/TCP，避免空连接）。</summary>
        public const int MinStreamsPerConnection = 2;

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

        /// <summary>当前这次分派实际允许的「每连接在途流数」= 本 pool 均摊配额，再与实测刹车上限取小；无锁读避免高并发取槽时锁竞争。</summary>
        private static int StreamsPerConnectionNow(string taskId)
        {
            TaskState st = StateOf(taskId);
            int pools = Volatile.Read(ref st.PoolCount);
            if (pools < 1) pools = 1;
            int streams = Volatile.Read(ref st.TargetStreams);
            if (streams < 1) streams = 1;
            int perPool = (streams + pools - 1) / pools;
            if (perPool < 1) perPool = 1;
            int desired = Volatile.Read(ref st.DesiredConnections);
            int maxConn = Volatile.Read(ref st.MaxConnectionsForTask);
            if (maxConn < 1) maxConn = MaxConnections;
            if (desired < pools) desired = pools;
            if (desired > maxConn) desired = maxConn;
            int conns = (desired + pools - 1) / pools;
            if (conns < 1) conns = 1;
            int perConn = (perPool + conns - 1) / conns;
            if (perConn < 1) perConn = 1;
            int brake = Volatile.Read(ref st.LimitPerConn);
            if (brake < 1) brake = 1;
            return perConn < brake ? perConn : brake;
        }

        /// <summary>连续失败几次就判定这条连接坏了、换一条新建的。</summary>
        private const int FailuresBeforeRetire = 3;

        /// <summary>诊断日志出口（由 FusionDownloader 注入）。</summary>
        public static Action<string> Log;

        /// <summary>每 20 秒打一次「在途分布」。</summary>
        private static void MaybeReportPool(string host, List<Conn> pool, string taskId, bool force = false)
        {
            TaskState st = StateOf(taskId);
            long now = DateTime.UtcNow.Ticks;
            lock (st.Sync)
            {
                long last = st.LastPoolReportTicks;
                if (!force && last != 0 && now - last < 20 * TimeSpan.TicksPerMillisecond * 1000) return;
                st.LastPoolReportTicks = now;
            }

            int retired = 0;
            int draining = 0;
            List<Conn> snapshot;
            try { lock (Instance._gate) snapshot = new List<Conn>(pool); }
            catch { return; }
            var parts = new List<string>(snapshot.Count);
            foreach (var c in snapshot)
            {
                if (c.Retired) { retired++; parts.Add("退"); continue; }
                if (c.Draining) { draining++; parts.Add("收"); continue; }
                parts.Add(Volatile.Read(ref c.InFlight).ToString());
            }
            int desired;
            int targetStreams;
            int limitPerConn;
            lock (st.Sync)
            {
                desired = DesiredConnectionsPerPoolLocked(st);
                targetStreams = TargetStreamsPerPoolLocked(st);
                limitPerConn = st.LimitPerConn;
            }
            WriteLog("[h2] " + (string.IsNullOrEmpty(taskId) ? "" : "[" + taskId + "] ") + host
                + " 连接数=" + pool.Count + " 目标连接=" + desired
                + " 目标流=" + targetStreams
                + " 在途分布 " + string.Join("/", parts)
                + " 上限=" + limitPerConn + " 退役=" + retired);
        }

        private static void WriteLog(string msg)
        {
            var h = Log;
            if (h == null) return;
            try { h(msg); } catch { /* 日志回调是外部注入的：写日志失败不能反过来打断连接池或请求。 */ }
        }

        /// <summary>压力信号统一处理：每连接流上限减半并记住学习到的安全上限，按实测退避；同一退避窗口内不重复减半。</summary>
        private static void ApplyPressureLocked(TaskState st, long now)
        {
            if (now < st.GrowthCooldownUntilTicks) return;
            st.SuccessSinceRetire = 0;
            st.LastStepDownTicks = now;
            int cur = st.LimitPerConn;
            int next = AdaptiveTuning.HalveDown(cur);
            if (next < cur) st.LimitPerConn = next;
            if (st.PerConnCeiling <= 0 || next < st.PerConnCeiling)
                st.PerConnCeiling = next;
            st.GrowthFailureStreak++;
            long baseTicks = Math.Max(TimeSpan.TicksPerSecond, st.TrialStartTicks > 0
                ? now - st.TrialStartTicks : TimeSpan.TicksPerSecond);
            st.GrowthCooldownUntilTicks = now
                + AdaptiveTuning.BackoffTicks(st.GrowthFailureStreak, baseTicks);
        }

        /// <summary>连接因故障退役时的钩子：每连接流上限减半，按实测退避，不写死固定值。</summary>
        private static void StepDown(string taskId)
        {
            TaskState st = StateOf(taskId);
            long now = DateTime.UtcNow.Ticks;
            if (now < Interlocked.Read(ref st.GrowthCooldownUntilTicks)) return;
            lock (st.Sync) ApplyPressureLocked(st, now);
        }

        /// <summary>429/5xx/408 等服务端压力信号：降每连接流上限并退避，不把压力当成本地慢连接。</summary>
        private static void NotePressure(string taskId)
        {
            TaskState st = StateOf(taskId);
            long now = DateTime.UtcNow.Ticks;
            if (now < Interlocked.Read(ref st.GrowthCooldownUntilTicks)) return;
            lock (st.Sync) ApplyPressureLocked(st, now);
        }

        private static long _lastReviveTicks;

        /// <summary>开关 AIMD（按任务独立；目标速度 &gt; 0 时才真正生效）。</summary>
        public static void EnableAimd(bool on, long targetBps = 0, string taskId = "")
        {
            TaskState st = StateOf(taskId);
            lock (st.Sync)
            {
                st.AimdOn = on;
                st.AimdTargetBps = targetBps > 0 ? targetBps : 0;
            }
        }

        /// <summary>设置本次任务的并发档位（分片流总数）。TCP 目标由实测容量/试探决定，不再用固定 64 流公式。</summary>
        public static void SetTargetStreams(int streams, string taskId = "")
        {
            streams = AdaptiveTuning.Clamp(streams, 1,
                GeZi.DownloadEngine.Planning.ChunkSplitter.MaxRealConcurrency);
            TaskState st = StateOf(taskId);
            lock (st.Sync)
            {
                bool decreased = streams < st.TargetStreams;
                if (st.TargetStreams != streams)
                {
                    st.TargetStreams = streams;
                    st.TrialActive = false;
                    st.TrialForBandwidth = false;
                    st.TrialBytes = 0;
                    st.TrialSamples = 0;
                }
                int maxConn = MaxConnectionsForTaskLocked(st);
                st.MaxConnectionsForTask = maxConn;
                if (!st.PerConnInitialized && streams > 1)
                {
                    st.LimitPerConn = AdaptiveTuning.InitialPerConnLimit(streams, maxConn);
                    st.PerConnInitialized = true;
                    int initialTcp = AdaptiveTuning.InitialTcpCount(maxConn, streams);
                    if (initialTcp > streams) initialTcp = streams;
                    if (st.DesiredConnections < initialTcp) st.DesiredConnections = initialTcp;
                }
                if (st.ThrottleActive)
                {
                    if (decreased)
                    {
                        st.DesiredConnections = AdaptiveTuning.ScaledTcpTarget(
                            st.PreThrottleDesiredConnections, st.PreThrottleStreams, streams, maxConn);
                    }
                }
                else
                {
                    if (decreased)
                    {
                        int capByPerConn = AdaptiveTuning.TcpTargetForStreams(
                            streams, Math.Max(1, st.LimitPerConn), maxConn);
                        if (st.DesiredConnections > capByPerConn)
                            st.DesiredConnections = capByPerConn;
                    }
                    else
                    {
                        int needTcp = AdaptiveTuning.TcpTargetForStreams(
                            streams, Math.Max(1, st.LimitPerConn), maxConn);
                        if (st.DesiredConnections < needTcp)
                            st.DesiredConnections = needTcp;
                    }
                    if (st.DesiredConnections <= 0) st.DesiredConnections = 1;
                    if (st.DesiredConnections > maxConn) st.DesiredConnections = maxConn;
                }
            }
            EnforceTarget(taskId);
        }

        private static int MaxConnectionsForTaskLocked(TaskState st)
        {
            int max = MaxConnections;
            if (max < 1) max = 1;
            return max;
        }

        private static int DesiredConnectionsLocked(TaskState st)
        {
            int maxConn = MaxConnectionsForTaskLocked(st);
            int minConn = st.PoolCount > 0 ? st.PoolCount : 1;
            int d = st.DesiredConnections;
            if (d < minConn) d = minConn;
            if (d > maxConn) d = maxConn;
            return d;
        }

        private static int DesiredConnections(string taskId)
        {
            TaskState st = StateOf(taskId);
            lock (st.Sync) return DesiredConnectionsLocked(st);
        }

        private static int MaxConnectionsForTask(string taskId)
        {
            TaskState st = StateOf(taskId);
            lock (st.Sync) return MaxConnectionsForTaskLocked(st);
        }

        private static int DesiredConnectionsPerPoolLocked(TaskState st)
        {
            int total = DesiredConnectionsLocked(st);
            int pools = st.PoolCount < 1 ? 1 : st.PoolCount;
            int per = (total + pools - 1) / pools;
            if (per < 1) per = 1;
            int maxPer = MaxConnectionsPerPoolLocked(st);
            if (per > maxPer) per = maxPer;
            return per;
        }

        private static int MaxConnectionsPerPoolLocked(TaskState st)
        {
            int total = MaxConnectionsForTaskLocked(st);
            int pools = st.PoolCount < 1 ? 1 : st.PoolCount;
            int per = (total + pools - 1) / pools;
            if (per < 1) per = 1;
            return per;
        }

        private static int TargetStreamsPerPoolLocked(TaskState st)
        {
            int total = st.TargetStreams < 1 ? 1 : st.TargetStreams;
            int pools = st.PoolCount < 1 ? 1 : st.PoolCount;
            int per = (total + pools - 1) / pools;
            if (per < 1) per = 1;
            return per;
        }

        private static int DesiredConnectionsPerPool(string taskId)
        {
            TaskState st = StateOf(taskId);
            lock (st.Sync) return DesiredConnectionsPerPoolLocked(st);
        }

        private static int MaxConnectionsPerPool(string taskId)
        {
            TaskState st = StateOf(taskId);
            lock (st.Sync) return MaxConnectionsPerPoolLocked(st);
        }

        private static int TargetStreamsPerPool(string taskId)
        {
            TaskState st = StateOf(taskId);
            lock (st.Sync) return TargetStreamsPerPoolLocked(st);
        }

        private static int ConnectionsForBase(int streams)
        {
            if (streams < 1) streams = 1;
            int need = (streams + SafeStreamsPerConnection - 1) / SafeStreamsPerConnection;
            if (need < 2) need = 2;
            if (need > MaxConnections) need = MaxConnections;
            return need;
        }

        /// <summary>每 TCP 限速时允许的连接上限：每连接至少留 2 流，再受 MaxConnections 夹取。</summary>
        public static int ConnectionsForMax(int streams)
        {
            if (streams < 1) streams = 1;
            int need = (streams + MinStreamsPerConnection - 1) / MinStreamsPerConnection;
            if (need < 2) need = 2;
            if (need > MaxConnections) need = MaxConnections;
            return need;
        }

        /// <summary>给定分片流总数，基础连接数（每连接目标 64 流；纯函数，自检钉住）。</summary>
        public static int ConnectionsFor(int streams)
        {
            if (ForcedConnections > 0)
            {
                int forced = ForcedConnections;
                if (streams < 1) streams = 1;
                if (streams < forced) forced = streams;
                if (forced < 2) forced = 2;
                if (forced > MaxConnections) forced = MaxConnections;
                return forced;
            }
            return ConnectionsForBase(streams);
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
            Interlocked.Add(ref st.WireBytes, bytes);
            if (Volatile.Read(ref st.AimdOn)) Interlocked.Add(ref st.AimdBytes, bytes);
        }

        private static void UpdateBaselineLocked(TaskState st, double bps)
        {
            if (bps <= 0) return;
            st.BaselineSamples++;
            double delta = bps - st.BaselineBps;
            st.BaselineBps += delta / st.BaselineSamples;
            if (st.BaselineSamples > 1)
            {
                double delta2 = bps - st.BaselineBps;
                st.BaselineVariance = ((st.BaselineVariance * (st.BaselineSamples - 1)) + delta * delta2)
                    / st.BaselineSamples;
                if (st.BaselineVariance < 0) st.BaselineVariance = 0;
            }
            else
            {
                st.BaselineVariance = 0;
            }
            if (bps > st.PeakBps) st.PeakBps = bps;
        }

        /// <summary>每秒采样一次：TCP 试探用实测基线/方差判断，限速期完全冻结，不写死 5%/6 秒/60 秒。</summary>
        private static void TuneConnections(string taskId)
        {
            TaskState st = StateOf(taskId);
            string log = null;
            bool enforce = false;
            lock (st.Sync)
            {
                if (st.ThrottleActive || st.SuppressRetire > 0)
                {
                    if (st.TrialActive)
                    {
                        st.DesiredConnections = st.TrialFromConnections;
                        st.TrialActive = false;
                        st.TrialForBandwidth = false;
                        st.TrialBytes = 0;
                        st.TrialSamples = 0;
                        enforce = true;
                    }
                    return;
                }

                long now = DateTime.UtcNow.Ticks;
                long last = st.LastTuneTicks;
                if (last == 0)
                {
                    st.LastTuneTicks = now;
                    return;
                }
                long elapsed = now - last;
                if (elapsed < TimeSpan.TicksPerSecond) return;
                long bytes = Interlocked.Exchange(ref st.WireBytes, 0);
                st.LastTuneTicks = now;
                double bps = bytes * (double)TimeSpan.TicksPerSecond / Math.Max(1, elapsed);
                int cur = DesiredConnectionsLocked(st);
                int maxConn = MaxConnectionsForTaskLocked(st);

                if (st.TrialActive)
                {
                    st.TrialBytes += bytes;
                    st.TrialSamples++;
                    if (st.TrialSamples < 3) return;
                    long trialElapsed = now - st.TrialStartTicks;
                    double trialBps = st.TrialBytes * (double)TimeSpan.TicksPerSecond / Math.Max(1, trialElapsed);
                    double std = Math.Sqrt(Math.Max(0, st.BaselineVariance));
                    bool bandwidthTrial = st.TrialForBandwidth;
                    bool improved = bandwidthTrial
                        ? trialBps > st.TrialStartBps + std
                        : AdaptiveTuning.Improved(trialBps, st.BaselineBps, std);
                    if (improved)
                    {
                        st.TrialActive = false;
                        st.TrialForBandwidth = false;
                        st.TrialBytes = 0;
                        st.TrialSamples = 0;
                        if (bandwidthTrial)
                        {
                            st.TcpScaleFailures = 0;
                            st.TcpScaleCooldownUntilTicks = now
                                + Math.Max(TimeSpan.TicksPerSecond, trialElapsed);
                        }
                        else if (st.PerConnCeiling <= 0)
                        {
                            st.GrowthFailureStreak = 0;
                            st.GrowthCooldownUntilTicks = 0;
                        }
                        else
                        {
                            st.GrowthCooldownUntilTicks = now + AdaptiveTuning.BackoffTicks(
                                Math.Max(1, st.GrowthFailureStreak), TimeSpan.TicksPerSecond);
                        }
                        UpdateBaselineLocked(st, trialBps);
                        log = "[h2] 连接自适应：TCP " + st.TrialFromConnections + "→" + cur
                            + (bandwidthTrial ? " 带宽有效" : " 有效") + "（吞吐 "
                            + (st.TrialStartBps / 1048576.0).ToString("0.0") + "→"
                            + (trialBps / 1048576.0).ToString("0.0") + " MB/s）";
                    }
                    else
                    {
                        int back = st.TrialFromConnections;
                        st.TrialActive = false;
                        st.TrialForBandwidth = false;
                        st.TrialBytes = 0;
                        st.TrialSamples = 0;
                        st.DesiredConnections = back;
                        long baseTicks = Math.Max(TimeSpan.TicksPerSecond, trialElapsed);
                        if (bandwidthTrial)
                        {
                            st.TcpScaleFailures++;
                            st.TcpScaleCooldownUntilTicks = now
                                + AdaptiveTuning.BackoffTicks(st.TcpScaleFailures, baseTicks);
                            if (st.TcpScaleFailures >= 2) st.TcpScaleCeiling = back;
                        }
                        else
                        {
                            st.GrowthFailureStreak++;
                            st.GrowthCooldownUntilTicks = now
                                + AdaptiveTuning.BackoffTicks(st.GrowthFailureStreak, baseTicks);
                        }
                        enforce = true;
                        log = "[h2] 连接自适应：TCP " + back + "→" + cur + " 无提升，回退到 " + back
                            + "（吞吐 " + (trialBps / 1048576.0).ToString("0.0") + " MB/s）";
                    }
                }
                else
                {
                    if (bps <= 0) return;
                    UpdateBaselineLocked(st, bps);
                    if (st.StreamTrialActive) return;
                    if (cur >= maxConn) return;

                    long target = st.AimdTargetBps;
                    if (target <= 0)
                    {
                        try { target = GlobalRateLimiter.Instance.Rate; } catch { target = 0; }
                    }
                    if (target > 0 && bps >= target) return;

                    int perConn = Math.Max(1, st.LimitPerConn);
                    long capacity = (long)cur * perConn;
                    bool capacityFull = st.TargetStreams > capacity;
                    if (capacityFull)
                    {
                        int need = AdaptiveTuning.TcpTargetForStreams(st.TargetStreams, perConn, maxConn);
                        int next = AdaptiveTuning.DoubleUp(cur, maxConn);
                        if (need > cur && need < next) next = need;
                        if (next <= cur) return;
                        st.DesiredConnections = next;
                        st.TrialActive = false;
                        st.TrialForBandwidth = false;
                        st.TrialBytes = 0;
                        st.TrialSamples = 0;
                        enforce = true;
                        log = "[h2] 连接自适应：容量需要 TCP " + cur + "→" + next + "（流 " + st.TargetStreams
                            + "，每连接上限 " + perConn + "）";
                    }
                    else
                    {
                        if (now < st.GrowthCooldownUntilTicks) return;
                        bool belowPeak = st.PeakBps > 0 && bps < st.PeakBps;
                        bool targetDemand = target > 0 && bps < target;
                        bool perConnSaturated = st.TargetStreams > cur
                            && st.LimitPerConn >= TargetStreamsPerPoolLocked(st);
                        double std = Math.Sqrt(Math.Max(0, st.BaselineVariance));
                        int maxTcp = maxConn;
                        if (st.TcpScaleCeiling > 0 && st.TcpScaleCeiling < maxTcp)
                            maxTcp = st.TcpScaleCeiling;
                        bool atPeak = st.BaselineSamples >= 2 && st.PeakBps > 0
                            && bps >= st.PeakBps - std;
                        bool bandwidthProbe = !belowPeak && !targetDemand && !perConnSaturated
                            && atPeak && st.TargetStreams > cur && cur < maxTcp
                            && now >= st.TcpScaleCooldownUntilTicks;
                        if (!belowPeak && !targetDemand && !perConnSaturated && !bandwidthProbe) return;

                        int next;
                        if (bandwidthProbe)
                        {
                            next = cur + Math.Max(1, cur / 2);
                            if (next > maxTcp) next = maxTcp;
                        }
                        else
                        {
                            next = AdaptiveTuning.DoubleUp(cur, maxConn);
                        }
                        if (next <= cur) return;
                        st.TrialActive = true;
                        st.TrialForBandwidth = bandwidthProbe;
                        st.TrialFromConnections = cur;
                        st.TrialBytes = 0;
                        st.TrialSamples = 0;
                        st.TrialStartBps = bps;
                        st.TrialStartTicks = now;
                        st.DesiredConnections = next;
                        log = bandwidthProbe
                            ? "[h2] 连接自适应：试探 TCP（每连接带宽）" + cur + "→" + next + "（流 " + st.TargetStreams
                                + "，当前 " + (bps / 1048576.0).ToString("0.0") + " MB/s）"
                            : "[h2] 连接自适应：试探 TCP " + cur + "→" + next + "（流 " + st.TargetStreams
                                + "，当前 " + (bps / 1048576.0).ToString("0.0") + " MB/s）";
                    }
                }
            }
            if (log != null) WriteLog(log);
            if (enforce) EnforceTarget(taskId);
        }

        /// <summary>每秒评估一次：按实测速度与目标差做乘性加/减，不写死 +4/*7/8/96。</summary>
        private static void AimdTick(string taskId)
        {
            TaskState st = StateOf(taskId);
            string log = null;
            lock (st.Sync)
            {
                if (st.ThrottleActive || st.SuppressRetire > 0) return;
                if (st.TrialActive) return;
                if (!st.AimdOn) return;
                long target = st.AimdTargetBps;
                if (target <= 0)
                {
                    try { target = GlobalRateLimiter.Instance.Rate; } catch { target = 0; }
                }
                if (target <= 0) return;

                long now = DateTime.UtcNow.Ticks;
                long last = st.AimdLastTicks;
                if (last != 0 && now - last < TimeSpan.TicksPerSecond) return;
                long bytes = Interlocked.Exchange(ref st.AimdBytes, 0);
                long elapsed = last == 0 ? 0 : now - last;
                st.AimdLastTicks = now;
                if (last == 0 || elapsed <= 0) return;

                double speed = bytes * (double)TimeSpan.TicksPerSecond / elapsed;
                if (speed < target)
                {
                    int cur = st.LimitPerConn;
                    int cap = st.TargetStreams;
                    if (st.PerConnCeiling > 0 && cap > st.PerConnCeiling) cap = st.PerConnCeiling;
                    int next = AdaptiveTuning.NextPerConnLimit(cur, cap);
                    if (next > cur)
                    {
                        st.LimitPerConn = next;
                        log = "[h2] AIMD 加并发 → " + next + " 流/连接（实测 "
                            + (long)(speed / 1024) + " KB/s，目标 " + (target / 1024) + " KB/s）";
                    }
                }
                else if (speed > target)
                {
                    int cur = st.LimitPerConn;
                    int next = AdaptiveTuning.HalveDown(cur);
                    if (next < cur)
                    {
                        st.LimitPerConn = next;
                        log = "[h2] AIMD 收一档 → " + next + " 流/连接（实测 "
                            + (long)(speed / 1024) + " KB/s，目标 " + (target / 1024) + " KB/s）";
                    }
                }
            }
            if (log != null) WriteLog(log);
        }

        /// <summary>探测式回升：压力后按退避逐步抬高学习到的每连接上限；未学习上限时不盲目升。</summary>
        private static void MaybeProbeUp(string taskId)
        {
            TaskState st = StateOf(taskId);
            string log = null;
            lock (st.Sync)
            {
                if (st.ThrottleActive || st.SuppressRetire > 0) return;
                if (st.TrialActive) return;
                long now = DateTime.UtcNow.Ticks;
                if (now < st.GrowthCooldownUntilTicks) return;
                int target = st.TargetStreams;
                int cur = st.LimitPerConn;
                int ceiling = st.PerConnCeiling;
                if (ceiling <= 0 || ceiling >= target) return;
                if (cur < ceiling) return;
                int nextCeiling = AdaptiveTuning.NextPerConnLimit(ceiling, target);
                if (nextCeiling > ceiling)
                {
                    st.PerConnCeiling = nextCeiling;
                    st.GrowthCooldownUntilTicks = now + AdaptiveTuning.BackoffTicks(
                        Math.Max(1, st.GrowthFailureStreak), TimeSpan.TicksPerSecond);
                    log = "[h2] 每连接上限试探升到 " + nextCeiling + " 流/连接";
                }
            }
            if (log != null) WriteLog(log);
        }

        /// <summary>成功打开一个请求后按成功样本倍增每连接流上限；限速期/压力退避期不升，且不超过学习到的安全上限。</summary>
        private static void NoteSuccess(string taskId)
        {
            TaskState st = StateOf(taskId);
            if (st.ThrottleActive || st.SuppressRetire > 0) return;
            if (st.TrialActive) return;
            // 未学习到安全上限时不盲目倍增每连接流数：初始上限已按目标流数与初始 TCP 数分摊，
            // 容量不足由 TuneConnections 扩 TCP 承担；否则 171→342→684 会在数秒内把单连接打爆。
            if (Volatile.Read(ref st.PerConnCeiling) <= 0) return;
            long now = DateTime.UtcNow.Ticks;
            if (now < Interlocked.Read(ref st.GrowthCooldownUntilTicks)) return;
            int success = Interlocked.Increment(ref st.SuccessSinceRetire);
            int threshold = Math.Max(1, Volatile.Read(ref st.LimitPerConn));
            if (success < threshold) return;
            lock (st.Sync)
            {
                if (st.ThrottleActive || st.SuppressRetire > 0) return;
                now = DateTime.UtcNow.Ticks;
                if (now < st.GrowthCooldownUntilTicks) return;
                if (st.SuccessSinceRetire < threshold) return;
                st.SuccessSinceRetire = 0;
                int cur = st.LimitPerConn;
                int cap = st.TargetStreams;
                if (st.PerConnCeiling > 0 && cap > st.PerConnCeiling) cap = st.PerConnCeiling;
                int next = AdaptiveTuning.NextPerConnLimit(cur, cap);
                if (next > cur) st.LimitPerConn = next;
            }
        }

        /// <summary>一条 h2 连接，带在途计数、槽位和健康状态。</summary>
        private sealed class Conn
        {
            public HttpClient Client;
            public string Host;
            public string TaskId;
            public readonly object Sync = new object();
            public readonly SemaphoreSlim Slots = new SemaphoreSlim(
                GeZi.DownloadEngine.Planning.ChunkSplitter.MaxRealConcurrency,
                GeZi.DownloadEngine.Planning.ChunkSplitter.MaxRealConcurrency);
            public int InFlight;
            public int Failures;
            public volatile bool Retired;
            public volatile bool Draining;

            /// <summary>本秒内这条连接收到的字节数（看门狗采样，每秒清零）。</summary>
            public long BytesIn;

            /// <summary>连续多少秒零吞吐。</summary>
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

        private static int CountUsable(List<Conn> pool)
        {
            int n = 0;
            for (int i = 0; i < pool.Count; i++)
            {
                Conn c = pool[i];
                if (!c.Retired && !c.Draining) n++;
            }
            return n;
        }

        /// <summary>目标下降时先清 0 在途连接；仍有在途的标记收缩中，停止分派新流，归零后释放。</summary>
        private static void TrimPool(List<Conn> pool, string taskId)
        {
            int desired = DesiredConnectionsPerPool(taskId);
            if (desired < 1) desired = 1;

            // 目标回升：先把收缩中的连接恢复使用，避免无谓新建。
            int usable = CountUsable(pool);
            if (usable < desired)
            {
                for (int i = 0; i < pool.Count && usable < desired; i++)
                {
                    Conn c = pool[i];
                    if (c.Retired || !c.Draining) continue;
                    c.Draining = false;
                    usable++;
                }
            }

            // 目标下降：优先把空闲连接标为收缩并立即释放；活跃连接只标记，等在途归零。
            if (usable > desired)
            {
                for (int i = pool.Count - 1; i >= 0 && usable > desired; i--)
                {
                    Conn c = pool[i];
                    if (c.Retired || c.Draining) continue;
                    c.Draining = true;
                    usable--;
                }
            }

            // 所有收缩中且 0 在途的连接立即释放（不保留固定 3 条空闲余量）。
            for (int i = pool.Count - 1; i >= 0; i--)
            {
                Conn c = pool[i];
                if (!c.Draining || Volatile.Read(ref c.InFlight) > 0) continue;
                pool.RemoveAt(i);
                try { c.Dispose(); } catch { /* 收缩释放失败不影响池的正确性。 */ }
            }
        }

        /// <summary>立即按当前目标收缩/恢复连接池（限速进入、流目标下降、退出恢复时调用）。</summary>
        private static void EnforceTarget(string taskId)
        {
            var inst = Instance;
            lock (inst._gate)
            {
                string prefix = (taskId ?? "") + "|";
                foreach (var kv in inst._pools)
                {
                    if (!kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    TrimPool(kv.Value, taskId);
                }
            }
        }

        /// <summary>把所有「已退役且无在途」的连接按目标重建；收缩中的连接不复活。</summary>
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
                    TrimPool(pool, taskId);
                    int desired = DesiredConnectionsPerPool(taskId);
                    int usable = CountUsable(pool);
                    for (int i = pool.Count - 1; i >= 0; i--)
                    {
                        Conn old = pool[i];
                        if (old.Draining)
                        {
                            if (Volatile.Read(ref old.InFlight) == 0)
                            {
                                pool.RemoveAt(i);
                                try { old.Dispose(); } catch { /* 收缩连接释放失败不影响池。 */ }
                            }
                            continue;
                        }
                        if (!old.Retired) continue;
                        if (Volatile.Read(ref old.InFlight) > 0) continue;
                        if (usable < desired)
                        {
                            pool[i] = Create(host, taskId);
                            usable++;
                            old.Dispose();
                        }
                        else
                        {
                            pool.RemoveAt(i);
                            try { old.Dispose(); } catch { /* 多余退役连接释放失败不影响池。 */ }
                        }
                    }
                }
            }
        }

        /// <summary>连接级看门狗：连续 3 个采样秒零吞吐才退役；限速期不退役，不写死 KB/s。</summary>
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
                        if (c.Retired || c.Draining) { c.LowSec = 0; continue; }

                        int inflight = Volatile.Read(ref c.InFlight);
                        if (inflight <= 0) { c.LowSec = 0; continue; }

                        if (IsSuppressRetire(c.TaskId))
                        {
                            c.LowSec = 0;
                            continue;
                        }

                        if (got <= 0)
                        {
                            c.LowSec++;
                            if (c.LowSec >= 3)
                            {
                                c.Retired = true;
                                c.LowSec = 0;
                                WriteLog("[h2] 连接连续 3 秒零吞吐（" + inflight + " 路在途），退役重建");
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
            TrimPool(pool, taskId);
        }

        private List<Conn> PoolOf(string host, string taskId)
        {
            string key = (taskId ?? "") + "|" + host;
            lock (_gate)
            {
                List<Conn> pool;
                if (!_pools.TryGetValue(key, out pool))
                {
                    int maxPer = MaxConnectionsPerPool(taskId);
                    pool = new List<Conn>(maxPer);
                    int initial = DesiredConnectionsPerPool(taskId);
                    if (initial < 1) initial = 1;
                    if (initial > maxPer) initial = maxPer;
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

        /// <summary>取一条连接并占用一个流槽；周期控制每 200ms 最多跑一次，满载等待指数退避，避免 2048 worker 疯狂轮询。</summary>
        private async Task<Conn> AcquireAsync(string host, string taskId, CancellationToken cancel)
        {
            List<Conn> pool = PoolOf(host, taskId);
            TaskState st = StateOf(taskId);
            int waitMs = 50;

            while (true)
            {
                long now = DateTime.UtcNow.Ticks;
                long lastTick = Interlocked.Read(ref st.LastAcquireTickTicks);
                if (now - lastTick >= TimeSpan.TicksPerMillisecond * 200
                    && Interlocked.CompareExchange(ref st.LastAcquireTickTicks, now, lastTick) == lastTick)
                {
                    TuneConnections(taskId);
                    MaybeProbeUp(taskId);
                    MaybeReviveAll();
                    AimdTick(taskId);
                    MaybeReportPool(host, pool, taskId);
                }
                int limit = StreamsPerConnectionNow(taskId);
                List<Conn> scan;
                lock (_gate) scan = new List<Conn>(pool);

                foreach (var c in scan)
                {
                    if (c.Retired || c.Draining) continue;
                    if (Volatile.Read(ref c.InFlight) >= limit) continue;
                    if (!c.Slots.Wait(0)) continue;
                    bool taken = false;
                    lock (c.Sync)
                    {
                        if (!c.Retired && !c.Draining && c.InFlight < limit)
                        {
                            c.InFlight++;
                            taken = true;
                        }
                    }
                    if (taken) return c;
                    try { c.Slots.Release(); } catch (ObjectDisposedException) { /* 槽位归还失败不影响下一次重试。 */ }
                }

                if (Grow(pool, host, taskId)) { waitMs = 50; continue; }

                Conn revived;
                lock (_gate) revived = ReviveOne(pool, host, taskId);
                if (revived != null) { waitMs = 50; continue; }

                // 所有目标连接都在 limit 上：等待流完成释放槽位，不扩 TCP、不绕过 limit。
                // 每连接流上限由 NoteSuccess/AIMD/ProbeUp 按实测逐步放开，不在满载时兜底顶满。
                await Task.Delay(waitMs, cancel).ConfigureAwait(false);
                if (waitMs < 500) waitMs = Math.Min(500, waitMs * 2);
            }
        }

        private static Conn ReviveOne(List<Conn> pool, string host, string taskId)
        {
            int desired = DesiredConnectionsPerPool(taskId);
            if (CountUsable(pool) >= desired) return null;
            for (int i = 0; i < pool.Count; i++)
            {
                Conn old = pool[i];
                if (old.Draining || !old.Retired) continue;
                if (Volatile.Read(ref old.InFlight) > 0) continue;
                Conn fresh = Create(host, taskId);
                pool[i] = fresh;
                old.Dispose();
                return fresh;
            }
            return null;
        }

        /// <summary>池子不够用且未达目标时扩容一条；严格受 DesiredConnections 约束，先恢复收缩中的连接。</summary>
        private bool Grow(List<Conn> pool, string host, string taskId)
        {
            lock (_gate)
            {
                int desired = DesiredConnectionsPerPool(taskId);
                int usable = CountUsable(pool);
                if (usable >= desired) return false;

                for (int i = 0; i < pool.Count && usable < desired; i++)
                {
                    Conn c = pool[i];
                    if (c.Retired || !c.Draining) continue;
                    c.Draining = false;
                    usable++;
                }
                if (usable >= desired) return true;

                int maxPer = MaxConnectionsPerPool(taskId);
                if (pool.Count >= maxPer)
                {
                    for (int i = pool.Count - 1; i >= 0; i--)
                    {
                        Conn c = pool[i];
                        if (!c.Draining && !c.Retired) continue;
                        if (Volatile.Read(ref c.InFlight) > 0) continue;
                        pool.RemoveAt(i);
                        try { c.Dispose(); } catch { /* 释放多余连接失败不影响池。 */ }
                    }
                    if (pool.Count >= maxPer) return false;
                }

                pool.Add(Create(host, taskId));
                return true;
            }
        }

        private static void Release(Conn conn)
        {
            if (conn == null) return;
            bool retire = false;
            lock (conn.Sync)
            {
                if (conn.InFlight > 0) conn.InFlight--;
                try { conn.Slots.Release(); } catch (ObjectDisposedException) { /* Slots 按设计从不 Dispose；这里只防将来加 Dispose 后 Release 抛。 */ }
                if (conn.InFlight == 0 && !conn.Retired
                    && Volatile.Read(ref conn.Failures) >= FailuresBeforeRetire)
                {
                    conn.Retired = true;
                    retire = true;
                }
            }
            if (retire) StepDown(conn.TaskId);
        }

        /// <summary>请求成功：清掉失败计数，让这条连接继续服役。</summary>
        private static void MarkGood(Conn conn)
        {
            if (conn == null || conn.Retired) return;
            Interlocked.Exchange(ref conn.Failures, 0);
        }

        /// <summary>请求失败：达到阈值或连接级错误立即软退役，不再等繁忙连接在途归零。</summary>
        private static void MarkBad(Conn conn, bool connectionLevel = false)
        {
            if (conn == null || conn.Retired) return;
            // 只做「软退役」：标记之后不再分派新分片，在途的继续跑完。
            // 真正 Dispose 交给 ReviveOne —— 那里确认在途为 0 才动手。
            int failures = Interlocked.Increment(ref conn.Failures);
            if (failures >= 2 || connectionLevel)
                NotePressure(conn.TaskId);
            if (connectionLevel || failures >= FailuresBeforeRetire)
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
                int statusCode = (int)resp.StatusCode;
                result.StatusCode = statusCode;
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

                if (statusCode == 429 || statusCode == 408 || statusCode >= 500)
                {
                    NotePressure(taskId);
                }
                else if (statusCode >= 200 && statusCode < 300)
                {
                    MarkGood(conn);
                    NoteSuccess(taskId);
                }
                ConnectionCounter.OnOpened();
                result.Counted = true;
                return result;
            }
            catch (Exception ex)
            {
                if (cancel.IsCancellationRequested)
                {
                    if (resp != null) { try { resp.Dispose(); } catch { /* 取消时释放未交付的响应失败不能盖住取消。 */ } }
                    Release(conn);
                    throw;
                }
                // 交给 H2BodyStream 之前失败，属于「这条连接自己出了问题」；
                // HttpRequestException 是连接级错误，立即软退役，避免繁忙连接继续接新流反复报错。
                MarkBad(conn, ex is HttpRequestException);
                if (resp != null) { try { resp.Dispose(); } catch { /* 响应还没交给调用方就失败：先释放再原样抛出，释放失败不能盖住真正的错误。 */ } }
                Release(conn);
                throw;
            }
        }

        internal static string HeaderOrNull(HttpResponseMessage resp, string name)
        {
            IEnumerable<string> values;
            if (resp.Headers.TryGetValues(name, out values))
            {
                foreach (var v in values) return v;
            }
            // Content-Range / Last-Modified 属于内容头，不在 resp.Headers 里；
            // 只查 resp.Headers 会让每个 206 分片都读不到区间起点，被误判为 StartMismatch。
            if (resp.Content != null && resp.Content.Headers.TryGetValues(name, out values))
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

        /// <summary>响应体读取失败时上报，让连接累计失败并触发压力/退役，避免坏连接继续接新流。</summary>
        internal static void NoteReadFailure(object conn)
        {
            var c = conn as Conn;
            if (c != null) MarkBad(c);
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
            try
            {
                int n = _inner.Read(buffer, offset, count);
                if (n > 0) H2ChunkTransport.NoteRead(_conn, n);
                return n;
            }
            catch (Exception ex)
            {
                if (!(ex is OperationCanceledException) && !(ex is ObjectDisposedException))
                    H2ChunkTransport.NoteReadFailure(_conn);
                throw;
            }
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            try
            {
                int n = await _inner.ReadAsync(buffer, offset, count, ct).ConfigureAwait(false);
                if (n > 0) H2ChunkTransport.NoteRead(_conn, n);
                return n;
            }
            catch (Exception ex)
            {
                if (!(ex is OperationCanceledException) && !(ex is ObjectDisposedException))
                    H2ChunkTransport.NoteReadFailure(_conn);
                throw;
            }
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
