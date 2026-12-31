using GeZi.DownloadEngine.Framework.Extensions.Helpers;
using GeZi.DownloadEngine.Framework.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using GeZi.DownloadEngine.Validation;
using GeZi.DownloadEngine.Transport;
using GeZi.DownloadEngine.Storage;

namespace GeZi.DownloadEngine.Framework;

internal class ChunkDownloader
{
    private readonly ILogger _logger;
    private readonly DownloadConfiguration _configuration;
    private readonly int _timeoutIncrement = 10;
    private ThrottledStream _sourceStream;

    /// <summary>配置变更日志的节流表（按属性名，60 秒一条）。</summary>
    private static readonly ConcurrentDictionary<string, long> LastConfigLogTicks =
        new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
    private IChunkStorage _storage;
    internal Chunk Chunk { get; set; }

    public event EventHandler<DownloadProgressChangedEventArgs> DownloadProgressChanged;

    private readonly IChunkTransport _transport;
    private readonly IContentValidator _validator;
    private readonly string _validatorValue;

    /// <summary>限速降并发时，超额 worker 的「该退出了」判据（2026-12-21）。</summary>
    private readonly Func<bool> _shouldPause;
    /// <summary>本分片当前所属直链序号（0 = 主链），用于分链速度统计。</summary>
    private int _linkIndex;

    public ChunkDownloader(Chunk chunk, DownloadConfiguration config, IChunkStorage storage,
        ILogger logger = null, IChunkTransport transport = null,
        IContentValidator validator = null, string validatorValue = null,
        Func<bool> shouldPause = null)
    {
        _shouldPause = shouldPause;
        Chunk = chunk;
        _configuration = config;
        _storage = storage;
        _logger = logger;
        _transport = transport ?? config?.Transport ?? H2ChunkTransport.Instance;
        _validator = validator ?? config?.Validator ?? IfRangeValidator.Instance;
        _validatorValue = validatorValue ?? "";
        _configuration.PropertyChanged += ConfigurationPropertyChanged;
    }

