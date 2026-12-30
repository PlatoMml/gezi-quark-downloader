// GeZi —— 多网盘下载器 (WPF/net48)

using System;
using System.Collections.Generic;
using GeZi.Core.Api;
using GeZi.Providers.Quark;

namespace GeZi
{
    /// <summary>「当前登录的是谁」这一簇状态（2026-12-05 从宿主收口出来）：当前客户端、 四家的缓存实例、当前账号属于哪家、登录是否过期、每家的实测结果与容量显示态。</summary>
    internal sealed class PanAccount
    {
        public QuarkClient Client { get; set; }


        /// <summary>四家网盘**已经登录过**的客户端实例，按网盘存放 —— 切走时不销毁，切回来直接复用。</summary>
        public Dictionary<PanKind, QuarkClient> QuarkCache { get; } = new Dictionary<PanKind, QuarkClient>();


        /// <summary>阿里 / 迅雷的已登录实例缓存（理由同 ）。</summary>
        public Dictionary<PanKind, IPanProvider> ProviderCache { get; } = new Dictionary<PanKind, IPanProvider>();


        /// <summary>启动时那次自动登录的任务（可能是 null：没有保存的 Cookie 时不会启动）。</summary>
        public System.Threading.Tasks.Task StartupLoginTask { get; set; }


        /// <summary>**当前登录的账号属于哪个网盘**（账号卡片、「我的网盘」都跟着它走）。</summary>
        public PanKind ActiveKind { get; set; } = PanKind.Quark;


        /// <summary>阿里 / 迅雷的**自有网盘**客户端（当前账号那一家）。</summary>
        public IPanProvider OwnProvider { get; set; }


        /// <summary>登录是否已被判定为失效（失效后停止刷容量/心跳，等用户重新登录）。</summary>
        public bool LoginExpired { get; set; }


        /// <summary>上次把续期后的 Cookie 落盘的时刻（UTC）。</summary>
        public DateTime LastCookiePersistUtc { get; set; } = DateTime.MinValue;


        /// <summary>四家网盘「各自都能用」的实测结果（只记成功，见 ValidatePanSessionsAsync）。</summary>
        public Dictionary<PanKind, bool> PanLive { get; } = new Dictionary<PanKind, bool>();


        /// <summary>实测通过时拿到的昵称（四家各一份）。</summary>
        public Dictionary<PanKind, string> PanNick { get; } = new Dictionary<PanKind, string>();

        /// <summary>实测/登录拿到的头像（按网盘各一份，绝不跨家复用）。</summary>
        public Dictionary<PanKind, string> PanAvatar { get; } = new Dictionary<PanKind, string>();

        /// <summary>昵称/头像缓存对应的账号稳定标识（按网盘各一份）。</summary>
        public Dictionary<PanKind, string> PanAccountKey { get; } = new Dictionary<PanKind, string>();


        /// <summary>四家各自网盘的容量（已用 / 总量）。</summary>
        public Dictionary<PanKind, long> PanUsed { get; } = new Dictionary<PanKind, long>();

        public Dictionary<PanKind, long> PanTotal { get; } = new Dictionary<PanKind, long>();

        /// <summary>这家网盘的凭证**过期了、但可以自动续**（阿里/迅雷）。</summary>
        public HashSet<PanKind> PanNeedRenew { get; } = new HashSet<PanKind>();
        public bool PanLiveValidating { get; set; }

        /// <summary>2026-12-30：已排期 300ms 后的全量校验，避免启动/登录连续两次 SyncLoginPageState 各排一次导致整轮校验跑两遍。</summary>
        public bool PanLiveScheduled { get; set; }

        public bool PanLiveDone { get; set; }

        /// <summary>2026-12-26：校验进行中又收到校验请求 → 本轮结束后补跑一次（旧版直接丢弃，导致全部停在「凭证已保存」）。</summary>
        public bool PanLiveRetryPending { get; set; }
    }
}
