// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// MainWindow partial（拆分自 MainWindow.Settings.cs）：分网盘线程设置与设置项加载保存

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;   // ToggleButton（续传列表的真复选框）
using System.Windows.Data;                  // Binding（同上）
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;   // RenderTargetBitmap（主题切换的双快照）
using System.Windows.Threading;
using GeZi.Core.Api;
using GeZi.DownloadEngine;
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.DownloadEngine.Storage;
using GeZi.Services;
using System.Text.RegularExpressions;
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;
using SelectionMode = System.Windows.Controls.SelectionMode;
using MessageBox = System.Windows.MessageBox;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Run = System.Windows.Documents.Run;
using TextTrimming = System.Windows.TextTrimming;
using DiagClock = System.Diagnostics.Stopwatch;
using GeZi.Providers;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Xunlei;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;
using ShapePath = System.Windows.Shapes.Path;   // 避免与 System.IO.Path 撞名

namespace GeZi
{
    public partial class MainWindow : Window
{
        /// <summary>设置页「跟随系统代理」开关（2026-10-11 新增）。</summary>
        /// <summary>链接池换链加速开关（2026-12-05）。</summary>
        internal void OnLinkPoolChanged(object sender, RoutedEventArgs e)
        {
            if (_applyingSettings) return;
            if (BlockSettingsWhenBusy(sender)) return;
            try
            {
                bool on = _settingsPage.LinkPoolOnRadio.IsChecked == true;
                // 2026-12-26 第十八轮（用户：「当打开此功能的时候应该有弹窗提示风险」）
                if (on && _settings.AltLinks < 2)
                {
                    var r = AppDialog.Show(this,
                        "开启后，大文件会预取多条直链并分流，速度掉下来时会换链重连。\n"
                        + "这会多打取链接口，可能触发网盘风控（限速或临时封禁）。\n\n确定开启吗？",
                        "开启链接池换链加速下载？",
                        MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                    if (r != MessageBoxResult.OK)
                    {
                        bool was = _applyingSettings;
                        _applyingSettings = true;
                        try { _settingsPage.LinkPoolOffRadio.IsChecked = true; }
                        finally { _applyingSettings = was; }
                        return;
                    }
                }
                _settings.AltLinks = on ? 3 : 1;
                _settings.LinkPoolConfigured = true;
                _altLinksUnavailable = false;
                SettingsStore.Save(_settings);
                Log(on
                    ? "已开启「链接池换链加速下载」：大文件会预取多条直链并分流，速度掉下来时会换链重连（下一个任务生效）；直链失效时的自动换链不受影响。"
                    : "已关闭「链接池换链加速下载」：改为单链取链，速度掉下来也不会换链，只有直链失效时才换（下一个任务生效）。");
            }
            catch (Exception ex)
            {
                Log("链接池设置保存失败: " + ex.Message);
            }
        }

        private void OnUseSystemProxyChanged(object sender, RoutedEventArgs e)
        {
            if (_applyingSettings) return;
            try
            {
                bool on = _settingsPage.UseSystemProxyCheck.IsChecked == true;
                _settings.UseSystemProxy = on;
                SettingsStore.Save(_settings);
                NetworkOptions.UseSystemProxy = on;
                Log(on
                    ? "已开启「跟随系统代理」：之后新建的连接会走 Windows 系统代理（重新开始下载 / 重新登录后生效）。"
                    : "已关闭「跟随系统代理」：之后新建的连接一律直连（PikPak 始终走系统代理，不受此开关影响）。");
            }
            catch (Exception ex)
            {
                Log("代理设置保存失败: " + ex.Message);
            }
        }

        /// <summary>滑到底部时继续加载：缓冲里还有没露的直接露，取完了才去要下一页。</summary>
        private async void LoadMoreItems()
        {
            if (_dirLoadingMore || _curDir == null) return;

            if (_files.Count < _curDir.Items.Count)
            {
                RevealNextBatch();
                UpdateDirMoreHint();
                return;
            }
            if (!_curDir.HasMore) return;      // 真到底了

            _dirLoadingMore = true;
            int token = _dirLoadToken;
            string fid = _curFid;
            try
            {
                var page = await FetchDirPageAsync(fid, _curDir.NextPage);
                if (token != _dirLoadToken) return;   // 期间又切了目录 → 作废
                _curDir.Items.AddRange(SortDirEntries(page.Items));
                _curDir.NextPage++;
                _curDir.HasMore = page.HasMore;
                RevealNextBatch();
                LogDetail("继续加载：本页 " + page.Items.Count + " 项（已取 "
                    + _curDir.Items.Count + " 项）");
            }
            catch (Exception ex)
            {
                Log("加载更多失败: " + ex.Message);
            }
            finally
            {
                if (token == _dirLoadToken)
                    _dirLoadingMore = false;
                UpdateDirMoreHint();
            }
        }

        private async Task<List<DownloadItem>> NoSaveGetItemsAsync(List<ShareFileItem> files,
            CancellationToken ct = default(CancellationToken))
        {
            ct.ThrowIfCancellationRequested();
            // ⚠️ 必须在**任何 await 之前**取快照：下载准备期间用户可能双击进别的目录，
            // _pathList 会变（提取码同理，下载器回调更不能回头读 _downloadPage.PassBox）。
            string shareDir = CurrentShareRelDir();
            string passcode = _share.Passcode;
            string startFid = _share.StartFid;
            var targets = files.Select(f => new LinkTarget { Fid = f.Fid, Token = f.Token, Name = f.Name, Size = f.Size }).ToList();
            var urlOf = await FetchUrlsWithRetryAsync(targets, fromShare: true, ct: ct);
            var items = new List<DownloadItem>();
            foreach (var f in files)
            {
                DownloadLink link;
                if (urlOf.TryGetValue(f.Fid, out link))
                {
                    var item = new DownloadItem
                    {
                        Name = f.Name, Size = f.Size, Url = link.DownloadUrl, RelDir = f.RelDir,
                        Md5 = link.Md5, Sha1 = link.Sha1, Sha256 = link.Sha256,
                        Fid = f.Fid, Token = f.Token, FromShare = true,
                        GuestCookie = link.GuestCookie,
                        MaxConnections = link.MaxConnections,
                        // 🚨 2026-11-03：把原始分享链接与转存 fid 也带上，
                        //   续传记录靠它们实现「百分百可恢复」。
                        ShareUrl = _share.ShareUrl,
                        SavedFid = LinkPick.SavedFidOf(link),
                        // f.RelDir 是「相对当前浏览目录」的，拼上 shareDir 才是「相对分享进入点」的完整路径
                        Passcode = passcode, StartFid = startFid,
                        ShareRelDir = Path.Combine(shareDir, f.RelDir ?? ""),
                        StoredKind = _share.Kind,
                        // 🚨 2026-11-22：分享上下文跟着任务走，换链不再读全局 _share.PwdId/_share.Stoken
                        PwdId = _share.PwdId, Stoken = _share.Stoken,
                        PanKind = _share.Kind,
                        AccountKey = ComputeAccountTag((int)_share.Kind),
                    };
                    // 阿里/迅雷分享取链会先转存一份，这个 id 要留到任务结束再删。
                    // ⚠️ 必须走 NoteStored：它同时落盘，崩溃后下次启动能补删。
                    NoteStored(item, _share.Kind, LinkPick.CleanupIdOf(link));
                    items.Add(item);
                }
                else
                    LogDetail("跳过（无直链）: " + f.Name);
            }
            return items;
        }

        /// <summary>provider 分享默认转存路线：调用 provider 的 SaveShareAsync，把结果转成 DownloadItem。</summary>
        private async Task<List<DownloadItem>> SaveProviderShareAsync(IPanShareSaver saver,
            List<ShareFileItem> files, CancellationToken ct = default(CancellationToken))
        {
            ct.ThrowIfCancellationRequested();
            string shareDir = CurrentShareRelDir();
            string passcode = _share.Passcode;
            string startFid = _share.StartFid;
            var targets = files.Select(f => new PanFileEntry
            {
                Fid = f.Fid, Token = f.Token ?? "", Name = f.Name, Size = f.Size, IsDir = f.IsDir,
            }).ToList();
            var links = await saver.SaveShareAsync(_share.ShareRef, targets, ct).ConfigureAwait(true);
            var byFid = new Dictionary<string, DownloadLink>(StringComparer.Ordinal);
            if (links != null)
            {
                foreach (var l in links)
                {
                    if (l == null) continue;
                    string cleanupId = LinkPick.CleanupIdOf(l);
                    if (!string.IsNullOrEmpty(cleanupId))
                        NoteStoredId(_share.Kind, cleanupId);
                    if (string.IsNullOrEmpty(l.Fid)) continue;
                    if (!byFid.ContainsKey(l.Fid)) byFid[l.Fid] = l;
                }
            }
            var items = new List<DownloadItem>();
            foreach (var f in files)
            {
                DownloadLink link;
                if (!byFid.TryGetValue(f.Fid, out link))
                {
                    LogDetail("跳过（无直链）: " + f.Name);
                    continue;
                }
                var item = new DownloadItem
                {
                    Name = f.Name, Size = f.Size, Url = link.DownloadUrl, RelDir = f.RelDir,
                    Md5 = link.Md5, Sha1 = link.Sha1, Sha256 = link.Sha256,
                    Fid = f.Fid, Token = f.Token, FromShare = true,
                    GuestCookie = link.GuestCookie,
                    MaxConnections = link.MaxConnections,
                    ShareUrl = _share.ShareUrl,
                    SavedFid = LinkPick.SavedFidOf(link),
                    Passcode = passcode, StartFid = startFid,
                    ShareRelDir = Path.Combine(shareDir, f.RelDir ?? ""),
                    StoredKind = _share.Kind,
                    PwdId = _share.PwdId, Stoken = _share.Stoken,
                    PanKind = _share.Kind,
                    AccountKey = ComputeAccountTag((int)_share.Kind),
                };
                NoteStored(item, _share.Kind, LinkPick.CleanupIdOf(link));
                items.Add(item);
            }
            if (items.Count == 0 && files.Count > 0)
                throw new QuarkApiException("没有取到任何直链，请检查分享文件/账号状态后重试");
            return items;
        }

        private static bool IsCapacityMessageText(string message)
        {
            if (string.IsNullOrEmpty(message)) return false;
            string m = message.ToLowerInvariant();
            return m.Contains("空间不足") || m.Contains("容量不足") || m.Contains("空间已满")
                || m.Contains("容量已满") || m.Contains("容量") || m.Contains("capacity")
                || m.Contains("no space") || m.Contains("not enough space")
                || m.Contains("insufficient storage") || m.Contains("insufficient space")
                || m.Contains("insufficient quota") || m.Contains("insufficient capacity")
                || m.Contains("quota") || m.Contains("storage full")
                || m.Contains("storage is full") || m.Contains("space limit")
                || m.Contains("disk full") || m.Contains("超出容量") || m.Contains("超出空间");
        }

        private async Task<List<DownloadItem>> SaveAndGetItemsAsync(List<ShareFileItem> files,
            CancellationToken ct = default(CancellationToken))
        {
            var items = new List<DownloadItem>();
            ct.ThrowIfCancellationRequested();

            // 🚨 转存用的客户端必须是**当前分享那一家**（夸克 / UC），不能用 _panAccount.Client。
            //    用户实测：登录着迅雷时下 UC 分享，_panAccount.Client 是 null → 整批失败。
            QuarkClient transit = TransitClient;
            if (transit == null)
            {
                Log("当前分享网盘不支持「转存后下载」，已改走免转存路径。");
                return await NoSaveGetItemsAsync(files, ct);
            }

            string toFid = await EnsureFolderAsync(QuarkConstants.DefaultFolder);
            if (string.IsNullOrEmpty(toFid))
                throw new QuarkApiException("无法创建中转文件夹，请检查登录态/空间后重试");

            // 转存失败（非容量类）的批次，循环结束后统一走免转存兜底。
            var failedBatches = new List<List<ShareFileItem>>();

            for (int i = 0; i < files.Count; i += 50)
            {
                ct.ThrowIfCancellationRequested();   // 每批转存前查一次 → 终止不必等整批跑完
                var batch = files.Skip(i).Take(50).ToList();
                var fids = batch.Select(f => f.Fid).ToList();
                var tokens = batch.Select(f => f.Token).ToList();
                List<string> newFids;
                try
                {
                    newFids = await transit.SaveShareAndGetFidsAsync(fids, tokens, toFid, _share.PwdId, _share.Stoken, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;   // 终止入队：原样上抛（否则会被下面的 catch 吞成"转存失败"继续跑）
                }
                catch (QuarkApiException ex) when (QuarkClient.IsCapacityMessage(ex.Message))
                {
                    // 容量不足：不用"continue 跳过这批"，而是整批降级 ——
                    // 容量满时后续每批都会失败，继续试只是浪费时间与请求额度。
                    throw new CapacityDowngradeException();
                }
                catch (Exception ex)
                {
                    // 原来转到一半失败（接口抖动、同名冲突、额度）这一批 50 个文件就没了，
                    Log("转存失败: " + ex.Message);
                    failedBatches.Add(batch);
                    continue;
                }

                if (newFids.Count == 0)
                {
                    Log("转存后未返回文件 ID，本批改走免转存兜底");
                    failedBatches.Add(batch);
                    continue;
                }

                if (newFids.Count > 0)
                {
                    // 🚨 转存**一旦成功就立刻登记待清理** —— 不能像原来那样等到本批循环
                    lock (_cleanupLock)
                    {
                        int cleanupKind = (int)_share.Kind;
                        foreach (var f in newFids)
                            _pendingCleanupFids.Add(cleanupKind + "|" + f);
                    }
                    foreach (var f in newFids)
                        NoteStoredId(_share.Kind, f);

                    ct.ThrowIfCancellationRequested();

                    // -> 白跑满 6 轮（0+1+1.5+2+2.5+3 = 10 秒）。改成只在取链失败时才回头校验。
                    var targets = new List<LinkTarget>();
                    for (int j = 0; j < newFids.Count; j++)
                    {
                        targets.Add(new LinkTarget
                        {
                            Fid = newFids[j],
                            Name = j < batch.Count ? batch[j].Name : newFids[j],
                        });
                    }
                    // 🚨 transit: true —— 这些 fid 在「转存用的中转文件夹」里，
                    // 归属**当前分享那一家**（夸克或 UC）的账号，必须用 TransitClient 取链。
                    var urlOf = await FetchUrlsWithRetryAsync(targets, fromShare: false, ct: ct, transit: true);

                    if (urlOf.Count == 0)
                    {
                        // 一个都没取到 -> 可能是转存没真正落盘，这时才做 ListDir 校验
                        ct.ThrowIfCancellationRequested();
                        newFids = await ResolveSavedFidsAsync(toFid, newFids);
                        if (newFids.Count == 0)
                        {
                            LogDetail("转存后校验：目标目录里找不到刚转存的文件，本批改走免转存兜底");
                            failedBatches.Add(batch);
                            continue;
                        }
                        targets = new List<LinkTarget>();
                        for (int j = 0; j < newFids.Count; j++)
                        {
                            targets.Add(new LinkTarget
                            {
                                Fid = newFids[j],
                                Name = j < batch.Count ? batch[j].Name : newFids[j],
                            });
                        }
                        urlOf = await FetchUrlsWithRetryAsync(targets, fromShare: false, ct: ct, transit: true);
                    }

                    int addedBefore = items.Count;
                    for (int j = 0; j < newFids.Count && j < batch.Count; j++)
                    {
                        DownloadLink link;
                        if (urlOf.TryGetValue(newFids[j], out link))
                        {
                            var savedItem = new DownloadItem
                            {
                                Name = batch[j].Name, Size = batch[j].Size, Url = link.DownloadUrl, RelDir = batch[j].RelDir,
                                Md5 = link.Md5, Sha1 = link.Sha1, Sha256 = link.Sha256,
                                // 转存后要按"新 fid"取链，所以这里记的是转存后的 fid，不是分享里的
                                Fid = newFids[j], FromShare = false,
                                GuestCookie = link.GuestCookie,
                                MaxConnections = link.MaxConnections,
                                // 🚨 2026-11-03：原始链接 + 转存后 fid 都带上（续传兜底）
                                ShareUrl = _share.ShareUrl,
                                SavedFid = newFids[j],
                                // 🚨 2026-11-22：转存后仍是"这家网盘"的任务，换链要用对客户端
                                PanKind = _share.Kind,
                                AccountKey = ComputeAccountTag((int)_share.Kind),
                            };
                            // 2026-12-20：转存副本登记到**任务**（并落盘崩溃恢复日志），
                            // 删任务时 CleanupStoredForDestAsync 才找得到它。
                            NoteStored(savedItem, _share.Kind, newFids[j]);
                            items.Add(savedItem);
                        }
                        else
                            LogDetail("无直链: " + batch[j].Name);
                    }
                    if (items.Count == addedBefore)
                        failedBatches.Add(batch);
                }
            }

            // 免转存兜底（2026-12-05）：只有「这家网盘本来就支持免转存直链」时才做 ——
            // 阿里/迅雷必须转存，没有这条路。失败也只记日志，绝不影响已转存成功的那部分。
            if (failedBatches.Count > 0)
            {
                if (!LinkRoutePolicy.SupportsNoSaveDirectLink(_share.Kind))
                {
                    Log("这 " + failedBatches.Count + " 批转存失败：" + PanUrlParser.DisplayNameOf(_share.Kind)
                        + " 必须先转存才能下载，请检查空间与登录态后重试。");
                }
                else
                {
                    int recovered = 0;
                    foreach (var batch in failedBatches)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            var alt = await NoSaveGetItemsAsync(batch, ct).ConfigureAwait(true);
                            if (alt != null && alt.Count > 0)
                            {
                                items.AddRange(alt);
                                recovered += alt.Count;
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            LogDetail("免转存兜底也失败: " + ex.Message);
                        }
                    }
                    Log("转存失败，已改走免转存：" + recovered + " 个文件（共 "
                        + failedBatches.Count + " 批）");
                }
            }
            return items;
        }

        /// <summary>2026-12-20：把配置里的 per-pan 连接数回填到八段选择器上。</summary>
        private void SyncPanThreadRadios()
        {
            SyncOnePanThreadRadio(_settingsPage.PanThreadQuarkRadio, "夸克网盘", _settings.ThreadsQuark, _settings.ProtocolQuark);
            SyncOnePanThreadRadio(_settingsPage.PanThreadUcRadio, "UC 网盘", _settings.ThreadsUc, _settings.ProtocolUc);
            SyncOnePanThreadRadio(_settingsPage.PanThreadAliyunRadio, "阿里云盘", _settings.ThreadsAliyun, _settings.ProtocolAliyun);
            SyncOnePanThreadRadio(_settingsPage.PanThreadXunleiRadio, "迅雷云盘", _settings.ThreadsXunlei, _settings.ProtocolXunlei);
            SyncOnePanThreadRadio(_settingsPage.PanThreadC139Radio, "移动云盘", _settings.ThreadsC139, _settings.ProtocolC139);
            SyncOnePanThreadRadio(_settingsPage.PanThreadPan115Radio, "115网盘", _settings.ThreadsPan115, _settings.ProtocolPan115);
            SyncOnePanThreadRadio(_settingsPage.PanThreadTianyiRadio, "天翼云盘", _settings.ThreadsTianyi, _settings.ProtocolTianyi);
            SyncOnePanThreadRadio(_settingsPage.PanThreadPikPakRadio, "PikPak", _settings.ThreadsPikPak, _settings.ProtocolPikPak);
        }

        /// <summary>单段回填：只写 ToolTip，不动 IsChecked（理由见 SyncPanThreadRadios）。</summary>
        private static void SyncOnePanThreadRadio(RadioButton radio, string name, int configured, int protocol)
        {
            if (radio == null) return;
            string proto = PanProtocolPolicy.Name(protocol);
            radio.ToolTip = (configured > 0
                ? name + "：已配置 " + configured + " 路"
                : name + "：未单独配置，按默认值跑")
                + " · 协议 " + proto + "，点击设置";
        }

        /// <summary>读某家网盘的协议选择（0=自动，1=H1，2=H2）。</summary>
        private int ReadPerPanProtocol(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Uc: return PanProtocolPolicy.Normalize(_settings.ProtocolUc);
                case PanKind.Aliyun: return PanProtocolPolicy.Normalize(_settings.ProtocolAliyun);
                case PanKind.Xunlei: return PanProtocolPolicy.Normalize(_settings.ProtocolXunlei);
                case PanKind.C139: return PanProtocolPolicy.Normalize(_settings.ProtocolC139);
                case PanKind.Pan115: return PanProtocolPolicy.Normalize(_settings.ProtocolPan115);
                case PanKind.Tianyi: return PanProtocolPolicy.Normalize(_settings.ProtocolTianyi);
                case PanKind.PikPak: return PanProtocolPolicy.Normalize(_settings.ProtocolPikPak);
                default: return PanProtocolPolicy.Normalize(_settings.ProtocolQuark);
            }
        }

