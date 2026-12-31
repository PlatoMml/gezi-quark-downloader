// GeZi 鸽子下载器

using System;
using GeZi.Core.Support;

namespace GeZi.DownloadEngine.Transport
{
    /// <summary>一次分片取流请求。刻意不依赖 bezzad 的 类型， 这样 transport 实现可以独立测试、也能被自研引擎复用。</summary>
    public sealed class ChunkRequest
    {
        /// <summary>完整 URL（含查询串）。</summary>
        public string Url;

        /// <summary>本次要读的起始偏移（绝对字节位置）。</summary>
        public long Start;

        /// <summary>本次要读的结束偏移（含）；&lt;0 表示到文件末尾。</summary>
        public long End = -1;

        /// <summary>Referer 头（没有则 null）。</summary>
        public string Referer;

        /// <summary>User-Agent 头（没有则 null）。</summary>
        public string UserAgent;

        /// <summary>Origin 头（没有则 null）。</summary>
        public string Origin;

        /// <summary>Cookie 头原文（没有则 null）。</summary>
        public string Cookie;

        /// <summary>If-Range 头（强 ETag 或 Last-Modified；没有则 null）。</summary>
        public string IfRange;

        /// <summary>连接/读超时（毫秒）。</summary>
        public int TimeoutMs = 30000;

        /// <summary>该 host 期望的并发连接上限；0 表示不改（保持 transport 默认）。</summary>
        public int ConnectionLimit;

        /// <summary>额外请求头（可为 null）。</summary>
        public System.Collections.Generic.IDictionary<string, string> ExtraHeaders;

        /// <summary>主机名。</summary>
        public string Host
        {
            get { return new Uri(Url).Host; }
        }

        /// <summary>连接池键。null = 按 分池（单链的老行为）。</summary>
        public string PoolKey;

        /// <summary>2026-12-28：任务标识；H2 连接池/自适应状态按任务隔离。</summary>
        public string TaskId;

        /// <summary>2026-12-31：协议选择（0=自动，1=强制 H1，2=强制 H2）。</summary>
        public int ProtocolPreference;

        /// <summary>路径 + 查询串。</summary>
        public string PathAndQuery
        {
            get
            {
                Uri u = new Uri(Url);
                string pq = u.PathAndQuery;
                return string.IsNullOrEmpty(pq) ? "/" : pq;
            }
        }

        /// <summary>本次请求的字节数；未知返回 0。</summary>
        public long ExpectedBytes
        {
            get { return End >= Start ? End - Start + 1 : 0; }
        }
    }

    /// <summary>一次分片取流的结果。 由调用方负责释放。</summary>
    public sealed class ChunkResponse : IDisposable
    {
        /// <summary>响应体流（只读）。</summary>
        public System.IO.Stream Stream;

        /// <summary>HTTP 状态码。</summary>
        public int StatusCode;

        /// <summary>实际协商出的协议（HTTP/2 / HTTP/1.1）；仅用于日志与诊断，不参与下载判断。</summary>
        public string Protocol;

        /// <summary>Content-Range 起点（没有则 -1）。</summary>
        public long ContentRangeStart = -1;

        /// <summary>Content-Range 里的资源总长（没有则 -1）。</summary>
        public long ContentRangeTotal = -1;

        /// <summary>响应头里的 ETag（没有则 null）。</summary>
        public string ETag;

        /// <summary>响应头里的 Last-Modified（没有则 null）。</summary>
        public string LastModified;

        /// <summary>这个响应是否已在 里记过一条活跃连接。</summary>
        internal bool Counted;

        /// <summary>释放响应流。</summary>
        public void Dispose()
        {
            if (Counted)
            {
                Counted = false;
                ConnectionCounter.OnClosed();
            }
            if (Stream != null)
            {
                try { Stream.Dispose(); }
                catch { /* ChunkResponse.Dispose 是收尾路径：流释放失败没有第二处理点，Stream 已置空防重复释放。 */ }
                Stream = null;
            }
        }
    }

    /// <summary>取流零件：按 Range 打开一个响应流。</summary>
    public interface IChunkTransport
    {
        /// <summary>传输通道的简短名字（写日志用）。</summary>
        string Name { get; }

        /// <summary>按 打开响应流。</summary>
        System.Threading.Tasks.Task<ChunkResponse> OpenAsync(ChunkRequest request,
            System.Threading.CancellationToken cancel);
    }
}
