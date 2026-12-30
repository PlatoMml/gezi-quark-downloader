// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Xunlei;

namespace GeZi.Providers
{
    /// <summary>创建一个网盘客户端的凭证集合。</summary>
    public sealed class PanCredential
    {
        /// <summary>夸克 Cookie（.quark.cn 域）。</summary>
        public string QuarkCookie { get; set; } = "";

        /// <summary>UC 网盘 Cookie（.uc.cn 域，含 __puus）。</summary>
        public string UcCookie { get; set; } = "";

        /// <summary>阿里云盘用 refresh_token。</summary>
        public string RefreshToken { get; set; } = "";

        /// <summary>阿里云盘网页登录拿到的 access_token（与 互斥）。</summary>
        public string AccessToken { get; set; } = "";

        /// <summary>阿里云盘的设备 ID（设备签名用）。</summary>
        public string AliyunDeviceId { get; set; } = "";

        /// <summary>阿里云盘的设备私钥（64 hex secp256k1），与 成对。</summary>
        public string AliyunDevicePrivateKey { get; set; } = "";

        /// <summary>迅雷云盘用 pan_token（Authorization: Bearer）。</summary>
        public string PanToken { get; set; } = "";

        /// <summary>迅雷云盘的极验验证码 token（x-captcha-token）。</summary>
        public string CaptchaToken { get; set; } = "";

        /// <summary>迅雷云盘的设备标识（X-Device-Id）。</summary>
        public string DeviceId { get; set; } = "";

        /// <summary>2026-12-27：迅雷 App 体系（安卓协议）设备号（32 位 hex）——App 路线 captcha_sign 用。</summary>
        public string XunleiAppDeviceId { get; set; } = "";

        /// <summary>迅雷账号登录（安卓 OAuth）的 refresh_token；请求层 401 自动续期用。</summary>
        public string XunleiRefreshToken { get; set; } = "";

        /// <summary>迅雷网页登录的 refresh_token；请求层 401 自动续期用。</summary>
        public string XunleiWebRefreshToken { get; set; } = "";

        /// <summary>移动 139 网页 Cookie（含 authorization 或 auth_token+ORCHES-I-ACCOUNT-ENCRYPT）。</summary>
        public string C139Cookie { get; set; } = "";

        /// <summary>115网盘网页 Cookie（含 pan115_session）。</summary>
        public string Pan115Cookie { get; set; } = "";

        /// <summary>天翼网页 Cookie（含 COOKIE_LOGIN_USER 或 LOGIN_USER）。</summary>
        public string TianyiCookie { get; set; } = "";

        /// <summary>PikPak refresh_token（pprt: 前缀串）。</summary>
        public string PikPakRefreshToken { get; set; } = "";

        /// <summary>PikPak 设备指纹（32 hex，登录时生成并永久保存）。</summary>
        public string PikPakDeviceId { get; set; } = "";

        public bool HasAny
        {
            get
            {
                return !string.IsNullOrEmpty(QuarkCookie)
                    || !string.IsNullOrEmpty(UcCookie)
                    || !string.IsNullOrEmpty(RefreshToken)
                    || !string.IsNullOrEmpty(AccessToken)
                    || !string.IsNullOrEmpty(PanToken)
                    || !string.IsNullOrEmpty(XunleiRefreshToken)
                    || !string.IsNullOrEmpty(XunleiWebRefreshToken)
                    || !string.IsNullOrEmpty(C139Cookie)
                    || !string.IsNullOrEmpty(Pan115Cookie)
                    || !string.IsNullOrEmpty(TianyiCookie)
                    || !string.IsNullOrEmpty(PikPakRefreshToken);
            }
        }
    }

    /// <summary>网盘客户端注册表：把"网盘种类"映射到"具体实现"，并集中声明能力。</summary>
    public static class PanProviderRegistry
    {
        /// <summary>所有支持的网盘（顺序即 UI 展示顺序）。</summary>
        public static readonly PanKind[] All =
        {
            PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
            PanKind.C139, PanKind.Pan115, PanKind.Tianyi, PanKind.PikPak,
        };

        /// <summary>创建指定网盘的客户端。凭证不足时不抛异常 —— 客户端自己会报告 为 false，由 UI 引导登录。</summary>
        public static IPanProvider Create(PanKind kind, PanCredential cred)
        {
            if (cred == null)
                cred = new PanCredential();

            switch (kind)
            {
                case PanKind.Uc:
                    return new UcDriveClient(cred.UcCookie);

                case PanKind.Aliyun:
                    // 阿里有两条登录路线：refresh_token（可续期）与网页 access_token（约 2 小时）。
                    // 两者都要传进去，客户端自己按有没有 refresh_token 决定续期策略。
                    return new AliyunClient(cred.RefreshToken, null, null, cred.AccessToken,
                                            cred.AliyunDeviceId, cred.AliyunDevicePrivateKey);

                case PanKind.Xunlei:
                    return new XunleiClient(cred.PanToken, cred.CaptchaToken, null, cred.DeviceId,
                        null, cred.XunleiRefreshToken, cred.XunleiWebRefreshToken,
                        cred.XunleiAppDeviceId);

                case PanKind.Quark:
                    // 夸克复用已验证的 QuarkClient，用适配器接入统一接口（不重写网络逻辑）。
                    // 注意用 QuarkCookie 而不是 UcCookie —— 两者是不同的登录态。
                    return new QuarkProviderAdapter(cred.QuarkCookie);

                case PanKind.C139:
                    return new C139.C139Client(cred.C139Cookie);

                case PanKind.Pan115:
                    return new Pan115.Pan115Client(cred.Pan115Cookie);

                case PanKind.Tianyi:
                    return new Tianyi.TianyiClient(cred.TianyiCookie);

                case PanKind.PikPak:
                    return new PikPak.PikPakClient(cred.PikPakRefreshToken, cred.PikPakDeviceId);

                default:
                    throw new ArgumentOutOfRangeException("kind");
            }
        }

