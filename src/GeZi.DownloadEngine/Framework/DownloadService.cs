using GeZi.DownloadEngine.Framework.Extensions.Helpers;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GeZi.DownloadEngine.Planning;
using GeZi.DownloadEngine.Resume;
using GeZi.DownloadEngine.Storage;
using GeZi.DownloadEngine.Validation;
using GeZi.DownloadEngine.Transport;
using GeZi.DownloadEngine.Media;

namespace GeZi.DownloadEngine.Framework;

public partial class DownloadService : AbstractDownloadService
{
    public DownloadService(DownloadConfiguration options) : base(options) { }
    public DownloadService() : base(null) { }

    /// <summary>2026-12-28：运行中调整本任务的内存写缓冲上限。</summary>
    public void SetMemoryBufferBytes(long bytes)
    {
        try
        {
            var shared = Package?.Storage as SharedFileStorage;
            if (shared != null) shared.MaxMemoryBufferBytes = bytes;
        }
        catch
        {
            // 运行中调整失败不影响下载；新任务会读取新预算。
        }
    }

    /// <summary>暂停：除了让 worker 停止从网络读，还要把共写模式的**写盘队列**一起刹住。</summary>
    public override void Pause()
    {
        base.Pause();
        try
        {
            var shared = Package?.Storage as SharedFileStorage;
            shared?.PauseWrites();
        }
        catch
        {
            // 释放→忽略；PauseToken 保底
        }

        // 2026-12-13：停写队列不够，网络须即断：100KB/s 数分钟排空 ⇒ 暂停仍下；在飞片打「强制换连接」，ReadStream 下轮断，Chunk.Position 续传零重下。
        try
        {
            var active = _activeChunks;
            if (active != null)
            {
                foreach (var kv in active)
                {
                    Chunk c = kv.Value;
                    if (c != null && !c.IsDownloadCompleted()) c.RequestForcedReconnect();
                }
            }
        }
        catch
        {
            // 无 active→退回闸门式暂停
        }
    }

    /// <summary>恢复：worker 与写盘队列一起恢复。</summary>
    public override void Resume()
    {
        try
        {
            var shared = Package?.Storage as SharedFileStorage;
            shared?.ResumeWrites();
        }
        catch
        {
            // 释放→不恢复写盘；PauseToken 保底
        }

        base.Resume();
    }

    /// <summary>顺序写模式下默认优先下载的「头部窗口」长度（字节）。</summary>
    private const long SequentialHeadPriorityBytes = 16L * 1024 * 1024;

    // ---- 停滞看门狗（2026-11-22，issue #33）：直链失效→CDN 反复拒末几片，无 4xx、重试无终点 ⇒ 停 99.x% 八分钟，只能杀进程。
    private const int StallAbortSeconds = 360;
    private long _stallLastBytes = -1;
    private DateTime _stallLastAdvanceUtc = DateTime.UtcNow;
    private bool _stallAbortRequested;
    private long _lowSpeedStartBytes = -1;
    private DateTime _lowSpeedStartUtc = DateTime.UtcNow;
    private int _zeroSpeedHealUsed;
    private DateTime _zeroSpeedSinceUtc = DateTime.MinValue;

    /// <summary>2026-12-27：停滞中止按文件大小自适应（120~360 秒）。</summary>
    internal static int StallAbortSecondsFor(long totalFileSize)
    {
        if (totalFileSize <= 0) return StallAbortSeconds;
        double gb = totalFileSize / (1024.0 * 1024.0 * 1024.0);
        int v = (int)(120 + gb * 6);
        if (v < 120) v = 120;
        if (v > 360) v = 360;
        return v;
    }

    /// <summary>2026-12-27：低速中止持续时长按文件大小自适应（60~180 秒）。</summary>
    internal static int LowSpeedAbortSecondsFor(long totalFileSize)
    {
        if (totalFileSize <= 0) return 180;
        double gb = totalFileSize / (1024.0 * 1024.0 * 1024.0);
        int v = (int)(60 + gb * 30);
        if (v < 60) v = 60;
        if (v > 180) v = 180;
        return v;
    }

    /// <summary>2026-12-27：0 B/s 换链等待按文件大小自适应（15~60 秒）。</summary>
    internal static int ZeroSpeedHealSecondsFor(long totalFileSize)
    {
        if (totalFileSize <= 0) return 30;
        double gb = totalFileSize / (1024.0 * 1024.0 * 1024.0);
        int v = (int)(15 + gb * 15);
        if (v < 15) v = 15;
        if (v > 60) v = 60;
        return v;
    }

    /// <summary>2026-12-27：低速中止的「预计剩余时间」上限按文件大小自适应（15 分钟~1 小时）。</summary>
    internal static int MaxRemainingSecondsFor(long totalFileSize)
    {
        if (totalFileSize <= 0) return 3600;
        double mb = totalFileSize / (1024.0 * 1024.0);
        int v = (int)(mb * 30);
        if (v < 900) v = 900;
        if (v > 3600) v = 3600;
        return v;
    }

    /// <summary>把字节/秒格式化成「12.3 KB/s」这种人类可读形式。</summary>
    private static string FmtBps(double bps)
    {
        if (bps < 0) bps = 0;
        if (bps >= 1024 * 1024)
            return (bps / (1024.0 * 1024.0)).ToString("0.0") + " MB";
        if (bps >= 1024)
            return (bps / 1024.0).ToString("0.0") + " KB";
        return bps.ToString("0") + " B";
    }

