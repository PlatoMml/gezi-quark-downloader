// GeZi —— 多网盘下载器 (WPF/net48)

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Providers.Shared;

namespace GeZi
{
    /// <summary>转存清理要用到的宿主能力（只有这四样，接口故意开得很小）。</summary>
    internal interface IStoredCleanupHost
    {
        /// <summary>按网盘取一个可用客户端（当前实例 / 缓存 / 临时新建）；拿不到返回 null。</summary>
        IPanProvider ResolveProvider(PanKind kind);

        /// <summary>至少一家网盘已登录 —— 启动兜底清扫的前提。</summary>
        bool IsLoggedInAny { get; }

        /// <summary>用户是否开着「下载完成后自动清理转存文件」。</summary>
        bool AutoClean { get; }

        /// <summary>写 [详细] 日志（清理是收尾工作，失败只能记日志，不能抛）。</summary>
        void LogDetail(string msg);
    }

    /// <summary>「为了取链而转存」的临时副本清理（2026-12-05 从 MainWindow.Cleanup.cs 收口出来）。</summary>
    internal sealed class StoredCleanupService
    {
        private readonly IStoredCleanupHost _host;

        public StoredCleanupService(IStoredCleanupHost host)
        {
            _host = host;
        }

        /// <summary>待清理记录，形如 "2|fileId"（前段是 PanKind 的整数值）。</summary>
        private readonly HashSet<string> _storedJournal =
            new HashSet<string>(StringComparer.Ordinal);

        private bool _storedJournalLoaded;

        /// <summary>「GeZi.cleanup.txt 读失败」标志：为 true 时**一律不写回**，避免空集合抹掉崩溃恢复记录。</summary>
        private bool _storedJournalLoadFailed;
        private bool _storedSweepStarted;

        /// <summary>目标路径 → 下载条目。</summary>
        private readonly Dictionary<string, DownloadItem> _itemByDest =
            new Dictionary<string, DownloadItem>(StringComparer.OrdinalIgnoreCase);

        /// <summary>登记「这个目标路径对应哪个下载条目」，供终态清理反查。</summary>
        public void TrackItemForDest(string dest, DownloadItem item)
        {
            if (string.IsNullOrEmpty(dest) || item == null) return;
            _itemByDest[dest] = item;
        }

        private static string StoredJournalPath
        {
            get
            {
                string dir = null;
                try { dir = Path.GetDirectoryName(typeof(StoredCleanupService).Assembly.Location); }
                catch
                {
                    // 单文件发布或影子复制时 Assembly.Location 可能为空或抛异常，下一行立刻退回 AppDomain.CurrentDomain.BaseDirectory，日志路径始终有值。
                }
                if (string.IsNullOrEmpty(dir)) dir = AppDomain.CurrentDomain.BaseDirectory;
                return Path.Combine(dir ?? ".", "GeZi.cleanup.txt");
            }
        }

        private static string StoredRecord(PanKind kind, string id)
        {
            return ((int)kind).ToString() + "|" + id;
        }

        private void LoadStoredJournal()
        {
            if (_storedJournalLoaded) return;
            _storedJournalLoaded = true;
            try
            {
                if (!File.Exists(StoredJournalPath)) return;
                foreach (string line in File.ReadAllLines(StoredJournalPath, Encoding.UTF8))
                {
                    string s = (line ?? "").Trim();
                    if (s.Length > 2 && s.IndexOf('|') > 0)
                        _storedJournal.Add(s);
                }
            }
            catch (Exception ex)
            {
                // 读失败绝不能当成「没有记录」：置标志后 SaveStoredJournal 直接返回，
                // 否则下一次 NoteStored 会用空集合重写文件，把历史崩溃恢复记录永久抹掉。
                _storedJournalLoadFailed = true;
                _host.LogDetail("[转存] 恢复日志读取失败，本次运行不写回（避免覆盖原记录）: "
                    + ex.GetType().Name + " " + ex.Message);
            }
        }

        private void SaveStoredJournal()
        {
            // 读失败过就别写：手上的 _storedJournal 不完整，写回等于删记录（见 LoadStoredJournal）。
            if (_storedJournalLoadFailed) return;
            try
            {
                if (_storedJournal.Count == 0)
                {
                    if (File.Exists(StoredJournalPath)) File.Delete(StoredJournalPath);
                    return;
                }
                var sb = new StringBuilder();
                foreach (string rec in _storedJournal) sb.AppendLine(rec);
                WriteJournalShared(StoredJournalPath, sb.ToString());
            }
            catch (Exception ex)
            {
                // 写失败时这次转存只留在内存：崩溃/强杀后启动清扫找不到它，云端会留下无主文件。
                // 不能因此让转存流程失败，但必须在日志里留下「哪次没落盘」。
                _host.LogDetail("[转存] 恢复日志写入失败（崩溃后可能漏清理）: "
                    + ex.GetType().Name + " " + ex.Message);
            }
        }

