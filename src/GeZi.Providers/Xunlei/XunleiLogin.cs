// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Support;
using GeZi.Core.Api;
using GeZi.Core.Models;

namespace GeZi.Providers.Xunlei
{
    /// <summary>迅雷账号登录结果。</summary>
    public sealed class XunleiLoginResult
    {
        /// <summary>业务访问令牌（api-pan.xunlei.com 的 Authorization）。</summary>
        public string AccessToken = "";

        /// <summary>刷新令牌 —— 有它就能自动续期，不用天天重新登录。</summary>
        public string RefreshToken = "";

        /// <summary>昵称（登录响应里带的，可能为空）。</summary>
        public string NickName = "";

        /// <summary>账号 id。</summary>
        public string UserId = "";

        public bool Ok
        {
            get { return !string.IsNullOrEmpty(AccessToken); }
        }
    }

    /// <summary>迅雷账号登录（手机号 + 短信验证码 / 账号密码）。</summary>
    public sealed class XunleiLoginService : IDisposable
    {
        private readonly HttpClient _http;
        private readonly HttpClientHandler _handler;
        private readonly string _authBase;

        private string _deviceId;
        private string _creditKey = "";
        private string _smsToken = "";
        private bool _disposed;

        /// <summary>最近一次失败原因（成功时为空串）。</summary>
        public string LastError { get; private set; }

        /// <summary>设备标识（32 位 hex）。</summary>
        public string DeviceId
        {
            get { return _deviceId; }
        }

        /// <param name="deviceId">已保存的设备标识；传空则新建一个。</param>
        /// <param name="authBase">登录服务根地址（测试时可指向本地 mock）。</param>
        public XunleiLoginService(string deviceId = null, string authBase = null)
        {
            _deviceId = XunleiProtocol.IsIdentifier(deviceId)
                ? deviceId
                : XunleiProtocol.NewIdentifier();
            _authBase = string.IsNullOrEmpty(authBase)
                ? XunleiConstants.AuthBase
                : authBase.TrimEnd('/');
            LastError = "";

            _handler = new HttpClientHandler
            {
                UseCookies = false,
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                MaxConnectionsPerServer = 8,
            };
            NetworkOptions.ApplyTo(_handler);
            _http = new HttpClient(_handler) { Timeout = TimeSpan.FromSeconds(30) };
        }

        /// <summary>手机号格式检查：中国大陆 11 位（1 开头），允许带 +86 / 86 前缀。</summary>
        public static bool IsMobile(string value)
        {
            string digits = NormalizeMobile(value);
            if (digits.Length != 11 || digits[0] != '1')
                return false;

            foreach (var c in digits)
            {
                if (c < '0' || c > '9')
                    return false;
            }
            return true;
        }

        /// <summary>去掉空格与 +86 / 86 国家码，返回纯数字串。</summary>
        public static string NormalizeMobile(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "";

            var sb = new System.Text.StringBuilder(value.Length);
            foreach (var c in value)
            {
                if (c >= '0' && c <= '9')
                    sb.Append(c);
            }

            string digits = sb.ToString();
            if (digits.Length == 13 && digits.StartsWith("86", StringComparison.Ordinal))
                digits = digits.Substring(2);
            return digits;
        }