        /// <summary>点四段网盘选择器的某一段：该段自己反色（RadioButton 模板）， 然后打开**这一家**的连接数弹窗。</summary>
        internal void OnPerPanSegmentChecked(object sender, RoutedEventArgs e)
        {
            if (_applyingSettings) return;
            if (BlockSettingsWhenBusy(sender)) return;

            PanKind kind = PanKind.Quark;
            if (ReferenceEquals(sender, _settingsPage.PanThreadUcRadio)) kind = PanKind.Uc;
            else if (ReferenceEquals(sender, _settingsPage.PanThreadAliyunRadio)) kind = PanKind.Aliyun;
            else if (ReferenceEquals(sender, _settingsPage.PanThreadXunleiRadio)) kind = PanKind.Xunlei;
            // 2026-12-20：第二条胶囊的新四家。不加判断会静默落进夸克分支（开错弹窗）。
            else if (ReferenceEquals(sender, _settingsPage.PanThreadC139Radio)) kind = PanKind.C139;
            else if (ReferenceEquals(sender, _settingsPage.PanThreadPan115Radio)) kind = PanKind.Pan115;
            else if (ReferenceEquals(sender, _settingsPage.PanThreadTianyiRadio)) kind = PanKind.Tianyi;
            else if (ReferenceEquals(sender, _settingsPage.PanThreadPikPakRadio)) kind = PanKind.PikPak;

            OpenPerPanThreadsDialog(kind);
        }

