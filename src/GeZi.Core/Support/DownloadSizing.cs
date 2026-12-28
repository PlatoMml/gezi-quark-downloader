// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;

namespace GeZi.Core.Support
{
    /// <summary>下载调度的纯计算规则（放在 Core 是为了让 GeZi.SelfTest 能直接断言边界，且不反向依赖 Providers）。</summary>
    public static class DownloadSizing
    {
        /// <summary>速度自适应块的秒数支点（对齐对照来源的 TARGET_SECONDS）。</summary>
        public const double TargetSeconds = 5.0;

        /// <summary>自适应块的绝对上限（对齐对照来源的 MAX_ELASTIC_BLOCK）。</summary>
        public const long MaxSliceBytes = 4L * 1024 * 1024;

        /// <summary>缺口的默认等价上界（与现有固定并发上限一致，见 ThreadAllocator.DefaultBudget）。</summary>
        public const int DefaultInflightCap = 512;

        /// <summary>共写写合并：机械盘单批最多多少个包（现状值，逐字等价）。</summary>
        public const int HddBatchMaxCount = 512;

        /// <summary>共写写合并：机械盘单批最多多少字节（现状值，逐字等价）。</summary>
        public const long HddBatchMaxBytes = 64L * 1024 * 1024;

        /// <summary>🚨 2026-11-14：该来源给的哈希元数据是否可信（决定收尾跑不跑全量哈希）。</summary>
        public static bool TrustsExpectedHash(int panKind)
        {
            // 0 = Quark（见 GeZi.Core.Api.PanKind）；其余一律信任
            return panKind != 0;
        }

        /// <summary>顺序写的内存重排窗口（字节）：全局唯一公式，规划层与落盘层共用同一份。</summary>
        /// <remarks>
        /// 2026-11-22：这个值原来只长在 FusionDownloader.BuildOptions 里，分片规划完全
        /// 不知道窗口有多大 —— 512 路 + 13.8GB 时算出 3.21MB 片长，窗口只装得下 40 片，
        /// 其余 472 个 worker 全卡在背压里，实测 1.47 MB/s。抽出来是为了让
        /// 「片长 <= 窗口 / 并发」这条约束能在规划阶段就成立。
        /// </remarks>
        public static long SequentialWindowBytes(int parallel)
        {
            int eff = parallel > 0 ? parallel : 1;
            long win = (long)eff * 512L * 1024L;
            if (win < 32L * 1024 * 1024) win = 32L * 1024 * 1024;
            long cap = eff <= 512 ? 128L * 1024 * 1024
                : eff <= 1024 ? 256L * 1024 * 1024
                : 384L * 1024 * 1024;
            if (win > cap) win = cap;
            return win;
        }

        /// <summary>🚨 2026-11-14：共写落盘的内存写缓冲上限（字节）。</summary>
        /// <summary>这个任务在磁盘上要预留多少字节。</summary>
        /// <remarks>
        /// 2026-11-22：顺序写换成分片落盘后，同一时刻磁盘上同时存在
        /// 「已合并的目标文件」和「还没合并的临时分片」，峰值是文件大小的 2 倍
        /// （合并完一片就删一片，稳态回落到 1 倍）。共写是预分配，1 倍就够。
        /// 磁盘提示按这个数算，否则用户看到「空间够」却在合并时写失败。
        /// </remarks>
        public static long RequiredDiskBytes(long fileBytes, bool sequential)
        {
            if (fileBytes <= 0) return 0;
            if (!sequential) return fileBytes;
            // 极端大文件也不至于溢出：long 上限 9.22e18，两倍到不了。
            return fileBytes * 2;
        }

        /// <summary>2026-12-26：宿主注入的用户配置内存写缓存总预算（字节）；0 = 用默认 128 MB。</summary>
        public static long ConfiguredMemoryBudgetBytes;

        /// <summary>2026-12-28：当前真正在跑的任务数（含更新任务）；0 = 还没开始，按 PlannedTasks 估算。</summary>
        public static int ActiveTasks;

