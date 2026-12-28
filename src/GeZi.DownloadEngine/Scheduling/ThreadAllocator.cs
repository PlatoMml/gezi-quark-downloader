// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;

namespace GeZi.DownloadEngine
{
    /// <summary>把单任务并发设置分给一批下载任务。</summary>
    /// <remarks>
    /// 2026-12-28：多任务各自独立，不再共享 2048 预算、不再按文件大小比例摊薄。
    /// 每个任务都拿到自己的 perFileCap（最高 2048/任务）；调度器不再做共享租约。
    /// </remarks>
    public static class ThreadAllocator
    {
        /// <summary>单任务并发上限（与 PanConnBudget、ChunkSplitter.MaxRealConcurrency 同步）。</summary>
        public const int DefaultBudget = 2048;

        /// <summary>单个文件至少给几条连接（保留兼容；独立分配下不再需要挤占）。</summary>
        public const int MinPerFile = 4;

        /// <summary>每个任务都拿到自己的 perFileCap；不再按大小比例/任务数摊薄。</summary>
        public static int[] Allocate(IList<long> sizes, int perFileCap,
            int budget = DefaultBudget, int minPerFile = MinPerFile, int concurrency = 1)
        {
            int cap = Math.Max(1, perFileCap);
            if (cap > DefaultBudget) cap = DefaultBudget;
            int n = sizes == null ? 0 : sizes.Count;
            var result = new int[n];
            for (int i = 0; i < n; i++) result[i] = cap;
            return result;
        }
    }
}
