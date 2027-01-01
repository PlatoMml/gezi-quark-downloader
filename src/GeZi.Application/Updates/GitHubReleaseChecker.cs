// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.Net;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Core.Support;

namespace GeZi.Services
{
    /// <summary>查 GitHub Releases 的「最新发布」（2026-10-18 新一代检查更新）。</summary>
    public sealed class GitHubReleaseChecker
    {
        /// <summary>仓库归属（与 README 的开源地址一致）。</summary>
        public const string RepoOwner = "huaotem-bot";

        /// <summary>仓库名（与 README 的开源地址一致）。</summary>
        public const string RepoName = "GeZi-downloader";

        /// <summary>最新发布接口（GitHub 固定语义：永远指向 latest release）。</summary>
        public const string LatestApiUrl =
            "https://api.github.com/repos/" + RepoOwner + "/" + RepoName + "/releases/latest";

        /// <summary>仓库 Releases 列表页（API 失败时给用户的手动入口）。</summary>
        public const string ReleasesPageUrl =
            "https://github.com/" + RepoOwner + "/" + RepoName + "/releases";

        /// <summary>最新发布页（API 限流/失败时回退读取跳转后的 tag，不消耗匿名 API 配额）。</summary>
        public const string LatestPageUrl =
            "https://github.com/" + RepoOwner + "/" + RepoName + "/releases/latest";

        /// <summary>GitHub API 要求的 User-Agent。</summary>
        private const string UserAgent = "GeZi-Updater (https://github.com/" + RepoOwner + "/" + RepoName + ")";

        private readonly TimeSpan _timeout;

        /// <summary>最近一次查询失败的原因（供上层显示，不再一律说网络不通/仓库地址有变）。</summary>
        public string LastError { get; private set; }

        public GitHubReleaseChecker(TimeSpan? timeout = null)
        {
            _timeout = timeout ?? TimeSpan.FromSeconds(10);
        }

        /// <summary>查最新发布。API 失败时回退读取 Releases 最新页的跳转 tag；都失败返回 null。</summary>
        public async Task<GitHubRelease> FindLatestAsync(CancellationToken ct = default(CancellationToken))
        {
            LastError = null;

            FetchResult api = await FetchAsync(LatestApiUrl, "application/vnd.github+json", ct).ConfigureAwait(false);
            if (api.Status == HttpStatusCode.OK && !string.IsNullOrEmpty(api.Body))
            {
                GitHubRelease parsed = Parse(api.Body);
                if (parsed != null) return parsed;
                LastError = "GitHub Releases 返回内容无法解析";
            }
            else if (api.RateLimited)
            {
                LastError = FormatRateLimit(api.RateLimitResetLocal);
            }
            else if (!string.IsNullOrEmpty(api.Error))
            {
                LastError = "GitHub 接口请求失败：" + api.Error;
            }
            else
            {
                LastError = "GitHub 接口返回 HTTP " + (int)api.Status;
            }

            // API 限流/失败时回退到网页：/releases/latest 会 302 到 /releases/tag/vX.Y.Z。
            FetchResult page = await FetchAsync(LatestPageUrl, "text/html,application/xhtml+xml", ct).ConfigureAwait(false);
            if (page.Status == HttpStatusCode.OK && page.FinalUri != null)
            {
                string tag = ExtractTagFromReleaseUrl(page.FinalUri.ToString());
                UpdateVersion v;
                if (!string.IsNullOrEmpty(tag) && UpdateVersion.TryParse(tag, out v) && v != null)
                {
                    return new GitHubRelease
                    {
                        TagName = tag,
                        Version = v,
                        HtmlUrl = page.FinalUri.ToString(),
                    };
                }
                if (string.IsNullOrEmpty(LastError))
                    LastError = "GitHub Releases 页面无法解析版本号";
            }
            else if (!string.IsNullOrEmpty(LastError))
            {
                LastError += "；发布页也读取失败";
            }
            else if (!string.IsNullOrEmpty(page.Error))
            {
                LastError = "GitHub Releases 页面请求失败：" + page.Error;
            }
            else
            {
                LastError = "GitHub Releases 页面返回 HTTP " + (int)page.Status;
            }
            return null;
        }

