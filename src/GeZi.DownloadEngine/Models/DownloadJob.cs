// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Core.Support;

namespace GeZi.DownloadEngine
{
    /// <summary>一个下载任务：URL + 目标路径 + 独立取消/暂停令牌。</summary>
    public class DownloadJob
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "";
        public string Url { get; set; } = "";

        /// <summary>这条 是**什么时候取到的**（UTC）。</summary>
        public DateTime UrlIssuedUtc { get; set; }

        /// <summary>这条直链**自身声明的**过期时刻（Unix 秒，取自 URL 里的 Expires）；null = URL 没写。</summary>
        public long? UrlExpiresUnix { get; set; }

        public string Dest { get; set; } = "";

        /// <summary>本次任务实际采用的落盘方式：0 = 顺序写，1 = 共写，-1 = 还没决定。</summary>
        public int ResolvedStorageMode { get; set; } = -1;
        public string Cookie { get; set; } = "";

        /// <summary>取「当前最新 Cookie」的回调（可选，宿主注入）。</summary>
        public Func<string> CookieProvider { get; set; }

        /// <summary>下载请求的 Referer。</summary>
        public string Referer { get; set; }

        /// <summary>下载请求的 User-Agent。</summary>
        public string UserAgent { get; set; }

        /// <summary>下载请求的 Origin。</summary>
        public string Origin { get; set; }

        /// <summary>降速自愈（速度掉到线以下就换一条直链、让连接重连）是否允许。</summary>
        public bool EnableSpeedHeal { get; set; } = true;

        /// <summary>0 表示用默认线程数。</summary>
        public int Threads { get; set; } = 0;

        /// <summary>2026-12-26：直链自带的并发上限（115 直链 URL 的 c 参数，0=不限）。</summary>
        public int MaxConnections { get; set; } = 0;

        /// <summary>本任务的总速上限（字节/秒）。</summary>
        public long MaxTotalSpeedBytes { get; set; } = 0;

        /// <summary>网盘列表里声明的文件大小（0 = 未知）。</summary>
        public long ExpectedSize { get; set; }

        /// <summary>内容哈希（取链接口有就带；没有则完成时标记“未校验”）。</summary>
        public string Md5 { get; set; }
        public string Sha1 { get; set; }
        public string Sha256 { get; set; }

        /// <summary>分片/续传元数据的根目录覆盖。</summary>
        public string PartsRoot { get; set; }

        /// <summary>2026-11-04 新增：**源文件指纹**，用于识别「同一目标路径换成了另一个源文件」。</summary>
        public string SourceKey { get; set; }

        /// <summary>UI 提示回调（限速/恢复时用，宿主注入；可为 null）。</summary>
        public Action<string> Notice { get; set; }

        /// <summary>重新获取本文件直链的回调。</summary>
        public Func<CancellationToken, Task<string>> LinkRefresher { get; set; }

        /// <summary>备用直链（同一文件的另外几条独立直链）。</summary>
        public IList<string> AlternateUrls { get; set; }

        /// <summary>降速自愈时一次性重取全部直链（主链 = 返回列表的第 0 条）。</summary>
        public Func<CancellationToken, Task<IList<string>>> AlternateUrlsRefresher { get; set; }

        /// <summary>为 true 时，失败文案**不再承诺"可续传"**。</summary>
        public bool ResumeCannotRefresh { get; set; }

        /// <summary>这个网盘能承受的最大并发连接数（0 = 不限，按全局预算均分）。</summary>
        public int MaxParallelCount { get; set; }

        /// <summary>源文件所在网盘（Quark=0 / Uc=1 / Aliyun=2 / Xunlei=3）。</summary>
        public int PanKind { get; set; }

        /// <summary>严格校验（下载完成后全量哈希比对）。</summary>
        public bool StrictVerify { get; set; }

        /// <summary>下载数据面的额外请求头（Sec-Ch-Ua / Sec-Fetch-* / Accept-Language 等）。</summary>
        public Dictionary<string, string> ExtraHeaders { get; set; }

        /// <summary>这个网盘的「慢连接」绝对下限（字节/秒）。</summary>
        public long SlowFloorBps { get; set; }

        /// <summary>续传上下文（可选）。由 UI 层在创建任务时填好，用于把该任务写进 「未完成任务」持久化记录，使程序重启后能**不依赖界面上下文**地重取直链续传。</summary>
        public PendingInfo Pending { get; set; }

        /// <summary>为 true 时，这个任务**不会**被写进「未完成任务」持久化记录 （重启后不会提示续传）。</summary>
        public bool SkipPersist { get; set; }

        /// <summary>🚨 2026-11-07：用户右键「删除并移除」时置 true。</summary>
        public volatile bool DeleteAndRemoveRequested;

        public CancellationTokenSource Cancel { get; } = new CancellationTokenSource();
        public PauseToken Pause { get; } = new PauseToken();

        public void CancelJob() { try { Cancel.Cancel(); } catch { /* 取消令牌的回调由外部注册，任一回调抛异常都会让 Cancel 抛 AggregateException；取消已经生效，不能因此让删除流程失败。 */ } }
        public void PauseJob() => Pause.Pause();
        public void ResumeJob() => Pause.Resume();
    }

    /// <summary>一个下载任务的「续传上下文」—— 让任务能在程序重启后被重新取链并续下。</summary>
    public class PendingInfo
    {
        /// <summary>分享的 pwd_id（分享模式才有）。</summary>
        public string PwdId { get; set; }
        /// <summary>分享的 stoken（分享模式才有）。</summary>
        public string Stoken { get; set; }
        /// <summary>提取码；无码为空。</summary>
        public string Passcode { get; set; }
        /// <summary>网盘文件 fid（所有模式都有）。</summary>
        public string Fid { get; set; }
        /// <summary>分享内文件的 share fid token（分享模式才有）。</summary>
        public string Token { get; set; }
        /// <summary>是否来自分享（否则为"我的网盘"）。</summary>
        public bool FromShare { get; set; }

        /// <summary>来源网盘（0 = 夸克）。</summary>
        public int PanKind { get; set; }

        /// <summary>这条任务属于**哪个账号**的指纹（见 AccountStore.StableCookieFingerprint）。</summary>
        public string AccountTag { get; set; }
        /// <summary>相对目录（含尾部分隔符时也算合法），用于重建目标路径。</summary>
        public string RelDir { get; set; }
        /// <summary>分享进入目录 fid（带 fid 的分享链接才有意义，普通分享是 "0"）。</summary>
        public string StartFid { get; set; }
        /// <summary>文件在分享内的完整相对目录（相对 ）。</summary>
        public string ShareRelDir { get; set; }
        /// <summary>目标文件完整路径。</summary>
        public string Dest { get; set; }
        /// <summary>文件总大小（0 = 未知）。</summary>
        public long Size { get; set; }

        /// <summary>内容哈希；跨重启续传后仍用同一组期望值校验。</summary>
        public string Md5 { get; set; }
        public string Sha1 { get; set; }
        public string Sha256 { get; set; }

        /// <summary>原始分享链接（完整 URL）。</summary>
        public string ShareUrl { get; set; }

        /// <summary>转存后的文件 fid（「转存→取直链」时取链要用这个）。</summary>
        public string SavedFid { get; set; }

        /// <summary>是否具备重取链所需的全部信息。</summary>
        public bool CanResume
        {
            get
            {
                return GeZi.Core.Models.ResumePolicy.CanResume(
                    Dest, Fid, FromShare, Token, PwdId, Stoken, PanKind);
            }
        }
    }
}
