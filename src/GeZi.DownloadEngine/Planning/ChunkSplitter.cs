// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;

namespace GeZi.DownloadEngine.Planning
{
    /// <summary>自研分片算法（从 Legacy/SegmentedDownloader.Split.cs 原样搬运， 逻辑一字未改，只是把「返回 (Start,End) 元组列表」抽成纯静态类， 让 Legacy 引擎与 bezzad…</summary>
    public static class ChunkSplitter
    {
        /// <summary>实际能开出的最大并发连接数。</summary>
        public const int MaxRealConcurrency = 2048;

        /// <summary>2026-12-28：按文件大小反推「有用并发」——小文件不空转，大文件保持用户并发。</summary>
        public static int UsefulConcurrency(long total, int requested)
        {
            int req = requested > 0 ? Math.Min(requested, MaxRealConcurrency) : 1;
            if (total <= 0) return req;
            long minSeg = total < 8L * 1024 * 1024 ? 512L * 1024
                : total < 64L * 1024 * 1024 ? 256L * 1024
                : 128L * 1024;
            long useful = total / minSeg;
            if (useful < 1) useful = 1;
            if (useful > MaxRealConcurrency) useful = MaxRealConcurrency;
            return (int)Math.Min(req, useful);
        }

        /// <summary>把文件切成若干区间，供多 worker 以「工作窃取」方式领取。</summary>
        /// <param name="total">文件总字节数。</param>
        /// <param name="threads">用户请求的并发数（会被 夹取）。</param>
        /// <returns>按起点升序、首尾相接、完整覆盖 [0, total-1] 的区间列表。</returns>
        /// <param name="zoomHead">是否按并发缩放头部片长。</param>
        /// <param name="seqMaxSegBytes">顺序写时的片长上限（字节），由落盘层的重排窗口除以并发得出；0 表示不限。</param>
        public static List<(long Start, long End)> Split(long total, int threads,
            bool zoomHead = false, long seqMaxSegBytes = 0)
        {
            if (total <= 0)
                return new List<(long, long)>();

            // 🚨🚨 2026-11-07 重构：从「先算片数、再反推片大小」改成「先定片大小、再算片数」。
            int eff = threads > 0 ? Math.Min(threads, MaxRealConcurrency) : 1;
            if (eff < 1) eff = 1;

            // 最小片长（三档）。**不能为了「片数够分」就把小文件的片切到 128KB** ——
            // ⚠️ 128KB 是硬底线，不能再往下：单片 64KB 在 13KB/s 的连接上只要 4.7 秒，
            long minSegBytes;
            if (total < 8L * 1024 * 1024) minSegBytes = 512L * 1024;                 // 512KB
            else if (total < 64L * 1024 * 1024) minSegBytes = 256L * 1024;           // 256KB
            else minSegBytes = 128L * 1024;                                          // 128KB

            // 最大片长：文件越大，单片可以越大（总时长久，单片大一点也不显著拖长尾）。
            // 但必须有上限 —— 否则 100GB 会出 25.6MB 的巨片，一条慢连接就能拖死收尾。
            long maxSegBytes;
            if (total < 32L * 1024 * 1024) maxSegBytes = 1L * 1024 * 1024;            // <32MB → 1MB
            else if (total < 256L * 1024 * 1024) maxSegBytes = 2L * 1024 * 1024;      // <256MB → 2MB
            else if (total < 2L * 1024 * 1024 * 1024) maxSegBytes = 8L * 1024 * 1024; // <2GB → 8MB
            else maxSegBytes = 16L * 1024 * 1024;                                      // ≥2GB → 16MB

            // 元数据护栏（不是调优参数）：只防病态输入把 .qmeta 撑爆。
            // 4096 那个老值是当年「先算片数」结构的调优结果，在「先定片长」结构里已无意义。
            const long MaxPartsGuard = 65536;

            long seg = total / ((long)eff * 8);
            if (seg < 1) seg = 1;
            if (seg < minSegBytes) seg = minSegBytes;
            if (seg > maxSegBytes) seg = maxSegBytes;

            // 🚨🚨 2026-11-22：顺序写的片长必须装得进重排窗口。
            if (zoomHead && seqMaxSegBytes > 0 && seg > seqMaxSegBytes)
            {
                seg = seqMaxSegBytes;
                if (seg < minSegBytes) seg = minSegBytes;
            }
            if (seg < 1) seg = 1;

            // 片数由「片长覆盖整个文件」自然得出 —— 这里**不做任何反向夹取**。
            long n = (total + seg - 1) / seg;
            if (n < 1) n = 1;
            if (n > MaxPartsGuard) n = MaxPartsGuard;
            if (n > int.MaxValue) n = int.MaxValue;

            // 重算一次对齐后的片大小（n 被护栏夹过时才会变化，正常情况逐字节等于 seg）
            long finalSeg = (total + n - 1) / n;
            if (finalSeg < 1) finalSeg = 1;

            var parts = new List<(long Start, long End)>((int)Math.Min(n, int.MaxValue));
            for (long i = 0; i < n; i++)
            {
                long s = i * finalSeg;
                if (s >= total) break;
                long e = Math.Min(s + finalSeg - 1, total - 1);
                parts.Add((s, e));
            }

            // 真实 CDN 单连接只有 ~40KB/s，而合并必须严格按片序 —— 于是目标文件的
            // ⚠️ **必须是纯函数**：RunSegmentedAsync 每次都会重算 parts 并与 .qmeta 比对
            const long HeadZoneMinTotal = 8L * 1024 * 1024;        // ≥8MB 就启用
            const long HeadZoneBytes = 64L * 1024 * 1024;          // 头部区域最大 64MB
            const long HeadSegBytes = 1L * 1024 * 1024;            // 头部分片 1MB
            const int HeadMaxParts = 256;                          // 头部最多 256 片

            if (total >= HeadZoneMinTotal)
            {
                long headZone = Math.Min(HeadZoneBytes, total / 4);

                // 🚨 2026-11-22：头部片长原来是写死的 1MB（HeadSegBytes），那是 16~64 并发
                // 二三十秒才下得完 —— 而顺序写的前缀必须等头片完成才能推进，于是界面
                long headSeg = HeadSegBytes;
                long headParts;
                if (zoomHead)
                {
                    // 头片数 = 并发数（封顶 512），片长由「头区 ÷ 片数」得出并夹在 32KB~1MB。
                    const long MinHeadSegBytes = 32L * 1024;
                    long zoomParts = eff;
                    if (zoomParts > 512) zoomParts = 512;
                    if (zoomParts < 2) zoomParts = 2;

                    headSeg = headZone / zoomParts;
                    if (headSeg < MinHeadSegBytes) headSeg = MinHeadSegBytes;
                    if (headSeg > HeadSegBytes) headSeg = HeadSegBytes;

                    headParts = headZone / headSeg;
                    if (headParts > zoomParts) headParts = zoomParts;
                    if (headParts < 2) headParts = 2;
                }
                else
                {
                    headParts = headZone / headSeg;
                    if (headParts > HeadMaxParts) headParts = HeadMaxParts;
                }

                // 至少 2 片才有并行意义；剩余部分还要够切（否则不如不分）
                long headEnd = headParts * headSeg - 1;
                long remainTotal = total - (headEnd + 1);
                if (headParts >= 2 && remainTotal >= minSegBytes)
                {
                    // 中后部**必须沿用上面已经验证过能覆盖到 total 的 finalSeg**，
                    // 绝不能按 nMid 重新算 midSeg = remainTotal / nMid ——
                    long midSeg = finalSeg;

                    var v = new List<(long Start, long End)>((int)(headParts + n));
                    long s = 0;
                    for (long i = 0; i < headParts; i++)
                    {
                        v.Add((s, s + headSeg - 1));
                        s += headSeg;
                    }
                    // 中后部：从 headEnd+1 起按 midSeg 连续切，最后一片吃到 total-1。
                    while (s < total)
                    {
                        long e = Math.Min(s + midSeg - 1, total - 1);
                        v.Add((s, e));
                        s = e + 1;
                    }
                    // 开发期不变量（T39）：头部变长切片是历史上最容易切漏尾部的分支，
                    // 这里每次 DEBUG 跑都验一遍。Release 下这一行不存在（[Conditional("DEBUG")]）。
                    ChunkPlanInvariants.EnsureValid("ChunkSplitter.Split(头部变长)", total, 0, v);
                    return v;
                }
            }

            ChunkPlanInvariants.EnsureValid("ChunkSplitter.Split", total, 0, parts);
            return parts;
        }
    }
}
