// GeZi —— 多网盘下载器 (WPF/net48)

using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Support;

namespace GeZi.Providers.Shared
{
    /// <summary>八网盘统一的请求重试：429/5xx/408 退避重试，传输层断连也重试；401 交给各 provider 自己续期。</summary>
    public static class ProviderHttp
    {
        public const int DefaultMaxAttempts = 3;

        public static async Task<HttpResponseMessage> SendWithRetryAsync(
            Func<HttpRequestMessage> requestFactory,
            HttpClient http,
            CancellationToken cancel,
            Action<string> log = null,
            int maxAttempts = DefaultMaxAttempts)
        {
            if (requestFactory == null) throw new ArgumentNullException("requestFactory");
            if (http == null) throw new ArgumentNullException("http");
            if (maxAttempts < 1) maxAttempts = 1;

            for (int attempt = 1; ; attempt++)
            {
                HttpRequestMessage req = null;
                try
                {
                    req = requestFactory();
                    HttpResponseMessage resp = await http.SendAsync(req, cancel).ConfigureAwait(false);
                    int status = (int)resp.StatusCode;
                    if (RetryPolicy.IsRetryableHttpStatus(status) && attempt < maxAttempts)
                    {
                        resp.Dispose();
                        if (log != null)
                            log("HTTP " + status + "，第 " + attempt + "/" + maxAttempts + " 次失败，退避后重试");
                        await RetryPolicy.BackoffAsync(attempt, cancel).ConfigureAwait(false);
                        continue;
                    }
                    return resp;
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (RetryPolicy.IsTransportIo(ex) && attempt < maxAttempts)
                {
                    if (log != null)
                        log("网络异常（" + ex.Message + "），第 " + attempt + "/" + maxAttempts + " 次失败，退避后重试");
                    await RetryPolicy.BackoffAsync(attempt, cancel).ConfigureAwait(false);
                }
                finally
                {
                    if (req != null) req.Dispose();
                }
            }
        }
    }
}