        /// <param name="isHdd">目标文件所在盘是否为机械盘。</param>
        public static long MemoryBufferBytes(bool isHdd)
        {
            // 2026-12-28：按「实际活跃任务数」切分，不再按用户计划任务数；去掉 SSD 32MB/HDD 64MB 硬上限，
            // 让 256/512 档真正生效。任务少/HDD 单任务时吃满预算；多任务合计仍不超过总预算。
            int tasks = ActiveTasks > 0 ? ActiveTasks : (PlannedTasks < 1 ? 1 : PlannedTasks);
            bool explicitBudget = ConfiguredMemoryBudgetBytes > 0;
            long total = explicitBudget ? ConfiguredMemoryBudgetBytes : TotalMemoryBudgetBytes;
            long perTask = total / tasks;
            // 2026-12-28：自动档单任务封顶 64MB，避免 512 线程单任务默认吃 128MB；显式 256/512 档仍生效。
            if (!explicitBudget && perTask > 64L * 1024 * 1024) perTask = 64L * 1024 * 1024;
            if (perTask < 16L * 1024 * 1024) perTask = 16L * 1024 * 1024;
            return perTask;
        }

        /// <summary>全场写入队列的总内存预算（字节）。</summary>
        public const long TotalMemoryBudgetBytes = 128L * 1024 * 1024;

        /// <summary>计划同时运行的任务数，用来切分写入队列预算。</summary>
        public static int PlannedTasks = 3;

        /// <summary>🚨 2026-11-07 修「单文件吃不满线程」：算连接预算的批次分母。</summary>
        public static int PlannedConcurrency(int jobCount, int maxConcurrent)
        {
            int planned = jobCount < maxConcurrent ? jobCount : maxConcurrent;
            if (planned < 1) planned = 1;
            if (jobCount == 1) planned = 1;
            return planned;
        }

        /// <summary>🚨 2026-11-07 初版：把配置里的「落盘方式」旧值归一到共写(1)。</summary>
        public static int NormalizeStorageMode(string raw)
        {
            // 所以 0 必须原样保留；未知值/老枚举名也不再强行归到共写，而是归到「自动」——
            if (string.IsNullOrWhiteSpace(raw)) return 2;
            string v = raw.Trim();

            if (v.Equals("Sequential", System.StringComparison.OrdinalIgnoreCase)
                || v.Equals("SequentialFile", System.StringComparison.OrdinalIgnoreCase)
                || v.Equals("Ordered", System.StringComparison.OrdinalIgnoreCase)) return 0;
            if (v.Equals("SharedFile", System.StringComparison.OrdinalIgnoreCase)
                || v.Equals("Shared", System.StringComparison.OrdinalIgnoreCase)) return 1;
            if (v.Equals("Auto", System.StringComparison.OrdinalIgnoreCase)) return 2;

            int n;
            if (int.TryParse(v, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out n))
            {
                if (n <= 0) return 0;
                if (n == 1) return 1;
                return 2;
            }
            return 2;
        }

        /// <summary>把设置值 + 目标盘介质解析成最终落盘方式：0 = 顺序写，1 = 共写。</summary>
        public static int ResolveStorageMode(int setting, bool isHdd)
        {
            if (setting == 0) return 0;
            if (setting == 1) return 1;
            return isHdd ? 0 : 1;
        }

