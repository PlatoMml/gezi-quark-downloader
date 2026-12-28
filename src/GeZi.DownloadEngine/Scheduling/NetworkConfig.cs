// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Net;
using System.Threading;

namespace GeZi.DownloadEngine
{
    /// <summary>.NET Framework 网络参数调优：默认值对下载器很不友好，必须显式调整。</summary>
    public static class NetworkConfig
    {
        /// <summary>线程池"最小工作线程数"的下限。</summary>
        private const int ThreadPoolMinFloor = 64;

        public static void Apply(int connBudget = 64)
        {
            try
            {
                // 全局连接预算。注意这不只是"够不够用"的问题：
                if (connBudget < 64) connBudget = 64;
                if (connBudget > 8192) connBudget = 8192;
                ServicePointManager.DefaultConnectionLimit = connBudget;
                // 🚨 2026-11-21：DNS 缓存 5 分钟（原来写 0 = 每次新建连接都重新解析）。
                ServicePointManager.DnsRefreshTimeout = 300000;
                // 省掉 Expect: 100-continue 的一次往返
                ServicePointManager.Expect100Continue = false;
                // 关闭 Nagle 算法，降低小请求（API 调用）延迟
                ServicePointManager.UseNagleAlgorithm = false;
                // 2026-12-28：空闲连接 30 秒回收，兼顾复用与内存；不再留 2 分钟。
                ServicePointManager.MaxServicePointIdleTime = 30000;

                // 关键：这里要按"单文件最大并发"来算，而不是按"全局连接预算"。
                int min = Math.Max(ThreadPoolMinFloor, Environment.ProcessorCount * 8);
                if (min > 32767) min = 32767;
                int ioMin;
                ThreadPool.GetMinThreads(out _, out ioMin);
                ThreadPool.SetMinThreads(min, Math.Max(ioMin, min));
            }
            catch { /* 这些是进程级吞吐调优（连接上限 / DNS 缓存 / 线程池下限），平台拒绝某项设置只影响性能，不影响下载正确性。 */ }
        }
    }
}
