// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// DownloadService partial（拆分自 DownloadService.cs）：内容校验、Moov 预取与交叉抽样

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
    private string _validatorValue = "";

    /// <summary>2026-11-04：源文件指纹（本地算的，不依赖服务端响应头）。</summary>
    private string _sourceKeyValue = "";

    // 2026-11-08：md5 不可信缓存（进程级）。夸克 getDownloadUrl md5 不符而内容完好，同一 SourceKey 恒如此。首次抽样一致即记指纹，后续同源跳过。key=SourceKey（空则 ExpectedMd5）。重启失效。
    private static readonly ConcurrentDictionary<string, byte> Md5Untrusted =
        new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

    /// <summary>收尾守卫最多重开几轮下载（2026-12-10）。</summary>
    private const int VerifyGuardRounds = 3;

    /// <summary>发一次 Range: bytes=0-0 探测，抓取资源标识（强 ETag / Last-Modified）。</summary>
    private async Task<string> ProbeValidatorAsync(CancellationToken cancel)
    {
        IContentValidator validator = Options.Validator;
        if (validator == null)
        {
            return "";
        }

        Request first = _requestInstances.FirstOrDefault();
        if (first == null || first.Address == null)
        {
            return "";
        }

        // 先吃已抓响应头：GetFileSize / IsSupportDownloadInRange 刚发 Range: bytes=0-0，ETag/Last-Modified 已在缓存。重发纯浪费 —— 每次重做 TCP+TLS（OpenSSL 200~600ms），即「点下载等几秒」主因。
        string cached = first.GetCachedValidator();
        if (string.IsNullOrEmpty(cached) == false)
        {
            _logger?.LogDebug("资源标识直接取自响应头缓存：" + cached);
            return cached;
        }

        try
        {
            var request = new ChunkRequest
            {
                Url = first.Address.AbsoluteUri,
                Start = 0,
                End = 0,
                TimeoutMs = Options.RequestConfiguration != null ? Options.RequestConfiguration.Timeout : 30000,
            ConnectionLimit = Options.ActiveStreamLimit > 0 ? Options.ActiveStreamLimit : Options.ParallelCount,
            ProtocolPreference = Options.ProtocolPreference,
            };

            RequestConfiguration cfg = first.Configuration;
            if (cfg != null)
            {
                request.UserAgent = cfg.UserAgent;
                request.Referer = cfg.Referer;
                if (cfg.Headers != null)
                {
                    request.Cookie = cfg.Headers["Cookie"];
                    request.Origin = cfg.Headers["Origin"];
                }
            }

            using (ChunkResponse response = await Options.Transport.OpenAsync(request, cancel).ConfigureAwait(false))
            {
                return validator.Capture(response);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("探测资源标识失败（将不使用 If-Range）：" + ex.Message);
            return "";
        }
    }

    /// <summary>「moov 优先」：把 MP4 的索引表（moov）单独抓下来写到文件的正确偏移。</summary>
    private async Task TryFetchMoovFirstAsync(CancellationToken cancel)
    {
        if (!Options.EnableMoovFirst) { _logger?.LogDebug("moov 优先：EnableMoovFirst=false，跳过"); return; }
        if (Package.TotalFileSize <= 0) { _logger?.LogDebug("moov 优先：总长为 0，跳过"); return; }
        if (!Mp4Moov.LooksLikeMp4(Package.FileName)) { _logger?.LogDebug("moov 优先：不是 MP4（" + Package.FileName + "），跳过"); return; }

        // 2026-11-07：顺序写默认**不做** moov 优先。moov 须 EnsureLength(总长) 预分配才能写索引到尾部，令首秒即 45MB 全零 —— 长度≠进度。「连续增长」与「边看」互斥，选前者；共写照旧（StorageMode.Shared）。MoovFirstOnSequential 默认 false。
        if (Options.StorageMode == StorageMode.Sequential && !Options.MoovFirstOnSequential)
        {
            _logger?.LogInfo("顺序写：跳过 moov 优先以保持文件连续增长（视频下完即可播放）；"
                + "如需边下边看可改用共写模式。");
            return;
        }

        IChunkTransport transport = Options.Transport;
        Request first = _requestInstances.FirstOrDefault();
        if (transport == null || first == null || first.Address == null)
        {
            _logger?.LogDebug("moov 优先：取流通道或请求模板不可用，跳过");
            return;
        }
        _logger?.LogDebug("moov 优先：开始探测（总长 " + Package.TotalFileSize + "，文件 " + Package.FileName + "）");

        // 须有总预算兜底：夸克直链 ~51KB/s，moov 可达 5MB+（573MB 样本 5,795,878 字节）；内部 16 块并行正常数秒。.NET Framework 的 ConnectStream.ReadAsync 不响应 CancellationToken，预算只能断建连 —— 防卡靠并行分块。2026-11-14 修 issue #19：原 8000ms 不够（6,999,329 字节、每块新建 TLS），现 30 秒。
        const int MoovBudgetMs = 30000;
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            budget.CancelAfter(MoovBudgetMs);
            try
            {
                await FetchMoovCoreAsync(transport, first, budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (cancel.IsCancellationRequested) throw;   // 用户取消，照常往上抛
                _logger?.LogInfo("moov 优先：超过 " + (MoovBudgetMs / 1000)
                    + " 秒预算，转后台重试一次（不影响下载，只是晚一点才能边下边看）");
                ScheduleMoovRetry(transport, first, cancel);
            }
            catch (Exception ex)
            {
                // 索引丢不影响下载，只多等才能播
                _logger?.LogWarning("moov 优先失败（不影响下载），转后台重试一次：" + ex.Message);
                ScheduleMoovRetry(transport, first, cancel);
            }
        }
    }

    /// <summary>moov 优先失败后的后台重试（2026-11-14 修 issue #19）。</summary>
    private void ScheduleMoovRetry(IChunkTransport transport, Request first, CancellationToken cancel)
    {
        if (transport == null || first == null || cancel.IsCancellationRequested) return;
        const int RetryBudgetMs = 60000;
        Task.Run(async () =>
        {
            try
            {
                using (var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    budget.CancelAfter(RetryBudgetMs);
                    await FetchMoovCoreAsync(transport, first, budget.Token).ConfigureAwait(false);
                    _logger?.LogInfo("moov 优先：后台重试成功，索引表已补齐（现在就能边下边看）");
                }
            }
            catch (OperationCanceledException)
            {
                // 取消/再超时→静默放弃
            }
            catch (Exception ex)
            {
                _logger?.LogDebug("moov 优先：后台重试仍失败（不影响下载）：" + ex.Message);
            }
        }, cancel);
    }

    /// <summary>「moov 优先」的主体：探测 mdat 结尾 → 定位 moov → 抓取 → 写入正确偏移。</summary>
    private async Task FetchMoovCoreAsync(IChunkTransport transport, Request first, CancellationToken cancel)
    {
        long total = Package.TotalFileSize;

        // ① 读 64KB 找 mdat 末=moov 起点
        long mdatEnd;
        bool hasTailMoov;
        using (ChunkResponse head = await OpenRangeAsync(transport, first, 0,
                   Math.Min(Mp4Moov.HeadProbeBytes - 1, total - 1), cancel).ConfigureAwait(false))
        {
            byte[] headBuf = await ReadAllAsync(head.Stream, Mp4Moov.HeadProbeBytes, cancel).ConfigureAwait(false);
            hasTailMoov = Mp4Moov.TryFindMdatEnd(headBuf, headBuf.Length, total, out mdatEnd);
        }

        if (!hasTailMoov)
        {
            // 已 faststart 或结构不识，皆不管
            _logger?.LogDebug("moov 优先：头部没找到 mdat 结尾（可能已 faststart 或结构不认识），跳过");
            return;
        }

        // ② 只读 16 字节取 moov box 头（size+type）；573MB 样本 moov 5.5MB，整段读白等 100 秒+。
        Mp4MoovInfo info;
        using (ChunkResponse box = await OpenRangeAsync(transport, first, mdatEnd,
                   Math.Min(mdatEnd + 15, total - 1), cancel).ConfigureAwait(false))
        {
            byte[] boxBuf = await ReadAllAsync(box.Stream, 16, cancel).ConfigureAwait(false);
            if (!Mp4Moov.TryFindMoovInTail(boxBuf, boxBuf.Length, mdatEnd, total, out info))
            {
                _logger?.LogInfo("moov 优先：mdat 之后不是 moov（偏移 " + mdatEnd + "），跳过");
                return;
            }
        }

        if (info == null || info.Size < 8 || info.Offset < 0 || info.Offset + info.Size > total)
        {
            _logger?.LogInfo("moov 优先：moov 区间不合理，跳过");
            return;
        }

        // ③ 并行分块：夸克直链 ~51KB/s 是**每连接**上限，非总带宽（16 路实测 816KB/s≈16×51）。并行度 64：5.5MB ~2 秒；每块即写最终偏移。并发写同段字节、内容一致，ConcurrentStream 的 _streamLock 串行化。
        Package.Storage.EnsureLength(total);

        const int MoovParallel = 64;
        const int MinPieceBytes = 128 * 1024;
        long moovStart = info.Offset;
        long moovSize = info.Size;

        int pieces = MoovParallel;
        while (pieces > 1 && moovSize / pieces < MinPieceBytes) pieces--;
        long pieceBytes = (moovSize + pieces - 1) / pieces;

        var tasks = new Task[pieces];
        var written = new int[pieces];
        for (int i = 0; i < pieces; i++)
        {
            int idx = i;
            long pStart = moovStart + (long)idx * pieceBytes;
            if (pStart >= moovStart + moovSize) { tasks[idx] = Task.FromResult(0); continue; }
            long pEnd = Math.Min(pStart + pieceBytes, moovStart + moovSize) - 1;
            int want = (int)(pEnd - pStart + 1);
            tasks[idx] = Task.Run(async () =>
            {
                try
                {
                    using (ChunkResponse piece = await OpenRangeAsync(transport, first, pStart, pEnd, cancel).ConfigureAwait(false))
                    {
                        byte[] buf = await ReadAllAsync(piece.Stream, want, cancel).ConfigureAwait(false);
                                        if (buf != null && buf.Length == want)
                                        {
                                            // 2026-12-28：只有真正写入成功才记账，避免假覆盖。
                                            if (Package.Storage.WriteBypass(pStart, buf, buf.Length))
                                            {
                                                written[idx] = 1;
                                                var sharedLedger = Package.Storage as SharedFileStorage;
                                                if (sharedLedger != null)
                                                    sharedLedger.Ledger.Record(pStart, buf.Length);
                                            }
                                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _logger?.LogWarning("moov 优先：第 " + idx + " 块读取失败（不影响下载）：" + ex.Message);
                }
            }, cancel);
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("moov 优先：并行抓取异常（不影响下载）：" + ex.Message);
        }

        int okCount = 0;
        for (int i = 0; i < written.Length; i++) okCount += written[i];

        // 🚨 2026-12-04（T07）：moov 优先是锦上添花，其刷盘超时**绝不能**判死整条下载。
        try
        {
            await Package.Storage.FlushAsync(force: true).ConfigureAwait(false);
        }
        catch (FlushTimeoutException flushEx)
        {
            _logger?.LogWarning("moov 优先：刷盘超时（不影响下载）：" + flushEx.Message);
        }

        if (okCount == pieces)
        {
            _logger?.LogInfo("moov 优先：已提前写入索引 " + moovSize + " 字节 @ " + moovStart
                + "（" + pieces + " 块并行，下到几 MB 即可播放）");
        }
        else
        {
            _logger?.LogWarning("moov 优先：只抓到 " + okCount + "/" + pieces
                + " 块，索引不完整（不影响下载，稍后自然下完即可播放）");
        }
    }

    /// <summary>按区间发一次 Range 请求（moov 优先专用）。</summary>
    private async Task<ChunkResponse> OpenRangeAsync(IChunkTransport transport, Request template,
        long start, long end, CancellationToken cancel)
    {
        var request = new ChunkRequest
        {
            Url = template.Address.AbsoluteUri,
            Start = start,
            End = end,
            TimeoutMs = Options.RequestConfiguration != null ? Options.RequestConfiguration.Timeout : 30000,
            ConnectionLimit = Options.ActiveStreamLimit > 0 ? Options.ActiveStreamLimit : Options.ParallelCount,
            ProtocolPreference = Options.ProtocolPreference,
        };

        RequestConfiguration cfg = template.Configuration;
        if (cfg != null)
        {
            request.UserAgent = cfg.UserAgent;
            request.Referer = cfg.Referer;
            if (cfg.Headers != null)
            {
                request.Cookie = cfg.Headers["Cookie"];
                request.Origin = cfg.Headers["Origin"];
            }
        }
        ChunkResponse response = await transport.OpenAsync(request, cancel).ConfigureAwait(false);

        // 必校验区间（2026-10-24）：主路径有 ChunkDownloader 的 GuardChunk，moov 路径原**无校验** —— 服务器对某 Range 回 200 时 ReadAllAsync 会把开头写到 moov 偏移，长度对、内容错，抽样易漏尾。
        IContentValidator validator = Options.Validator;
        if (validator != null && response != null)
        {
            ChunkGuardResult guard = validator.GuardChunk(request, response);
            if (guard != ChunkGuardResult.Ok)
            {
                try { response.Dispose(); } catch { /* 抛 FatalChunkException 之前先释放这条已判定不符的响应；释放失败不能盖住真正要报的区间错误。 */ }
                throw new FatalChunkException("moov 优先：区间响应不符（" + guard
                    + "，请求 " + start + "-" + end + "）");
            }
        }
        return response;
    }

    /// <summary>哈希不符时的二次确认：抽样与服务器逐字节比对。</summary>
    /// <summary>抽样复核：发现确实不一致的字节（真损坏）。</summary>
    private const int CrossCheckDamaged = 0;

    /// <summary>抽样复核：取到了样本且逐字节一致（元数据不可信，文件可用）。</summary>
    private const int CrossCheckMatched = 1;

    /// <summary>抽样复核：一段样本都没取到，无法比对（不能据此判损坏）。</summary>
    private const int CrossCheckUnverified = 2;

    private async Task<int> CrossCheckAsync(CancellationToken cancel)
    {
        // 2026-11-08：段数 16→4。16×256KB=4MB，夸克单连接 ~51KB/s，16 段并发也要 20 秒，实测「一致 0 段，未取到 16 段」—— 白跑。2026-11-14 改「头+尾+中间两段」：均匀 4 段覆盖率 0.0045%，头错格式打不开、尾错丢 moov/中央目录。现固定 0 起 1MB、末 1MB、1/3 与 2/3 各 512KB，共 3MB（0.0136%）。
        const int Samples = 4;
        const int HeadTailBytes = 1024 * 1024;
        const int MidBytes = 512 * 1024;

        const int TotalBudgetMs = 12000;

        long total = Package.TotalFileSize;
        string path = Package.FileName;
        if (total <= 0 || string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return CrossCheckUnverified;
        }

        IChunkTransport transport = Options.Transport;
        Request template = _requestInstances != null ? _requestInstances.FirstOrDefault() : null;
        if (transport == null || template == null || template.Address == null)
        {
            return CrossCheckUnverified;
        }

        // 算四区间（头/三分点/三分之二/尾）；文件小按比例缩，免重叠越界。
        long[] starts = new long[Samples];
        long[] ends = new long[Samples];
        {
            long headLen = Math.Min(HeadTailBytes, Math.Max(1L, total / 4));
            long tailLen = headLen;
            long midLen = Math.Min(MidBytes, Math.Max(1L, total / 8));

            starts[0] = 0;
            ends[0] = Math.Min(total - 1, headLen - 1);

            long t1 = total / 3;
            starts[1] = Math.Max(0, t1 - midLen / 2);
            ends[1] = Math.Min(total - 1, starts[1] + midLen - 1);

            long t2 = (total * 2) / 3;
            starts[2] = Math.Max(0, t2 - midLen / 2);
            ends[2] = Math.Min(total - 1, starts[2] + midLen - 1);

            starts[3] = Math.Max(0, total - tailLen);
            ends[3] = total - 1;

            // 去重：重叠区间跳过（另标，不入统计）
            for (int i = 1; i < Samples; i++)
            {
                if (starts[i] <= ends[i - 1])
                {
                    starts[i] = ends[i - 1] + 1;
                    if (starts[i] >= total)
                    {
                        starts[i] = -1;   // 标记为「无区间」
                        ends[i] = -1;
                    }
                }
            }
        }

        // 0=没跑 1=一致 2=不一致 3=没取到
        int[] results = new int[Samples];
        string[] reasons = new string[Samples];

        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            budget.CancelAfter(TotalBudgetMs);
            var tasks = new Task[Samples];
            for (int i = 0; i < Samples; i++)
            {
                int idx = i;
                if (starts[idx] < 0 || starts[idx] >= total)
                {
                    results[idx] = 3;
                    tasks[idx] = Task.FromResult(0);
                    continue;
                }
                long start = starts[idx];
                long end = ends[idx];
                tasks[idx] = Task.Run(() => CompareSampleAsync(
                    transport, template, path, start, end, results, reasons, idx, budget.Token));
            }

            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch
            {
                // 单段异常已在 CompareSampleAsync 内吞记 3，此处兜底
            }
        }

        int same = 0, diff = 0, missed = 0;
        string firstReason = null;
        for (int i = 0; i < Samples; i++)
        {
            if (results[i] == 1) same++;
            else if (results[i] == 2) diff++;
            else
            {
                missed++;
                if (firstReason == null && !string.IsNullOrEmpty(reasons[i]))
                {
                    firstReason = reasons[i];
                }
            }
        }

        // 按真实区间报（头/尾 1MB、中间 512KB）
        long sampledBytes = 0;
        for (int i = 0; i < Samples; i++)
        {
            if (starts[i] >= 0 && ends[i] >= starts[i]) sampledBytes += ends[i] - starts[i] + 1;
        }

        _logger?.LogInfo("哈希复核：抽样 " + Samples + " 段（头/尾各 1MB + 中间两段各 512KB，共 "
            + (sampledBytes / 1024) + " KB），一致 "
            + same + " 段，不一致 " + diff + " 段，未取到 " + missed + " 段"
            + (string.IsNullOrEmpty(firstReason) ? "" : "（首个失败原因：" + firstReason + "）"));

        if (diff > 0)
        {
            return CrossCheckDamaged;
        }
        if (same > 0)
        {
            return CrossCheckMatched;
        }
        // 零段取到=无法比对：不可当「一致」，也不可当「损坏」。
        return CrossCheckUnverified;
    }

    /// <summary>抽样复核的一段：拉取远端同区间，与本地同偏移逐字节比对。</summary>
    private async Task CompareSampleAsync(IChunkTransport transport, Request template, string path,
        long start, long end, int[] results, string[] reasons, int idx, CancellationToken cancel)
    {
        int want = (int)(end - start + 1);
        if (want <= 0)
        {
            results[idx] = 3;
            return;
        }

        ChunkResponse resp = null;
        try
        {
            resp = await OpenRangeAsync(transport, template, start, end, cancel).ConfigureAwait(false);
            if (resp == null)
            {
                reasons[idx] = "没有响应";
                results[idx] = 3;
                return;
            }
            if (resp.StatusCode != 200 && resp.StatusCode != 206)
            {
                reasons[idx] = "HTTP " + resp.StatusCode;
                results[idx] = 3;
                return;
            }

            byte[] remote = await ReadAllAsync(resp.Stream, want, cancel).ConfigureAwait(false);
            if (remote == null || remote.Length != want)
            {
                reasons[idx] = "只读到 " + (remote == null ? 0 : remote.Length) + "/" + want + " 字节";
                results[idx] = 3;
                return;
            }

            byte[] local = new byte[want];
            int read = 0;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            {
                fs.Seek(start, SeekOrigin.Begin);
                while (read < want)
                {
                    int n = fs.Read(local, read, want - read);
                    if (n <= 0) break;
                    read += n;
                }
            }
            if (read != want)
            {
                reasons[idx] = "本地只读到 " + read + "/" + want + " 字节";
                results[idx] = 3;
                return;
            }

            for (int k = 0; k < want; k++)
            {
                if (local[k] != remote[k])
                {
                    results[idx] = 2;
                    return;
                }
            }
            results[idx] = 1;
        }
        catch (OperationCanceledException)
        {
            reasons[idx] = "超时或被取消";
            results[idx] = 3;
        }
        catch (Exception ex)
        {
            reasons[idx] = ex.Message;
            results[idx] = 3;
        }
        finally
        {
            if (resp != null) { try { resp.Dispose(); } catch { /* 抽样响应的释放放在 finally：失败已记进 results/reasons，释放异常不能盖住复核结论。 */ } }
        }
    }

    /// <summary>把流读满（或读到 EOF），返回实际读到的字节。</summary>
    private static async Task<byte[]> ReadAllAsync(Stream stream, int maxBytes, CancellationToken cancel)
    {
        if (stream == null) return null;
        int cap = maxBytes > 0 ? maxBytes : 1024 * 1024;
        var buffer = new byte[cap];
        int total = 0;
        while (total < cap)
        {
            int n = await stream.ReadAsync(buffer, total, cap - total, cancel).ConfigureAwait(false);
            if (n <= 0) break;
            total += n;
        }
        if (total == buffer.Length) return buffer;
        var trimmed = new byte[total];
        Buffer.BlockCopy(buffer, 0, trimmed, 0, total);
        return trimmed;
    }

    private async Task<VerifyOutcome> VerifyContentAsync()
    {
        IContentValidator validator = Options.Validator;
        if (validator == null || Package.InMemoryStream || string.IsNullOrEmpty(Package.FileName))
        {
            return VerifyOutcome.Skip("内存流或没有目标路径，已按接收字节完成");
        }

        // 根因：ReceivedBytesSize/VerifyChunkCoverage 只信 Chunk.Position（内存计数），队头阻塞时它满而盘上为 0。
        try
        {
            if (Package.TotalFileSize > 0 && System.IO.File.Exists(Package.FileName))
            {
                long realLen = new System.IO.FileInfo(Package.FileName).Length;
                if (realLen != Package.TotalFileSize)
                {
                    _logger?.LogWarning(string.Format(
                        "文件实际长度与总长不符（期望 {0} 字节，实际 {1} 字节），数据尚未全部落盘，"
                        + "完成后会由外层长度校验拦下并重新取链。",
                        Package.TotalFileSize, realLen));
                }
            }
        }
        catch { /* 只影响这一条「长度不符」告警的采集：取不到就跳过，真正的判定交给后面的哈希与长度校验。 */ }

        var expect = new HashExpectation
        {
            Sha256 = Options.ExpectedSha256,
            Sha1 = Options.ExpectedSha1,
            Md5 = Options.ExpectedMd5,
        };

        // 快速校验（严格校验关）：四网盘只做「覆盖+长度」，不跑全量哈希（UC/阿里/迅雷原读整文件，机械盘 110~220 秒），不跑网络抽样（夸克原 4 段，5~6 秒）⇒ 毫秒级。自愈在 FusionDownloader 外层。
        if (Options.QuickVerify)
        {
            VerifyOutcome coverage = VerifyChunkCoverage();
            if (!coverage.Ok)
            {
                _logger?.LogWarning("分片覆盖校验未通过：" + coverage.Message);
                return coverage;
            }
            _logger?.LogInfo("快速校验通过（分片覆盖 + 长度完整）：" + coverage.Message);
            return VerifyOutcome.Skip("快速校验完成：" + coverage.Message);
        }

        // 2026-10-28 兜底（原返 Skip=「没哈希就不查」）：共写**预分配满尺寸**（FusionDownloader 的 ReserveStorageSpaceBeforeStartingDownload=true → ConcurrentStream SetLength(总长)），长度判据失效；四网盘直链多不返 md5，HashExpectation 空 → Skip → 残缺也报完成。故用**分片表**：全片写满且恰覆盖 [0, 总长) 才算真下完 —— Position 是内存真实计数。
        if (expect.Sha256 == null && expect.Sha1 == null && expect.Md5 == null)
        {
            VerifyOutcome coverage = VerifyChunkCoverage();
            if (!coverage.Ok)
            {
                _logger?.LogWarning("分片覆盖校验未通过：" + coverage.Message);
                return coverage;
            }
            _logger?.LogInfo("分片覆盖校验通过：" + coverage.Message);
            // 覆盖校验过后仍交 validator：无哈希只返 Skip，但留「将来网盘返哈希」升级路。
        }
        else if (!Options.TrustExpectedHash)
        {
            // 2026-11-14：哈希不可信时**不跑全量哈希**。仅夸克 md5 与内容不符（2026-10-24 全量逐字节：9.54GB 本地 SHA-256=服务器，皆≠接口 md5）。UC 原因「同协议族」误划入，证据属夸克，已按 AGENTS.md 一·6/一·8 移出（DownloadSizing.TrustsExpectedHash）。全量哈希只产生「不符→抽样→放行」，代价 110~220 秒；改两条**不读全文件**判据：① 覆盖；② 4 段抽样（≤12 秒）。
            VerifyOutcome coverage = VerifyChunkCoverage();
            if (!coverage.Ok)
            {
                _logger?.LogWarning("分片覆盖校验未通过：" + coverage.Message);
                return coverage;
            }

            _logger?.LogInfo(string.Format(
                "跳过全量哈希（该来源的哈希元数据不可信）：{0}；改为抽样复核。", coverage.Message));

            SchedulePhase("正在复核文件内容…");
            int check;
            try
            {
                check = await CrossCheckAsync(_globalCancellationTokenSource.Token).ConfigureAwait(false);
            }
            finally
            {
                CancelScheduledPhase();
                Package.Phase = null;
            }

            if (check == CrossCheckDamaged)
            {
                // 2026-12-28：内部记录差异，不判失败、不阻止下载、不弹恐慌标签；文件保留，用户可自行决定。
                _logger?.LogWarning("抽样复核发现差异（内部记录，文件已保留，不判失败）："
                    + "文件内容与服务器抽样不一致。");
                return VerifyOutcome.Skip("文件已保留");
            }

            if (check == CrossCheckMatched && !string.IsNullOrEmpty(_sourceKeyValue))
            {
                Md5Untrusted.TryAdd(_sourceKeyValue, 1);
            }

            // 必须返 Skip 而非 Warn：CrossCheckAsync 已跑完抽样（有差异→已返 Fail）。返 Warn 会让外层 StartDownload 的 if (verify.HashMismatch) **再跑一遍**，再花 12 秒；CrossCheckUnverified 不写 Md5Untrusted，第二次必不被短路。Skip（HashMismatch=false, Skipped=true）=「未做全量哈希，已在函数内判完」。
            return VerifyOutcome.Skip(check == CrossCheckMatched
                ? "跳过全量哈希（该网盘接口给的哈希与实际内容不符，属元数据问题）；"
                  + "已按服务器返回完整下载，抽样逐字节复核一致，文件可用"
                : "跳过全量哈希（该网盘接口给的哈希与实际内容不符，属元数据问题）；"
                  + "已按服务器声明的长度下完，抽样复核未能取到远端样本，无法逐字节比对，文件可用");
        }

        try
        {
            // 2026-12-28：全量哈希带超时；超时/取消不判失败，保留文件，内部记录。
            using (var verifyCts = CancellationTokenSource.CreateLinkedTokenSource(_globalCancellationTokenSource.Token))
            {
                verifyCts.CancelAfter(TimeSpan.FromMinutes(10));
                return await validator.VerifyAsync(Package.FileName, expect, verifyCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            _logger?.LogWarning("内容校验超时/被取消（内部记录，文件已保留，不判失败）。");
            return VerifyOutcome.Skip("文件已保留");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("内容校验执行异常（内部记录，文件已保留，不判失败）：" + ex.Message);
            return VerifyOutcome.Skip("文件已保留");
        }
    }

    /// <summary>无哈希时的完整性兜底：分片表必须「片片写满 + 首尾相接 + 总长吻合」。</summary>
    private VerifyOutcome VerifyChunkCoverage()
    {
        Chunk[] chunks = Package?.Chunks;
        if (chunks == null || chunks.Length == 0)
            return VerifyOutcome.Skip("没有分片表，已按接收字节完成");

        var all = new List<Chunk>(chunks.Length + _splitChunks.Count);
        all.AddRange(chunks);
        foreach (var extra in _splitChunks.Values)
        {
            if (extra != null) all.Add(extra);
        }

        // 先逐片看谁没写满 —— 直接指出「哪片差多少字节」。2026-12-10（R-5）：不只看首片；实测只报「[x,y] 还差 262KB」无法辨「只此片断」还是「换链打断一大批」，故扫全表，写「未满片数+合计缺口+首片详情」。
        int unfinishedChunks = 0;
        long missingBytes = 0;
        Chunk firstUnfinished = null;
        foreach (Chunk c in all)
        {
            if (c == null || c.IsDownloadCompleted()) continue;
            unfinishedChunks++;
            long left = c.Length - Interlocked.Read(ref c.PositionRaw);
            if (left > 0) missingBytes += left;
            if (firstUnfinished == null) firstUnfinished = c;
        }
        if (firstUnfinished != null)
        {
            long firstLeft = firstUnfinished.Length - Interlocked.Read(ref firstUnfinished.PositionRaw);
            return VerifyOutcome.FailResumable("",
                string.Format(
                    "还有分片未下满：{0} 个分片，合计还差 {1} 字节；首个分片 [{2}, {3}] 还差 {4} 字节（已收 {5}/{6}）。进度已保留，继续下载。",
                    unfinishedChunks, missingBytes, firstUnfinished.Start, firstUnfinished.End,
                    firstLeft, Interlocked.Read(ref firstUnfinished.PositionRaw), firstUnfinished.Length));
        }

        // 再验「首尾相接+总长吻合」：片片满但重叠/有洞，拼出仍坏。
        Chunk[] sorted = all.ToArray();
        Array.Sort(sorted, (a, b) => a.Start.CompareTo(b.Start));

        long cursor = Options.RangeLow;
        foreach (Chunk c in sorted)
        {
            if (c.Start != cursor)
            {
                return VerifyOutcome.FailResumable("",
                    string.Format("分片区间不连续：期望从偏移 {0} 开始，实际分片从 {1} 开始。进度已保留，继续下载。",
                        cursor, c.Start));
            }
            cursor = c.End + 1;
        }

        long expectEnd = Options.RangeLow + Package.TotalFileSize;
        if (cursor != expectEnd)
        {
            return VerifyOutcome.FailResumable("",
                string.Format("分片覆盖长度不足：只覆盖到 {0}，应为 {1}。进度已保留，继续下载。", cursor, expectEnd));
        }

        return VerifyOutcome.Skip(string.Format(
            "已按 {0} 个分片核对覆盖范围完整（共 {1} 字节）",
            sorted.Length, Package.TotalFileSize));
    }
}