    private void ConfigurationPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        // 2026-12-20：原来每次属性变更都记一条调试日志，抢占逻辑每轮都会改配置 → 一万多行刷屏。
        // 改为每个属性 60 秒最多记一条（只用于排查「配置到底变没变」）。
        long now = Environment.TickCount;
        long last = LastConfigLogTicks.TryGetValue(e.PropertyName ?? "", out long t) ? t : long.MinValue;
        if (last == long.MinValue || now - last >= 60000 || now < last)
        {
            LastConfigLogTicks[e.PropertyName ?? ""] = now;
            _logger?.LogDebug($"配置项 {e.PropertyName} 已变更");
        }
        if (e.PropertyName == nameof(_configuration.MaximumBytesPerSecond))
        {
            // 2026-12-28：全局限速由宿主统一设置，任务不覆盖；这里只更新本流上限。
            if (_sourceStream?.CanRead == true)
                _sourceStream.BandwidthLimit = _configuration.MaximumSpeedPerChunk;
        }
    }

    public async Task<Chunk> Download(Request downloadRequest, PauseToken pause, CancellationToken cancelToken)
    {
        try
        {
            _logger?.LogDebug($"开始下载分片 {Chunk.Id}");
            await DownloadChunk(downloadRequest, pause, cancelToken).ConfigureAwait(false);
            return Chunk;
        }
        catch (FatalChunkException)
        {
            // 资源变更/区间不符：保留进度，交给上层转「可继续」状态
            _logger?.LogWarning($"分片 {Chunk.Id} 区间异常：源文件已变化或区间不符，保留进度待继续");
            throw;
        }
        catch (RangeIgnoredException ignored)
        {
            // 2026-11-07：服务端未回 206 但在容忍内——按失败请求计，非主动放弃。
            _logger?.LogWarning(
                $"分片 {Chunk.Id} 服务端区间响应异常（第 {ignored.Occurrence} 次），"
                + "本次按普通重试处理，不判定下载失败");
            // 2026-12-28：连续异常时让出连接冷却，避免无限重试打满 CPU/连接。
            int rounds = Chunk.MarkNoProgress();
            int stallRounds = _configuration.StalledChunkRounds;
            if (stallRounds > 0 && rounds >= stallRounds)
            {
                int cooldown = _configuration.StalledChunkCooldownSeconds;
                Chunk.MarkCooldown(cooldown);
                Chunk.TouchProgress();
                _logger?.LogWarning(
                    $"分片 {Chunk.Id} 连续 {rounds} 轮区间响应异常，让出连接 {cooldown} 秒，其它分片继续；"
                    + "到点自动重试，续传点已保留。");
                return Chunk;
            }
            return await ContinueWithDelay(downloadRequest, pause, cancelToken).ConfigureAwait(false);
        }
        catch (LinkRefreshedException refreshed)
        {
            // 非失败：链签名到期，下次 DownloadChunk 用新地址
            _logger?.LogInfo(
                $"分片 {Chunk.Id} 直链已更新（{refreshed.StatusCode}），原地继续，进度 "
                + Chunk.Position + "/" + Chunk.Length);
            // 2026-12-23：502/503/504 是限流不是签名过期，换链后必须退避，不能零退避原地撞。
            if (refreshed.StatusCode == 502 || refreshed.StatusCode == 503 || refreshed.StatusCode == 504)
            {
                int delay = _configuration.TransientRefreshDelayMs;
                if (delay > 0)
                    await Task.Delay(delay, cancelToken).ConfigureAwait(false);
            }
            return await Download(downloadRequest, pause, cancelToken).ConfigureAwait(false);
        }
        catch (ThrottlePauseException)
        {
            // 2026-12-28：限速降并发让出的 worker 不重连、不计慢连接次数；
            // 等并发升回（或取消）再继续，避免「throttle pause → 递归 Download → 立刻再 pause」风暴。
            int waitMs = 100;
            while (_shouldPause != null && _shouldPause())
            {
                cancelToken.ThrowIfCancellationRequested();
                await Task.Delay(waitMs, cancelToken).ConfigureAwait(false);
                if (waitMs < 500) waitMs = Math.Min(500, waitMs * 2);
            }
            return await Download(downloadRequest, pause, cancelToken).ConfigureAwait(false);
        }
        catch (SlowReconnectException slow)
        {
            // 2026-11-05：慢连接换连接。
            // 2026-12-28：零退避会形成重连风暴；至少给 50ms 让出 CPU/握手，且限速暂停期间不重连。
            int slowDelay = _configuration.SlowReconnectDelayMs;
            if (slowDelay < 50) slowDelay = 50;
            _logger?.LogWarning(
                $"分片 {Chunk.Id} 慢连接换连接（" + slowDelay + "ms 退避"
                + "），已下 " + Chunk.Position + "/" + Chunk.Length
                + "，剩余 " + Chunk.EmptyLength + "，实测 " + slow.MeasuredBps.ToString("F0") + " B/s");
            if (_shouldPause != null && _shouldPause())
            {
                int waitMs = 100;
                while (_shouldPause != null && _shouldPause())
                {
                    cancelToken.ThrowIfCancellationRequested();
                    await Task.Delay(waitMs, cancelToken).ConfigureAwait(false);
                    if (waitMs < 500) waitMs = Math.Min(500, waitMs * 2);
                }
            }
            await Task.Delay(slowDelay, cancelToken).ConfigureAwait(false);
            return await Download(downloadRequest, pause, cancelToken).ConfigureAwait(false);
        }
        // 2026-11-07 修「暂停/删除刷几十条 [critical] 分片 N 致命错误」：
        // 取消已请求则任何异常静默重抛（不打日志/不重试/不计失败）。
        catch (Exception) when (cancelToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException error) // when stream reader timeout occurred
        {
            // 取消与读超时同异常，须分开：cancelToken 已取消由上面的 filter 重抛；
            // 这里只处理读流 inner token 超时，不能落到通用 catch 记致命错误让 worker 退出。
            if (cancelToken.IsCancellationRequested) throw;
            _logger?.LogError(error, $"分片 {Chunk.Id} 读取超时，准备重试");
            return await ContinueWithDelay(downloadRequest, pause, cancelToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException error) // when stream reader cancel/timeout occurred 
        {
            // 同上：取消时 cancelToken 注册的 stream.Close 也抛此异常。
            if (cancelToken.IsCancellationRequested) throw;
            _logger?.LogError(error, $"分片 {Chunk.Id} 连接被关闭，准备重试");
            return await ContinueWithDelay(downloadRequest, pause, cancelToken).ConfigureAwait(false);
        }
        // 2026-12-04 T17：顺序勿反。
        catch (Exception error) when (error.IsMomentumError() && Chunk.CanTryAgainOnFailover())
        {
            bool connectionError = error is System.Net.Http.HttpRequestException
                || error is System.Net.Sockets.SocketException;
            if (connectionError)
                _logger?.LogInfo($"分片 {Chunk.Id} 连接中断，准备重试，{DescribeNetworkError(error)}");
            else
                _logger?.LogError(error, $"分片 {Chunk.Id} 下载出错，准备重试");

            // 2026-11-14 熔断：连续数轮零字节则收手。
            // CDN 限 0 的连接会在失败→退避→重连→再失败里打转。
            int stallRounds = _configuration.StalledChunkRounds;
            if (stallRounds > 0)
            {
                int rounds = Chunk.MarkNoProgress();
                if (rounds >= stallRounds)
                {
                    int cooldown = _configuration.StalledChunkCooldownSeconds;
                    Chunk.MarkCooldown(cooldown);
                    // 计数清零：冷却后重试给满整窗，
                    // 否则带 30 回来，首败即 31→再熔断，永远循环。
                    Chunk.TouchProgress();
                    _logger?.LogWarning(
                        $"分片 {Chunk.Id} 连续 {rounds} 轮没有任何进展"
                        + $"（已下 {Chunk.Position}/{Chunk.Length}），"
                        + $"让出连接 {cooldown} 秒，其它分片继续；"
                        + "到点自动重试，续传点已保留，不会重下。");
                    return Chunk;
                }
            }

            return await ContinueWithDelay(downloadRequest, pause, cancelToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // Can't handle this exception
            _logger?.LogCritical(error, $"分片 {Chunk.Id} 发生致命错误");
            throw;
        }
        finally
        {
            _logger?.LogDebug($"分片 {Chunk.Id} 下载方法退出");

            // 2026-12-04：退订配置变更。
            try { _configuration.PropertyChanged -= ConfigurationPropertyChanged; } catch { }

            await Task.Yield();
        }
    }

    private static string DescribeNetworkError(Exception error)
    {
        if (error == null) return "";
        string text = error.Message ?? "";
        Exception inner = error.InnerException;
        for (int depth = 0; inner != null && depth < 2; depth++)
        {
            text += "；内层 " + inner.GetType().Name + " HResult=0x" + inner.HResult.ToString("X8");
            if (!string.IsNullOrEmpty(inner.Message)) text += " " + inner.Message;
            inner = inner.InnerException;
        }
        if (text.Length > 400) text = text.Substring(0, 400);
        return text;
    }

    private async Task<Chunk> ContinueWithDelay(Request request, PauseToken pause, CancellationToken cancelToken)
    {
        _logger?.LogDebug($"分片 {Chunk.Id} 进入退避重试");
        await request.ThrowIfIsNotSupportDownloadInRange().ConfigureAwait(false);

        // 重试须指数退避，勿等 Chunk.Timeout（2026-10-24 实测）。
        // CDN 限流（迅雷 32 并发大面积 503）时，每个失败分片
        int attempt = Chunk.FailoverCount;
        if (attempt < 0) attempt = 0;
        if (attempt > 10) attempt = 10;

        long delay = _configuration.RetryBaseDelayMs;
        for (int i = 0; i < attempt; i++)
        {
            delay *= 2;
            if (delay >= _configuration.RetryMaxDelayMs)
            {
                delay = _configuration.RetryMaxDelayMs;
                break;
            }
        }
        if (delay > _configuration.RetryMaxDelayMs)
            delay = _configuration.RetryMaxDelayMs;

        // 同一批失败分片不要同一毫秒一起重试：按分片号做确定性抖动，最多再加 25%。
        int jitter = 0;
        if (delay > 0)
        {
            string id = Chunk.Id ?? "";
            int hash = 17;
            for (int i = 0; i < id.Length; i++) hash = unchecked(hash * 31 + id[i]);
            int spread = (int)Math.Min(delay / 4, 5000);
            if (spread > 0) jitter = (int)((uint)hash % (uint)(spread + 1));
        }

        // 读超时放大，免「正常但慢」误判超时
        Chunk.Timeout += _timeoutIncrement;

        // 队列 worker 路径：把退避交给分片冷却 + 回队，worker 立刻去领别的片；
        // 不再让失败分片占着 worker 在 Task.Delay 里睡觉（178 条错误同时退避会把活跃流打空）。
        if (_shouldPause != null)
        {
            Chunk.MarkCooldownMs(delay + jitter);
            return Chunk;
        }

        // 串行路径没有回队 worker，保持原地等待后重试。
        await Task.Delay((int)delay + jitter, cancelToken).ConfigureAwait(false);
        return await Download(request, pause, cancelToken).ConfigureAwait(false);
    }

    private async Task DownloadChunk(Request downloadRequest, PauseToken pauseToken, CancellationToken cancelToken)
    {
        cancelToken.ThrowIfCancellationRequested();
        // 2026-12-28：限速降并发时先检查再建连，避免超额 worker 反复 OpenAsync 后立刻 pause。
        if (_shouldPause != null && _shouldPause())
            throw new ThrottlePauseException("throttle pause before open");
        _logger?.LogDebug($"开始下载分片 {Chunk.Id}");
        if (Chunk.IsDownloadCompleted() == false)
        {
            // 取流走 IChunkTransport：当前固定为 H2 多路复用通道。
            ChunkRequest chunkRequest = BuildChunkRequest(downloadRequest);
            using (ChunkResponse response = await _transport.OpenAsync(chunkRequest, cancelToken).ConfigureAwait(false))
            {
                // 2026-11-22 用户要求「换链无形」：
                // 签名过期勿毁任务、勿重建服务实例（速度曲线
                if (response.StatusCode == 401 || response.StatusCode == 403 || response.StatusCode == 412)
                {
                    string fresh = await _configuration.TryRefreshLinkAsync(cancelToken)
                        .ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(fresh) && downloadRequest.Redirect(fresh))
                    {
                        throw new LinkRefreshedException(
                            $"分片 {Chunk.Id} 收到 {response.StatusCode}，已换新直链原地重试", response.StatusCode);
                    }
                }

                // 2026-11-22：502/503/504 也换链。
                // 2026-12-23：换链前先记无进展并检查熔断；每片换链有上限，超过走普通失败退避。
                if (response.StatusCode == 502 || response.StatusCode == 503 || response.StatusCode == 504)
                {
                    int rounds = Chunk.MarkNoProgress();
                    int stallRounds = _configuration.StalledChunkRounds;
                    if (stallRounds > 0 && rounds >= stallRounds)
                    {
                        int cooldown = _configuration.StalledChunkCooldownSeconds;
                        Chunk.MarkCooldown(cooldown);
                        Chunk.TouchProgress();
                        _logger?.LogWarning(
                            $"分片 {Chunk.Id} 连续 {rounds} 轮没有任何进展"
                            + $"（已下 {Chunk.Position}/{Chunk.Length}），"
                            + $"让出连接 {cooldown} 秒，其它分片继续；"
                            + "到点自动重试，续传点已保留，不会重下。");
                        return;
                    }
                    if (Chunk.TransientRefreshCount < _configuration.MaxTransientLinkRefreshes)
                    {
                        Chunk.TransientRefreshCount++;
                        string fresh = await _configuration.TryRefreshLinkAsync(cancelToken)
                            .ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(fresh) && downloadRequest.Redirect(fresh))
                        {
                            throw new LinkRefreshedException(
                                $"分片 {Chunk.Id} 收到 {response.StatusCode}，已换新直链重试", response.StatusCode);
                        }
                    }
                }

                if (response.StatusCode == 200 || response.StatusCode == 206 ||
                    response.StatusCode == 201 || response.StatusCode == 202 ||
                    response.StatusCode == 205)
                {
                    ChunkGuardResult guard = _validator.GuardChunk(chunkRequest, response);
                    if (guard == ChunkGuardResult.ResourceChanged)
                    {
                        // 2026-11-07 修「单次偶发 200 致 90% 全部作废」：
                        // 直接 ClearResumeAsync()，任务失败+续传文件删除。
                        GeZi.Core.Support.RangeDowngradeGate gate = _configuration.RangeDowngrade;
                        if (gate != null)
                        {
                            bool exceeded = gate.Observe(
                                Environment.TickCount,
                                _configuration.RangeDowngradeTolerance,
                                _configuration.RangeDowngradeWindowMs);
                            if (!exceeded)
                            {
                                throw new RangeIgnoredException(
                                    $"分片 {Chunk.Id} 请求区间但服务端回了 200（第 {gate.Count} 次，在容忍范围内）",
                                    gate.Count);
                            }
                        }

                        throw new FatalChunkException(
                            $"资源在下载期间发生变化（分片 {Chunk.Id} 请求区间，服务端回了 200 而非 206）。" +
                            "已保留已下载部分，重新取链或点重试后可继续。");
                    }

                    if (guard == ChunkGuardResult.StartMismatch)
                    {
                        // 2026-12-28：206 缺 Content-Range/起点不符不判死任务；按可重试处理，保留进度，换链/退避后再试。
                        throw new RangeIgnoredException(
                            $"分片 {Chunk.Id} 的 206 区间头缺失或不符（请求 {chunkRequest.Start}-{chunkRequest.End}，" +
                            $"服务端起点 {response.ContentRangeStart}、总长 {response.ContentRangeTotal}），本次不写入，重试/换链。",
                            1);
                    }

                    _logger?.LogDebug($"分片 {Chunk.Id} 已连接：HTTP {response.StatusCode}，通道 {response.Protocol ?? _transport.Name}");
                    if (response.Stream != null)
                    {
                        // 走全局限速：分片共享令牌桶，非每片均分额度。
                        using (_sourceStream = new ThrottledStream(response.Stream,
                            _configuration.MaximumSpeedPerChunk, GlobalRateLimiter.Instance))
                        {
                            await ReadStream(_sourceStream, pauseToken, cancelToken).ConfigureAwait(false);
                        }
                    }
                }
                else
                {
                    throw new WebException($"Download response status of the chunk {Chunk.Id} was {response.StatusCode}");
                }
            }
        }
    }

    /// <summary>把 bezzad 的 Request + 当前分片状态翻译成一次取流请求。</summary>
    /// <summary>给这个分片挑一条直链。 按分片起点取模而不是按 Id 哈希：同一条直链拿到的始终是同一批分片， 断点续传时「哪个分片属于哪条链」不会变，重连后行为可复现。</summary>
    private string PickChunkUrl(string primary, out int linkIndex)
    {
        linkIndex = 0;
        IList<string> alts = _configuration.AlternateUrls;
        if (alts == null || alts.Count < 2) return primary;

        int idx = (int)(Chunk.Start % alts.Count);
        if (idx < 0) idx = 0;
        string picked = alts[idx];
        if (string.IsNullOrEmpty(picked)) return primary;
        // 索引对齐 AlternateUrls，供分链速度统计。
        linkIndex = idx;
        return picked;
    }

    private ChunkRequest BuildChunkRequest(Request downloadRequest)
    {
        var chunkRequest = new ChunkRequest();
        chunkRequest.TaskId = _configuration.TaskId;
        chunkRequest.ProtocolPreference = _configuration.ProtocolPreference;
        int linkIndex;
        chunkRequest.Url = PickChunkUrl(downloadRequest.Address.AbsoluteUri, out linkIndex);
        _linkIndex = linkIndex;
        // 多链按链分池：同域名各走 TCP，否则三链一池＝没分流。
        if (linkIndex > 0)
            chunkRequest.PoolKey = chunkRequest.Host + "#" + (linkIndex + 1);

        var startOffset = Chunk.Start + Chunk.Position;
        chunkRequest.Start = startOffset;

        // 同 SetRequestRange：多片/已读部分/显式区间才限上界
        bool limitRange = Chunk.End > 0 &&
            (_configuration.ChunkCount > 1 || Chunk.Position > 0 || _configuration.RangeDownload);
        if (limitRange && startOffset < Chunk.End)
            chunkRequest.End = Chunk.End;
        else
            chunkRequest.End = -1;

        chunkRequest.TimeoutMs = _configuration.RequestConfiguration != null
            ? _configuration.RequestConfiguration.Timeout
            : 30000;
        // 2026-12-28：h1 连接池上限跟随自适应活跃流，不再用全局 2048/64 兜底。
        chunkRequest.ConnectionLimit = _configuration.ActiveStreamLimit > 0
            ? _configuration.ActiveStreamLimit
            : _configuration.ParallelCount;

        RequestConfiguration cfg = downloadRequest.Configuration;
        if (cfg != null)
        {
            chunkRequest.UserAgent = cfg.UserAgent;
            chunkRequest.Referer = cfg.Referer;

            if (cfg.Headers != null)
            {
                chunkRequest.Cookie = cfg.Headers["Cookie"];
                chunkRequest.Origin = cfg.Headers["Origin"];
                chunkRequest.IfRange = cfg.Headers["If-Range"];

                var extra = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string key in cfg.Headers.AllKeys)
                {
                    if (string.IsNullOrEmpty(key)) continue;
                    if (string.Equals(key, "Cookie", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(key, "Origin", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(key, "If-Range", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(key, "Host", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(key, "Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(key, "Range", StringComparison.OrdinalIgnoreCase)) continue;
                    extra[key] = cfg.Headers[key];
                }
                if (extra.Count > 0) chunkRequest.ExtraHeaders = extra;
            }
        }

        // 探测期捕获的 ETag/Last-Modified 在此补 If-Range；
        // 调用方显式 Headers["If-Range"] 时 Guard 不覆盖。
        _validator.Guard(chunkRequest, _validatorValue);

        return chunkRequest;
    }

    internal async Task ReadStream(Stream stream, PauseToken pauseToken, CancellationToken cancelToken)
    {
        int readSize = 1;
        CancellationToken? innerToken = null;

        // 2026-11-05：慢阈值 = max(绝对下限, 动态相对阈值)。
        int lowestSpeedSeconds = _configuration.LowestSpeedLimitSeconds;
        bool speedWatchEnabled = _configuration.MaxSpeedReconnects > 0;
        long speedWindowStartTicks = DateTime.UtcNow.Ticks;
        long speedWindowBytes = 0;

        // 2026-12-20：读缓冲移出循环并走池。原每读 new 64KB，
        // 2048 连接每秒数万次大对象分配，GC 是「高线程就卡」首因。
        byte[] readBuffer = GeZi.Core.Support.ByteArrayPool.Rent(_configuration.BufferBlockSize);

        try
        {
            // 取消时关流（.NET Framework 不自动）
            using var cancelRegistration = cancelToken.Register(stream.Close);
            while (readSize > 0 && Chunk.CanWrite)
            {
                cancelToken.ThrowIfCancellationRequested();
                await pauseToken.WaitWhilePausedAsync().ConfigureAwait(false);

                // 2026-12-21：限速降并发 —— 超额 worker 主动退出（片回队，等并发升回再领）。
                // 只靠「领活前检查 cap」不够：夸克 15MB 一片、限速后 1.9KB/s，一片要跑 2 小时。
                if (_shouldPause != null && _shouldPause())
                {
                    stream.Close();
                    throw new ThrottlePauseException("throttle pause");
                }

                // 2026-12-27：0 B/s 强制换连接（绕开限速期抑制与全局限速闸门，仍受每片次数上限约束）。
                if (Chunk.TakeZeroSpeedReconnect())
                {
                    if (Chunk.SpeedReconnectCount < _configuration.MaxSpeedReconnects)
                    {
                        Chunk.SpeedReconnectCount++;
                        _logger?.LogWarning(
                            $"分片 {Chunk.Id} 0 B/s 强制换连接（第 {Chunk.SpeedReconnectCount}/"
                            + $"{_configuration.MaxSpeedReconnects} 次），已下 {Chunk.Position}/{Chunk.Length}");
                        stream.Close();
                        throw new SlowReconnectException(
                            $"chunk {Chunk.Id} zero-speed reconnect", 0);
                    }
                }

                // 2026-11-05：检查外部换连接请求，
                // 否则被稳定限速的连接无限重连，带宽耗于握手。
                bool forcedReconnect = Chunk.TakeForcedReconnect();
                if (Chunk.TakeExternalReconnectRequest())
                {
                    // 2026-11-22：此路径原只查每片重连次数，未查整体/全局限速闸门
                    // 慢检测分支已有两闸，口径须一致。
                    if (Chunk.SpeedReconnectCount < _configuration.MaxSpeedReconnects
                        && (forcedReconnect
                            || (!_configuration.SuppressSlowReconnect && SpeedReconnectGovernor.TryAcquire(_configuration.TaskId))))
                    {
                        Chunk.SpeedReconnectCount++;
                        _logger?.LogWarning(
                            $"分片 {Chunk.Id} 被判定为掉队连接，主动换连接（第 {Chunk.SpeedReconnectCount}/"
                            + $"{_configuration.MaxSpeedReconnects} 次），已下 {Chunk.Position}/{Chunk.Length}");
                        stream.Close();
                        throw new SlowReconnectException(
                            $"chunk {Chunk.Id} preempted by external watchdog (peer-relative slow)",
                            0);
                    }
                    // 额度用尽：忽略此请求，连接继续慢啃；
                    // 剩余区间由 PreemptRound 切片分支摊给别 worker。
                }
                byte[] buffer = readBuffer;
                using var innerCts = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);
                innerToken = innerCts.Token;
                innerCts.CancelAfter(Chunk.Timeout);
                using (innerToken.Value.Register(stream.Close))
                {
                    // innerToken 超时：仅读流期间关流。
                    // WinHttpHandler 的 ReadAsync 不响应取消/Dispose，必须用 WhenAny 抢跑，
                    // 否则读超时会把 worker 永久挂住；放弃的读任务完成后归还缓冲。
                    Task<int> readTask = stream.ReadAsync(buffer, 0, buffer.Length, innerToken.Value);
                    var timeoutTcs = new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    using (innerToken.Value.Register(() => timeoutTcs.TrySetResult(true)))
                    {
                        Task finished = await Task.WhenAny(readTask, timeoutTcs.Task).ConfigureAwait(false);
                        if (finished != readTask && !readTask.IsCompleted)
                        {
                            byte[] abandoned = readBuffer;
                            readBuffer = null;
                            if (abandoned != null)
                            {
                                _ = readTask.ContinueWith(
                                    t =>
                                    {
                                        var ignored = t.Exception;
                                        GeZi.Core.Support.ByteArrayPool.Return(abandoned);
                                    },
                                    CancellationToken.None,
                                    TaskContinuationOptions.ExecuteSynchronously,
                                    TaskScheduler.Default);
                            }
                            try { stream.Close(); } catch { /* 超时收尾：关流失败也要继续抛超时。 */ }
                            cancelToken.ThrowIfCancellationRequested();
                            throw new OperationCanceledException("read timeout");
                        }
                        readSize = await readTask.ConfigureAwait(false);
                    }
                }

                readSize = (int)Math.Min(Chunk.EmptyLength, readSize);
                if (readSize > 0)
                {
                    // 2026-12-25：救援通道可能已把这一片记满（Position=Length），再写就落到片外。
                    long posNow = Interlocked.Read(ref Chunk.PositionRaw);
                    if (posNow >= Chunk.Length) break;
                    await _storage.WriteAsync(Chunk.Start + posNow - _configuration.RangeLow, buffer, readSize).ConfigureAwait(false);
                    Chunk.Position += readSize;
                    // 分链统计：字节记所属直链（null＝未开）。
                    _configuration.LinkCounter?.Add(_linkIndex, readSize);

                    // 2026-11-08：分片写期间或被抢占/补片切分（End 缩小）。
                    long clampLen = Chunk.Length;
                    if (Chunk.Position > clampLen)
                        Chunk.Position = clampLen;

                    // 2026-11-14：本轮读到数据，零进展熔断计数清零
                    Chunk.TouchProgress();

                    // 2026-11-21：进度不再复制字节数组。
                    OnDownloadProgressChanged(new DownloadProgressChangedEventArgs(Chunk.Id) {
                        TotalBytesToReceive = Chunk.Length,
                        ReceivedBytesSize = Chunk.Position,
                        ProgressedByteSize = readSize,
                        ReceivedBytes = null
                    });

                    if (speedWatchEnabled)
                    {
                        speedWindowBytes += readSize;
                        long nowTicks = DateTime.UtcNow.Ticks;
                        long elapsedMs = (nowTicks - speedWindowStartTicks) / TimeSpan.TicksPerMillisecond;
                        if (elapsedMs >= lowestSpeedSeconds * 1000L)
                        {
                            double bps = speedWindowBytes * 1000.0 / elapsedMs;
                            // 2026-11-07 重做（实测坐实）：旧逻辑自伤。
                            long dynamicFloor = _configuration.DynamicSlowThresholdBps;
                            long absoluteFloor = _configuration.LowestSpeedLimit;
                            // 判慢线抽为纯函数（GeZi.Core.Support.SlowWatchdog），
                            long lowestSpeed = GeZi.Core.Support.SlowWatchdog.EffectiveFloor(
                                dynamicFloor, absoluteFloor, _configuration.SlowDeathFloorBps);
                            // 判据按时间非字节数：
                            // 2026-11-08 修「收尾卡死、暂停恢复才动」：
                            bool worthReconnect = GeZi.Core.Support.SlowWatchdog.ShouldReconnect(
                                bps, Chunk.EmptyLength,
                                _configuration.EndgameNow
                                    ? GeZi.Core.Support.SlowWatchdog.EndgameReconnectCostMs
                                    : GeZi.Core.Support.SlowWatchdog.ReconnectCostMs);
                            // R-4 2026-12-10：0 B/s 不再一窗就换。限速期唯一下载分片被判 0→换→仍 0→再换，在飞越换越少。
                            // 须连续 2 窗（约 6s）无字节才换；死连接 6s 够触发，慢启动首包不误换。
                            if (bps <= 0)
                            {
                                Chunk.ZeroSpeedWindows++;
                                if (Chunk.ZeroSpeedWindows < 2) worthReconnect = false;
                            }
                            else
                            {
                                Chunk.ZeroSpeedWindows = 0;
                            }
                            // 2026-11-21：整体限速时不因慢重连。
                            // 2026-11-22：头片（覆盖已刷盘位置）是顺序写流水线咽喉。
                            bool isHeadChunk = false;
                            try
                            {
                                long flushed = _storage != null ? _storage.Length : 0;
                                isHeadChunk = flushed >= Chunk.Start && flushed < Chunk.End;
                            }
                            catch
                            {
                                isHeadChunk = false;
                            }

                            if (bps < lowestSpeed && worthReconnect &&
                                Chunk.SpeedReconnectCount < _configuration.MaxSpeedReconnects &&
                                (isHeadChunk || (!_configuration.SuppressSlowReconnect && SpeedReconnectGovernor.TryAcquire(_configuration.TaskId))))
                            {
                                Chunk.SpeedReconnectCount++;
                                _logger?.LogWarning(
                                    $"分片 {Chunk.Id} 速度 {bps:F0} B/s 低于下限 {lowestSpeed} B/s，" +
                                    $"主动断开重连（第 {Chunk.SpeedReconnectCount}/{_configuration.MaxSpeedReconnects} 次），" +
                                    $"已下 {Chunk.Position}/{Chunk.Length}，剩余 {Chunk.EmptyLength}");
                                // 2026-11-05：抛专用异常，不抛 TaskCanceledException。
                                stream.Close();
                                throw new SlowReconnectException(
                                    $"分片 {Chunk.Id} 读取速度过慢（{bps:F0} B/s），已重新连接",
                                    bps);
                            }

                            // 无论判慢与否，开新窗观察
                            speedWindowStartTicks = nowTicks;
                            speedWindowBytes = 0;
                        }
                    }
                }
            }
        }
        catch (ObjectDisposedException exp) // When closing stream manually, ObjectDisposedException will be thrown
        {
            _logger?.LogError(exp, $"分片 {Chunk.Id} 的连接被服务端关闭或强制取消");
            cancelToken.ThrowIfCancellationRequested();
            if (innerToken?.IsCancellationRequested == true)
            {
                _logger?.LogError(exp, $"分片 {Chunk.Id} 读取超时");
                throw new TaskCanceledException($"分片 {Chunk.Id} 读取超时", exp);
            }

            throw; // throw origin stack trace of exception 
        }
        finally
        {
            GeZi.Core.Support.ByteArrayPool.Return(readBuffer);
        }

        // 2026-11-14 修「结尾卡 99%」兜底：
        // 短读须转可重试异常，让 Download() 重连续传，
        if (!Chunk.IsDownloadCompleted())
            throw new IOException(
                $"连接已关闭（分片 {Chunk.Id} 读到 EOF 但未下满，已下 {Chunk.Position}/{Chunk.Length} 字节）");

        _logger?.LogDebug($"分片 {Chunk.Id} 数据流读取完成");
    }

    private void OnDownloadProgressChanged(DownloadProgressChangedEventArgs e)
    {
        DownloadProgressChanged?.Invoke(this, e);
    }
}
