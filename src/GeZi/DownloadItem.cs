// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System.Collections.Generic;
using GeZi.Core.Api;

namespace GeZi
{
    /// <summary>取直链后的下载条目（名字/大小/直链/相对目录），与分享原 fid 解耦。</summary>
    internal class DownloadItem
    {
        /// <summary>为取这条直链而转存到自己网盘的文件 id（阿里/迅雷才会填，夸克/UC 免转存恒为空）。</summary>
        public readonly List<string> StoredIds = new List<string>();

        /// <summary>上面这些转存 id 属于哪家网盘 —— 清理时必须用对客户端。</summary>
        public PanKind StoredKind;

        /// <summary>记一次转存（自动去重）。</summary>
        public void AddStored(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            if (!StoredIds.Contains(id)) StoredIds.Add(id);
        }

        public string Name;
        public long Size;
        public string Url;
        public string RelDir;

        /// <summary>取链接口返回的内容哈希；为空表示服务端没给（内部记录，不在界面显示恐慌标签）。</summary>
        public string Md5;
        public string Sha1;
        public string Sha256;

        /// <summary>文件在网盘/分享里的 fid。</summary>
        public string Fid;

        /// <summary>分享内下载用的 share_fid_token（免转存路径需要）。</summary>
        public string Token;

        /// <summary>true = 走「分享免转存」取链（需要 pwd_id + stoken + token），false = 走我的网盘取链。</summary>
        public bool FromShare;

        /// <summary>分享提取码。重解析分享（换新 stoken）时要带上。</summary>
        public string Passcode;

        /// <summary>分享进入目录 fid（普通分享为 "0"）。</summary>
        public string StartFid;

        /// <summary>文件在分享内的完整相对目录（相对 ）。</summary>
        public string ShareRelDir;

        /// <summary>原始分享链接（完整 URL）。</summary>
        public string ShareUrl;

        /// <summary>转存后的文件 fid（走「转存→取直链」时文件已在自己网盘，取链要用这个）。</summary>
        public string SavedFid;

        /// <summary>这条任务所属的**分享 id**（夸克/UC 的 pwd_id，阿里/迅雷的 share_id）。</summary>
        public string PwdId;

        /// <summary>取链用的分享 stoken（会过期；重解析后写回这里，不回写全局）。</summary>
        public string Stoken;

        /// <summary>任务所属网盘。**不要用全局 _share.Kind/_panAccount.ActiveKind 代替** —— 那两个表示"界面现在停在哪"，跟已经在跑的任务没有关系。</summary>
        public PanKind PanKind;

        /// <summary>创建任务时「这家网盘、当前这个账号」的**稳定指纹**（`ComputeAccountTag`： 夸克/UC 用 __pus，阿里/迅雷用设备号）。</summary>
        public string AccountKey;

        /// <summary>2026-12-26：取链响应头下发的下载专用 Cookie（115 直链 CDN 的 path 绑定 Cookie）。</summary>
        public string GuestCookie;

        /// <summary>2026-12-26：直链自带的并发上限（115 直链 URL 的 c 参数，0=不限）。</summary>
        public int MaxConnections;
    }
}