        /// <summary>🚨 2026-11-07：混合网盘批次里，**某一桶**能用的连接预算。</summary>
        /// <remarks>
        /// <para>
        /// 「继续下载」一批里可能同时有夸克、UC、阿里、迅雷的记录，
        /// 必须按网盘分桶各算一次分配（见 <c>MainWindow.AllocateThreadsByPan</c>）。
        /// </para>
        /// <para>
        /// ⚠️ 关键在于 **不能每个桶都给满 512**：<c>ThreadAllocator.Allocate</c> 在
        /// <c>n == 1</c> 时会直接返回 <c>perFileCap</c>（源码注释「单文件：保持原行为」），
        /// 四个桶各 1 个文件就是 夸克 512 + UC 256 + 阿里 64 + 迅雷 16 = 848 路，
        /// 直接绕过 512 总预算。
        /// </para>
        /// <para>
        /// ⇒ 按桶内任务数占比分摊。单桶（= 单网盘批，整批都在一家）时占比为 1、
        /// 得满额，**与改造前逐字等价**。
        /// </para>
        /// <para>
        /// ⚠️ 这里**不做** <c>⌈n/concurrency⌉</c> 的批次放大 ——
        /// <c>Allocate</c> 内部已经按同一口径放大过 <c>effBudget</c>，外部再乘就是双重放大。
        /// </para>
        /// </remarks>
        /// <param name="totalBudget">总连接预算（= ThreadAllocator.DefaultBudget 512）。</param>
        /// <param name="bucketCount">这一桶里有多少个任务。</param>
        /// <param name="totalCount">整批任务总数（所有桶之和）。</param>
        /// <param name="minPerFile">每文件下限，保证小批不会被算成 0。</param>
        /// <returns>该桶可用的预算，恒 ≥ 。</returns>
        public static int PanBucketBudget(int totalBudget, int bucketCount, int totalCount, int minPerFile)
        {
            if (totalBudget <= 0) return minPerFile > 0 ? minPerFile : 1;
            if (totalCount <= 0 || bucketCount <= 0) return minPerFile > 0 ? minPerFile : 1;
            if (bucketCount > totalCount) bucketCount = totalCount;

            long b = (long)totalBudget * bucketCount / totalCount;
            int r = b > int.MaxValue ? int.MaxValue : (int)b;
            if (r < minPerFile) r = minPerFile;
            if (r > totalBudget) r = totalBudget;
            return r;
        }

        /// <summary>速度自适应末段补片粒度：块 ≈ 单连接 5 秒能下完的量，夹在 [minBytes, MaxSliceBytes]。</summary>
        /// <param name="avgPerConnBps">平均单连接速度（字节/秒）；≤0 表示还没测出来。</param>
        /// <param name="minBytes">下限（调用方传 TailRefillMinBytes，默认 256KB）。</param>
        /// <returns>算出的块大小；0 表示「速度测不出来，调用方保持原值」。</returns>
        public static long AdaptiveSliceBytes(double avgPerConnBps, long minBytes)
        {
            if (avgPerConnBps <= 0 || minBytes <= 0)
                return 0;

            double want = avgPerConnBps * TargetSeconds;
            if (want < minBytes) want = minBytes;
            if (want > MaxSliceBytes) want = MaxSliceBytes;
            return (long)want;
        }

        /// <summary>在飞分片配额推导（对照来源按其可用内存推导、封顶 512 的思路）。</summary>
        /// <param name="availableBytes">可用内存字节数；≤0 表示拿不到，退回默认等价。</param>
        /// <param name="bytesPerInflight">单个在飞分片的内存预算（读缓冲 + 重排窗口摊销）。</param>
        /// <returns>推导出的在飞上限；恒不小于 1，且不大于 DefaultInflightCap。</returns>
        public static int InflightCap(long availableBytes, long bytesPerInflight)
        {
            // 默认等价：拿不到内存信息或预算非法时，一律返回现有固定上限。
            // 这样未接线的调用方拿到的值与改造前完全相同。
            if (availableBytes <= 0 || bytesPerInflight <= 0)
                return DefaultInflightCap;

            long byBudget = availableBytes / bytesPerInflight;
            if (byBudget < 1) byBudget = 1;
            if (byBudget > DefaultInflightCap) byBudget = DefaultInflightCap;
            return (int)byBudget;
        }

        /// <summary>尾部收缩：剩余量不足 workers×块时，把块压到 remaining/workers（下限 minBytes，上限 base）。</summary>
        public static long TailShrink(long remaining, int workers, long baseSlice, long minBytes)
        {
            if (remaining <= 0 || baseSlice <= 0 || minBytes <= 0) return 0;
            int w = workers < 1 ? 1 : workers;
            long limit = 0;
            try { limit = (long)w * baseSlice; } catch { return 0; }
            long result;
            if (remaining <= limit)
            {
                result = remaining / w;
                if (result < minBytes) result = minBytes;
                if (result > baseSlice) result = baseSlice;
            }
            else
            {
                result = baseSlice;
            }
            return result;
        }
    }
}
