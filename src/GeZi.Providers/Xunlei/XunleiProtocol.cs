// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Security.Cryptography;
using System.Text;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Core.Support;

namespace GeZi.Providers.Xunlei
{
    /// <summary>迅雷账号登录协议里那几个"必须算对否则一律失败"的签名。</summary>
    public static class XunleiProtocol
    {
        /// <summary>网页登录凭据打包后的前缀。</summary>
        public const string RecordPrefix = "xlrec:";


        /// <summary>判断一段文本是不是打包记录（区分"裸 token"与"记录"）。</summary>
        public static bool IsRecord(string text)
        {
            return !string.IsNullOrEmpty(text)
                && text.StartsWith(RecordPrefix, StringComparison.Ordinal);
        }

        /// <summary>把网页登录拿到的 5 个字段打包成一条记录（空字段保留占位）。</summary>
        public static string BuildRecord(string accessToken, string refreshToken,
            string sub, string deviceId, string captchaToken)
        {
            return BuildRecord(accessToken, refreshToken, sub, deviceId, captchaToken, "");
        }

        /// <summary>把网页/账号登录的字段打包成一条记录；第 6 段是账号登录的 refresh_token（旧记录没有该段）。</summary>
        public static string BuildRecord(string accessToken, string refreshToken,
            string sub, string deviceId, string captchaToken, string appRefreshToken)
        {
            string head = RecordPrefix
                + Clean(accessToken) + "|"
                + Clean(refreshToken) + "|"
                + Clean(sub) + "|"
                + Clean(deviceId) + "|"
                + Clean(captchaToken);
            string app = Clean(appRefreshToken);
            return app.Length == 0 ? head : head + "|" + app;
        }

        /// <summary>拆开打包记录。不是记录（例如用户手动粘贴的裸 token）时返回 false， 由调用方按裸 token 处理。</summary>
        public static bool TryParseRecord(string text, out string accessToken,
            out string refreshToken, out string sub, out string deviceId, out string captchaToken)
        {
            string ignored;
            return TryParseRecord(text, out accessToken, out refreshToken, out sub,
                out deviceId, out captchaToken, out ignored);
        }

        /// <summary>拆开打包记录（含第 6 段账号登录 refresh_token；旧记录该段为空）。</summary>
        public static bool TryParseRecord(string text, out string accessToken,
            out string refreshToken, out string sub, out string deviceId, out string captchaToken,
            out string appRefreshToken)
        {
            accessToken = "";
            refreshToken = "";
            sub = "";
            deviceId = "";
            captchaToken = "";
            appRefreshToken = "";

            if (!IsRecord(text))
                return false;

            string body = text.Substring(RecordPrefix.Length);
            string[] parts = body.Split('|');
            if (parts.Length > 0) accessToken = parts[0];
            if (parts.Length > 1) refreshToken = parts[1];
            if (parts.Length > 2) sub = parts[2];
            if (parts.Length > 3) deviceId = parts[3];
            if (parts.Length > 4) captchaToken = parts[4];
            if (parts.Length > 5) appRefreshToken = parts[5];
            return true;
        }

        /// <summary>把网页设备号（wdi10.&lt;64hex&gt; / div101.&lt;64hex&gt;）或 App 设备号归一成 32 位小写 hex；认不出返回 null。</summary>
        public static string NormalizeDeviceId(string value)
        {
            if (string.IsNullOrEmpty(value))
                return null;
            string d = value.Trim();
            if (d.Length == 0)
                return null;
            int dot = d.IndexOf('.');
            if (dot > 0 && d.Length > 32)
                d = d.Substring(dot + 1);
            if (d.Length > 32)
                d = d.Substring(0, 32);
            d = d.ToLowerInvariant();
            return IsIdentifier(d) ? d : null;
        }

        /// <summary>从 access_token 的 JWT payload 里取 aud（client_id）；不是 JWT 或没有 aud 返回空串。</summary>
        public static string ReadJwtAudience(string token)
        {
            try
            {
                string t = token ?? "";
                int d1 = t.IndexOf('.');
                if (d1 < 0) return "";
                int d2 = t.IndexOf('.', d1 + 1);
                if (d2 < 0) return "";
                string payload = t.Substring(d1 + 1, d2 - d1 - 1)
                    .Replace('-', '+').Replace('_', '/');
                int pad = payload.Length % 4;
                if (pad == 2) payload += "==";
                else if (pad == 3) payload += "=";
                string json = Encoding.UTF8.GetString(Convert.FromBase64String(payload));
                var obj = PanJson.Deserialize(json);
                string aud = PanJson.AsString(PanJson.Get(obj, "aud"));
                if (!string.IsNullOrEmpty(aud))
                    return aud;
                var arr = PanJson.AsArray(PanJson.Get(obj, "aud"));
                if (arr != null && arr.Length > 0)
                    return PanJson.AsString(arr[0]) ?? "";
            }
            catch
            {
                // 非 JWT / 编码异常：调用方按未知处理。
            }
            return "";
        }