        /// <summary>四段选择器/弹窗里用的网盘全名。</summary>
        private static string PanThreadsNameOf(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Uc: return "UC 网盘";
                case PanKind.Aliyun: return "阿里云盘";
                case PanKind.Xunlei: return "迅雷云盘";
                case PanKind.C139: return "移动云盘";
                case PanKind.Pan115: return "115网盘";
                case PanKind.Tianyi: return "天翼云盘";
                case PanKind.PikPak: return "PikPak";
                default: return "夸克网盘";
            }
        }

        /// <summary>每家一句「为什么要这么设」的说明（与旧四家弹窗同一套文案）。</summary>
        private static string PanThreadsHintOf(PanKind kind)
        {
            switch (kind)
            {
                // 原来 UC / 阿里写的是「单 IP 总带宽约 7~8 MB/s」「单 IP 约 2.5 MB/s 硬限速」，
                case PanKind.Uc: return "单 IP 有总带宽限制，默认 256 路";
                case PanKind.Aliyun: return "单 IP 有总带宽限制，默认 64 路";
                case PanKind.Xunlei: return "16 路以上易 503，默认 8 路更稳（仍可手动选 16 路）";
                // 2026-12-20 新四家：默认路数由引擎侧 DefaultThreadsFor 决定，这里不写死数字。
                case PanKind.C139: return "按连接限速，加连接基本有效（用默认即可）";
                case PanKind.Pan115: return "非会员限速，加连接也突破不了上限（用默认即可）";
                case PanKind.Tianyi: return "单 IP 有总带宽限制，连接过多易被限流（用默认即可）";
                case PanKind.PikPak: return "境外接口延迟高，非会员服务端限速（用默认即可）";
                default: return "按连接限速，加连接线性有效（默认 512 路）";
            }
        }

