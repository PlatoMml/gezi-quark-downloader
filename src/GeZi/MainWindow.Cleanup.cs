// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Providers.Shared;

namespace GeZi
{
    /// <summary>「为取直链而转存」的临时文件清理。</summary>
    public partial class MainWindow
    {
        /// <summary>转存清理（2026-12-05 收口到 StoredCleanupService；字段与实现都在那边）。</summary>
        private readonly StoredCleanupService _cleanupService;

        private void TrackItemForDest(string dest, DownloadItem item)
            => _cleanupService.TrackItemForDest(dest, item);

        private void NoteStored(DownloadItem item, PanKind kind, string storedId)
            => _cleanupService.NoteStored(item, kind, storedId);

        private void NoteStoredId(PanKind kind, string storedId)
            => _cleanupService.NoteStoredId(kind, storedId);

        private Task CleanupStoredForDestAsync(string dest)
            => _cleanupService.CleanupStoredForDestAsync(dest);

        private Task CleanupStoredByKindAsync(PanKind kind, IList<string> storedIds, bool ignoreAutoClean = false)
            => _cleanupService.CleanupStoredIdsAsync(kind, storedIds, ignoreAutoClean);

        private List<string> StoredIdsFor(PanKind kind)
            => _cleanupService.StoredIdsFor(kind);

        private void ForgetStoredIds(PanKind kind, IList<string> storedIds)
            => _cleanupService.ForgetStoredIds(kind, storedIds);

        private Task SweepStaleStoredAsync()
            => _cleanupService.SweepStaleStoredAsync();

        // —— IStoredCleanupHost：只交出服务真正需要的四样，别的一概不暴露 ——
        IPanProvider IStoredCleanupHost.ResolveProvider(PanKind kind) => ResolveProviderForCleanup(kind);

        bool IStoredCleanupHost.IsLoggedInAny => IsLoggedInAny;

        // 老代码判的是「拿不到设置就当开着」；这条语义必须原样保留（设置读失败时用户没关过开关）。
        bool IStoredCleanupHost.AutoClean => _settings == null || _settings.AutoClean;

        void IStoredCleanupHost.LogDetail(string msg) => LogDetail(msg);

        /// <summary>按网盘分组取一个可用的客户端（优先当前实例 / 缓存实例，最后临时新建）。</summary>
        private IPanProvider ResolveProviderForCleanup(PanKind kind)
        {
            if (_panAccount.OwnProvider != null && _panAccount.ActiveKind == kind) return _panAccount.OwnProvider;

            IPanProvider cached;
            if (_panAccount.ProviderCache != null && _panAccount.ProviderCache.TryGetValue(kind, out cached) && cached != null)
                return cached;

            try
            {
                if (kind == PanKind.C139 || kind == PanKind.Pan115
                    || kind == PanKind.Tianyi || kind == PanKind.PikPak)
                    return CreateExtendedPanProvider(kind);
                return CreateProviderFor(kind);
            }
            catch { return null; }
        }
    }
}
