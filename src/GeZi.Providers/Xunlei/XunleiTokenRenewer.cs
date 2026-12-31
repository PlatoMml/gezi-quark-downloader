// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GeZi.Providers.Xunlei
{
    /// <summary>一次迅雷令牌续期请求：带上当前 pan_token 与两套 OAuth 刷新令牌。</summary>
    public sealed class XunleiRefreshRequest
    {
        public string PanToken = "";
        public string AppRefreshToken = "";
        public string WebRefreshToken = "";
        public string AppDeviceId = "";
        public string WebDeviceId = "";
        public string AuthBase = "";
        /// <summary>true=强制网页 OAuth；false=强制账号 OAuth；null=按 pan_token 的 JWT aud 判断。</summary>
        public bool? PreferWeb;
    }

    /// <summary>续期结果（不包含任何日志原文，错误信息已由登录服务脱敏）。</summary>
    public sealed class XunleiRefreshOutcome
    {
        public bool Ok;
        public bool FromWeb;
        public string AccessToken = "";
        public string RefreshToken = "";
        public string DeviceId = "";
        public string Error = "";
    }

    /// <summary>
    /// 迅雷 refresh_token 全局协调器：同一旧 refresh_token 的并发刷新只发一次网络请求，
    /// 其余调用复用结果；网页/账号两套 OAuth 客户端按 pan_token 的 aud 选择，绝不混用。
    /// </summary>
    public static class XunleiTokenRenewer
    {
        private sealed class CacheEntry
        {
            public XunleiRefreshOutcome Outcome;
            public DateTime ExpiresUtc;
        }

        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);
        private static readonly Dictionary<string, CacheEntry> Cache =
            new Dictionary<string, CacheEntry>(StringComparer.Ordinal);
        private static readonly TimeSpan SuccessTtl = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan FailureTtl = TimeSpan.FromSeconds(10);

        /// <summary>清掉进程内缓存（自检/测试用）。</summary>
        public static void ResetCache()
        {
            Gate.Wait();
            try { Cache.Clear(); }
            finally { Gate.Release(); }
        }

        public static async Task<XunleiRefreshOutcome> RenewAsync(XunleiRefreshRequest req,
            CancellationToken cancel = default)
        {
            if (req == null)
                return Fail("续期请求为空");

            await Gate.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                DateTime now = DateTime.UtcNow;
                Prune(now);

                bool? preferWeb = req.PreferWeb;
                if (!preferWeb.HasValue)
                {
                    if (XunleiProtocol.IsWebToken(req.PanToken))
                        preferWeb = true;
                    else if (XunleiProtocol.IsAppToken(req.PanToken))
                        preferWeb = false;
                }

                var candidates = new List<KeyValuePair<bool, string>>();
                if (preferWeb.HasValue)
                {
                    // 已知 aud：只认同一套 OAuth 客户端，避免拿另一个账号/另一种登录的 refresh_token 串号。
                    if (preferWeb.Value)
                    {
                        if (!string.IsNullOrEmpty(req.WebRefreshToken))
                            candidates.Add(new KeyValuePair<bool, string>(true, req.WebRefreshToken));
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(req.AppRefreshToken))
                            candidates.Add(new KeyValuePair<bool, string>(false, req.AppRefreshToken));
                    }
                }
                else
                {
                    if (!string.IsNullOrEmpty(req.AppRefreshToken))
                        candidates.Add(new KeyValuePair<bool, string>(false, req.AppRefreshToken));
                    if (!string.IsNullOrEmpty(req.WebRefreshToken))
                        candidates.Add(new KeyValuePair<bool, string>(true, req.WebRefreshToken));
                }

                if (candidates.Count == 0)
                {
                    if (preferWeb.HasValue)
                        return Fail(preferWeb.Value
                            ? "缺少网页登录刷新令牌，请重新扫码登录"
                            : "缺少账号登录刷新令牌，请重新登录");
                    return Fail("缺少 refresh_token，请重新登录");
                }

                string lastError = "";
                foreach (var c in candidates)
                {
                    string key = CacheKey(req.AuthBase, c.Key, c.Value);
                    CacheEntry hit;
                    if (Cache.TryGetValue(key, out hit) && hit != null && hit.Outcome != null)
                    {
                        if (hit.Outcome.Ok)
                            return Clone(hit.Outcome);
                        lastError = hit.Outcome.Error ?? lastError;
                        continue;
                    }

                    XunleiRefreshOutcome outcome = await TryOneAsync(req, c.Key, c.Value, cancel)
                        .ConfigureAwait(false);
                    if (outcome.Ok)
                    {
                        Cache[key] = new CacheEntry { Outcome = Clone(outcome), ExpiresUtc = now + SuccessTtl };
                        return outcome;
                    }
                    lastError = outcome.Error ?? lastError;
                    Cache[key] = new CacheEntry { Outcome = Clone(outcome), ExpiresUtc = now + FailureTtl };
                }

                return Fail(string.IsNullOrEmpty(lastError) ? "刷新迅雷令牌失败" : lastError);
            }
            finally
            {
                Gate.Release();
            }
        }

        private static async Task<XunleiRefreshOutcome> TryOneAsync(XunleiRefreshRequest req,
            bool web, string refreshToken, CancellationToken cancel)
        {
            try
            {
                using (var svc = new XunleiLoginService(req.AppDeviceId, req.AuthBase))
                {
                    XunleiLoginResult r = web
                        ? await svc.RefreshWebAsync(refreshToken, req.WebDeviceId, cancel).ConfigureAwait(false)
                        : await svc.RefreshAsync(refreshToken, cancel).ConfigureAwait(false);
                    if (r == null || !r.Ok || string.IsNullOrEmpty(r.AccessToken))
                    {
                        string why = svc.LastError;
                        if (string.IsNullOrEmpty(why))
                            why = web ? "网页登录刷新令牌续期失败" : "账号登录刷新令牌续期失败";
                        return Fail(why);
                    }

                    return new XunleiRefreshOutcome
                    {
                        Ok = true,
                        FromWeb = web,
                        AccessToken = r.AccessToken,
                        RefreshToken = string.IsNullOrEmpty(r.RefreshToken) ? refreshToken : r.RefreshToken,
                        DeviceId = web
                            ? (XunleiProtocol.NormalizeDeviceId(req.WebDeviceId) ?? req.WebDeviceId ?? "")
                            : (svc.DeviceId ?? ""),
                    };
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Fail(ex.Message ?? "刷新迅雷令牌异常");
            }
        }

        private static XunleiRefreshOutcome Fail(string error)
        {
            return new XunleiRefreshOutcome { Ok = false, Error = error ?? "" };
        }

        private static XunleiRefreshOutcome Clone(XunleiRefreshOutcome o)
        {
            return new XunleiRefreshOutcome
            {
                Ok = o.Ok,
                FromWeb = o.FromWeb,
                AccessToken = o.AccessToken ?? "",
                RefreshToken = o.RefreshToken ?? "",
                DeviceId = o.DeviceId ?? "",
                Error = o.Error ?? "",
            };
        }

        private static void Prune(DateTime now)
        {
            if (Cache.Count == 0)
                return;
            var dead = new List<string>();
            foreach (var kv in Cache)
            {
                if (kv.Value == null || kv.Value.ExpiresUtc <= now)
                    dead.Add(kv.Key);
            }
            foreach (var k in dead)
                Cache.Remove(k);
        }

        private static string CacheKey(string authBase, bool web, string token)
        {
            string baseUrl = string.IsNullOrEmpty(authBase)
                ? XunleiConstants.AuthBase
                : authBase.TrimEnd('/');
            using (var sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(
                    baseUrl + "|" + (web ? "w|" : "a|") + (token ?? "")));
                var sb = new StringBuilder(h.Length * 2);
                foreach (byte b in h)
                    sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