        /// <summary>当前 pan_token 是否网页登录签发（aud = 网页 client_id）。</summary>
        public static bool IsWebToken(string token)
        {
            return string.Equals(ReadJwtAudience(token), XunleiConstants.WebClientId,
                StringComparison.Ordinal);
        }

        /// <summary>当前 pan_token 是否账号登录签发（aud = App client_id）。</summary>
        public static bool IsAppToken(string token)
        {
            return string.Equals(ReadJwtAudience(token), XunleiConstants.AppClientId,
                StringComparison.Ordinal);
        }

        /// <summary>去掉会破坏打包格式的字符（换行与分隔符本身）。</summary>
        private static string Clean(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "";
            return value.Replace("|", "").Replace("\r", "").Replace("\n", "").Trim();
        }

        /// <summary>生成一个 32 位小写 hex 标识（设备 id / peer id 都用它）。</summary>
        public static string NewIdentifier()
        {
            var bytes = new byte[16];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(bytes);

            var sb = new StringBuilder(32);
            foreach (var b in bytes)
                sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        /// <summary>设备标识是否合法（32 位**小写** hex）—— 用于校验存下来的旧值。</summary>
        public static bool IsIdentifier(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length != 32)
                return false;

            foreach (var c in value)
            {
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                if (!hex)
                    return false;
            }
            return true;
        }

        /// <summary>设备签名："div101." + id + md5(sha1(id + 包名 + 固定盐))，固定 71 字符。</summary>
        public static string DeviceSign(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId))
                throw new ArgumentException("设备标识不能为空。", "deviceId");

            string inner = deviceId + XunleiConstants.AppPackageName + XunleiConstants.DeviceSignSalt;
            string sha1Hex = Sha1Hex(inner);
            return "div101." + deviceId + Md5Hex(sha1Hex);
        }

        /// <summary>验证码签名：以 clientId+version+包名+设备id+时间戳 为种子， 按固定顺序对 10 个盐逐轮 md5，最后加 "1." 前缀。</summary>
        public static string CaptchaSign(string deviceId, string timestamp)
        {
            if (string.IsNullOrEmpty(deviceId))
                throw new ArgumentException("设备标识不能为空。", "deviceId");
            if (string.IsNullOrEmpty(timestamp))
                throw new ArgumentException("时间戳不能为空。", "timestamp");

            string digest = XunleiConstants.AppClientId + XunleiConstants.AppVersion
                          + XunleiConstants.AppPackageName + deviceId + timestamp;

            foreach (var salt in XunleiConstants.CaptchaSalts)
                digest = Md5Hex(digest + salt);

            return "1." + digest;
        }

        /// <summary>当前毫秒时间戳字符串（captcha_sign 用的就是它）。</summary>
        public static string NowTimestamp()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        }

        /// <summary>登录请求体的公共字段。每次请求都要重新生成 sequenceNo， 复用同一个值会被服务端判重。</summary>
        public static System.Collections.Generic.Dictionary<string, object> BaseBody(
            string deviceId, string sdkVersion, string creditKey = "")
        {
            return new System.Collections.Generic.Dictionary<string, object>
            {
                { "protocolVersion", "301" },
                { "sequenceNo", (10000000 + NextInt(89999999)).ToString() },
                { "platformVersion", "10" },
                { "isCompressed", "0" },
                { "appid", "40" },
                { "clientVersion", XunleiConstants.AppVersion },
                { "peerID", PeerIdFor(deviceId) },
                { "appName", "ANDROID-" + XunleiConstants.AppPackageName },
                { "sdkVersion", sdkVersion },
                { "devicesign", DeviceSign(deviceId) },
                { "netWorkType", "WIFI" },
                { "providerName", "NONE" },
                { "deviceModel", "M2004J7AC" },
                { "deviceName", "Xiaomi_M2004j7ac" },
                { "OSVersion", "12" },
                { "creditkey", creditKey ?? "" },
                { "hl", "zh-CN" },
            };
        }

        /// <summary>peerID。参考实现里它和设备 id 是两个独立的随机值， 这里由设备 id 派生 —— 结果同样是 32 位 hex，且不需要多存一个字段。</summary>
        public static string PeerIdFor(string deviceId)
        {
            return Md5Hex("gezi-peer:" + (deviceId ?? ""));
        }

        private static int NextInt(int maxExclusive)
        {
            // 用加密随机源，避免多个实例同时启动时 sequenceNo 撞车。
            var bytes = new byte[4];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(bytes);
            return (int)(BitConverter.ToUInt32(bytes, 0) % (uint)maxExclusive);
        }

        private static string Sha1Hex(string value)
        {
            using (var sha1 = SHA1.Create())
            {
                byte[] hash = sha1.ComputeHash(Encoding.UTF8.GetBytes(value));
                return ToHex(hash);
            }
        }

        private static string Md5Hex(string value)
        {
            using (var md5 = MD5.Create())
            {
                byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(value));
                return ToHex(hash);
            }
        }

        private static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes)
                sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }
}
