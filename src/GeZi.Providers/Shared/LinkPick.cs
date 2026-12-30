// GeZi —— 多网盘下载器 (WPF/net48)

using System.Collections.Generic;
using GeZi.Core.Models;

namespace GeZi.Providers.Shared
{
    /// <summary>「从一批取链结果里挑一条能用的」。</summary>
    public static class LinkPick
    {
        /// <summary>取第一个带非空 download_url 的链；集合为空或全不可用返回 null。</summary>
        public static DownloadLink FirstUsable(IEnumerable<DownloadLink> links)
        {
            if (links == null) return null;
            foreach (var l in links)
            {
                if (l != null && !string.IsNullOrEmpty(l.DownloadUrl))
                    return l;
            }
            return null;
        }

        /// <summary>写回 SavedFid 时优先用转存副本的文件 id，不能把中转目录 id 当成文件 id。</summary>
        public static string SavedFidOf(DownloadLink link)
        {
            return link == null ? null : SavedFidOf(link.StoredFileId, link.StoredId, link.StoredIdIsFolder);
        }

        /// <summary>同上，供 RefreshedLink 等只带两个字段的调用方使用。</summary>
        public static string SavedFidOf(string storedFileId, string storedId, bool storedIdIsFolder = false)
        {
            if (!string.IsNullOrEmpty(storedFileId)) return storedFileId;
            return storedIdIsFolder ? null : storedId;
        }

        /// <summary>该登记到清理日志的转存 id：复用副本不归本任务清理；目录型副本优先用目录 id。</summary>
        public static string CleanupIdOf(DownloadLink link)
        {
            return link == null ? null : CleanupIdOf(link.StoredId, link.StoredFileId, link.ReusedStoredId);
        }

        public static string CleanupIdOf(string storedId, string storedFileId, string reusedStoredId)
        {
            if (!string.IsNullOrEmpty(storedId)) return storedId;
            if (!string.IsNullOrEmpty(reusedStoredId)) return null;
            return storedFileId;
        }
    }
}
