// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;

namespace GeZi.DownloadEngine.Framework
{
    /// <summary>
    /// 自适应并发/连接控制的纯计算部分。
    /// 这里只保留协议/物理边界和用户上限；所有“快慢、试探、退避、降幅”都由实测分布推导，
    /// 不按网盘或固定 KB/s 写死。
    /// </summary>
    public static class AdaptiveTuning
    {
        public static int Clamp(int value, int min, int max)
        {
            if (max < min) max = min;
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        /// <summary>起始流数：多路复用通道可直接用用户上限，由传输层按每连接容量逐步放开；单连接通道从最小单元起步。</summary>
        public static int InitialStreamTarget(bool multiplexed, int maxStreams)
        {
            if (maxStreams < 1) return 1;
            return multiplexed ? maxStreams : 1;
        }

        /// <summary>试探性加倍，不超过用户/协议上限。</summary>
        public static int DoubleUp(int current, int max)
        {
            if (max < 1) max = 1;
            if (current < 1) current = 1;
            if (current >= max) return max;
            long next = (long)current * 2;
            if (next > max) next = max;
            return (int)next;
        }

        /// <summary>限速/失败时按二分法收缩，至少保留 1 路。</summary>
        public static int HalveDown(int current)
        {
            if (current <= 1) return 1;
            int next = current / 2;
            return next < 1 ? 1 : next;
        }

        /// <summary>连续失败按指数退避；基准由实测试探窗口推导，不写死 60 秒/5 分钟。</summary>
        public static long BackoffTicks(int failures, long baseTicks)
        {
            if (baseTicks < 1) baseTicks = 1;
            int shift = failures < 0 ? 0 : (failures > 10 ? 10 : failures);
            long mult = 1L << shift;
            if (baseTicks > long.MaxValue / mult) return long.MaxValue;
            return baseTicks * mult;
        }

        /// <summary>试探是否显著优于基线：必须超过基线均值 + 基线标准差（没有方差时至少高于均值）。</summary>
        public static bool Improved(double trialMean, double baselineMean, double baselineStdDev)
        {
            if (trialMean <= 0) return false;
            if (baselineMean <= 0) return true;
            double noise = baselineStdDev > 0 ? baselineStdDev : 0;
            return trialMean > baselineMean + noise;
        }

        /// <summary>由流目标与实测每连接容量推导 TCP 目标，受用户/协议上限约束。</summary>
        public static int TcpTargetForStreams(int streams, int perConnLimit, int maxConnections)
        {
            if (streams < 1) streams = 1;
            if (perConnLimit < 1) perConnLimit = 1;
            if (maxConnections < 1) maxConnections = 1;
            long need = ((long)streams + perConnLimit - 1) / perConnLimit;
            if (need < 1) need = 1;
            if (need > maxConnections) need = maxConnections;
            return (int)need;
        }

        /// <summary>限速时按流目标下降比例同步收缩 TCP 目标，至少保留 1 条。</summary>
        public static int ScaledTcpTarget(int preTcp, int preStreams, int newStreams, int maxConnections)
        {
            if (maxConnections < 1) maxConnections = 1;
            if (preTcp < 1) preTcp = 1;
            if (preStreams < 1) preStreams = 1;
            if (newStreams < 1) newStreams = 1;
            long scaled = ((long)preTcp * newStreams + preStreams - 1) / preStreams;
            if (scaled < 1) scaled = 1;
            if (scaled > preTcp) scaled = preTcp;
            if (scaled > maxConnections) scaled = maxConnections;
            return (int)scaled;
        }

        /// <summary>初始 TCP 数：按 MaxConnections 的平方根推导基础值；有流目标时再按目标每连接流数补足，不写死固定 TCP 数。</summary>
        public static int InitialTcpCount(int maxConnections, int streams = 0)
        {
            if (maxConnections < 1) maxConnections = 1;
            int root = (int)Math.Sqrt(maxConnections);
            if (root < 1) root = 1;
            int initial = root * 2;
            if (streams > 0)
            {
                int targetPerConn = maxConnections;
                int need = (streams + targetPerConn - 1) / targetPerConn;
                if (need > initial) initial = need;
                if (initial > streams) initial = streams;
            }
            if (initial < 1) initial = 1;
            if (initial > maxConnections) initial = maxConnections;
            return initial;
        }

        /// <summary>初始每连接流上限：按目标流数与初始 TCP 数分摊，不写死 96/64 或固定 TCP 数。</summary>
        public static int InitialPerConnLimit(int streams, int maxConnections)
        {
            if (streams < 1) streams = 1;
            if (maxConnections < 1) maxConnections = 1;
            int initialTcp = InitialTcpCount(maxConnections, streams);
            if (initialTcp > streams) initialTcp = streams;
            return (streams + initialTcp - 1) / initialTcp;
        }

        /// <summary>每连接流上限按成功样本增长，不超过当前流目标。</summary>
        public static int NextPerConnLimit(int current, int maxStreams)
        {
            if (maxStreams < 1) maxStreams = 1;
            if (current < 1) current = 1;
            if (current >= maxStreams) return maxStreams;
            long next = (long)current * 2;
            if (next > maxStreams) next = maxStreams;
            return (int)next;
        }

        /// <summary>H1 每连接 1 流：给定每 pool 目标流数与 pool 数，总 TCP 目标就是流总数。</summary>
        public static int H1TargetConnections(int streamsPerPool, int pools)
        {
            if (streamsPerPool < 1) streamsPerPool = 1;
            if (pools < 1) pools = 1;
            long total = (long)streamsPerPool * pools;
            if (total > int.MaxValue) total = int.MaxValue;
            return (int)total;
        }

        /// <summary>H1 初始 TCP：每个 pool 按自身目标流数用 InitialTcpCount 推导，再乘 pool 数；不写死固定 TCP。</summary>
        public static int H1InitialTcpCount(int streamsPerPool, int pools)
        {
            if (streamsPerPool < 1) streamsPerPool = 1;
            if (pools < 1) pools = 1;
            int perPool = InitialTcpCount(streamsPerPool, streamsPerPool);
            long total = (long)perPool * pools;
            int target = H1TargetConnections(streamsPerPool, pools);
            if (total > target) total = target;
            if (total < pools) total = pools;
            return (int)total;
        }

        /// <summary>H1 连接失败压力阈值：按当前 TCP 目标推导，目标越大允许的瞬时失败越多，不写死固定次数。</summary>
        public static int H1FailurePressureThreshold(int desiredConnections)
        {
            if (desiredConnections < 1) desiredConnections = 1;
            int n = (int)Math.Ceiling(Math.Sqrt(desiredConnections));
            return n < 2 ? 2 : n;
        }

        /// <summary>H1 空闲收缩/失败观察窗口：按已建立基线样本数推导，样本越多观察越久，不写死固定秒数。</summary>
        public static long H1ObservationWindowTicks(long baselineSamples)
        {
            if (baselineSamples < 2) baselineSamples = 2;
            int seconds = (int)Math.Ceiling(Math.Log(baselineSamples, 2));
            if (seconds < 2) seconds = 2;
            return TimeSpan.TicksPerSecond * seconds;
        }

        /// <summary>H1 空闲收缩判据：活跃流不足当前目标一半才收缩，留出滞回避免收缩/扩容来回握手。</summary>
        public static bool H1ShouldShrinkIdle(int activeStreams, int currentConnections)
        {
            if (currentConnections < 2) return false;
            if (activeStreams < 0) activeStreams = 0;
            return (long)activeStreams * 2 < currentConnections;
        }

        /// <summary>H1 空闲收缩目标：保留活跃流的 1.5 倍余量，且一次最多减半，避免从 512 直接掉到 1 再重建。</summary>
        public static int H1IdleShrinkTarget(int activeStreams, int currentConnections, int minConnections)
        {
            if (currentConnections < 1) currentConnections = 1;
            if (minConnections < 1) minConnections = 1;
            if (activeStreams < 0) activeStreams = 0;
            int keep = activeStreams + activeStreams / 2;
            int half = currentConnections / 2;
            int next = Math.Max(keep, half);
            if (next < minConnections) next = minConnections;
            if (next > currentConnections) next = currentConnections;
            return next;
        }

        /// <summary>H2 连接零吞吐退役采样数：按本任务已建立的基线样本数推导，不写死固定秒数。</summary>
        public static int ZeroThroughputRetireSamples(int baselineSamples)
        {
            if (baselineSamples < 2) baselineSamples = 2;
            int n = (int)Math.Ceiling(Math.Sqrt(baselineSamples));
            return n < 2 ? 2 : n;
        }

        /// <summary>连接失败退役阈值：按每连接流数推导，不写死固定 3 次；H1 每连接 1 流即 1 次。</summary>
        public static int RetireFailureThreshold(int streamsPerConnection)
        {
            if (streamsPerConnection < 1) streamsPerConnection = 1;
            int n = (int)Math.Ceiling(Math.Log(Math.Max(2, streamsPerConnection), 2));
            return n < 1 ? 1 : n;
        }

        /// <summary>整体限速判据：基线已建立、过半样本慢，且总吞吐低于基线噪声带；基线未建立时不误判。</summary>
        public static bool IsSystemicSlow(double totalBps, double baselineMean, double baselineStdDev,
            int sampled, int slowCount)
        {
            if (sampled < 2) return false;
            if (baselineMean <= 0) return false;
            if (slowCount * 2 < sampled) return false;
            if (totalBps <= 0) return true;
            double noise = baselineStdDev > 0 ? baselineStdDev : 0;
            return totalBps < baselineMean - noise;
        }
    }
}