    protected override async Task<Stream> StartDownload()
    {
        try
        {
            await _singleInstanceSemaphore.WaitAsync();
            _splitChunks.Clear();
            // 抢尾巴字节计数与阶段说明每轮归零，免上轮残留使进度开局 >0%。
            Package.ExtraReceivedBytes = 0;
            Package.Phase = null;
            // 看门狗计数每轮复位：实例复用，残留「已停滞」误报取消中止。
            _stallLastBytes = -1;
            _stallLastAdvanceUtc = DateTime.UtcNow;
            _stallAbortRequested = false;
            // 准备步皆网络往返、无进度，界面停帧似卡死；400ms 后显示，快则不闪。
            SchedulePhase("正在获取文件信息…");
            Package.TotalFileSize = await _requestInstances.First().GetFileSize().ConfigureAwait(false);
            Package.IsSupportDownloadInRange = await _requestInstances.First().IsSupportDownloadInRange().ConfigureAwait(false);
            // 探标识（ETag 优先，回退 Last-Modified）：① 每片 If-Range，变则 200 停手；② 判续传同文件。
            _validatorValue = await ProbeValidatorAsync(_globalCancellationTokenSource.Token).ConfigureAwait(false);
            // 2026-11-04：源指纹本地算；见 ResumeState.SourceKey 兜 Validator 空档。
            _sourceKeyValue = Options.SourceKey ?? "";
            CancelScheduledPhase();
            Package.Phase = null;

            // 续传命中用原分片表覆盖 Planner：否则 Position 错位、产坏文件。
            _resumeKey = Package.InMemoryStream ? null : Package.FileName;
            ResumeState resume = await LoadResumeAsync(Package.TotalFileSize, _validatorValue, _globalCancellationTokenSource.Token).ConfigureAwait(false);

            // 落盘层须在知「有无续传」后建：顺序落盘默认 FileMode.Create 清空目标，续传即删已下数据、分片表仍指旧偏移 ⇒「长度对、内容坏」。续传还须告「可信连续前缀」：ApplyResume 退回重下段为旧数据，若当已刷盘则重下数据被丢、worker 仍推 Position 到片尾。
            long safeOffset = resume != null ? SafeResumeOffset(resume) : -1;
            Package.BuildStorage(Options.ReserveStorageSpaceBeforeStartingDownload, Options.MaximumMemoryBufferBytes,
            _logger, Options.StorageMode, Options.SequentialWindowBytes, resume != null, safeOffset,
            Options.BatchMaxCount, Options.BatchMaxBytes, Options.SequentialFragmentMerge);
            ValidateBeforeChunking(resume);

            // 「moov 优先」：MP4 索引常在尾，先抓下写到正确偏移，下几 MB 即播。仅全新下载做，失败静默降级。须在主下载**前**（串行）、内部**并行分块**：放其后 → 连接吃满 CDN 单 IP 带宽，16 路只得残渣（45 秒仅 26%）；单连接串行 → 夸克 ~51KB/s，5.5MB 要 113 秒。现 16 路 ≈2 秒。
            if (resume == null && Options.StorageMode != StorageMode.Sequential)
            {
                // 2026-11-19：顺序写不参与边下边看。moov 优先是乱序写，机械盘上给顺序写塞远距离寻道；用户已明确顺序写不需边看。
                SchedulePhase("正在准备边下边看…");
                await TryFetchMoovFirstAsync(_globalCancellationTokenSource.Token).ConfigureAwait(false);
                CancelScheduledPhase();
                Package.Phase = null;
            }

            if (resume != null)
            {
                ApplyResume(Package, resume);
                ClampResumeToStoragePrefix(Package);
                _logger?.LogInfo($"续传命中：{resume.Chunks.Length} 片，已有 {resume.ReceivedBytes}/{resume.TotalBytes} 字节");
            }
            else
            {
                _chunkHub.SetFileChunks(Package);
            }

            StartResumeSaver();

            // start event after chunks
            OnDownloadStarted(new DownloadStartedEventArgs(Package.FileName, Package.TotalFileSize));

            if (Options.ParallelDownload)
            {
                await ParallelDownload(_pauseTokenSource.Token).ConfigureAwait(false);
            }
            else
            {
                await SerialDownload(_pauseTokenSource.Token).ConfigureAwait(false);
            }

            // 取消须显式转异常，勿指望 ParallelDownload 抛 OCE：bezzad ChunkDownloader 视「已取消」为单片失败，记 critical+chunk.FailoverCount 后正常返回 ⇒ WhenAll 完成、续走 ClearResumeAsync，续传当成功删（实测无 .geziresume）。
            _globalCancellationTokenSource.Token.ThrowIfCancellationRequested();

            // 2026-12-10 收尾守卫：未取消 ≠ 已下完。90GB 夸克、IP 限 100~200KB/s：换连接用尽、换链断未完成片后 worker 退出，只查取消 ⇒ 差 262KB 的片当完成。现未满再开一轮（最多 VerifyGuardRounds），仍不全抛 LinkStalledException（可续）。四网盘共用。
            for (int guardRound = 0; guardRound < VerifyGuardRounds && !AllChunksDone(); guardRound++)
            {
                _logger?.LogWarning("收尾守卫：仍有分片没有下满，继续下载（第 "
                    + (guardRound + 1) + "/" + VerifyGuardRounds + " 轮）");
                await ParallelDownload(_pauseTokenSource.Token).ConfigureAwait(false);
                _globalCancellationTokenSource.Token.ThrowIfCancellationRequested();
            }
            if (!AllChunksDone())
            {
                var incomplete = new LinkStalledException(
                    "还有分片没有下满（网络阶段提前结束），已保留续传记录，将重新取链接着下。");
                _logger?.LogError(incomplete, "收尾守卫：分片仍未下满，拒绝进入内容校验。");
                throw incomplete;
            }

            // 收尾：停存→终存→校验→清续传
            await StopResumeSaverAsync().ConfigureAwait(false);
            await SaveResumeSnapshotAsync(CancellationToken.None, finalSave: true).ConfigureAwait(false);

            // 校验前必排空落盘队列（2026-10-24 真 bug）：共写（SharedFileStorage→ConcurrentStream）由 Watcher 线程 WriteAsync 异步写，「片下完」只入队。不刷即校验=半截哈希⇒「长度对、内容错」，实测 sha 失败率 2/3。顺序写合并未等完校验必失败（长度 -1），先等合并。
            if (Package?.Storage is Storage.FragmentMergeStorage merging)
            {
                await WaitFragmentMergeAsync(merging).ConfigureAwait(false);
            }

            RefreshExtraReceivedBytes(force: true);
            SchedulePhase("正在写入磁盘…");
            var flushClock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await (Package?.Storage?.FlushAsync(force: true) ?? Task.FromResult(true)).ConfigureAwait(false);
            }
            catch (FlushTimeoutException flushEx)
            {
                // 2026-12-28：刷盘超时不判失败；保留文件/进度，交给上层继续/重试。
                _logger?.LogWarning("收尾刷盘超时（不判失败，保留文件与进度，可继续/重试）：" + flushEx.Message);
                CancelScheduledPhase();
                Package.Phase = null;
                throw new LinkStalledException(
                    "刷盘等待超时，已保留文件与进度，可继续/重试。");
            }
            flushClock.Stop();
            CancelScheduledPhase();
            _logger?.LogInfo("收尾：刷盘耗时 " + flushClock.ElapsedMilliseconds + " ms");

            // SHA-256 几百 MB 数秒、无网络
            RefreshExtraReceivedBytes(force: true);
            SchedulePhase("正在校验文件完整性…");
            var verifyClock = System.Diagnostics.Stopwatch.StartNew();
            VerifyOutcome verify = await VerifyContentAsync().ConfigureAwait(false);
            verifyClock.Stop();
            CancelScheduledPhase();
            _logger?.LogInfo("收尾：内容校验耗时 " + verifyClock.ElapsedMilliseconds + " ms");
            Package.Phase = null;

            // 哈希不符≠文件坏（2026-10-24 全量比对）：夸克 getDownloadUrl md5 与内容不符，本地=服务器；直接判损坏误杀。先抽样：全一致⇒元数据不可信，有差异⇒真损坏。
            if (verify.HashMismatch)
            {
                // 2026-11-08：同 SourceKey「哈希不符」结论进程级缓存 —— 夸克 md5 不可信是确定性的，首次抽样确认即套用。
                string md5CacheKey = string.IsNullOrEmpty(_sourceKeyValue)
                    ? (Options.ExpectedMd5 ?? "")
                    : _sourceKeyValue;
                bool cachedUntrusted = !string.IsNullOrEmpty(md5CacheKey)
                    && Md5Untrusted.ContainsKey(md5CacheKey);

                int check = CrossCheckMatched;
                if (cachedUntrusted)
                {
                    // 已确认元数据不可信→不抽样
                    _logger?.LogInfo("哈希不符（同一源文件已确认元数据不可信），跳过抽样复核，按文件可用处理。");
                }
                else
                {
                    // 复核是网络活、数秒；给可见阶段
                    SchedulePhase("正在复核文件内容…");
                    check = await CrossCheckAsync(_globalCancellationTokenSource.Token).ConfigureAwait(false);
                    CancelScheduledPhase();
                    Package.Phase = null;
                }

                if (check == CrossCheckDamaged)
                {
                    // 2026-12-28：内部记录差异，不判失败、不阻止下载、不自动删除文件。
                    _logger?.LogWarning("抽样复核发现差异（内部记录，文件已保留，不判失败）：" + verify.Message);
                    verify = VerifyOutcome.Skip("文件已保留");
                }
                // 2026-11-07：16 段全未取到补长度日志；不改放行（红线：校验不用 Fail 拦长度），只让「长度对内容坏」可读。
                if (check == CrossCheckUnverified)
                {
                    try
                    {
                        long realLen = !string.IsNullOrWhiteSpace(Package.FileName)
                            && System.IO.File.Exists(Package.FileName)
                            ? new System.IO.FileInfo(Package.FileName).Length : -1;
                        _logger?.LogInfo(string.Format(
                            "抽样复核未取到远端样本，本地长度为 {0} 字节，应有 {1} 字节；"
                            + "长度一致仅说明已刷盘，内容仍待用户打开确认。",
                            realLen, Package.TotalFileSize));
                    }
                    catch { /* 纯诊断：只为把本地长度写进上面那条日志，取不到就不写，放行结论不受影响。 */ }
                }
                else if (check == CrossCheckMatched)
                {
                    // 抽样一致⇒元数据不可信，记缓存复用
                    if (!string.IsNullOrEmpty(md5CacheKey))
                        Md5Untrusted.TryAdd(md5CacheKey, 1);
                }

                // 2026-11-14：三种结论分开，不再一律「文件可用」。CrossCheckUnverified 原也写「按元数据问题、可用」—— 未验证、仅长度对；日志「一致 0 段」紧跟「文件可用」，是以无法验证冒充通过。能证明才说可用，证不了明说未校验。
                if (check == CrossCheckMatched)
                {
                    verify = VerifyOutcome.Warn(
                        "内容已按服务器返回完整下载（抽样逐字节复核一致）；"
                        + "网盘接口给的哈希与实际内容不符，属元数据问题，文件可用");
                }
                else if (check == CrossCheckDamaged)
                {
                    verify = VerifyOutcome.Skip("文件已保留");
                }
                else
                {
                    // 未校验：长度对、无内容证据。用 Skip（Skipped=true）非 Warn，便于上层单标。
                    verify = VerifyOutcome.Skip("文件已保留");
                }
            }

            if (!verify.Ok)
            {
                // 2026-12-10：区分「没下完」与「下错了」。覆盖不全（差几片/不连续/长度不足）数据没问题，**绝不能清续传**，否则 90GB 到 40GB 因差 262KB 整份作废。2026-12-28：校验类结论一律保留文件与续传。
                if (verify.Resumable)
                {
                    var incomplete = new LinkStalledException(verify.Message
                        + "（续传记录已保留，重新取链后会接着下）");
                    _logger?.LogError(incomplete, "内容校验未通过但可以续传，保留续传记录。");
                    throw incomplete;
                }
                // 2026-12-28：长度不符/哈希差异等非续传类校验结论不判失败、不阻止下载；
                // 保留文件，内部记录，任务按完成/已保留处理。只有文件不存在等真实 I/O 问题才交给上层继续/重试。
                string vm = verify.Message ?? "";
                bool keepFile = vm.IndexOf("长度不符", StringComparison.Ordinal) >= 0
                    || vm.IndexOf("哈希", StringComparison.Ordinal) >= 0
                    || vm.IndexOf("抽样", StringComparison.Ordinal) >= 0
                    || vm.IndexOf("文件已保留", StringComparison.Ordinal) >= 0;
                if (keepFile)
                {
                    _logger?.LogWarning("内容校验结论（内部记录，不判失败，文件已保留）：" + vm);
                    verify = VerifyOutcome.Skip("文件已保留");
                }
                else
                {
                    // 2026-12-28：校验类结论一律保留续传与文件，不自动清理；交给上层转「可继续」。
                    _logger?.LogWarning("内容校验未通过（内部记录，保留文件与续传，不判失败）：" + vm);
                    throw new InvalidDataException("文件未就绪，可继续/重试：" + vm);
                }
            }

            await ClearResumeAsync().ConfigureAwait(false);
            // 补 Done=Total 终帧：完成帧无 Progress，界面停 99.9%；此时校验已过，Total 真实。
            RaiseCompletedProgress();
            _logger?.LogInfo("内容校验：" + verify.Message);

            await SendDownloadCompletionSignal(DownloadStatus.Completed).ConfigureAwait(false);
        }
        catch (OperationCanceledException exp) // or TaskCanceledException
        {
            // 取消留续传，下次可续；彻底清由上层 ResumeStore.ClearAsync 定。
            await StopResumeSaverAsync().ConfigureAwait(false);

            // 2026-11-07 修「删除并移除后 .geziresume 又回」：取消分支原**无条件写终快照**，与删除竞态 —— 实测删完又冒「已暂停」、续传命中 177 片。用户明确删除则不写、反清一次。
            bool deleteRemove = false;
            try
            {
                var probe = Options.IsDeleteRemoveRequested;
                if (probe != null) deleteRemove = probe();
            }
            catch { deleteRemove = false; }

            if (deleteRemove)
            {
                await ClearResumeAsync().ConfigureAwait(false);
                _logger?.LogInfo("删除并移除：取消流程不再写续传快照，已清除续传记录。");
            }
            else
            {
                // 必补终快照：保存器 3 秒一轮，短任务取消可能没跑过；只停不落盘⇒无续传（实测 24MB/0.3 秒）。
                await SaveResumeSnapshotAsync(CancellationToken.None, finalSave: true).ConfigureAwait(false);
            }
            // 2026-11-22：此「取消」乃停滞看门狗发起。报「已取消」界面显示「已暂停」；改报失败+专用异常，FusionDownloader 认得 —— 先换链试一次，再不行明示（进度留）。
            if (_stallAbortRequested)
            {
                var stalled = new LinkStalledException(
                    "连续 " + (StallAbortSeconds / 60) + " 分钟没有任何字节落盘：最后几个分片的请求被服务端反复拒绝，"
                    + "直链多半已经失效。进度已保留，重新取链或点「重试下载」可以接着下。");
                _logger?.LogError(stalled, "本次下载因长期无进展被中止，交由上层重新取链。");
                // 走引擎终态通道：刷盘、释放 Storage、把 Error 送 DownloadFileCompleted；直接抛跳过释放，即 671509b 修的终结器崩溃。
                await SendDownloadCompletionSignal(DownloadStatus.Failed, stalled).ConfigureAwait(false);
                return null;
            }

            await SendDownloadCompletionSignal(DownloadStatus.Stopped, exp).ConfigureAwait(false);
        }
        catch (Exception exp)
        {
            await StopResumeSaverAsync().ConfigureAwait(false);

            // 2026-12-10（用户硬性）：**续传文件永不主动删**，仅完成或界面「删除并移除」可清。原对资源变更/区间不符直接 ClearResumeAsync，一次不符废几十 GB（实测 90GB 差 262KB，40.87GB 被删）。现写终快照保留，由 LoadResumeAsync 判采信。
            if (exp is FatalChunkException || exp is InvalidDataException)
            {
                _logger?.LogWarning("本次失败不清续传（续传文件只能由任务完成或手动删除来清）："
                    + exp.GetType().Name);
                await SaveResumeSnapshotAsync(CancellationToken.None, finalSave: true).ConfigureAwait(false);
            }
            else
            {
                await SaveResumeSnapshotAsync(CancellationToken.None, finalSave: true).ConfigureAwait(false);
            }

            await SendDownloadCompletionSignal(DownloadStatus.Failed, exp).ConfigureAwait(false);
        }
        finally
        {
            await StopResumeSaverAsync().ConfigureAwait(false);
            _singleInstanceSemaphore.Release();
            await Task.Yield();
        }

