// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using GeZi.Core.Api;

namespace GeZi.Core.Support
{
    /// <summary>降速时该做什么动作（2026-11-22，用户原话「不同的网盘有不同策略」）。</summary>
    public enum SlowHealAction
    {
        /// <summary>不换链：本网盘的限速来自**单台 CDN 主机**或**单 IP 总带宽**， 换一条链只是换签名，服务端配额一分不多 —— 换了纯属空转。</summary>
        None = 0,

        /// <summary>热切换直链 + 让活跃分片重连：本网盘的多条直链可能落在**不同节点**， 换一条确实有机会换到给得多的那台。</summary>
        HotSwitchLink = 1,
    }

    /// <summary>各网盘的「降速自愈」策略表。</summary>
    public static class PanHealPolicy
    {
        /// <summary>这个网盘掉速时该做什么。</summary>
        /// <summary>这个网盘掉速时该做什么（带用户开关）。</summary>
        public static SlowHealAction ActionFor(int panKind, bool speedHealEnabled)
        {
            return speedHealEnabled ? ActionFor(panKind) : SlowHealAction.None;
        }

        public static SlowHealAction ActionFor(int panKind)
        {
            // 2026-11-22 二轮：四家统一换链。None 留按网盘关（现无人走）；轮换有效，换完须连接跟上。
            return SlowHealAction.HotSwitchLink;
        }

        /// <summary>2026-12-28：不再按网盘写死绝对掉速线；返回 0 表示由任务自身基线/相对下降判断。</summary>
        public static double FloorBpsFor(int panKind)
        {
            return 0;
        }

        /// <summary>日志用：为什么这家不做换链（说明给用户看，避免以为程序卡了）。</summary>
        public static string ReasonFor(int panKind)
        {
            switch (panKind)
            {
                case (int)PanKind.Uc:
                    return "UC 单 IP 总带宽 7~8 MB/s";
                case (int)PanKind.Aliyun:
                    return "阿里单 IP 约 2.5 MB/s 硬限速";
                case (int)PanKind.Xunlei:
                    return "迅雷并发封 16，超了会大面积 503";
                case (int)PanKind.C139:
                    return "移动 139 为 OBS 预签名直链，未见单 IP 硬限速";
                case (int)PanKind.Pan115:
                    return "115网盘非会员限速，加连接无效";
                case (int)PanKind.Tianyi:
                    return "天翼签名 CDN，限速随账号等级";
                case (int)PanKind.PikPak:
                    return "PikPak 非会员限速且境外链路延迟高";
                default:
                    return "夸克按连接限速，加连接线性有效";
            }
        }
    }
}