        /// <summary>第一步（短信）：给手机号发验证码。</summary>
        public async Task<bool> SendSmsAsync(string mobile, CancellationToken cancel = default)
        {
            LastError = "";
            _creditKey = "";
            _smsToken = "";

            if (!IsMobile(mobile))
            {
                LastError = "请输入正确的手机号（11 位，1 开头）。";
                return false;
            }

            // 服务端要裸号码；用户填了 +86 前缀的话在这里剥掉。
            string mobileDigits = NormalizeMobile(mobile);

            var body = XunleiProtocol.BaseBody(_deviceId, XunleiConstants.SmsSdkVersion);
            body["mobile"] = mobileDigits;
            body["register"] = "0";

            object res = await PostAsync("/xluser.core.login/v3/sendsms", body,
                "android-ok-http-client/xl-acc-sdk/version-5.0.12.512000", null, cancel)
                .ConfigureAwait(false);

            string errorCode = PanJson.AsString(PanJson.Get(res, "errorCode")) ?? "";
            string error = PanJson.AsString(PanJson.Get(res, "error")) ?? "";
            string creditKey = PanJson.AsString(PanJson.Get(res, "creditkey")) ?? "";

            if (!(errorCode.Length == 0 || errorCode == "0") || !(error.Length == 0 || error == "success"))
            {
                LastError = Describe(res, "短信发送失败，请稍后重试。");
                return false;
            }
            if (creditKey.Length == 0)
            {
                LastError = Describe(res, "短信发送失败（服务端未返回 creditkey）。");
                return false;
            }

            _creditKey = creditKey;
            _smsToken = PanJson.AsString(PanJson.Get(res, "token")) ?? "";
            // 记下手机号 —— 下一步 smslogin 必须带同一个，否则服务端判"验证已失效"。
            _pendingMobile = mobileDigits;
            return true;
        }

        /// <summary>第一步（短信）：用验证码完成账号验证并换取业务令牌。</summary>
        public async Task<XunleiLoginResult> VerifySmsAsync(string code, CancellationToken cancel = default)
        {
            LastError = "";

            string smsCode = (code ?? "").Trim();
            if (smsCode.Length < 4 || smsCode.Length > 8)
            {
                LastError = "请输入正确的短信验证码。";
                return null;
            }
            if (_creditKey.Length == 0)
            {
                LastError = "验证已失效，请重新发送验证码。";
                return null;
            }

            var body = XunleiProtocol.BaseBody(_deviceId, XunleiConstants.SmsSdkVersion, _creditKey);
            body["mobile"] = _pendingMobile ?? "";
            body["smsCode"] = smsCode;
            body["token"] = _smsToken;
            body["register"] = "0";

            object res = await PostAsync("/xluser.core.login/v3/smslogin", body,
                "android-ok-http-client/xl-acc-sdk/version-5.0.12.512000", null, cancel)
                .ConfigureAwait(false);

            return await FinishAsync(res, _pendingMobile ?? "", cancel).ConfigureAwait(false);
        }

        /// <summary>待验证的手机号（sendSms 与 smslogin 必须一致）。</summary>
        private string _pendingMobile = "";


        /// <summary>用 refresh_token 换新的 access_token。</summary>
        public async Task<XunleiLoginResult> RefreshAsync(string refreshToken,
            CancellationToken cancel = default)
        {
            LastError = "";
            if (string.IsNullOrEmpty(refreshToken))
            {
                LastError = "缺少 refresh_token，请重新登录。";
                return null;
            }

            using (var req = new HttpRequestMessage(HttpMethod.Post,
                _authBase + "/v1/auth/token"))
            {
                req.Headers.TryAddWithoutValidation("User-Agent", XunleiConstants.AppUa);
                req.Headers.TryAddWithoutValidation("Accept", "application/json;charset=UTF-8");
                req.Headers.TryAddWithoutValidation("X-Client-Id", XunleiConstants.AppClientId);
                req.Headers.TryAddWithoutValidation("X-Device-Id", _deviceId);
                req.Headers.TryAddWithoutValidation("X-Client-Version", XunleiConstants.AppVersion);
                req.Content = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("client_id", XunleiConstants.AppClientId),
                    new KeyValuePair<string, string>("client_secret", XunleiConstants.AppClientSecret),
                    new KeyValuePair<string, string>("grant_type", "refresh_token"),
                    new KeyValuePair<string, string>("refresh_token", refreshToken),
                });