        /// <summary>单家网盘连接数弹窗（2026-12-05 完全重做，四家共用）。</summary>
        private void OpenPerPanThreadsDialog(PanKind kind)
        {
            string name = PanThreadsNameOf(kind);
            string hintText = PanThreadsHintOf(kind);

            var dlg = new Window
            {
                Owner = this,
                Title = name + "设置",
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            // 216 → 240：下拉框下面多了一行辅助说明（helper text），
            // 不加高度的话会把按钮行顶出窗口底部。
            DialogChrome.StyleWindow(dlg, 440, 268);
            // 白底：现代 modal 的内容区是「一张纸」，不是灰底上再摆一张白卡。
            var surface = TryFindResource("SurfaceBrush") as Brush;
            if (surface != null) dlg.Background = surface;

            var root = DialogChrome.DialogRoot();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 说明
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 表单
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 按钮

            var hint = DialogChrome.Tip(hintText);
            Grid.SetRow(hint, 0);
            root.Children.Add(hint);

            int[] presets = kind == PanKind.Xunlei
                ? SpeedTier.VisiblePresets(XunleiThreadPresets, _settings.SpeedTier)
                : kind == PanKind.Pan115
                    ? SpeedTier.VisiblePresets(Pan115ThreadPresets, _settings.SpeedTier)
                    : SpeedTier.VisiblePresets(ThreadPresets, _settings.SpeedTier);

            var form = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };

            // 2027-01-01：连接数区域改成「标签 + 浅灰滚轮容器 + 大号当前值 + 默认徽标」，
            // 与协议分段统一成 iOS 设置面板的层次。
            var label = new TextBlock
            {
                Text = "连接数",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            form.Children.Add(label);

            int def = DefaultThreadsFor(kind);
            int initial = PresetIndexIn(presets, ThreadsFor(kind));
            if (initial < 0) initial = 0;

            var labels = new List<string>(presets.Length);
            foreach (int v in presets) labels.Add(v.ToString());

            var wheelHost = new Border
            {
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(6),
                Margin = new Thickness(0, 8, 0, 0),
                BorderThickness = new Thickness(1),
            };
            wheelHost.SetResourceReference(Border.BackgroundProperty, "SurfaceSunkenBrush");
            wheelHost.SetResourceReference(Border.BorderBrushProperty, "BorderBrushSoft");

            var picker = new GeZi.Controls.HorizontalWheelPicker();
            picker.SetItems(labels, initial);
            wheelHost.Child = picker;
            form.Children.Add(wheelHost);

            var valueRow = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 10, 0, 0),
            };
            valueRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            valueRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            valueRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var valueNumber = new TextBlock
            {
                FontSize = 20,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            };
            valueNumber.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            var valueUnit = new TextBlock
            {
                Text = "条",
                FontSize = 12,
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Bottom,
            };
            valueUnit.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            var valueMain = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            valueMain.Children.Add(valueNumber);
            valueMain.Children.Add(valueUnit);
            Grid.SetColumn(valueMain, 1);
            valueRow.Children.Add(valueMain);

