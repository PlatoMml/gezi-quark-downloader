// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.DownloadEngine;
using GeZi.DownloadEngine.Models;
using GeZi.Providers.Quark;
using GeZi.Providers.Shared;
using GeZi.Services;

namespace GeZi
{
    /// <summary>更新包下载状态（更新弹窗 / 灵动岛共用）。</summary>
    public sealed class UpdateDownloadState
    {
        public string Version { get; set; }
        public string FileName { get; set; }
        public string Dest { get; set; }
        public long Done { get; set; }
        public long Total { get; set; }
        public double Speed { get; set; }
        /// <summary>resolving / downloading / completed / failed / cancelled</summary>
        public string Phase { get; set; }
        public string Message { get; set; }
    }

    /// <summary>「夸克下载」更新包：解析夸克分享 → 找最新版本 → 独立下载（不进任务列表），进度走更新弹窗 / 灵动岛。</summary>
    public partial class MainWindow
    {
        /// <summary>更新包所在的夸克分享链接。</summary>
        public const string UpdateShareUrl = "https://pan.quark.cn/s/8e1d86190e5c";

        private UpdateDownloadState _updateDownload;
        private Action<UpdateDownloadState> _updateDownloadListener;
        private DownloadJob _updateDownloadJob;
        private CancellationTokenSource _updateDownloadCts;

        /// <summary>当前更新包下载状态（没有就是 null）。</summary>
        public UpdateDownloadState CurrentUpdateDownload
        {
            get { return _updateDownload; }
        }

        /// <summary>订阅更新包下载状态（打开更新弹窗时调用；关闭弹窗后下载继续，进度走灵动岛）。</summary>
        public void SubscribeUpdateDownload(Action<UpdateDownloadState> listener)
        {
            _updateDownloadListener = listener;
            if (_updateDownload != null && listener != null)
            {
                try { listener(_updateDownload); } catch { /* 弹窗订阅回调失败不影响下载本身。 */ }
            }
        }

        /// <summary>取消订阅（关闭更新弹窗时调用）。</summary>
        public void UnsubscribeUpdateDownload(Action<UpdateDownloadState> listener)
        {
            if (ReferenceEquals(_updateDownloadListener, listener))
                _updateDownloadListener = null;
        }

        /// <summary>取消正在进行的更新包下载。</summary>
        public void CancelUpdateDownload()
        {
            try { _updateDownloadJob?.CancelJob(); } catch { /* 取消失败只影响这次下载，用户可重试。 */ }
            try { _updateDownloadCts?.Cancel(); } catch { /* 同上。 */ }
        }

        /// <summary>点「夸克下载」：开始（或接入）更新包下载。</summary>
        public void StartUpdateDownload(GitHubRelease release, Action<UpdateDownloadState> listener)
        {
            if (release == null) return;
            if (listener != null) _updateDownloadListener = listener;

            // 已有下载在跑（同版本或任意版本）→ 直接接入，不重复解析。
            if (_updateDownload != null
                && (_updateDownload.Phase == "resolving" || _updateDownload.Phase == "downloading"))
            {
                if (listener != null)
                {
                    try { listener(_updateDownload); } catch { /* 订阅回调失败不影响下载。 */ }
                }
                return;
            }

            _ = RunUpdateDownloadAsync(release);
        }

