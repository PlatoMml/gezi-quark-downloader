// GeZi 鸽子下载器

using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Support;

namespace GeZi.DownloadEngine.Transport
{
    /// <summary>基于 的取流实现（SChannel）。</summary>
    public sealed class HttpChunkTransport : IChunkTransport
    {
        /// <summary>共享单例（无状态）。</summary>
        public static readonly HttpChunkTransport Instance = new HttpChunkTransport();

        /// <inheritdoc />
        public string Name
        {
            get { return "http"; }
        }

        /// <inheritdoc />
        public async Task<ChunkResponse> OpenAsync(ChunkRequest request, CancellationToken cancel)
        {
            if (request == null) throw new ArgumentNullException("request");

            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(request.Url);
            req.Method = "GET";
            req.AllowAutoRedirect = true;
            req.AutomaticDecompression = DecompressionMethods.None;
            // 🚨 必须 KeepAlive：一个 128 片 / 16 并发的任务里，每条 worker 要连续领 8 片。
            req.KeepAlive = true;
            // 2026-12-28：连接池上限跟随自适应活跃流；不再用全局 2048/64 兜底。
            int wantLimit = request.ConnectionLimit > 0 ? request.ConnectionLimit : 64;
            if (wantLimit > 0 && req.ServicePoint.ConnectionLimit < wantLimit)
            {
                req.ServicePoint.ConnectionLimit = wantLimit;
            }
            try { req.ServicePoint.MaxIdleTime = 30000; } catch { /* 空闲连接回收时间设置失败不影响本次请求。 */ }
            req.ServicePoint.Expect100Continue = false;
            req.Timeout = request.TimeoutMs;
            req.ReadWriteTimeout = request.TimeoutMs;

            // 🚨 代理策略必须与 API 层、老引擎完全一致：默认强制直连。
            NetworkOptions.ApplyTo(req);

            if (!string.IsNullOrEmpty(request.UserAgent)) req.UserAgent = request.UserAgent;
            if (!string.IsNullOrEmpty(request.Referer)) req.Referer = request.Referer;
            if (!string.IsNullOrEmpty(request.Cookie)) req.Headers["Cookie"] = request.Cookie;
            if (!string.IsNullOrEmpty(request.Origin)) req.Headers["Origin"] = request.Origin;
            if (!string.IsNullOrEmpty(request.IfRange)) req.Headers["If-Range"] = request.IfRange;

            if (request.ExtraHeaders != null)
            {
                foreach (var kv in request.ExtraHeaders)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    if (string.Equals(kv.Key, "Host", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(kv.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(kv.Key, "Range", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(kv.Key, "If-Range", StringComparison.OrdinalIgnoreCase)) continue;
                    req.Headers[kv.Key] = kv.Value;
                }
            }

            if (request.End >= request.Start)
                req.AddRange(request.Start, request.End);
            else if (request.Start > 0)
                req.AddRange(request.Start);

            using (cancel.Register(() => { try { req.Abort(); } catch { /* 取消回调可能落在请求已结束之后，此时 Abort 可能抛；取消本身已经生效。 */ } }))
            {
                WebResponse resp = await req.GetResponseAsync().ConfigureAwait(false);
                var http = resp as HttpWebResponse;
                var result = new ChunkResponse();
                result.Stream = resp.GetResponseStream();
                result.StatusCode = http != null ? (int)http.StatusCode : 200;

                if (http != null)
                {
                    string range = http.Headers["Content-Range"];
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
                    result.ETag = http.Headers["ETag"];
                    result.LastModified = http.Headers["Last-Modified"];
                }

                // 只读诊断：记一条活跃连接，ChunkResponse.Dispose 里配对减掉。
                ConnectionCounter.OnOpened();
                result.Counted = true;
                return result;
            }
        }
    }
}
