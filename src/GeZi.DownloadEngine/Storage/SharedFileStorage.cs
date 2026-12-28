// GeZi 鸽子下载器 — 多网盘下载器

using GeZi.DownloadEngine.Framework;
using GeZi.DownloadEngine.Framework.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace GeZi.DownloadEngine.Storage;

/// <summary>共写落盘 —— 直接复用 bezzad 原生的 ，行为与上游完全一致。</summary>
public sealed class SharedFileStorage : IChunkStorage
{
    private readonly ConcurrentStream _inner;

    /// <summary>已交给落盘层的写入区间并集（T45：共写没有合并阶段，这是「每字节都写到了」的唯一观测手段）。</summary>
    private readonly ChunkWriteLedger _ledger = new ChunkWriteLedger();

    /// <summary>计划总长；0 表示未知（此时不做「写入是否越界」的断言）。</summary>
    private long _totalBytes;
    private readonly object _gate = new object();
    private bool _disposed;

    /// <summary>内存流模式（ 为空时）。</summary>
    public SharedFileStorage(long maxMemoryBufferBytes = 0, ILogger logger = null)
    {
        _inner = new ConcurrentStream(maxMemoryBufferBytes, logger);
        _totalBytes = 0;
    }

    /// <summary>文件模式。</summary>
    /// <param name="filename">目标文件完整路径。</param>
    /// <param name="initSize">预分配尺寸（0 表示不预分配）。</param>
    /// <param name="batchMaxCount">写合并一批最多攒多少个 packet；0 = 默认 64。</param>
    /// <param name="batchMaxBytes">写合并一批最多攒多少字节；0 = 默认 16 MB。</param>
    public SharedFileStorage(string filename, long initSize, long maxMemoryBufferBytes = 0, ILogger logger = null,
        int batchMaxCount = 0, long batchMaxBytes = 0)
    {
        _inner = new ConcurrentStream(filename, initSize, maxMemoryBufferBytes, logger);
        _totalBytes = initSize > 0 ? initSize : 0;
        if (batchMaxCount > 0) _inner.BatchMaxCount = batchMaxCount;
        if (batchMaxBytes > 0) _inner.BatchMaxBytes = batchMaxBytes;
    }

    public string Name => "shared";

    /// <summary>2026-12-28：运行中调整内存写缓冲上限（由调度器在设置变更时调用）。</summary>
    public long MaxMemoryBufferBytes
    {
        get => _inner.MaxMemoryBufferBytes;
        set => _inner.MaxMemoryBufferBytes = value;
    }

    public bool CanWrite => !_disposed && _inner.CanWrite;

    public long Length => _inner.Length;

    /// <summary>已写入区间账本（只读观测用）。</summary>
    public ChunkWriteLedger Ledger => _ledger;

    public async Task WriteAsync(long position, byte[] bytes, int length, bool fireAndForget = true)
    {
        // 开发期不变量（T39）：写入偏移必须在 [0, 总长) 之内。
        // Release 版这一行不存在（[Conditional("DEBUG")]），零开销。
        StorageInvariants.EnsureWriteInRange("SharedFileStorage.WriteAsync", position, length, _totalBytes);

        // 顺序不能反：只有落盘层**真的接受了**这段数据才记账。
        // 若 _inner 抛异常（缓冲已关闭 / 队列已停止接收），这里就不该留下「写过」的痕迹。
        await _inner.WriteAsync(position, bytes, length, fireAndForget).ConfigureAwait(false);
        _ledger.Record(position, length);
    }

    public CompletionAuditResult BuildCompletionAudit(long plannedBytes,
        IReadOnlyList<ByteRange> trustedRanges = null)
    {
        long fileLength = -1;
        if (!string.IsNullOrWhiteSpace(_inner.Path))
        {
            try { fileLength = _inner.Length; } catch { fileLength = -1; }
        }

        return CompletionAudit.Evaluate(new CompletionAuditInput
        {
            PlannedBytes = plannedBytes,
            ActualFileLength = fileLength,
            CoverageAvailable = true,
            CoverageOverflowed = _ledger.Overflowed,
            CoveredRanges = _ledger.Snapshot(),
            TrustedRanges = trustedRanges,
        });
    }

    /// <summary>刷盘。 = true 表示收尾/取消场景， 必须先放行写盘闸门（见 ConcurrentStream.FlushAsync 的说明）。</summary>
    public Task<bool> FlushAsync(bool force = false) => _inner.FlushAsync(force);

    /// <summary>暂停/恢复写盘队列。共写模式下 worker 停了，Watcher 线程仍会继续把 队列里积压的数据（最多一个写合并窗口）写进磁盘 —— 用户看到的就是 「暂停了磁盘还在写」。</summary>
    public void PauseWrites() => _inner.PauseWrites();

    /// <summary>恢复写盘队列。</summary>
    public void ResumeWrites() => _inner.ResumeWrites();

    public Stream OpenRead() => _inner.OpenRead();

    /// <summary>把文件撑到完整尺寸（预分配）。</summary>
    public void EnsureLength(long totalBytes)
    {
        if (totalBytes <= 0) return;
        try
        {
            lock (_gate)
            {
                if (_inner.Length >= totalBytes) return;
                _inner.SetLength(totalBytes);
            }
        }
        catch { /* 预分配失败不影响下载本身 */ }
    }

    /// <summary>共写模式下「旁路写」就是普通写 —— 本来就是按偏移随机写，没有连续前缀的概念。</summary>
    public bool WriteBypass(long position, byte[] bytes, int length)
    {
        if (length <= 0 || bytes == null) return false;
        // 同步等待：调用方（moov 优先/边下边看救援）需要知道是否真正写入成功，失败不能记账。
        try
        {
            _inner.WriteAsync(position, bytes, length, false).GetAwaiter().GetResult();
            return true;
        }
        catch
        {
            // 旁路写失败不影响主流程，但调用方不得把它记成已写入。
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _inner.Dispose();
    }
}
