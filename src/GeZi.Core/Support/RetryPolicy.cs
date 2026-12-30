// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace GeZi.Core.Support
{
    /// <summary>失败重试的判据（纯函数，集中一份，供引擎与自检共用）。</summary>
    public static class RetryPolicy
    {
        /// <summary>判断异常是否属于「传输层连接断开」。</summary>
        public static bool IsTransportIo(Exception ex)
        {
            if (ex == null) return false;

            // 先看异常链里有没有明确的网络类型 —— 这是最可靠的判据。
            for (Exception cur = ex; cur != null; cur = cur.InnerException)
            {
                if (cur is WebException) return true;
                if (cur is SocketException) return true;
                // 2026-12-04：HttpClient 在连接层失败（DNS 失败、连接被重置、TLS 握手失败）
                // 抛的是 HttpRequestException，消息里没有任何中文关键字 —— 迅雷/阿里
                if (cur is System.Net.Http.HttpRequestException) return true;
            }

            // 再看消息关键字。ConnectStream 的 IOException 只能靠这条路认出来。
            string msg = ex.Message ?? "";
            if (msg.Length == 0) return false;

            if (msg.IndexOf("传输连接", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (msg.IndexOf("连接已关闭", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (msg.IndexOf("远程主机强迫关闭", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (msg.IndexOf("已意外停止", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (msg.IndexOf("OpenSSL", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (msg.IndexOf("SSL", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (msg.IndexOf("underlying connection was closed", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (msg.IndexOf("forcibly closed", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (msg.IndexOf("unexpectedly", StringComparison.OrdinalIgnoreCase) >= 0) return true;

            // 🚨🚨 2026-11-15 修：.NET Framework 的中文版消息是「从传输流收到意外的 EOF」，
            // 结果就是这种网络断开被套上「写盘失败：」的前缀，还会因为落进兜底 catch
            if (msg.IndexOf("意外的 EOF", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (msg.IndexOf("传输流", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (msg.IndexOf("收到意外", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (msg.IndexOf("意外结束", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (msg.IndexOf("意外的结束", StringComparison.OrdinalIgnoreCase) >= 0) return true;

            // 🚨🚨 2026-11-21：h2 通道下还有两种网络错误会被误判成「写盘失败」。
            // 用户日志 19:58:05 原文如此，却顶着「写盘失败：」前缀。
            if (msg.IndexOf("read operation failed", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (msg.IndexOf("连接池已满", StringComparison.OrdinalIgnoreCase) >= 0) return true;

            return false;
        }

        /// <summary>判断这次失败值不值得自动重试。</summary>
        /// <summary>HTTP 状态码值不值得退避重试：429（限流）+ 5xx（服务端临时故障）+ 408（超时）。</summary>
        public static bool IsRetryableHttpStatus(int status)
        {
            return status == 408 || status == 429 || (status >= 500 && status < 600);
        }

        /// <summary>退避等待：0.8s、1.8s、4s…（封顶 10 秒）+ ±30% 抖动。</summary>
        public static async Task BackoffAsync(int attempt, CancellationToken cancel)
        {
            if (attempt < 1) attempt = 1;
            int ms = (int)Math.Min(800 * Math.Pow(2.2, attempt - 1), 10000);
            ms = (int)(ms * (0.7 + 0.6 * new Random(Guid.NewGuid().GetHashCode()).NextDouble()));
            await Task.Delay(ms, cancel).ConfigureAwait(false);
        }

        public static bool IsRetryableFailure(string message)
        {
            if (string.IsNullOrEmpty(message))
                return true;   // 没给原因，按可重试处理（保守）

            // 2026-11-21：安装包缺 DLL（程序集加载失败）。重试只会让用户多等几轮，
            if (message.IndexOf("缺少运行库文件", StringComparison.Ordinal) >= 0) return false;
            if (message.IndexOf("内容校验失败", StringComparison.Ordinal) >= 0) return false;
            if (message.IndexOf("不一致", StringComparison.Ordinal) >= 0) return false;
            // 2026-12-26：长度不符/预览流/截断类不自动重试（文件已下完，重试浪费时间）。
            if (message.IndexOf("长度不符", StringComparison.Ordinal) >= 0) return false;
            if (message.IndexOf("小于网盘列表大小", StringComparison.Ordinal) >= 0) return false;
            if (message.IndexOf("预览流", StringComparison.Ordinal) >= 0) return false;
            if (message.IndexOf("截断内容", StringComparison.Ordinal) >= 0) return false;
            if (message.IndexOf("磁盘空间", StringComparison.Ordinal) >= 0) return false;
            if (message.IndexOf("空间不足", StringComparison.Ordinal) >= 0) return false;
            if (message.IndexOf("拒绝访问", StringComparison.Ordinal) >= 0) return false;
            if (message.IndexOf("没有权限", StringComparison.Ordinal) >= 0) return false;
            if (message.IndexOf("无权限", StringComparison.Ordinal) >= 0) return false;
            if (message.IndexOf("已不存在", StringComparison.Ordinal) >= 0) return false;
            if (message.IndexOf("目标文件不存在", StringComparison.Ordinal) >= 0) return false;
            if (message.IndexOf("无法读取目标文件长度", StringComparison.Ordinal) >= 0) return false;
            if (message.IndexOf("任务为空", StringComparison.Ordinal) >= 0) return false;
            if (message.IndexOf("下载地址为空", StringComparison.Ordinal) >= 0) return false;
            if (message.IndexOf("目标路径为空", StringComparison.Ordinal) >= 0) return false;
            if (message.IndexOf("不支持", StringComparison.Ordinal) >= 0) return false;
            if (message.IndexOf("已取消", StringComparison.Ordinal) >= 0) return false;

            // 其余（连接断开 / 超时 / 域名解析 / 直链失效 / 长度不符 …）一律值得再试。
            return true;
        }
    }
}