        private async Task RunUpdateDownloadAsync(GitHubRelease release)
        {
            var state = new UpdateDownloadState
            {
                Version = release.Version != null ? release.Version.ToString() : "",
                Phase = "resolving",
                Message = "正在查找最新版本…",
            };
            _updateDownload = state;
            _updateDownloadCts = new CancellationTokenSource();
            NotifyUpdateDownload();
            RunOnUi(() => ShowIslandUpdateProgress(state));

            QuarkClient client = null;
            string savedFid = null;
            try
            {
                var ct = _updateDownloadCts.Token;
                var share = PanUrlParser.Parse(UpdateShareUrl);
                string pwdId = share != null && !string.IsNullOrEmpty(share.ShareId)
                    ? share.ShareId : "8e1d86190e5c";
                string cookie = PanCredentialFor(PanKind.Quark) ?? "";
                client = new QuarkClient(cookie, PanKind.Quark);

                string stoken = await client.GetStokenAsync(pwdId, "", ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(stoken))
                {
                    FailUpdateDownload(state, "读取夸克分享失败（分享可能已失效）");
                    return;
                }

                var files = new List<QuarkFileEntry>();
                await CollectShareFilesAsync(client, pwdId, stoken, "0", 0, files, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                QuarkFileEntry best;
                UpdateVersion bestVer;
                if (!PickLatestUpdatePackage(files, out best, out bestVer))
                {
                    FailUpdateDownload(state, "分享里没有找到安装包");
                    return;
                }
                if (UpdateService.CurrentVersion != null && bestVer.CompareTo(UpdateService.CurrentVersion) <= 0)
                {
                    FailUpdateDownload(state,
                        "分享里还没有比当前版本 v" + UpdateService.CurrentVersion
                        + " 更新的安装包（最新是 v" + bestVer + "）");
                    return;
                }

                // 2026-12-28：与正常夸克分享下载一致：已登录先转存到 GeZi 中转文件夹，
                // 用转存副本取直链；容量不足或转存失败自动改走免转存直链。
                DownloadLink link = null;
                if (!string.IsNullOrEmpty(cookie))
                {
                    string toFid = null;
                    try
                    {
                        toFid = await EnsureUpdateTransitFolderAsync(client, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Log("更新包中转文件夹处理失败，改用免转存路径: " + ex.Message);
                    }

                    if (!string.IsNullOrEmpty(toFid))
                    {
                        try
                        {
                            var newFids = await client.SaveShareAndGetFidsAsync(
                                new List<string> { best.Fid },
                                new List<string> { best.Token ?? "" },
                                toFid, pwdId, stoken, ct).ConfigureAwait(false);
                            string newFid = newFids != null && newFids.Count > 0 ? newFids[0] : null;
                            if (!string.IsNullOrEmpty(newFid))
                            {
                                savedFid = newFid;
                                RunOnUi(() => NoteStoredId(PanKind.Quark, newFid));
                                try
                                {
                                    link = await GetUpdateSavedLinkAsync(client, newFid, ct).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException)
                                {
                                    throw;
                                }
                                catch (Exception ex)
                                {
                                    Log("更新包转存后取直链失败: " + ex.Message);
                                }
                                if (link == null)
                                {
                                    Log("更新包转存后取直链失败，改用免转存路径。");
                                    await CleanupUpdateTransferAsync(savedFid).ConfigureAwait(false);
                                    savedFid = null;
                                }
                            }
                            else
                            {
                                Log("更新包转存未返回文件 ID，改用免转存路径。");
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (QuarkApiException ex) when (QuarkClient.IsCapacityMessage(ex.Message))
                        {
                            Log("网盘容量不足，更新包改用免转存路径下载。");
                        }
                        catch (Exception ex)
                        {
                            Log("更新包转存失败，改用免转存路径: " + ex.Message);
                        }
                    }
                }

                if (link == null)
                {
                    var links = await client.GetShareDownloadAsync(
                        new List<string> { best.Fid },
                        new List<string> { best.Token ?? "" },
                        pwdId, stoken, ct).ConfigureAwait(false);
                    link = links != null ? links.FirstOrDefault(l => l != null && !string.IsNullOrEmpty(l.DownloadUrl)) : null;
                }
                if (link == null || string.IsNullOrEmpty(link.DownloadUrl))
                {
                    FailUpdateDownload(state, "获取安装包直链失败");
                    return;
                }

                string dir = EffectiveOutDir();
                try { Directory.CreateDirectory(dir); }
                catch (Exception ex)
                {
                    FailUpdateDownload(state, "创建下载目录失败：" + ex.Message);
                    return;
                }
                string dest = Path.Combine(dir, PathUtil.SanitizeFileName(best.Name));

                // 本地已有完整同大小文件 → 直接算完成。
                try
                {
                    if (File.Exists(dest) && best.Size > 0 && new FileInfo(dest).Length == best.Size)
                    {
                        state.FileName = best.Name;
                        state.Dest = dest;
                        state.Total = best.Size;
                        state.Done = best.Size;
                        state.Phase = "completed";
                        state.Message = "已下载到：" + dest;
                        NotifyUpdateDownload();
                        RunOnUi(() => ShowIslandUpdateDone(dest));
                        return;
                    }
                }
                catch
                {
                    // 读本地文件长度失败只影响「是否已存在」判断，继续正常下载。
                }

                state.FileName = best.Name;
                state.Dest = dest;
                state.Total = best.Size;
                state.Done = 0;
                state.Speed = 0;
                state.Phase = "downloading";
                state.Message = "正在下载…";
                NotifyUpdateDownload();
                RunOnUi(() => ShowIslandUpdateProgress(state));

                var profile = PanClientProfile.For(PanKind.Quark);
                string fid = best.Fid;
                string token = best.Token ?? "";
                string jobCookie = string.IsNullOrEmpty(link.GuestCookie) ? client.CookieStr : link.GuestCookie;
                var job = new DownloadJob
                {
                    Name = best.Name,
                    Url = link.DownloadUrl,
                    Dest = dest,
                    ExpectedSize = best.Size,
                    Cookie = jobCookie,
                    CookieProvider = () =>
                    {
                        string live = PanCredentialFor(PanKind.Quark);
                        return !string.IsNullOrEmpty(live) ? live : client.CookieStr;
                    },
                    Referer = profile.Referer,
                    UserAgent = profile.DownloadUserAgent,
                    Origin = profile.Origin,
                    UseOpenSsl = profile.UseOpenSsl,
                    UseH2 = H2Switch.Enabled,
                    UrlIssuedUtc = DateTime.UtcNow,
                    UrlExpiresUnix = LinkQuality.ExpiresUnix(link.DownloadUrl),
                    Threads = CapThreadsByLink(Math.Min(16, Math.Max(1, ThreadsFor(PanKind.Quark))), link.MaxConnections),
                    MaxConnections = link.MaxConnections,
                    MaxParallelCount = ThreadsFor(PanKind.Quark),
                    MaxTotalSpeedBytes = TotalSpeedCapBytes,
                    PanKind = (int)PanKind.Quark,
                    SkipPersist = true,
                    EnableSpeedHeal = false,
                    ExtraHeaders = DownloadExtraHeadersFor(PanKind.Quark),
                    LinkRefresher = async ct2 =>
                    {
                        if (!string.IsNullOrEmpty(savedFid))
                        {
                            try
                            {
                                var own = await client.GetDownloadAsync(
                                    new List<string> { savedFid }, false, ct2).ConfigureAwait(false);
                                var hit = own != null ? own.FirstOrDefault(l => l != null && !string.IsNullOrEmpty(l.DownloadUrl)) : null;
                                if (hit != null) return hit.DownloadUrl;
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                LogDetail("更新包已转存副本换链失败，改走分享直链: " + ex.Message);
                            }
                        }
                        var fresh = await client.GetShareDownloadAsync(
                            new List<string> { fid }, new List<string> { token },
                            pwdId, stoken, ct2).ConfigureAwait(false);
                        var f = fresh != null ? fresh.FirstOrDefault(l => l != null && !string.IsNullOrEmpty(l.DownloadUrl)) : null;
                        return f != null ? f.DownloadUrl : null;
                    },
                };
                _updateDownloadJob = job;

                var scheduler = new DownloadScheduler(1);
                var progress = new Progress<JobUpdate>(u => RunOnUi(() => OnUpdateDownloadUpdate(state, u)));
                await scheduler.RunAllAsync(new[] { job }, progress, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                state.Phase = "cancelled";
                state.Message = "已取消下载";
                NotifyUpdateDownload();
                RunOnUi(() => HideIsland());
            }
            catch (Exception ex)
            {
                FailUpdateDownload(state, ErrorText.Describe(ex));
            }
            finally
            {
                if (!string.IsNullOrEmpty(savedFid))
                {
                    await CleanupUpdateTransferAsync(savedFid).ConfigureAwait(false);
                    savedFid = null;
                }
                try { client?.Dispose(); } catch { /* 下载结束释放临时夸克客户端；失败不影响结果。 */ }
                _updateDownloadJob = null;
                try { _updateDownloadCts?.Dispose(); } catch { /* 释放取消源失败无影响。 */ }
                _updateDownloadCts = null;
            }
        }

        /// <summary>更新包转存用的中转文件夹（与正常夸克下载同一个 GeZi 目录）。</summary>
        private static async Task<string> EnsureUpdateTransitFolderAsync(QuarkClient client, CancellationToken ct)
        {
            string path = "/" + QuarkConstants.DefaultFolder;
            ct.ThrowIfCancellationRequested();
            string fid = await client.PathFidAsync(path).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(fid))
            {
                fid = await client.MkdirAsync(path).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
            return fid;
        }

        /// <summary>用转存后的 fid 取直链；刚转存时可能还没落盘，短重试一次。</summary>
        private static async Task<DownloadLink> GetUpdateSavedLinkAsync(QuarkClient client, string savedFid, CancellationToken ct)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (attempt > 0) await Task.Delay(500, ct).ConfigureAwait(false);
                var links = await client.GetDownloadAsync(new List<string> { savedFid }, false, ct).ConfigureAwait(false);
                var hit = links != null ? links.FirstOrDefault(l => l != null && !string.IsNullOrEmpty(l.DownloadUrl)) : null;
                if (hit != null) return hit;
            }
            return null;
        }

        /// <summary>更新包下载结束/取消/失败后清理转存副本（遵守自动清理设置与恢复日志）。</summary>
        private async Task CleanupUpdateTransferAsync(string savedFid)
        {
            if (string.IsNullOrEmpty(savedFid)) return;
            try
            {
                var op = Dispatcher.InvokeAsync(new Func<Task>(() =>
                    CleanupStoredByKindAsync(PanKind.Quark, new[] { savedFid })));
                await op.Task.Unwrap().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogDetail("更新包转存清理失败: " + ex.Message);
            }
        }

        private void OnUpdateDownloadUpdate(UpdateDownloadState state, JobUpdate u)
        {
            if (state == null || u == null) return;
            if (u.State == JobState.Downloading && u.Progress != null)
            {
                state.Done = u.Progress.Done;
                if (u.Progress.Total > 0) state.Total = u.Progress.Total;
                state.Speed = u.Progress.Speed;
                NotifyUpdateDownload();
                ShowIslandUpdateProgress(state);
            }
            else if (u.State == JobState.Completed)
            {
                if (state.Total > 0) state.Done = state.Total;
                state.Phase = "completed";
                state.Message = "已下载到：" + state.Dest;
                NotifyUpdateDownload();
                ShowIslandUpdateDone(state.Dest);
            }
            else if (u.State == JobState.Failed
                || (u.State == JobState.Paused && !string.IsNullOrEmpty(u.Error)))
            {
                FailUpdateDownload(state, string.IsNullOrEmpty(u.Error) ? "更新包未完成，可重试" : u.Error);
            }
            else if (u.State == JobState.Cancelled)
            {
                state.Phase = "cancelled";
                state.Message = "已取消下载";
                NotifyUpdateDownload();
                HideIsland();
            }
        }

        private void FailUpdateDownload(UpdateDownloadState state, string message)
        {
            if (state == null) return;
            state.Phase = "failed";
            state.Message = string.IsNullOrEmpty(message) ? "更新包未完成，可重试" : message;
            NotifyUpdateDownload();
            RunOnUi(() => ShowIslandNotice("更新包未完成：" + state.Message));
        }

        private void NotifyUpdateDownload()
        {
            var s = _updateDownload;
            var l = _updateDownloadListener;
            if (s == null || l == null) return;
            RunOnUi(() =>
            {
                try { l(s); } catch { /* 弹窗刷新失败不影响下载本身。 */ }
            });
        }

        private static async Task CollectShareFilesAsync(QuarkClient client, string pwdId, string stoken,
            string fid, int depth, List<QuarkFileEntry> into, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (depth > 3) return;
            var list = await client.ShareDetailAsync(pwdId, stoken, fid, ct).ConfigureAwait(false);
            if (list == null) return;
            foreach (var e in list)
            {
                ct.ThrowIfCancellationRequested();
                if (e == null) continue;
                if (e.IsDir)
                    await CollectShareFilesAsync(client, pwdId, stoken, e.Fid, depth + 1, into, ct).ConfigureAwait(false);
                else
                    into.Add(e);
            }
        }

        /// <summary>从分享文件里挑版本号最大的安装包（按版本号数值比较，不按文件名/时间）。</summary>
        internal static bool PickLatestUpdatePackage(IEnumerable<QuarkFileEntry> files,
            out QuarkFileEntry best, out UpdateVersion bestVer)
        {
            best = null;
            bestVer = null;
            if (files == null) return false;
            foreach (var f in files)
            {
                if (f == null || f.IsDir || string.IsNullOrEmpty(f.Name)) continue;
                if (!f.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                var m = Regex.Match(f.Name, @"v?(\d+\.\d+\.\d+)");
                if (!m.Success) continue;
                UpdateVersion v;
                if (!UpdateVersion.TryParse(m.Groups[1].Value, out v) || v == null) continue;
                if (bestVer == null || v.CompareTo(bestVer) > 0)
                {
                    best = f;
                    bestVer = v;
                }
            }
            return best != null;
        }
    }
}
