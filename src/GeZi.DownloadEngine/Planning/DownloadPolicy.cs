// GeZi —— 多网盘下载器 (WPF/net48)

using System;
using GeZi.Core.Api;
using GeZi.Core.Support;

namespace GeZi.DownloadEngine.Planning
{
    /// <summary>一次下载批次用到的**配置快照**（不可变）。</summary>
    public sealed class DownloadPolicy
    {
        public readonly int Revision;
        public readonly int ConcurrentTasks;
        public readonly int SpeedTier;
        public readonly int ThreadsQuark;
        public readonly int ThreadsUc;
        public readonly int ThreadsAliyun;
        public readonly int ThreadsXunlei;
        public readonly int ThreadsC139;
        public readonly int ThreadsPan115;
        public readonly int ThreadsTianyi;
        public readonly int ThreadsPikPak;
        public readonly int ProtocolQuark;
        public readonly int ProtocolUc;
        public readonly int ProtocolAliyun;
        public readonly int ProtocolXunlei;
        public readonly int ProtocolC139;
        public readonly int ProtocolPan115;
        public readonly int ProtocolTianyi;
        public readonly int ProtocolPikPak;
        public readonly int HddMaxConcurrency;
        public readonly int MaxTotalSpeedKb;
        public readonly int AltLinks;
        public readonly bool StrictVerify;
        public readonly bool AutoClean;
        public readonly string OutDir;
        public readonly string PartsRoot;
        private readonly string[] _partsDirsKnown;

        public DownloadPolicy(int revision, int concurrentTasks, int speedTier,
            int threadsQuark, int threadsUc, int threadsAliyun, int threadsXunlei,
            int hddMaxConcurrency, int maxTotalSpeedKb, int altLinks,
            bool strictVerify, bool autoClean, string outDir, string partsRoot,
            System.Collections.Generic.IEnumerable<string> partsDirsKnown,
            int threadsC139 = 0, int threadsPan115 = 0, int threadsTianyi = 0, int threadsPikPak = 0,
            int protocolQuark = 0, int protocolUc = 0, int protocolAliyun = 0, int protocolXunlei = 0,
            int protocolC139 = 0, int protocolPan115 = 0, int protocolTianyi = 0, int protocolPikPak = 0)
        {
            Revision = revision;
            ConcurrentTasks = concurrentTasks;
            SpeedTier = speedTier;
            ThreadsQuark = threadsQuark;
            ThreadsUc = threadsUc;
            ThreadsAliyun = threadsAliyun;
            ThreadsXunlei = threadsXunlei;
            ThreadsC139 = threadsC139;
            ThreadsPan115 = threadsPan115;
            ThreadsTianyi = threadsTianyi;
            ThreadsPikPak = threadsPikPak;
            ProtocolQuark = PanProtocolPolicy.Normalize(protocolQuark);
            ProtocolUc = PanProtocolPolicy.Normalize(protocolUc);
            ProtocolAliyun = PanProtocolPolicy.Normalize(protocolAliyun);
            ProtocolXunlei = PanProtocolPolicy.Normalize(protocolXunlei);
            ProtocolC139 = PanProtocolPolicy.Normalize(protocolC139);
            ProtocolPan115 = PanProtocolPolicy.Normalize(protocolPan115);
            ProtocolTianyi = PanProtocolPolicy.Normalize(protocolTianyi);
            ProtocolPikPak = PanProtocolPolicy.Normalize(protocolPikPak);
            HddMaxConcurrency = hddMaxConcurrency;
            MaxTotalSpeedKb = maxTotalSpeedKb;
            AltLinks = altLinks;
            StrictVerify = strictVerify;
            AutoClean = autoClean;
            OutDir = outDir;
            PartsRoot = partsRoot;

            if (partsDirsKnown == null)
            {
                _partsDirsKnown = new string[0];
            }
            else
            {
                var list = new System.Collections.Generic.List<string>();
                foreach (string s in partsDirsKnown)
                {
                    if (!string.IsNullOrEmpty(s)) list.Add(s);
                }
                _partsDirsKnown = list.ToArray();
            }
        }

