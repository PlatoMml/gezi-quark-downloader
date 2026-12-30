// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Text.RegularExpressions;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Core.Support;

namespace GeZi.Providers.Shared
{
    /// <summary>多网盘分享链接识别器。 职责只有一件事：**从一段粘贴进来的文本里判断是哪个网盘、分享 ID 是什么、提取码是什么**。</summary>
    public static class PanUrlParser
    {
        // ---- 各网盘的域名特征 ----
        // 用 host 判断而不是整串包含，避免 "quark.cn.evil.com" 这类伪装被误判。
        private static readonly Regex QuarkHost =
            new Regex(@"^(?:[\w-]+\.)*quark\.cn$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex UcHost =
            new Regex(@"^(?:[\w-]+\.)*uc\.cn$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex AliyunHost =
            new Regex(@"^(?:[\w-]+\.)*(?:aliyundrive\.com|alipan\.com)$",
                RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex XunleiHost =
            new Regex(@"^(?:[\w-]+\.)*xunlei\.com$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex C139Host =
            new Regex(@"^(?:[\w-]+\.)*(?:yun\.139\.com|caiyun\.139\.com)$",
                RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex Pan115Host =
            new Regex(@"^(?:[\w-]+\.)*(?:115\.com|115cdn\.com|115rc\.com|anxia\.com)$",
                RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex TianyiHost =
            new Regex(@"^(?:[\w-]+\.)*189\.cn$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex PikPakHost =
            new Regex(@"^(?:[\w-]+\.)*mypikpak\.com$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // 天翼分享码在 query（?code=）或 /t/{code}。
        private static readonly Regex TianyiCodeQuery =
            new Regex(@"[?&]code=([A-Za-z0-9]+)", RegexOptions.Compiled);
        private static readonly Regex TianyiCodePath =
            new Regex(@"/t/([A-Za-z0-9]+)", RegexOptions.Compiled);
        // 天翼的 code 是分享 ID，访问码在 accessCode 键 —— 不能交给通用提取码正则抢。
        private static readonly Regex TianyiAccessCode =
            new Regex(@"[?&]accessCode=([A-Za-z0-9]{1,16})", RegexOptions.Compiled);

        // 115 分享路径 /s/{share_code}（115.com / 115cdn.com / 115rc.com）；提取码在 ?password=。
        private static readonly Regex Pan115Id =
            new Regex(@"^/s/([A-Za-z0-9]+)/?$", RegexOptions.Compiled);

        // 2026-12-27：115 口令形式 https://115.com/{code}-{pwd}/（参考 YunX pan115CommandRegex）。
        private static readonly Regex Pan115Command =
            new Regex(@"^/(sw[A-Za-z0-9]{8,})-([A-Za-z0-9]{4,8})/?$", RegexOptions.Compiled);

        // ---- 分享 ID ----
        // 夸克/UC/阿里/迅雷都是 /s/{id}；id 允许字母数字下划线与短横。
        private static readonly Regex ShareId =
            new Regex(@"/s/([A-Za-z0-9_-]{4,64})", RegexOptions.Compiled);

        // 子目录 fid：/s/{id}/{fid}，fid 通常是 32 位十六进制（夸克/UC）
        private static readonly Regex StartFid =
            new Regex(@"/s/[A-Za-z0-9_-]{4,64}/([A-Za-z0-9]{16,64})", RegexOptions.Compiled);

        // 夸克/UC 的 hash 路由：/s/{id}#/list/share/{fid}
        private static readonly Regex HashStartFid =
            new Regex(@"#/list/share/([A-Za-z0-9]{16,64})(?:[/?#]|$)", RegexOptions.Compiled);

        // ---- 提取码 ----
        // 链接里的 ?pwd=xxxx
        private static readonly Regex PasscodeQuery =
            new Regex(@"[?&](?:pwd|password|passcode|pass_code|code|accessCode|p)=([A-Za-z0-9]{1,16})",
                RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // ⚠️ 负向后顾不能省：分享 ID 本身可能叫 pwd1234，
        private static readonly Regex PasscodeCn = new Regex(
            @"(?<![/A-Za-z0-9])(?:提取码|提取碼|密码|密碼|访问码|訪問碼|分享码|口令)\s*[=:：]?\s*([A-Za-z0-9]{1,16})",
            RegexOptions.Compiled);

        /// <summary>解析一段文本。识别不出网盘或分享 ID 时返回 null（调用方给"无法识别"提示）。</summary>
        public static PanShareRef Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;

            string url = ExtractFirstUrl(text);
            if (string.IsNullOrEmpty(url))
                return null;

            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
                return null;

            PanKind? kind = DetectKind(uri.Host);
            if (kind == null)
                return null;

            string shareId;
            string prePasscode = "";
            switch (kind.Value)
            {
                case PanKind.C139:
                    string lid, lpwd;
                    if (!C139.C139ShareLink.TryParse(text, out lid, out lpwd))
                        return null;
                    shareId = lid;
                    prePasscode = lpwd;
                    break;
                case PanKind.Tianyi:
                    var tm = TianyiCodeQuery.Match(uri.AbsoluteUri);
                    if (!tm.Success) tm = TianyiCodePath.Match(uri.AbsoluteUri);
                    if (!tm.Success) return null;
                    shareId = tm.Groups[1].Value;
                    var ta = TianyiAccessCode.Match(uri.Query);
                    if (ta.Success) prePasscode = ta.Groups[1].Value;
                    break;
                case PanKind.Pan115:
                    var cm = Pan115Id.Match(uri.AbsolutePath);
                    if (!cm.Success && uri.Fragment.Length > 1)
                        cm = Pan115Id.Match(uri.Fragment.TrimStart('#'));
                    if (cm.Success)
                    {
                        shareId = cm.Groups[1].Value;
                    }
                    else
                    {
                        // 2026-12-27：115 口令形式 https://115.com/{code}-{pwd}/（参考 YunX）。
                        var cc = Pan115Command.Match(uri.AbsolutePath);
                        if (!cc.Success && uri.Fragment.Length > 1)
                            cc = Pan115Command.Match(uri.Fragment.TrimStart('#'));
                        if (!cc.Success) return null;
                        shareId = cc.Groups[1].Value;
                        prePasscode = cc.Groups[2].Value;
                    }
                    break;
                default:
                    var m = ShareId.Match(uri.AbsoluteUri);
                    if (!m.Success) return null;
                    shareId = m.Groups[1].Value;
                    break;
            }

            var result = new PanShareRef
            {
                Kind = kind.Value,
                ShareId = shareId,
                RawUrl = text,
            };
            if (!string.IsNullOrEmpty(prePasscode))
                result.Passcode = prePasscode;

            // 子目录 fid（只有夸克/UC 用得上；其它网盘忽略）
            var fm = StartFid.Match(uri.AbsoluteUri);
            if (!fm.Success)
                fm = HashStartFid.Match(uri.AbsoluteUri);
            if (fm.Success)
                result.StartFid = fm.Groups[1].Value;

            // 提取码：家专属预提取优先（139 pwd / 天翼 accessCode），再查询参数、再整段文案。
            if (!result.HasPasscode)
            {
                var pm = PasscodeQuery.Match(uri.Query);
                if (pm.Success)
                {
                    result.Passcode = pm.Groups[1].Value;
                }
                else
                {
                    var cn = PasscodeCn.Match(text);
                    if (cn.Success)
                        result.Passcode = cn.Groups[1].Value;
                }
            }

            return result;
        }

        /// <summary>按域名判断网盘类型；不认识返回 null。</summary>
        /// <summary>2026-12-26（issue #17）：识别本程序不支持的网盘链接（百度网盘），用于给明确提示。</summary>
        public static bool IsUnsupportedPanLink(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string url = ExtractFirstUrl(text);
            if (string.IsNullOrEmpty(url)) return false;
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)) return false;
            string host = uri.Host ?? "";
            return Regex.IsMatch(host, @"^(?:[\w-]+\.)*baidu\.com$", RegexOptions.IgnoreCase);
        }

        public static PanKind? DetectKind(string host)
        {
            if (string.IsNullOrEmpty(host))
                return null;

            if (QuarkHost.IsMatch(host)) return PanKind.Quark;
            if (UcHost.IsMatch(host)) return PanKind.Uc;
            if (AliyunHost.IsMatch(host)) return PanKind.Aliyun;
            if (XunleiHost.IsMatch(host)) return PanKind.Xunlei;
            if (C139Host.IsMatch(host)) return PanKind.C139;
            if (Pan115Host.IsMatch(host)) return PanKind.Pan115;
            if (TianyiHost.IsMatch(host)) return PanKind.Tianyi;
            if (PikPakHost.IsMatch(host)) return PanKind.PikPak;
            return null;
        }

        /// <summary>从任意文本里抠出第一个 http(s) 链接。</summary>
        private static string ExtractFirstUrl(string text)
        {
            var m = Regex.Match(text, @"https?://[^\s""'<>，。；、）】]+", RegexOptions.IgnoreCase);
            if (m.Success)
                return m.Value.TrimEnd('.', ',', ';', ')', ']', '}');

            // 没有协议头时，按域名特征补一个（用户常直接粘 "pan.quark.cn/s/xxx"）
            var bare = Regex.Match(text,
                @"(?:[\w-]+\.)*(?:quark\.cn|uc\.cn|aliyundrive\.com|alipan\.com|xunlei\.com"
                + @"|yun\.139\.com|caiyun\.139\.com|115\.com|115cdn\.com|115rc\.com|anxia\.com"
                + @"|cloud\.189\.cn|mypikpak\.com)/[^\s""'<>，。；、）】]+",
                RegexOptions.IgnoreCase);
            if (bare.Success)
                return "https://" + bare.Value.TrimEnd('.', ',', ';', ')', ']', '}');

            return null;
        }

        /// <summary>网盘展示名。</summary>
        public static string DisplayNameOf(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Quark: return "夸克网盘";
                case PanKind.Uc: return "UC网盘";
                case PanKind.Aliyun: return "阿里云盘";
                case PanKind.Xunlei: return "迅雷云盘";
                case PanKind.C139: return "移动云盘";
                case PanKind.Pan115: return "115网盘";
                case PanKind.Tianyi: return "天翼云盘";
                case PanKind.PikPak: return "PikPak";
                default: return kind.ToString();
            }
        }
    }
}