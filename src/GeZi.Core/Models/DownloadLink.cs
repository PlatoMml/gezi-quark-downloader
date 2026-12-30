// GeZi —— 多网盘下载器 (Multi-cloud downloader)

namespace GeZi.Core.Models
{
    /// <summary>取直链接口返回的单条记录（drive 与分享下载共用）。</summary>
    public class DownloadLink
    {
        public string Fid { get; set; }
        public string DownloadUrl { get; set; }
        public string Name { get; set; }
        public long Size { get; set; }

        /// <summary>服务端返回的内容哈希；没有就为 null（完成时标记“未校验”）。</summary>
        public string Md5 { get; set; }
        public string Sha1 { get; set; }
        public string Sha256 { get; set; }

        /// <summary>「为了取这条直链而转存到自己网盘」产生的文件（或临时目录）id。</summary>
        public string StoredId { get; set; }

        /// <summary>转存后**文件本身**的 id（换链复用副本时用；目录型副本可空，回落 StoredId）。</summary>
        public string StoredFileId { get; set; }

        /// <summary>StoredId 是临时目录而不是文件（阿里）：没有 StoredFileId 时不能把它当 SavedFid。</summary>
        public bool StoredIdIsFolder { get; set; }

        /// <summary>2026-12-22：复用中转文件夹里已有副本时，该副本的 fid（不登记清理，只用于写回 SavedFid）。</summary>
        public string ReusedStoredId { get; set; }

        /// <summary>2026-12-26：取链响应头下发的下载专用 Cookie（115 直链 CDN 的 path 绑定 Cookie，约 900 秒有效）。</summary>
        public string GuestCookie { get; set; }

        /// <summary>2026-12-26：直链自带的并发上限（115 直链 URL 的 c 参数，0=不限；超过会 403「115 pmt 3-2」）。</summary>
        public int MaxConnections { get; set; }
    }
}