                using (var resp = await _http.SendAsync(req, cancel).ConfigureAwait(false))
                {
                    string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        // 🚨 别把响应体原文塞进 LastError：LastError 会进运行日志，
                        // 而换 token 接口的响应体里可能带 access_token / refresh_token。
                        LastError = "刷新迅雷令牌失败（HTTP " + (int)resp.StatusCode + "）："
                                    + SafeReason(text, "服务端未给出原因");
                        return null;
                    }

                    var obj = PanJson.Deserialize(text);
                    if (obj == null)
                    {
                        LastError = "刷新迅雷令牌失败：响应无法解析。";
                        return null;
                    }

                    var result = new XunleiLoginResult
                    {
                        AccessToken = PanJson.AsString(PanJson.Get(obj, "access_token"))
                                      ?? PanJson.AsString(PanJson.Get(obj, "accessToken")) ?? "",
                        RefreshToken = PanJson.AsString(PanJson.Get(obj, "refresh_token"))
                                       ?? PanJson.AsString(PanJson.Get(obj, "refreshToken")) ?? "",
                    };
                    if (!result.Ok)
                    {
                        LastError = Describe(obj, "刷新迅雷令牌失败。");
                        return null;
                    }
                    if (result.RefreshToken.Length == 0)
                        result.RefreshToken = refreshToken;
                    return result;
                }
            }
        }

        /// <summary>用**网页登录**的 refresh_token 换新令牌。</summary>
        public async Task<XunleiLoginResult> RefreshWebAsync(string refreshToken,
            string deviceId, CancellationToken cancel = default)
        {
            LastError = "";
            if (string.IsNullOrEmpty(refreshToken))
            {
                LastError = "缺少网页登录的 refresh_token，请重新扫码登录。";
                return null;
            }

            // 网页设备号可能是 wdi10.<64hex> / div101.<64hex>；YunX 用 Cookie 归一后的 32 位 hex。
            string dev = XunleiProtocol.NormalizeDeviceId(deviceId);
            if (string.IsNullOrEmpty(dev))
                dev = string.IsNullOrEmpty(deviceId) ? _deviceId : deviceId;

            using (var req = new HttpRequestMessage(HttpMethod.Post,
                _authBase + "/v1/auth/token"))
            {
                // 桌面 UA 必须与这套 client hints 一致：只改 UA 不同步
                // Sec-CH-UA 会被判成移动端，进而拒绝网页令牌的刷新。
                req.Headers.TryAddWithoutValidation("User-Agent", XunleiConstants.DesktopUa);
                req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
                req.Headers.TryAddWithoutValidation("Origin", "https://pan.xunlei.com");
                req.Headers.TryAddWithoutValidation("Referer", "https://pan.xunlei.com/");
                req.Headers.TryAddWithoutValidation("X-Client-Id", XunleiConstants.WebClientId);
                if (!string.IsNullOrEmpty(dev))
                    req.Headers.TryAddWithoutValidation("X-Device-Id", dev);
                req.Headers.TryAddWithoutValidation("Sec-Ch-Ua", XunleiConstants.DesktopSecChUa);
                req.Headers.TryAddWithoutValidation("Sec-Ch-Ua-Mobile", XunleiConstants.DesktopSecChUaMobile);
                req.Headers.TryAddWithoutValidation("Sec-Ch-Ua-Platform", XunleiConstants.DesktopSecChUaPlatform);

                string body = "{\"grant_type\":\"refresh_token\",\"client_id\":\""
                              + XunleiConstants.WebClientId + "\",\"refresh_token\":\""
                              + XunleiConstants.EscapeJson(refreshToken) + "\"}";
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");

                using (var resp = await _http.SendAsync(req, cancel).ConfigureAwait(false))
                {
                    string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        LastError = "刷新迅雷网页令牌失败（HTTP " + (int)resp.StatusCode + "）："
                                    + SafeReason(text, "服务端未给出原因");
                        return null;
                    }

                    var obj = PanJson.Deserialize(text);
                    if (obj == null)
                    {
                        LastError = "刷新迅雷网页令牌失败：响应无法解析。";
                        return null;
                    }

                    var result = new XunleiLoginResult
                    {
                        AccessToken = PanJson.AsString(PanJson.Get(obj, "access_token"))
                                      ?? PanJson.AsString(PanJson.Get(obj, "accessToken")) ?? "",
                        RefreshToken = PanJson.AsString(PanJson.Get(obj, "refresh_token"))
                                       ?? PanJson.AsString(PanJson.Get(obj, "refreshToken")) ?? "",
                    };
                    if (!result.Ok)
                    {
                        LastError = Describe(obj, "刷新迅雷网页令牌失败。");
                        return null;
                    }
                    if (result.RefreshToken.Length == 0)
                        result.RefreshToken = refreshToken;
                    return result;
                }
            }
        }

        /// <summary>第二段：把登录响应里的 sessionID 换成业务令牌。</summary>
        private async Task<XunleiLoginResult> FinishAsync(object login, string userName,
            CancellationToken cancel)
        {
            string errorCode = PanJson.AsString(PanJson.Get(login, "errorCode")) ?? "";
            string error = PanJson.AsString(PanJson.Get(login, "error")) ?? "";
            string sessionId = PanJson.AsString(PanJson.Get(login, "sessionID")) ?? "";
            string verifyType = PanJson.AsString(PanJson.Get(login, "verifyType")) ?? "";

            if (!(errorCode == "0" || errorCode.Length == 0 || error == "success") || sessionId.Length == 0)
            {
                if (error == "review_panel" || errorCode == "1007" || verifyType.Length > 0)
                {
                    LastError = "迅雷要求安全验证：请在官方页面完成验证后再试。"
                                + Describe(login, "");
                    return null;
                }
                LastError = Describe(login, "登录失败，请检查账号、密码或验证码。");
                return null;
            }

            string userId = PanJson.AsString(PanJson.Get(login, "userID")) ?? "";
            string nickName = PanJson.AsString(PanJson.Get(login, "nickName")) ?? "";

            // ① 验证码初始化
            string timestamp = XunleiProtocol.NowTimestamp();
            var captchaBody = new Dictionary<string, object>
            {
                { "action", "POST:/auth/signin/token" },
                { "captcha_token", "" },
                { "client_id", XunleiConstants.AppClientId },
                { "device_id", _deviceId },
                { "meta", new Dictionary<string, object>
                    {
                        { "username", userName ?? "" },
                        { "client_version", XunleiConstants.AppVersion },
                        { "package_name", XunleiConstants.AppPackageName },
                        { "timestamp", timestamp },
                        { "captcha_sign", XunleiProtocol.CaptchaSign(_deviceId, timestamp) },
                        { "user_id", userId },
                    }
                },
                { "redirect_uri", "xlaccsdk01://xunlei.com/callback?state=harbor" },
            };

            object captchaRes = await PostAsync("/v1/shield/captcha/init", captchaBody,
                XunleiConstants.AppUa, null, cancel).ConfigureAwait(false);
            string captchaToken = PanJson.AsString(PanJson.Get(captchaRes, "captcha_token")) ?? "";
            if (captchaToken.Length == 0)
            {
                LastError = Describe(captchaRes, "安全验证初始化失败，请重试。");
                return null;
            }

            // ② 用 sessionID + captcha_token 换业务令牌
            var tokenBody = new Dictionary<string, object>
            {
                { "client_id", XunleiConstants.AppClientId },
                { "client_secret", XunleiConstants.AppClientSecret },
                { "provider", "access_end_point_token" },
                { "signin_token", sessionId },
            };

            object tokenRes = await PostAsync("/v1/auth/signin/token", tokenBody,
                XunleiConstants.AppUa, captchaToken, cancel).ConfigureAwait(false);

            string access = PanJson.AsString(PanJson.Get(tokenRes, "access_token"))
                            ?? PanJson.AsString(PanJson.Get(tokenRes, "accessToken")) ?? "";
            string refresh = PanJson.AsString(PanJson.Get(tokenRes, "refresh_token"))
                             ?? PanJson.AsString(PanJson.Get(tokenRes, "refreshToken")) ?? "";

            if (access.Length == 0)
            {
                LastError = Describe(tokenRes, "登录凭证获取失败，请重新登录。");
                return null;
            }

            return new XunleiLoginResult
            {
                AccessToken = access,
                RefreshToken = refresh,
                NickName = nickName,
                UserId = userId,
            };
        }

        // ---------------- HTTP ----------------

        private async Task<object> PostAsync(string path, Dictionary<string, object> body,
            string agent, string captchaToken, CancellationToken cancel)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Post, _authBase + path))
            {
                req.Headers.TryAddWithoutValidation("User-Agent", agent);
                req.Headers.TryAddWithoutValidation("Accept", "application/json;charset=UTF-8");
                req.Headers.TryAddWithoutValidation("X-Client-Id", XunleiConstants.AppClientId);
                req.Headers.TryAddWithoutValidation("X-Device-Id", _deviceId);
                req.Headers.TryAddWithoutValidation("X-Client-Version", XunleiConstants.AppVersion);
                if (!string.IsNullOrEmpty(captchaToken))
                    req.Headers.TryAddWithoutValidation("X-Captcha-Token", captchaToken);

                req.Content = new StringContent(PanJson.Serialize(body),
                    System.Text.Encoding.UTF8, "application/json");

                using (var resp = await _http.SendAsync(req, cancel).ConfigureAwait(false))
                {
                    string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);

                    int status = (int)resp.StatusCode;
                    if (status == 408 || status == 429 || status >= 500)
                        throw new QuarkApiException("迅雷登录服务暂不可用，请稍后重试（HTTP "
                                                    + status + "）。");

                    var obj = PanJson.Deserialize(text);
                    if (obj == null)
                    {
                        if (!resp.IsSuccessStatusCode)
                            throw new QuarkApiException("迅雷登录请求失败（HTTP " + status + "）："
                                                        + SafeReason(text, "服务端未给出原因"));
                        throw new QuarkApiException("迅雷登录响应无法解析（HTTP " + status
                                                    + "），请稍后重试。");
                    }
                    return obj;
                }
            }
        }

        /// <summary>把服务端的错误字段拼成一句人话。</summary>
        private static string Describe(object res, string fallback)
        {
            string msg = PanJson.AsString(PanJson.Get(res, "errorDesc"))
                         ?? PanJson.AsString(PanJson.Get(res, "error_description"))
                         ?? PanJson.AsString(PanJson.Get(res, "message")) ?? "";
            if (msg.Length > 0)
                return msg;
            return fallback ?? "";
        }

        /// <summary>从失败响应里抽一句**安全**的原因：只取 JSON 的错误字段，绝不回吐响应体原文。</summary>
        private static string SafeReason(string text, string fallback)
        {
            if (string.IsNullOrEmpty(text))
                return fallback ?? "";
            try
            {
                var obj = PanJson.Deserialize(text);
                if (obj != null)
                {
                    string msg = Describe(obj, "");
                    if (!string.IsNullOrEmpty(msg))
                        return msg;
                }
            }
            catch
            {
                // 不是 JSON：不猜内容，走兜底
            }
            return fallback ?? "";
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            try { _http.Dispose(); } catch { /* 登录用的 Client / Handler 释放失败没有补救动作，Dispose 不应抛。 */ }
            try { _handler.Dispose(); } catch { /* 同上：Handler 释放失败无补救。 */ }
        }
    }

    /// <summary>迅雷要求安全验证（滑块/人工审核）时抛出。</summary>
    public sealed class XunleiVerificationRequiredException : Exception
    {
        public XunleiVerificationRequiredException(string message) : base(message) { }
    }
}