        /// <summary>历史分片目录（防御性拷成数组，调用方拿不到可变集合）。</summary>
        public string[] PartsDirsKnown
        {
            get { return _partsDirsKnown; }
        }

        /// <summary>这一批允许的并发天花板：档位上限与服务端硬上限取小。</summary>
        public int MaxParallelFor()
        {
            int tierCap = SpeedTier_Ceiling();
            int hard = ChunkSplitter.MaxRealConcurrency;
            return tierCap < hard ? tierCap : hard;
        }

        private int SpeedTier_Ceiling()
        {
            return GeZi.Core.Support.SpeedTier.Ceiling(SpeedTier);
        }

        /// <summary>某网盘的 per-pan 覆盖值；0 = 无覆盖（回落默认基准）。</summary>
        public int ThreadsOverrideFor(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Uc: return ThreadsUc;
                case PanKind.Aliyun: return ThreadsAliyun;
                case PanKind.Xunlei: return ThreadsXunlei;
                case PanKind.C139: return ThreadsC139;
                case PanKind.Pan115: return ThreadsPan115;
                case PanKind.Tianyi: return ThreadsTianyi;
                case PanKind.PikPak: return ThreadsPikPak;
                default: return ThreadsQuark;
            }
        }

        /// <summary>某网盘的协议选择：0=自动，1=强制 H1，2=强制 H2。</summary>
        public int ProtocolFor(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Uc: return ProtocolUc;
                case PanKind.Aliyun: return ProtocolAliyun;
                case PanKind.Xunlei: return ProtocolXunlei;
                case PanKind.C139: return ProtocolC139;
                case PanKind.Pan115: return ProtocolPan115;
                case PanKind.Tianyi: return ProtocolTianyi;
                case PanKind.PikPak: return ProtocolPikPak;
                default: return ProtocolQuark;
            }
        }

        /// <summary>某网盘的**默认**并发（不看 per-pan 覆盖）：夸克 512 / UC 256 / 阿里 64 / 迅雷 8。</summary>
        public int DefaultThreadsFor(PanKind kind)
        {
            int want;
            switch (kind)
            {
                case PanKind.Uc: want = 256; break;
                case PanKind.Aliyun: want = 64; break;
                case PanKind.Xunlei: want = 8; break;   // 2026-12-23：16 路实测部分分片 503，默认降 8（仍可手动选 16）
                case PanKind.C139: want = 64; break;
                case PanKind.Pan115: want = 32; break;   // 2026-12-26：用户要求 115 默认 32 路
                case PanKind.Tianyi: want = 32; break;
                case PanKind.PikPak: want = 32; break;
                default: want = 512; break; // 夸克
            }
            int cap = MaxParallelFor();
            if (cap > 0 && want > cap) return cap;
            return want;
        }

        /// <summary>某网盘**实际**可用的并发：覆盖值优先，否则走默认，都叠加上限。</summary>
        public int ThreadsFor(PanKind kind)
        {
            int want = ThreadsOverrideFor(kind);
            if (want <= 0) return DefaultThreadsFor(kind);

            int cap = MaxParallelFor();
            if (cap > 0 && want > cap) return cap;
            return want;
        }

        /// <summary>全场总速上限（字节/秒）。</summary>
        public long TotalSpeedCapBytes
        {
            get { return MaxTotalSpeedKb > 0 ? (long)MaxTotalSpeedKb * 1024L : 0L; }
        }

        /// <summary>每网盘的「慢连接」绝对下限：不再按网盘写死，运行时由本任务实测中位数动态写入。</summary>
        public static long SlowFloorFor(PanKind kind)
        {
            return 0;
        }
    }
}