        /// <summary>从 /releases/tag/vX.Y.Z 或 /releases/latest 跳转后的地址里取 tag。</summary>
        internal static string ExtractTagFromReleaseUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            try
            {
                var uri = new Uri(url);
                string path = uri.AbsolutePath.TrimEnd('/');
                const string marker = "/releases/tag/";
                int idx = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) return null;
                string tag = Uri.UnescapeDataString(path.Substring(idx + marker.Length));
                int slash = tag.IndexOf('/');
                if (slash >= 0) tag = tag.Substring(0, slash);
                return string.IsNullOrEmpty(tag) ? null : tag;
            }
            catch
            {
                return null;
            }
        }

        private static string FormatRateLimit(DateTime? resetLocal)
        {
            string when = resetLocal.HasValue
                ? "，约 " + resetLocal.Value.ToString("HH:mm") + " 后重试"
                : "，请稍后再试";
            return "GitHub 接口限流（匿名接口每小时 60 次）" + when;
        }

        private sealed class FetchResult
        {
            public string Body;
            public Uri FinalUri;
            public HttpStatusCode Status;
            public string Error;
            public bool RateLimited;
            public DateTime? RateLimitResetLocal;
        }

        /// <summary>GET 一个 URL，保留 HTTP 状态/限流头/最终跳转地址；失败不抛，写进 Error。</summary>
        private async Task<FetchResult> FetchAsync(string url, string accept, CancellationToken ct)
        {
            var result = new FetchResult();
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "GET";
            request.UserAgent = UserAgent;
            request.Accept = accept;
            request.Timeout = (int)_timeout.TotalMilliseconds;
            request.ReadWriteTimeout = (int)_timeout.TotalMilliseconds;
            request.AllowAutoRedirect = true;
            // 与下载器同一套纪律：本机开着代理会拖慢/卡死直连
            request.Proxy = null;

            try
            {
                using (ct.Register(() => { try { request.Abort(); } catch { /* 取消时中止请求，异常不影响返回结果 */ } }))
                {
                    // 2026-12-27：HttpWebRequest.Timeout 对 GetResponseAsync 不生效（.NET Framework 已知行为），
                    // 直连 GitHub 被丢包时会永远卡住——这里用 Task.WhenAny 加真超时。
                    var getTask = request.GetResponseAsync();
                    var done = await Task.WhenAny(getTask, Task.Delay(_timeout, ct)).ConfigureAwait(false);
                    if (done != getTask)
                    {
                        try { request.Abort(); } catch { /* 超时后中止请求，异常不影响返回结果 */ }
                        result.Error = "请求超时";
                        return result;
                    }
                    using (var resp = (HttpWebResponse)await getTask.ConfigureAwait(false))
                    {
                        result.Status = resp.StatusCode;
                        result.FinalUri = resp.ResponseUri;
                        using (var stream = resp.GetResponseStream())
                        {
                            if (stream != null)
                            {
                                using (var reader = new System.IO.StreamReader(stream, System.Text.Encoding.UTF8))
                                    result.Body = await reader.ReadToEndAsync().ConfigureAwait(false);
                            }
                        }
                    }
                }
            }
            catch (WebException wex)
            {
                var errResp = wex.Response as HttpWebResponse;
                if (errResp != null)
                {
                    result.Status = errResp.StatusCode;
                    result.FinalUri = errResp.ResponseUri;
                    string remaining = errResp.Headers["X-RateLimit-Remaining"];
                    string reset = errResp.Headers["X-RateLimit-Reset"];
                    result.RateLimited = errResp.StatusCode == HttpStatusCode.Forbidden && remaining == "0";
                    long resetSec;
                    if (result.RateLimited && long.TryParse(reset, out resetSec) && resetSec > 0)
                    {
                        try
                        {
                            result.RateLimitResetLocal = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                                .AddSeconds(resetSec).ToLocalTime();
                        }
                        catch
                        {
                            // 时间戳异常时只显示「请稍后再试」
                        }
                    }
                    result.Error = "HTTP " + (int)errResp.StatusCode + " " + errResp.StatusDescription;
                }
                else
                {
                    result.Error = wex.Status.ToString();
                }
            }
            catch (OperationCanceledException)
            {
                result.Error = "已取消";
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
            }
            return result;
        }

        /// <summary>把 GitHub 的 release JSON 解析成 。</summary>
        internal static GitHubRelease Parse(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                var ser = new DataContractJsonSerializer(typeof(ReleaseDto));
                using (var ms = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(json)))
                {
                    var dto = ser.ReadObject(ms) as ReleaseDto;
                    if (dto == null) return null;

                    var rel = new GitHubRelease
                    {
                        TagName = dto.tag_name ?? "",
                        Title = dto.name ?? "",
                        Body = dto.body ?? "",
                        HtmlUrl = dto.html_url ?? "",
                    };

                    UpdateVersion v;
                    if (!UpdateVersion.TryParse(dto.tag_name, out v) || v == null)
                        return null;   // tag 不符合 v主.次.补 → 当作没有（不误报）
                    rel.Version = v;

                    DateTime pub;
                    if (!string.IsNullOrEmpty(dto.published_at)
                        && DateTime.TryParse(dto.published_at,
                            System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.RoundtripKind, out pub))
                        rel.PublishedAt = pub;

                    // 🚨 2026-11-15 修「永远找不到安装包」：
                    foreach (var a in NonNull(dto.assets))
                    {
                        if (a == null) continue;
                        if (!UpdateAsset.IsWindowsPackage(a.name)) continue;

                        rel.AssetSize = a.size;
                        rel.AssetUrl = a.browser_download_url ?? "";
                        break;
                    }
                    return rel;
                }
            }
            catch
            {
                return null;
            }
        }

        private static IEnumerable<AssetDto> NonNull(List<AssetDto> list)
        {
            return list ?? new List<AssetDto>();
        }

        /// <summary>GitHub release JSON 的最小字段集（snake_case → DataMember Name）。</summary>
        [DataContract]
        internal sealed class ReleaseDto
        {
            [DataMember(Name = "tag_name")] public string tag_name = null;
            [DataMember(Name = "name")] public string name = null;
            [DataMember(Name = "body")] public string body = null;
            [DataMember(Name = "html_url")] public string html_url = null;
            [DataMember(Name = "published_at")] public string published_at = null;
            [DataMember(Name = "assets")] public List<AssetDto> assets = null;
        }

        [DataContract]
        internal sealed class AssetDto
        {
            [DataMember(Name = "name")] public string name = null;
            [DataMember(Name = "size")] public long size = 0;

            /// <summary>安装包直链（GitHub 附件下载 URL）；取不到为空串。</summary>
            [DataMember(Name = "browser_download_url")] public string browser_download_url = null;
        }
    }
}