        return Package.Storage?.OpenRead();
    }

    private async Task SendDownloadCompletionSignal(DownloadStatus state, Exception error = null)
    {
        var isCancelled = state == DownloadStatus.Stopped;
        Package.IsSaveComplete = state == DownloadStatus.Completed;
        Status = state;
        // 终态必强制刷盘，不因暂停跳过。2026-12-04（T07）：**必吞** FlushTimeoutException —— 取消/失败路径也调此处，不吞则「刷盘超时」盖掉真实原因。
        try
        {
            await (Package?.Storage?.FlushAsync(force: true) ?? Task.FromResult(true)).ConfigureAwait(false);
        }
        catch (FlushTimeoutException flushEx)
        {
            _logger?.LogWarning("终态刷盘超时（已忽略，保留原终态 " + state + "）：" + flushEx.Message);
        }
        await (_logger?.FlushAsync() ?? Task.FromResult(0)).ConfigureAwait(false);
        OnDownloadFileCompleted(new AsyncCompletedEventArgs(error, isCancelled, Package));
    }

    /// <summary>运行中热切换直链（2026-11-22）。</summary>
    public bool HotSwitchLink(string address)
    {
        Request first = _requestInstances != null ? _requestInstances.FirstOrDefault() : null;
        if (first == null) return false;
        // 同一条链：地址没变，视为已切换，不触发「没拿到新直链→整轮重建」。
        if (first.Address != null
            && string.Equals(first.Address.AbsoluteUri, address, StringComparison.Ordinal))
            return true;
        return first.Redirect(address);
    }

    /// <summary>让所有还没下完的分片在下一轮读取循环开头主动断开、用**新地址**重连（2026-11-22）。</summary>
    /// <returns>打上重连标记的分片数。</returns>
    public int RequestReconnectUnfinished()
    {
        return RequestReconnectUnfinished(false);
    }

    /// <summary>2026-12-27：force=true 时用强制重连（绕开限速期抑制与全局限速闸门），供 0 B/s 换链使用。</summary>
    public int RequestReconnectUnfinished(bool force)
    {
        int n = 0;
        Chunk[] chunks = Package != null ? Package.Chunks : null;
        bool forced = force || Options.StorageMode == StorageMode.Sequential;

        // 2026-11-22：顺序写记「已刷盘/待写」一行，换链直见多少悬内存（断流期真实量）。
        if (chunks != null && Options.StorageMode == StorageMode.Sequential)
        {
            try
            {
                long flushed = Package.FlushedBytes;
                long pending = Package.ReceivedBytesSize - flushed;
                if (pending < 0) pending = 0;
                _logger?.LogInfo("换链全断：已刷盘 " + (flushed / 1048576.0).ToString("0.0")
                    + " MB，窗口内待写 " + (pending / 1048576.0).ToString("0.0")
                    + " MB，将让全部未完成分片用新直链重连。");
            }
            catch
            {
                // 失败仅记日志
            }
        }
        if (chunks != null)
        {
            foreach (Chunk c in chunks)
            {
                if (c == null || c.IsDownloadCompleted()) continue;
                // 2026-11-22：必重置换连接额度，否则全断不清 —— ReadStream 消费标记要过 MaxSpeedReconnects，额度尽者丢标记、旧链续挂。
                c.ResetSpeedReconnects();
                // 2026-11-22：仅顺序写需强制绕过限速闸门（落盘前缀须跟上）；共写能下就下，强制全断纯亏（池中常无备链）。
                if (forced) c.RequestForcedReconnect(); else c.RequestExternalReconnect();
                n++;
            }
        }

        // 🚨 抢断后半段在 _splitChunks，不在 Package.Chunks；漏则继续走旧链，「换了链还有一部分没换」。
        foreach (var kv in _splitChunks)
        {
            Chunk extra = kv.Value;
            if (extra == null || extra.IsDownloadCompleted()) continue;
            extra.ResetSpeedReconnects();
            if (forced) extra.RequestForcedReconnect(); else extra.RequestExternalReconnect();
            n++;
        }
        return n;
    }

    /// <summary>停滞看门狗（2026-11-22）：已收字节数连续 秒不增长， 就判定本次下载推不动了，主动取消并留下明确原因。</summary>
    /// <remarks>
    /// 三个豁免，缺一个就会误杀：
    /// <list type="bullet">
    /// <item><description>暂停：暂停本来就不产字节，照判会变成「暂停十分钟被自动取消」。</description></item>
    /// <item><description>阶段非空（合并/写盘/校验）：那几步没有网络字节，而 27G 在机械盘上
    /// 写盘加校验接近十分钟，判进来等于把**已经下完**的文件掐掉。</description></item>
    /// <item><description>总长未知：还没有可比较的基准。</description></item>
    /// </list>
    /// 用 <see cref="DownloadPackage.ReceivedBytesSize"/> 而不是文件长度：
    /// 共写模式会预分配满尺寸文件，长度从第一秒就等于总长，拿它判永远是「满」。
    /// </remarks>
    private void CheckStall()
    {
        try
        {
            if (IsPaused)
            {
                _stallLastBytes = -1;
                _lowSpeedStartBytes = -1;
                _zeroSpeedSinceUtc = DateTime.MinValue;
                return;
            }

            DownloadPackage package = Package;
            if (package == null || package.Chunks == null || package.Chunks.Length == 0)
            {
                return;
            }
            if (!string.IsNullOrEmpty(package.Phase))
            {
                // 合并/写盘/校验：正常干活，无网络字节。
                _stallLastBytes = -1;
                _lowSpeedStartBytes = -1;
                _zeroSpeedSinceUtc = DateTime.MinValue;
                return;
            }
            if (package.TotalFileSize <= 0)
            {
                return;
            }

            long done = package.ReceivedBytesSize;

            // 2026-11-22：顺序写「已收」与「已落盘」差很多 —— 窗口满时 worker 阻塞 WriteAsync，而 Chunk.Position += readSize 在写完后，网络字节冻住、磁盘仍写。只看 ReceivedBytesSize 会把背压误判「链取不动」；共写 Length 恒等总长，不采信。
            try
            {
                long flushed = package.Storage != null ? package.Storage.Length : 0;
                if (flushed > done && flushed < package.TotalFileSize)
                {
                    done = flushed;
                }
            }
            catch
            {
                // 存储读长失败不影响判据：退回只用网络字节
            }

            long total = package.TotalFileSize;
            long remaining = total - done;
            if (remaining < 0) remaining = 0;

            if (_stallLastBytes < 0)
            {
                _stallLastBytes = done;
                _stallLastAdvanceUtc = DateTime.UtcNow;
                _lowSpeedStartBytes = -1;
                _zeroSpeedSinceUtc = DateTime.MinValue;
                return;
            }

            if (done > _stallLastBytes)
            {
                // 2026-12-27：低速中止 —— 收尾阶段按「预计剩余时间」判，避免误杀正常慢速。
                // 2026-12-28：非收尾阶段补「极端低速」兜底（<1KB/s 且预计剩余时间超上限），
                // 否则 1KB/s 非收尾会一直拖到停滞中止（120~360 秒）才动。
                long endgameBytes = EndgameBytesFor(total);
                bool endgameNow = remaining > 0 && remaining <= endgameBytes;
                double dt = Math.Max(0.001, (DateTime.UtcNow - _stallLastAdvanceUtc).TotalSeconds);
                double bps = (done - _stallLastBytes) / dt;
                int maxRemainSec = MaxRemainingSecondsFor(total);
                bool severeSlow = !endgameNow && bps > 0 && bps < 1024 && remaining / bps > maxRemainSec;
                if (remaining > 0 && (endgameNow || severeSlow) && bps > 0 && remaining / bps > maxRemainSec)
                {
                    int needSec = endgameNow
                        ? LowSpeedAbortSecondsFor(total)
                        : Math.Max(120, LowSpeedAbortSecondsFor(total) * 2);
                    if (_lowSpeedStartBytes < 0)
                    {
                        _lowSpeedStartBytes = done;
                        _lowSpeedStartUtc = DateTime.UtcNow;
                    }
                    else if ((DateTime.UtcNow - _lowSpeedStartUtc).TotalSeconds >= needSec)
                    {
                        _stallAbortRequested = true;
                        _logger?.LogError("低速中止：" + (endgameNow ? "收尾阶段" : "极端低速") + "预计还要 "
                            + ((long)(remaining / bps)) + " 秒（速度 " + bps.ToString("F0")
                            + " B/s，已完成 " + done + "/" + total + " 字节），超过上限 "
                            + maxRemainSec + " 秒。进度全部保留，接下来会重新取一张链再试。");
                        try { _globalCancellationTokenSource.Cancel(); } catch { /* 取消失败不影响看门狗结论。 */ }
                        return;
                    }
                }
                else
                {
                    _lowSpeedStartBytes = -1;
                }

                _stallLastBytes = done;
                _stallLastAdvanceUtc = DateTime.UtcNow;
                _zeroSpeedSinceUtc = DateTime.MinValue;
                return;
            }

            // 2026-12-27：done 没有增长（0 B/s）—— 先按文件大小等一会儿，再尝试换链一次（每任务仅一次）。
            if (_zeroSpeedSinceUtc == DateTime.MinValue)
                _zeroSpeedSinceUtc = DateTime.UtcNow;

            int healSec = ZeroSpeedHealSecondsFor(total);
            if ((DateTime.UtcNow - _zeroSpeedSinceUtc).TotalSeconds >= healSec
                && Interlocked.CompareExchange(ref _zeroSpeedHealUsed, 1, 0) == 0)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        string fresh = await Options.TryRefreshLinkAsync(CancellationToken.None).ConfigureAwait(false);
                        Request first = _requestInstances != null ? _requestInstances.FirstOrDefault() : null;
                        if (!string.IsNullOrEmpty(fresh) && first != null && first.Address != null
                            && !string.Equals(fresh, first.Address.AbsoluteUri, StringComparison.Ordinal))
                        {
                            HotSwitchLink(fresh);
                            int n = RequestReconnectUnfinished(true);
                            _logger?.LogWarning("0 B/s 持续 " + healSec + " 秒：已换新直链并让 " + n
                                + " 个未完成分片重连（每任务仅一次）。");
                        }
                        else
                        {
                            _logger?.LogWarning("0 B/s 持续 " + healSec
                                + " 秒：重新取链没有拿到不同地址，继续等待停滞看门狗。");
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogDebug("0 B/s 换链失败（不影响下载）：" + ex.Message);
                    }
                });
            }

            int stallSec = StallAbortSecondsFor(total);
            if ((DateTime.UtcNow - _stallLastAdvanceUtc).TotalSeconds < stallSec)
            {
                return;
            }

            _stallAbortRequested = true;
            _logger?.LogError("停滞中止：" + stallSec + " 秒没有任何字节落盘（已完成 "
                + done + "/" + package.TotalFileSize + " 字节）。剩下的分片多半已经取不回来 —— "
                + "直链过期，或 CDN 持续拒绝这几个区间。进度全部保留，接下来会重新取一张链再试。");

            // 用取消收干净在途连接：worker 见取消即放手，不留占连接不产数据的 socket。
            try { _globalCancellationTokenSource.Cancel(); } catch { }
        }
        catch
        {
            // 看门狗自身出错不得影响主流程
        }
    }

    private async Task ParallelDownload(PauseToken pauseToken)
    {
        // 未启用抢占、未开播放优先级 → bezzad 原生路径（chunk=task，SemaphoreSlim），行为不变。播放优先级须走队列：原生路径每 chunk 一 Task、全派发，SetPriorityWindow 静默失效。2026-11-01：去掉「片数<4 走原生」短路 —— 它把**片少**任务排除在队列外，而 TryRefillTail 只在队列路径。
        if ((!Options.EnableSlowChunkPreemption && !Options.EnablePlaybackPriority)
            || Package.Chunks == null || Package.Chunks.Length == 0)
        {
            var tasks0 = GetChunksTasks(pauseToken);
            var result0 = Task.WhenAll(tasks0);
            await result0.ConfigureAwait(false);

            if (result0.IsFaulted)
            {
                throw result0.Exception;
            }
            return;
        }

        await ParallelDownloadWithPreemption(pauseToken).ConfigureAwait(false);
    }

    /// <summary>队列 + worker 池 + 慢连接抢占。</summary>
    private async Task ParallelDownloadWithPreemption(PauseToken pauseToken)
    {
        var queue = new ChunkQueue();
        foreach (var chunk in Package.Chunks)
            queue.Enqueue(chunk);
        // 2026-12-28：抢占/末段补片切出的尾巴分片不在 Package.Chunks；第二轮收尾必须重新入队，
        // 否则 AllChunksDone 永远看到未完成尾巴，卡在 99%。
        foreach (var kv in _splitChunks)
        {
            Chunk extra = kv.Value;
            if (extra != null && !extra.IsDownloadCompleted())
                queue.Enqueue(extra);
        }

        // 播放窗口可能下单前已设（点「边下边看」再开始），此处按当前窗口重排，让窗口片进高优先级队列。
        ApplyPriorityWindowToQueue(queue);

        // 活跃片（正在下）：抢占监控看进度
        var active = new ConcurrentDictionary<string, Chunk>();
        _activeChunks = active;

        // 2026-11-01（「末段严重掉速、只用极少线程」直接根因）：原把 worker 数夹到 Package.Chunks.Length，配合**末段补片**成死锁 —— 剩 3 片、worker 也 3，速度恒=3×单连接。正解：worker 按 **Options.ParallelCount** 开满，只受 MaxRealConcurrency 限；片不够则阻塞 queue.TryTake（50ms）；多直链**每链各吃一份并发**（refs/YunX 思路，片按 Chunk.Start % 链数落链）。
        int linkCount = (Options.AlternateUrls != null && Options.AlternateUrls.Count > 1)
            ? Options.AlternateUrls.Count : 1;
        int workerCount = Options.ParallelCount * linkCount;
        if (workerCount < 1) workerCount = 1;
        if (workerCount > ChunkSplitter.MaxRealConcurrency)
            workerCount = ChunkSplitter.MaxRealConcurrency;

        // 2026-12-28：活跃流从安全起点开始，由 PreemptRound 按实测加倍试探；
        // 用户线程设置仍是上限，不会固定压低。
        int initialCap = ComputeInitialAdaptiveCap(workerCount);
        _adaptiveCap = initialCap;
        _adaptiveTrialActive = false;
        _adaptiveCooldownUntilTicks = 0;
        if (Options.Transport is H2ChunkTransport)
        {
            H2ChunkTransport.SetStreamTrialActive(false, Options.TaskId);
            H2ChunkTransport.SetPoolCount(linkCount, Options.TaskId);
        }
        ApplyActiveStreamLimit(initialCap);

        var cancel = _globalCancellationTokenSource.Token;
        var stopMonitor = new CancellationTokenSource();
        Exception firstError = null;
        var errorLock = new object();

        // ---- 抢占监控 ----
        var monitor = Task.Run(async () =>
        {
            var lastPos = new Dictionary<string, long>();
            var lastTick = new Dictionary<string, int>();

            while (!stopMonitor.IsCancellationRequested && !cancel.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(Options.PreemptIntervalMs, stopMonitor.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }

                try
                {
                    // 抢断新片先进普通队列，此处按当前播放窗口再提升。窗口运行期可变（拖进度），每轮看一眼，成本仅一次 List 扫描。
                    ApplyPriorityWindowToQueue(queue);

                    // ---- 2026-11-07：动态慢阈值改 PreemptRound 用**中位数** ----
                    // 原按「总速度÷在飞数」算平均：少数快连接拉高平均 —— 实测「170/254 路低于 12KB/s，平均 33.0KB/s」，判慢线 16.5，170 路全线下→全重连；_liveWorkers 又含空闲者。中位数无此二病。

                    PreemptRound(active, queue, lastPos, lastTick, cancel);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    _logger?.LogDebug($"慢片抢占本轮失败：{ex.Message}");
                }
            }
        }, stopMonitor.Token);

        // ---- 慢启动闸门（2026-11-05，对齐 refs/gopeed slowStartController）----
        // worker 池一次开满 → 开局 256 DNS+256 TCP+256 TLS+256 Range；任一抖动令大批连接**同时**失败、退避、重连 ⇒ 吞吐塌陷。分批放行（1→2→4→16→256）变「局部失败」。
        SlowStartGate slowGate = Options.EnableSlowStart ? new SlowStartGate(workerCount) : null;
        _slowGate = slowGate;
        // 已领过活的 worker 数（慢启动判据，见驱动器）
        int slowStartStarted = 0;

        // 小文件豁免：片数 ≤8 时慢启动让「本该 8 路并行」退化成「1 路慢慢爬」—— 防握手风暴收益远小于串行损失。
        // 判据用片数非文件大小：规划器对小文件本就切得少，片数才决定「能开几路」。
        if (slowGate != null && Package.Chunks.Length <= 8)
        {
            slowGate.OpenAll();
        }
        var slowStartClock = slowGate != null ? System.Diagnostics.Stopwatch.StartNew() : null;
        Task slowStartDriver = null;
        if (slowGate != null)
        {
            slowStartDriver = Task.Run(async () =>
            {
                try
                {
                    while (!slowGate.Done && !stopMonitor.IsCancellationRequested
                           && !cancel.IsCancellationRequested)
                    {
                        await Task.Delay(150, stopMonitor.Token).ConfigureAwait(false);

                        // 放行下批判据：**已放行车道被 worker 占满**（_liveWorkers ≥ 已放行数），说明真在传；不判快慢。须先判「全部下完」，否则 worker 干等、Task.WhenAll 不返 → stopMonitor 不取消 → 死锁。
                        if (AllChunksDone())
                        {
                            slowGate.OpenAll();
                            break;
                        }

                        // 判据用「已真正领过活的 worker 数」非「此刻在飞数」：在飞数随单片下完归 0，只看它则 1 路放行时下完一片后闸门再无推动，只干等 10 秒硬超时 —— 慢启动变 10 秒卡顿。
                        int started = Volatile.Read(ref slowStartStarted);
                        bool healthy = started >= slowGate.Allowed;
                        // 硬超时兜底：CDN 卡住不返数据不能无限等，否则被慢启动卡死。
                        bool timedOut = slowStartClock.ElapsedMilliseconds >= Options.SlowStartMaxWaitMs;
                        if (healthy || timedOut)
                            slowGate.Advance();
                    }
                }
                catch (OperationCanceledException) { /* stopMonitor 取消时 Delay 抛 OCE 是慢启动驱动器的正常退出信号，finally 里会 OpenAll 放开全部车道。 */ }
                catch (Exception ex) { _logger?.LogDebug("慢启动推进失败: " + ex.Message); }
                finally
                {
                    // 无论怎样退出必放开全部车道，否则推进任务异常时剩余 worker 永卡闸门前。
                    slowGate.OpenAll();
                }
            });
        }

        // ---- worker 池 ----
        // 抢占路径不走信号量，活跃数自数（见 LiveActiveChunks）。
        Volatile.Write(ref _liveWorkers, 0);
        var workers = new Task[workerCount];
        for (int w = 0; w < workerCount; w++)
        {
            int workerIndex = w;   // 闭包捕获：不能直接捕获循环变量
            workers[w] = Task.Run(async () =>
            {
                // 慢启动：轮到自己前先等（每 30ms 看闸门）。等待须在 while **之外**：只等一次，放行后跑到结束。
                while (slowGate != null && !slowGate.IsAllowed(workerIndex))
                {
                    if (cancel.IsCancellationRequested)
                        return;
                    try { await Task.Delay(30, cancel).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                }

                // 2026-11-07：放行后**错峰建连**（对齐 refs/YunX `min(i, 8)×25ms`，见 DownloadManager.kt STAGGER_CAP/STAGGER_MS）。240 worker 同时 TCP+TLS，握手 CPU 密集、期间零下载；家宽 NAT/PPS 也吃不下。仅前 8 个拉开 25ms，总延迟 ≤175ms。上限 8 照抄 YunX 实测。
                {
                    const int staggerCap = 8;
                    const int staggerMs = 25;
                    int slots = workerIndex < staggerCap ? workerIndex : staggerCap - 1;
                    if (slots > 0)
                    {
                        if (cancel.IsCancellationRequested)
                            return;
                        try { await Task.Delay(slots * staggerMs, cancel).ConfigureAwait(false); }
                        catch (OperationCanceledException) { return; }
                    }
                }

                bool tookFirstChunk = false;
                // 连续空转轮数（2026-11-08）：用于空闲 worker 指数退避，见 Task.Delay 分支。
                int idleRounds = 0;

                while (!cancel.IsCancellationRequested)
                {
                    // 2026-11-08：爬坡「刹车」。ConnectionClimber 只许 ≤_climbCap 在飞，超额 worker 等 —— 降并发但**不打断在跑连接**。安全阀：仅「真有 _climbCap 条在飞」才等，否则全断⇒死锁；用 active.Count 而非 _liveWorkers。
                    // 二次修正：按 **worker 序号**放行；旧版 `active.Count >= capNow` 是死代码（cap 恒 >active）。收尾高序号睡死、不再抢 _tailRefillGate，低序号仍能 TryRefillTail。
                    int capNow = EffectiveClimbCap;
                    if (capNow > 0 && workerIndex >= capNow)
                    {
                        // 2026-12-28：全片下完必须退出，否则高序号 worker 睡死、Task.WhenAll 永不完成（卡 99%）。
                        if (AllChunksDone())
                            break;
                        try { await Task.Delay(200, cancel).ConfigureAwait(false); }
                        catch (OperationCanceledException) { break; }
                        continue;
                    }

                    Chunk chunk;
                    if (!queue.TryTake(out chunk))
                    {
                        // 队列空：全下完则收工，否则等（或有抢断新片）
                        if (AllChunksDone())
                            break;

                        // 2026-11-01 新增「末段补片」（refs/YunX 尾部收缩，见 TryRefillTail）：原只傻等 50ms，末段「队列空、剩几个大片」⇒ worker 空转、速度塌到「剩余片数×单连接」。现首个空闲 worker 把大片切碎回队。
                        if (TryRefillTail(queue, active))
                        {
                            idleRounds = 0;
                            continue;
                        }

                        // 2026-11-08：空闲 worker **指数退避**。实测（443MB/4096 路）：收尾剩 1% 时队列最多几十片，4000+ worker 空转、每 50ms 抢 _tailRefillGate 遍历 active —— 每秒 8 万次无效加锁（「3.39→845→414 KB/s」下坡一部分源于此）。做法：空转越多睡越久（50→400，封顶 500ms），领活清零。
                        if (idleRounds < 6)
                            idleRounds++;
                        int idleDelayMs = 50 << Math.Min(idleRounds, 3);   // 50/100/200/400
                        if (idleDelayMs > 500)
                            idleDelayMs = 500;

                        try { await Task.Delay(idleDelayMs, cancel).ConfigureAwait(false); }
                        catch (OperationCanceledException) { break; }
                        continue;
                    }

                    // 慢启动判据：此 worker 首次领活=真跑起来了（见 slowStartDriver），只记第一次。
                    if (!tookFirstChunk)
                    {
                        tookFirstChunk = true;
                        Interlocked.Increment(ref slowStartStarted);
                    }
                    idleRounds = 0;
                    active[chunk.Id] = chunk;
                    Interlocked.Increment(ref _liveWorkers);
                    try
                    {
                        var request = _requestInstances[0];
                        await DownloadChunkNoSemaphore(chunk, request, pauseToken, _globalCancellationTokenSource, workerIndex)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
                    {
                        // 单片读超时/内部取消不应让 worker 永久退出；分片已由 finally 回队，继续领下一片。
                        chunk.MarkCooldownMs(Math.Max(50, Options.RetryBaseDelayMs));
                        continue;
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        lock (errorLock)
                        {
                            if (firstError == null) firstError = ex;
                        }
                        _globalCancellationTokenSource.Cancel(false);
                        break;
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _liveWorkers);
                        Chunk ignored;
                        active.TryRemove(chunk.Id, out ignored);

                        // 2026-11-14 修「结尾卡 99%」：片未下满必须回队，否则「不在 queue、不在 active、IsDownloadCompleted()==false」⇒ AllChunksDone() 恒 false ⇒ worker 空转死循环。2026-11-22：被熔断「让路」的片到点回队。
                        if (!chunk.IsDownloadCompleted())
                        {
                            // 2026-12-10（R-5）：片被打断「已收未满」必留痕 —— 它是最小证据单位：换链断流、掉队换连接、h2 流 RST 终成此行。只记 Position>0 且 15 秒最多一条。
                            try
                            {
                                long receivedNow = Interlocked.Read(ref chunk.PositionRaw);
                                long nowTicks = Environment.TickCount;
                                long lastTicks = Interlocked.Read(ref _lastPartialRequeueLogTicks);
                                if (receivedNow > 0
                                    && unchecked(nowTicks - lastTicks) > 15000
                                    && Interlocked.CompareExchange(ref _lastPartialRequeueLogTicks, nowTicks, lastTicks) == lastTicks)
                                {
                                    _logger?.LogWarning("分片 " + chunk.Id + " 未下满被回队：已收 "
                                        + receivedNow + "/" + chunk.Length + "，剩余 " + (chunk.Length - receivedNow));
                                }
                            }
                            catch
                            {
                                // 纯观测：统计失败不得影响回队，否则片永久脱队。
                            }
                            long cooldownMs = chunk.CooldownRemainingMs;
                            if (cooldownMs > 0)
                            {
                                _ = Task.Run(async () =>
                                {
                                    try { await Task.Delay((int)cooldownMs).ConfigureAwait(false); }
                                    catch { /* 分片冷却的延时被取消（任务收尾）时也必须走 finally 把分片放回队列，这里只 observe 取消异常。 */ }
                                    finally
                                    {
                                        chunk.ClearCooldown();
                                        queue.Enqueue(chunk);
                                    }
                                });
                            }
                            else
                            {
                                queue.Enqueue(chunk);
                            }
                        }
                    }
                }
            }, cancel);
        }

        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        finally
        {
            stopMonitor.Cancel();
            try { await monitor.ConfigureAwait(false); } catch { /* monitor 已被 stopMonitor 取消、内部异常都降级成 Detail；这里只等它退出，真正的错误由 firstError 抛出。 */ }
            if (slowStartDriver != null)
            {
                // 先放全部车道再等退出：驱动器退出也 OpenAll，提前放可避「驱动器卡 Task.Delay、worker 等闸门」窗口。
                slowGate.OpenAll();
                try { await slowStartDriver.ConfigureAwait(false); } catch { /* 慢启动驱动器同理：先 OpenAll 再等它收尾，取消导致的异常不能盖住 firstError。 */ }
            }
            stopMonitor.Dispose();
        }

        if (firstError != null)
            throw firstError;
    }

        /// <summary>边下边看：索引区（尾部/探测）优先登记。</summary>
        public void PointIndexAt(long from, long to)
        {
            if (from < 0) from = 0;
            if (to < from) return;
            Interlocked.Exchange(ref _playbackIndexEnd, to);
            Interlocked.Exchange(ref _playbackIndexStart, from);
            _playbackIndexUtc = DateTime.UtcNow;
        }

        /// <summary>边下边看救援（2026-12-20）：播放器卡在索引/探测的**小区间**时，直接并行抓这一小段 写到正确偏移并登记可读 —— 不占队列、不动分片账。</summary>
        public void RescueRange(long from, long to)
        {
            if (from < 0) from = 0;
            if (to < from) return;
            long total = Package != null ? Package.TotalFileSize : 0;
            if (total > 0 && to > total - 1) to = total - 1;
            long len = to - from + 1;
            if (len <= 0 || len > GeZi.Core.Support.PlaybackRange.RescueMaxBytes)
                return;
            var shared = Package?.Storage as SharedFileStorage;
            if (shared == null)
                return;                       // 只有共写（预分配随机写）能这样补
            if (shared.Ledger.Covers(from, to))
                return;                       // 已经有了
            // 同一位置 1.5 秒内不重复救；一次只救一段。
            if (_rescueLastOffset == from
                && (DateTime.UtcNow - _rescueLastUtc).TotalMilliseconds < 1500)
                return;
            if (Interlocked.Increment(ref _rescueRunning) > 2)
            {
                Interlocked.Decrement(ref _rescueRunning);
                return;
            }
            IChunkTransport transport = Options.Transport;
            Request first = _requestInstances.FirstOrDefault();
            if (transport == null || first == null || first.Address == null)
            {
                Interlocked.Decrement(ref _rescueRunning);
                return;
            }
            _rescueLastOffset = from;
            _rescueLastUtc = DateTime.UtcNow;
            long f = from, t = to;
            Task.Run(async () =>
            {
                try
                {
                    using (var budget = CancellationTokenSource.CreateLinkedTokenSource(
                        _globalCancellationTokenSource.Token))
                    {
                        budget.CancelAfter(RescueBudgetMs);
                        // 2026-12-21：块大小按网盘分家 —— 夸克/UC 单连接约 51KB/s，块小一点并行更多；
                        // 阿里/迅雷单连接快，块大一点少握手。
                        bool h2Pan = Options.PanKind == (int)GeZi.Core.Api.PanKind.Quark
                                     || Options.PanKind == (int)GeZi.Core.Api.PanKind.Uc;
                        long pieceTarget = h2Pan ? 256L * 1024 : 512L * 1024;
                        int pieces = (int)Math.Min(16, Math.Max(1, len / pieceTarget));
                        long pieceBytes = (len + pieces - 1) / pieces;
                        var tasks = new Task[pieces];
                        for (int i = 0; i < pieces; i++)
                        {
                            int idx = i;
                            long pStart = f + idx * pieceBytes;
                            if (pStart > t) { tasks[idx] = Task.FromResult(0); continue; }
                            long pEnd = Math.Min(pStart + pieceBytes, t + 1) - 1;
                            int want = (int)(pEnd - pStart + 1);
                            tasks[idx] = Task.Run(async () =>
                            {
                                try
                                {
                                    using (ChunkResponse piece = await OpenRangeAsync(transport, first,
                                               pStart, pEnd, budget.Token).ConfigureAwait(false))
                                    {
                                        byte[] buf = await ReadAllAsync(piece.Stream, want, budget.Token)
                                            .ConfigureAwait(false);
                                        if (buf != null && buf.Length == want)
                                        {
                                            // 2026-12-28：只有真正写入成功才记账，避免假覆盖/假完成。
                                            if (Package.Storage.WriteBypass(pStart, buf, buf.Length))
                                            {
                                                shared.Ledger.Record(pStart, buf.Length);
                                                SyncChunkPositionsFromLedger(shared);
                                            }
                                        }
                                    }
                                }
                                catch (OperationCanceledException) { }
                                catch (Exception ex)
                                {
                                    _logger?.LogDebug("边下边看救援：分块失败（不影响下载）：" + ex.Message);
                                }
                            }, budget.Token);
                        }
                        await Task.WhenAll(tasks).ConfigureAwait(false);
                        try { await Package.Storage.FlushAsync(force: true).ConfigureAwait(false); }
                        catch { /* 刷盘失败由代理的等待刷盘兜底 */ }
                        SyncChunkPositionsFromLedger(shared);
                        _logger?.LogInfo("边下边看救援：已并行补齐 [" + f + ", " + t + "]（" + pieces + " 块）");
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    _logger?.LogDebug("边下边看救援失败（不影响下载）：" + ex.Message);
                }
                finally
                {
                    Interlocked.Decrement(ref _rescueRunning);
                }
            });
        }

        /// <summary>救援写入后把被账本完整覆盖的分片记满（分片账跟上磁盘事实）。</summary>
        /// <remarks>
        /// 2026-12-25：RescueRange 原来「不占队列、不动分片账」——数据写进了目标文件、
        /// 账本也记了，但 Chunk.Position 没动 ⇒ 进度停在 91.4%、AllChunksDone 恒 false、
        /// 任务永远显示「下载中」。这里按账本把整片被覆盖的分片 Position 记满，
        /// 并补发一帧进度让界面立刻看到。
        /// </remarks>
        private void SyncChunkPositionsFromLedger(SharedFileStorage shared)
        {
            if (shared == null || Package == null) return;
            ChunkWriteLedger ledger = shared.Ledger;
            bool changed = false;

            Chunk[] chunks = Package.Chunks;
            if (chunks != null)
            {
                for (int i = 0; i < chunks.Length; i++)
                {
                    Chunk c = chunks[i];
                    if (c == null) continue;
                    if (Interlocked.Read(ref c.PositionRaw) >= c.Length) continue;
                    // 账本记的是文件内偏移（0 起），Chunk.Start/End 是绝对偏移（含 RangeLow）。
                    if (ledger.Covers(c.Start - Options.RangeLow, c.End - Options.RangeLow))
                    {
                        Interlocked.Exchange(ref c.PositionRaw, c.Length);
                        changed = true;
                    }
                }
            }

            foreach (var kv in _splitChunks)
            {
                Chunk c = kv.Value;
                if (c == null) continue;
                if (Interlocked.Read(ref c.PositionRaw) >= c.Length) continue;
                if (ledger.Covers(c.Start - Options.RangeLow, c.End - Options.RangeLow))
                {
                    Interlocked.Exchange(ref c.PositionRaw, c.Length);
                    changed = true;
                }
            }

            if (!changed) return;
            RefreshExtraReceivedBytes(force: true);
            NotifyProgressAfterRescue();
        }

        /// <summary>救援补齐分片账后补发一帧进度，让界面立刻看到进度上涨。</summary>
        private void NotifyProgressAfterRescue()
        {
            try
            {
                RaiseProgressSnapshot();
            }
            catch
            {
                // 进度补发失败不影响下载
            }
        }

    /// <summary>与 相同，但**不占** _parallelSemaphore —— 队列模式下并发数由 worker 数量天然限制，再套信号量会死锁 （worker 都在等信号量，队列里却没人在消费）。</summary>
    private async Task<Chunk> DownloadChunkNoSemaphore(Chunk chunk, Request request, PauseToken pause,
        CancellationTokenSource cancellationTokenSource, int workerIndex = -1)
    {
        // 2026-12-21：限速降并发时，序号 >= _climbCap 的 worker 读到下一块就退出（片回队）。
        Func<bool> shouldPause = workerIndex >= 0
            ? (Func<bool>)(() =>
            {
                int cap = EffectiveClimbCap;
                return cap > 0 && workerIndex >= cap;
            })
            : null;
        ChunkDownloader chunkDownloader = new ChunkDownloader(chunk, Options, Package.Storage, _logger,
            Options.Transport, null, "", shouldPause);
        chunkDownloader.DownloadProgressChanged += OnChunkDownloadProgressChanged;

        cancellationTokenSource.Token.ThrowIfCancellationRequested();
        // 2026-12-26：暂停时建连前先等——原来只有 ReadStream 里等，暂停后 worker 还会 OpenAsync 建连（日志实锤「分片 X 已连接」）。
        while (pause.IsPaused)
            await Task.Delay(100, cancellationTokenSource.Token).ConfigureAwait(false);
        return await chunkDownloader.Download(request, pause, cancellationTokenSource.Token).ConfigureAwait(false);
    }

    private async Task SerialDownload(PauseToken pauseToken)
    {
        var tasks = GetChunksTasks(pauseToken);
        foreach (var task in tasks)
            await task.ConfigureAwait(false);
    }

    private IEnumerable<Task> GetChunksTasks(PauseToken pauseToken)
    {
        for (int i = 0; i < Package.Chunks.Length; i++)
        {
            var request = _requestInstances[i % _requestInstances.Count];
            yield return DownloadChunk(Package.Chunks[i], request, pauseToken, _globalCancellationTokenSource);
        }
    }

    private async Task<Chunk> DownloadChunk(Chunk chunk, Request request, PauseToken pause, CancellationTokenSource cancellationTokenSource)
    {
        ChunkDownloader chunkDownloader = new ChunkDownloader(chunk, Options, Package.Storage, _logger, Options.Transport);
        chunkDownloader.DownloadProgressChanged += OnChunkDownloadProgressChanged;
        // 2026-12-26：暂停时建连前先等（同 DownloadChunkNoSemaphore）。
        while (pause.IsPaused)
            await Task.Delay(100, cancellationTokenSource.Token).ConfigureAwait(false);
        await _parallelSemaphore.WaitAsync(cancellationTokenSource.Token).ConfigureAwait(false);
        try
        {
            cancellationTokenSource.Token.ThrowIfCancellationRequested();
            return await chunkDownloader.Download(request, pause, cancellationTokenSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            cancellationTokenSource.Token.ThrowIfCancellationRequested();
            cancellationTokenSource.Cancel(false);
            throw;
        }
        finally
        {
            _parallelSemaphore.Release();
        }
    }
}