            var defaultBadgeText = new TextBlock { Text = "默认", FontSize = 10.5 };
            defaultBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            var defaultBadge = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
                Child = defaultBadgeText,
            };
            defaultBadge.SetResourceReference(Border.BackgroundProperty, "SurfaceSunkenBrush");
            Grid.SetColumn(defaultBadge, 2);
            valueRow.Children.Add(defaultBadge);

            // 左侧同尺寸占位：默认徽标显示时让「数字 + 条」保持居中，不往左偏。
            var defaultBadgeSpacer = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
                Child = new TextBlock { Text = "默认", FontSize = 10.5 },
            };
            Grid.SetColumn(defaultBadgeSpacer, 0);
            valueRow.Children.Add(defaultBadgeSpacer);
            form.Children.Add(valueRow);

            Action syncValueText = () =>
            {
                int i = picker.SelectedIndex;
                if (i < 0 || i >= presets.Length)
                {
                    valueNumber.Text = "";
                    defaultBadge.Visibility = Visibility.Collapsed;
                    defaultBadgeSpacer.Visibility = Visibility.Collapsed;
                    return;
                }
                valueNumber.Text = presets[i].ToString();
                bool isDefault = presets[i] == def;
                defaultBadge.Visibility = isDefault ? Visibility.Visible : Visibility.Collapsed;
                defaultBadgeSpacer.Visibility = isDefault ? Visibility.Hidden : Visibility.Collapsed;
            };
            syncValueText();

            // 2026-12-05 用户要求：把那句话放成下拉框的辅助说明（helper text）。
            var boxTip = new TextBlock
            {
                Text = "并非线程越多越快，大多时用默认即可",
                FontSize = 11.5,
                Margin = new Thickness(0, 8, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };
            boxTip.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
            form.Children.Add(boxTip);

            // 2026-12-31：每网盘协议选择（自动 / H1 / H2），默认自动。
            var protoLabel = new TextBlock
            {
                Text = "协议",
                FontSize = 12,
                Margin = new Thickness(0, 16, 0, 0),
            };
            protoLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            form.Children.Add(protoLabel);

            var protoHost = new Border
            {
                CornerRadius = new CornerRadius(10),
                Height = 38,
                Padding = new Thickness(3),
                Margin = new Thickness(0, 8, 0, 0),
            };
            protoHost.SetResourceReference(Border.BackgroundProperty, "SurfaceSunkenBrush");

            var protoGrid = new Grid();
            protoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            protoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            protoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            int currentProtocol = ReadPerPanProtocol(kind);
            string protoGroup = "PanProtocol_" + kind;
            string[] protoNames = { "自动", "H1", "H2" };
            string[] protoTips = { "自动：按服务器自动识别", "H1：强制 HTTP/1.1", "H2：强制 HTTP/2" };
            int[] protoValues = { PanProtocolPolicy.Auto, PanProtocolPolicy.H1, PanProtocolPolicy.H2 };
            var protoStyle = TryFindResource("PanProtocolSegment") as Style;
            var protoButtons = new List<RadioButton>();
            for (int i = 0; i < 3; i++)
            {
                int value = protoValues[i];
                var rb = new RadioButton
                {
                    GroupName = protoGroup,
                    IsChecked = currentProtocol == value,
                    ToolTip = protoTips[i],
                    Content = new TextBlock
                    {
                        Text = protoNames[i],
                        FontSize = 12.5,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                };
                if (protoStyle != null) rb.Style = protoStyle;
                rb.Checked += (s2, e2) =>
                {
                    if (ReadPerPanProtocol(kind) == value) return;
                    WritePerPanProtocol(kind, value);
                };
                Grid.SetColumn(rb, i);
                protoGrid.Children.Add(rb);
                protoButtons.Add(rb);
            }
            protoHost.Child = protoGrid;
            form.Children.Add(protoHost);

            Grid.SetRow(form, 1);
            root.Children.Add(form);

            bool reverting = false;
            picker.SelectedIndexChanged += (s2, e2) =>
            {
                syncValueText();
                if (reverting) return;
                if (picker.SelectedIndex < 0 || picker.SelectedIndex >= presets.Length) return;
                int chosen = presets[picker.SelectedIndex];
                int prev = ThreadsFor(kind);

                // 2027-01-01（用户）：八家网盘统一处理；超过默认值就提示，文案不再带网盘名。
                if (chosen > def)
                {
                    bool skipped = _settings.ThreadRiskWarnSkippedAll
                        || (_settings.ThreadRiskWarnSkipped != null
                            && _settings.ThreadRiskWarnSkipped.Count > 0);
                    if (!skipped)
                    {
                        bool dontAsk;
                        var warn = AppDialog.ShowWithDontAsk(dlg,
                            "将单文件并发数从 " + def + " 调到 " + chosen + "。\n"
                            + "并发过高时，网盘可能限速甚至临时封禁，建议保持默认值。",
                            "确认调高并发数",
                            "仍然调高", "保持默认",
                            MessageBoxImage.Warning, out dontAsk);
                        if (warn != MessageBoxResult.OK)
                        {
                            // 回滚到调之前的值；回滚本身会再触发一次事件，用 reverting 挡掉。
                            reverting = true;
                            picker.SelectedIndex = PresetIndexIn(presets, prev);
                            reverting = false;
                            syncValueText();
                            return;
                        }
                        if (dontAsk)
                        {
                            _settings.ThreadRiskWarnSkippedAll = true;
                            if (_settings.ThreadRiskWarnSkipped != null)
                                _settings.ThreadRiskWarnSkipped.Clear();
                            SettingsStore.Save(_settings);
                        }
                    }
                }

                WritePerPanThreads(kind, chosen);
            };

            // 分隔线 + 右对齐按钮：完成是实心主按钮，恢复默认是文字按钮。
            // 2026-12-26（用户：「下方就俩按钮为什么他的背景会占上下这么宽的空间」）：收紧底部间距。
            var footer = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
            var divider = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 12) };
            divider.SetResourceReference(Border.BackgroundProperty, "BorderBrushSoft");
            footer.Children.Add(divider);

            var resetBtn = DialogChrome.SecondaryButton("恢复默认");
            resetBtn.ToolTip = "恢复成按这家服务端上限取好的默认值";
            var okBtn = new Button { Content = "完成", MinWidth = 96 };
            var primaryStyle = TryFindResource("PrimaryButton") as Style;
            if (primaryStyle != null) okBtn.Style = primaryStyle;
            okBtn.Click += (s2, e2) => { dlg.Close(); };

            resetBtn.Click += (s2, e2) =>
            {
                int di = PresetIndexIn(presets, DefaultThreadsFor(kind));
                if (di >= 0 && di < presets.Length) picker.SelectedIndex = di;
            };

            var btns = DialogChrome.ButtonRow(resetBtn, okBtn);
            footer.Children.Add(btns);
            Grid.SetRow(footer, 2);
            root.Children.Add(footer);

            // 关闭弹窗后取消四段的选中：它只是「按下去开弹窗」的临时状态，
            // 不应留下一个永久反色的段（用户 2026-12-05 指出）。
            dlg.Closed += (s2, e2) =>
            {
                bool prev = _applyingSettings;
                _applyingSettings = true;
                try
                {
                    _settingsPage.PanThreadQuarkRadio.IsChecked = false;
                    _settingsPage.PanThreadUcRadio.IsChecked = false;
                    _settingsPage.PanThreadAliyunRadio.IsChecked = false;
                    _settingsPage.PanThreadXunleiRadio.IsChecked = false;
                    // 2026-12-20：第二条胶囊的新四家也要清，否则会留下一个永久反色的段。
                    _settingsPage.PanThreadC139Radio.IsChecked = false;
                    _settingsPage.PanThreadPan115Radio.IsChecked = false;
                    _settingsPage.PanThreadTianyiRadio.IsChecked = false;
                    _settingsPage.PanThreadPikPakRadio.IsChecked = false;
                }
                finally
                {
                    _applyingSettings = prev;
                }
            };

            // 2026-12-06（用户要求）：弹窗开着的时候，电脑的 ← / → 就能调档位 ——
            // 2026-12-26（用户：「一直按着左键或右键切换的速度就会变快」）：按住连发（IsRepeat）直接跳档，不再等 220ms 吸附动画。
            dlg.PreviewKeyDown += (s2, e2) =>
            {
                if (e2.Key == Key.Left || e2.Key == Key.Right)
                {
                    RadioButton focusedProto = null;
                    foreach (var rb in protoButtons)
                    {
                        if (rb.IsKeyboardFocusWithin)
                        {
                            focusedProto = rb;
                            break;
                        }
                    }
                    if (focusedProto != null)
                    {
                        int idx = protoButtons.IndexOf(focusedProto);
                        int next = e2.Key == Key.Left ? idx - 1 : idx + 1;
                        if (next >= 0 && next < protoButtons.Count)
                        {
                            protoButtons[next].IsChecked = true;
                            protoButtons[next].Focus();
                        }
                        e2.Handled = true;
                        return;
                    }
                }
                int cur = picker.SelectedIndex;
                if (cur < 0) return;
                if (e2.Key == Key.Left && cur > 0)
                {
                    picker.StepBy(-1, e2.IsRepeat);
                    e2.Handled = true;
                }
                else if (e2.Key == Key.Right && cur < presets.Length - 1)
                {
                    picker.StepBy(1, e2.IsRepeat);
                    e2.Handled = true;
                }
            };

            dlg.Content = root;
            // 2026-12-06：按内容取高度 —— 写死 268 会在「完成」下面留一大片空白（用户截图指出）。
            DialogChrome.FitToContent(dlg, root, 440);
            dlg.ShowDialog();
        }

        /// <summary>写一个网盘的协议选择并即时落盘 + 重建策略。</summary>
        private void WritePerPanProtocol(PanKind kind, int value)
        {
            value = PanProtocolPolicy.Normalize(value);
            switch (kind)
            {
                case PanKind.Uc: _settings.ProtocolUc = value; break;
                case PanKind.Aliyun: _settings.ProtocolAliyun = value; break;
                case PanKind.Xunlei: _settings.ProtocolXunlei = value; break;
                case PanKind.C139: _settings.ProtocolC139 = value; break;
                case PanKind.Pan115: _settings.ProtocolPan115 = value; break;
                case PanKind.Tianyi: _settings.ProtocolTianyi = value; break;
                case PanKind.PikPak: _settings.ProtocolPikPak = value; break;
                default: _settings.ProtocolQuark = value; break;
            }
            ApplySettings();
            SyncPanThreadRadios();
        }

        /// <summary>写一个网盘的线程覆盖值并即时落盘 + 重建调度器。</summary>
        private void WritePerPanThreads(PanKind kind, int value)
        {
            switch (kind)
            {
                case PanKind.Uc: _settings.ThreadsUc = value; break;
                case PanKind.Aliyun: _settings.ThreadsAliyun = value; break;
                case PanKind.Xunlei: _settings.ThreadsXunlei = value; break;
                // 2026-12-20 新四家：0=未配置的语义不变，这里写的是用户显式选的值。
                case PanKind.C139: _settings.ThreadsC139 = value; break;
                case PanKind.Pan115: _settings.ThreadsPan115 = value; break;
                case PanKind.Tianyi: _settings.ThreadsTianyi = value; break;
                case PanKind.PikPak: _settings.ThreadsPikPak = value; break;
                default: _settings.ThreadsQuark = value; break;
            }
            ApplySettings();
            // 弹窗里改完值，胶囊上的「已配置 N 路」提示跟着刷新。
            SyncPanThreadRadios();
        }
    }
}