        /// <summary>各网盘的能力声明（不需要创建客户端即可查询，UI 可用来预置界面）。</summary>
        public static PanCapabilities CapabilitiesOf(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Quark:
                    return new PanCapabilities
                    {
                        TransferFree = true,
                        NeedsCaptcha = false,
                        NeedsSignature = false,
                        SupportsPasscode = true,
                        SupportsSubFolder = true,
                        RequiresLogin = true,
                        Note = "本项目的主力网盘，取链链路已长期验证。",
                    };
                case PanKind.Uc:
                    return new PanCapabilities
                    {
                        TransferFree = true,
                        NeedsCaptcha = false,
                        NeedsSignature = false,
                        SupportsPasscode = true,
                        SupportsSubFolder = true,
                        RequiresLogin = true,
                        Note = "与夸克同一套后端；免转存取链只需登录 Cookie（__puus）。",
                    };
                case PanKind.Aliyun:
                    return new PanCapabilities
                    {
                        TransferFree = true,
                        NeedsCaptcha = false,
                        NeedsSignature = false,
                        SupportsPasscode = true,
                        SupportsSubFolder = true,
                        RequiresLogin = true,
                        Note = "用 refresh_token 鉴权；受账号等级与分享者设置限制。",
                    };
                case PanKind.Xunlei:
                    return new PanCapabilities
                    {
                        TransferFree = true,
                        NeedsCaptcha = true,
                        NeedsSignature = false,
                        SupportsPasscode = true,
                        SupportsSubFolder = true,
                        RequiresLogin = true,
                        Note = "取直链需要极验验证码 token —— 客户端会自动申请，无需用户手动操作；"
                             + "分享文件需先转存到自己的网盘再取链，取完立即清理。",
                    };
                case PanKind.C139:
                    return new PanCapabilities
                    {
                        TransferFree = true,
                        NeedsCaptcha = false,
                        NeedsSignature = true,
                        SupportsPasscode = true,
                        SupportsSubFolder = true,
                        RequiresLogin = true,
                        Note = "网页 Cookie 登录；分享走 dlFromOutLinkV3 免转存取链；直链为 OBS 预签名约 900 秒。",
                    };
                case PanKind.Pan115:
                    return new PanCapabilities
                    {
                        TransferFree = true,
                        NeedsCaptcha = false,
                        NeedsSignature = false,
                        SupportsPasscode = true,
                        SupportsSubFolder = true,
                        RequiresLogin = true,
                        Note = "网页 Cookie 登录（UID/CID/SEID）；分享默认先转存到临时文件夹再取链，容量不足时降级免转存直链（proapi app/share/downurl）；自有盘走电脑端加密 downurl。",
                    };
                case PanKind.Tianyi:
                    return new PanCapabilities
                    {
                        TransferFree = false,
                        NeedsCaptcha = false,
                        NeedsSignature = true,
                        SupportsPasscode = true,
                        SupportsSubFolder = true,
                        RequiresLogin = true,
                        Note = "首期网页 Cookie 导入登录；分享必须临时转存再取链，取完立即清理。",
                    };
                case PanKind.PikPak:
                    return new PanCapabilities
                    {
                        TransferFree = false,
                        NeedsCaptcha = true,
                        NeedsSignature = true,
                        SupportsPasscode = true,
                        SupportsSubFolder = true,
                        RequiresLogin = true,
                        Note = "账密登录（设备指纹+captcha 签名）；分享必须 restore 转存；境外接口需网络可达。",
                    };
                default:
                    return new PanCapabilities();
            }
        }

        /// <summary>需要哪些凭证字段（UI 据此显示对应的输入框）。</summary>
        public static string CredentialHint(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Quark:
                case PanKind.Uc:
                    return "登录 Cookie（含 __puus）";
                case PanKind.Aliyun:
                    return "refresh_token（阿里云盘开放平台/网页登录后取得）";
                case PanKind.Xunlei:
                    return "pan_token + x-captcha-token（后者需在浏览器过完滑块验证）";
                case PanKind.C139:
                    return "网页登录 Cookie（yun.139.com，含 authorization）";
                case PanKind.Pan115:
                    return "网页登录 Cookie（115.com，含 UID/CID/SEID）";
                case PanKind.Tianyi:
                    return "网页登录 Cookie（cloud.189.cn，含 COOKIE_LOGIN_USER）";
                case PanKind.PikPak:
                    return "账密登录（自动换 refresh_token 与设备指纹）";
                default:
                    return "";
            }
        }
    }
}