        /// <summary>写转存记录文件，允许别的实例同时读，并在被写占用时短暂重试。</summary>
        private static void WriteJournalShared(string path, string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write,
                        FileShare.ReadWrite, 4096, FileOptions.None))
                    {
                        fs.Write(bytes, 0, bytes.Length);
                    }
                    return;
                }
                catch (IOException) when (attempt < 5)
                {
                    // 另一个实例正在写同一个文件；60ms 后再试，5 次都失败才交给外层记录
                    System.Threading.Thread.Sleep(60);
                }
            }
        }


        /// <summary>把一次转存记进 item，并落盘到日志（防崩溃漏清理）。</summary>
        public void NoteStored(DownloadItem item, PanKind kind, string storedId)
        {
            if (item == null || string.IsNullOrEmpty(storedId)) return;
            item.StoredKind = kind;
            item.AddStored(storedId);

            LoadStoredJournal();
            if (_storedJournal.Add(StoredRecord(kind, storedId)))
                SaveStoredJournal();
        }

        /// <summary>只把转存 id 记进落盘日志（不绑 DownloadItem；续传换链等没有 item 的场景用）。</summary>
        public void NoteStoredId(PanKind kind, string storedId)
        {
            if (string.IsNullOrEmpty(storedId)) return;
            LoadStoredJournal();
            if (_storedJournal.Add(StoredRecord(kind, storedId)))
                SaveStoredJournal();
        }

        /// <summary>删除成功后把 id 从恢复日志销账（供直接调用客户端删除的路径使用）。</summary>
        public void ForgetStoredIds(PanKind kind, IList<string> storedIds)
        {
            if (storedIds == null || storedIds.Count == 0) return;
            LoadStoredJournal();
            bool changed = false;
            foreach (string id in storedIds)
            {
                if (!string.IsNullOrEmpty(id) && _storedJournal.Remove(StoredRecord(kind, id)))
                    changed = true;
            }
            if (changed) SaveStoredJournal();
        }

        /// <summary>2026-12-26（A2）：取「恢复日志」里这家网盘还没清理的转存 id（一键清理中转用）。</summary>
        public List<string> StoredIdsFor(PanKind kind)
        {
            LoadStoredJournal();
            string prefix = ((int)kind).ToString() + "|";
            var ids = new List<string>();
            foreach (string rec in _storedJournal)
            {
                if (rec.StartsWith(prefix, StringComparison.Ordinal))
                {
                    string id = rec.Substring(prefix.Length);
                    if (!string.IsNullOrEmpty(id) && !ids.Contains(id))
                        ids.Add(id);
                }
            }
            return ids;
        }

        /// <summary>按网盘 + id 直接清理转存副本（不依赖 dest→item 登记）。</summary>
        public async Task CleanupStoredIdsAsync(PanKind kind, IList<string> storedIds, bool ignoreAutoClean = false)
        {
            if (storedIds == null || storedIds.Count == 0)
                return;
            var ids = new List<string>();
            foreach (var id in storedIds)
            {
                if (!string.IsNullOrEmpty(id) && !ids.Contains(id))
                    ids.Add(id);
            }
            if (ids.Count == 0)
                return;

            LoadStoredJournal();
            if (!ignoreAutoClean && !_host.AutoClean)
            {
                _host.LogDetail("已保留网盘转存文件 " + ids.Count + " 个（"
                    + PanUrlParser.DisplayNameOf(kind) + "，可在设置里关闭自动清理）");
                return;
            }

            IPanProvider provider = _host.ResolveProvider(kind);
            if (provider == null)
            {
                _host.LogDetail("临时转存清理跳过（" + PanUrlParser.DisplayNameOf(kind) + " 无可用客户端）");
                return;
            }

            try
            {
                await provider.CleanupStoredAsync(ids).ConfigureAwait(true);
                foreach (string id in ids)
                    _storedJournal.Remove(StoredRecord(kind, id));
                SaveStoredJournal();
                _host.LogDetail("已清理临时转存 " + ids.Count + " 项（"
                    + PanUrlParser.DisplayNameOf(kind) + "）");
            }
            catch (Exception ex)
            {
                _host.LogDetail("临时转存清理失败（" + PanUrlParser.DisplayNameOf(kind) + "）: " + ex.Message);
            }
        }

        /// <summary>任务终态清理入口：按目标路径找到对应条目并清理它的临时转存。</summary>
        public async Task CleanupStoredForDestAsync(string dest)
        {
            if (string.IsNullOrEmpty(dest)) return;
            DownloadItem item;
            if (!_itemByDest.TryGetValue(dest, out item)) return;
            _itemByDest.Remove(dest);
            await CleanupStoredForItemAsync(item).ConfigureAwait(true);
        }

        /// <summary>任务终态清理：删掉这个任务为取链而转存的所有副本。</summary>
        private async Task CleanupStoredForItemAsync(DownloadItem item)
        {
            if (item == null || item.StoredIds.Count == 0) return;

            // 🚨🚨 2026-11-02 修「设置里的『下载完成后自动清理转存文件』对阿里/迅雷无效」。
            // 根因：转存清理有**两条独立路径** ——
            var ids = item.StoredIds.ToList();
            item.StoredIds.Clear();

            LoadStoredJournal();

            // 只有真的删成功才从恢复日志里销账；自动清理关闭/客户端不可用/删除失败时保留记录，
            // 否则「一键清理中转」和下次启动清扫都找不到这些副本。
            if (!_host.AutoClean)
            {
                _host.LogDetail("已保留网盘转存文件 " + ids.Count + " 个（"
                    + PanUrlParser.DisplayNameOf(item.StoredKind) + "，可在设置里关闭自动清理）");
                return;
            }

            IPanProvider provider = _host.ResolveProvider(item.StoredKind);
            if (provider == null)
            {
                _host.LogDetail("临时转存清理跳过（" + PanUrlParser.DisplayNameOf(item.StoredKind) + " 无可用客户端）");
                return;
            }

            try
            {
                await provider.CleanupStoredAsync(ids).ConfigureAwait(true);
                foreach (string id in ids) _storedJournal.Remove(StoredRecord(item.StoredKind, id));
                SaveStoredJournal();
                _host.LogDetail("已清理临时转存 " + ids.Count + " 项（" + PanUrlParser.DisplayNameOf(item.StoredKind) + "）");
            }
            catch (Exception ex)
            {
                _host.LogDetail("临时转存清理失败（" + PanUrlParser.DisplayNameOf(item.StoredKind) + "）: " + ex.Message);
            }
        }

        /// <summary>启动兜底：上一次运行崩溃 / 被强杀时来不及清理的转存，在登录态就绪后扫一遍删掉。</summary>
        public async Task SweepStaleStoredAsync()
        {
            if (_storedSweepStarted) return;
            if (!_host.IsLoggedInAny) return;
            if (!_host.AutoClean) return;

            LoadStoredJournal();
            if (_storedJournal.Count == 0) return;

            _storedSweepStarted = true;

            // 先按 kind 分组，避免为每家网盘反复建客户端。
            var byKind = new Dictionary<PanKind, List<string>>();
            foreach (string rec in _storedJournal.ToList())
            {
                int sep = rec.IndexOf('|');
                if (sep <= 0) continue;
                int k;
                if (!int.TryParse(rec.Substring(0, sep), out k)) continue;
                PanKind kind = (PanKind)k;
                List<string> list;
                if (!byKind.TryGetValue(kind, out list))
                {
                    list = new List<string>();
                    byKind[kind] = list;
                }
                list.Add(rec.Substring(sep + 1));
            }

            foreach (var kv in byKind)
            {
                IPanProvider provider = _host.ResolveProvider(kv.Key);
                if (provider == null) continue;   // 这家还没登录，留着下次再清
                try
                {
                    await provider.CleanupStoredAsync(kv.Value).ConfigureAwait(true);
                    foreach (string id in kv.Value)
                        _storedJournal.Remove(StoredRecord(kv.Key, id));
                    _host.LogDetail("启动清理遗留临时转存 " + kv.Value.Count + " 项（"
                        + PanUrlParser.DisplayNameOf(kv.Key) + "）");
                }
                catch (Exception ex)
                {
                    _host.LogDetail("启动清理临时转存失败（" + PanUrlParser.DisplayNameOf(kv.Key) + "）: " + ex.Message);
                }
            }

            SaveStoredJournal();
        }
    }
}
