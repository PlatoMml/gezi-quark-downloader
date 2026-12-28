using GeZi.DownloadEngine.Framework.Extensions.Logging;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace GeZi.DownloadEngine.Framework;

/// <summary>Represents a thread-safe, ordered collection of objects. With thread-safe multi-thread adding and single-thre…</summary>
/// <typeparam name="T">Specifies the type of elements in the ConcurrentDictionary.</typeparam>
/// <remarks>
[DebuggerTypeProxy(typeof(IReadOnlyCollection<>))]
[DebuggerDisplay("Count = {Count}")]
internal class ConcurrentPacketBuffer<T> : IReadOnlyCollection<T>, IDisposable where T : class, ISizeableObject
{
    private volatile bool _disposed = false;
    private long _bufferSize = long.MaxValue;

    /// <summary>队列里当前排队的字节数（2026-11-19 新增）。</summary>
    private long _queuedBytes;
    protected readonly ILogger _logger;
    protected readonly SemaphoreSlim _queueConsumeLocker = new SemaphoreSlim(0);
    protected readonly PauseTokenSource _addingBlocker = new PauseTokenSource();
    protected readonly PauseTokenSource _flushBlocker = new PauseTokenSource();
    protected readonly ConcurrentQueue<T> _queue;

    public long BufferSize
    {
        get => _bufferSize;
        set
        {
            _bufferSize = (value <= 0) ? long.MaxValue : value;
            // 2026-12-28：运行中调大上限后，若当前队列已低于新上限，立即恢复入队。
            if (Interlocked.Read(ref _queuedBytes) <= _bufferSize)
            {
                try { _addingBlocker.Resume(); } catch { /* 已释放时忽略 */ }
            }
        }
    }

    public ConcurrentPacketBuffer(long size, ILogger logger = null) : this(logger)
    {
        BufferSize = size;
    }

    public ConcurrentPacketBuffer(ILogger logger = null)
    {
        _queue = new ConcurrentQueue<T>();
        _logger = logger;
    }

    public IEnumerator<T> GetEnumerator()
    {
        return _queue.GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    public int Count => _queue.Count;

    /// <summary>当前排队字节数（只读快照，O(1)）。</summary>
    public long QueuedBytes => Interlocked.Read(ref _queuedBytes);
    public bool IsAddingCompleted => _addingBlocker.IsPaused;
    public bool IsEmpty => _queue.Count == 0;

    public T[] ToArray()
    {
        return _queue.ToArray();
    }

    public async Task<bool> TryAdd(T item)
    {
        try
        {
            await _addingBlocker.WaitWhilePausedAsync().ConfigureAwait(false);
            _flushBlocker.Pause();
            _queue.Enqueue(item);
            Interlocked.Add(ref _queuedBytes, item.Length);
            _queueConsumeLocker.Release();
            StopAddingIfLimitationExceeded();
            return true;
        }
        catch (OperationCanceledException)
        {
            // 取消必须上抛：以前这里连取消一起吞成 false，调用方又不看返回值，
            // 结果「暂停/取消瞬间正在写的那一包」静默消失，文件长度对、内容缺一段。
            throw;
        }
        catch
        {
            return false;
        }
    }


    /// <summary>一次取走**一批**元素（大厂式写合并的取数端）。</summary>
    /// <param name="cancellation">取消令牌</param>
    /// <param name="maxCount">本次最多取多少个</param>
    /// <param name="maxBytes">本次最多取多少字节（超过就不再取，留给下一批）</param>
    /// <param name="output">取出的元素写进这里（调用方负责 Clear）</param>
    /// <returns>取到至少一个元素返回 true</returns>
    public async Task<bool> WaitTryTakeBatchAsync(CancellationToken cancellation, int maxCount, long maxBytes, List<T> output)
    {
        if (maxCount < 1) maxCount = 1;
        if (maxBytes < 1) maxBytes = 1;

        output.Clear();

        // 先试着直接取：队列里可能已经有货，不必白等一次信号量
        if (!TryTakeBatchInternal(maxCount, maxBytes, output))
        {
            await _queueConsumeLocker.WaitAsync(cancellation).ConfigureAwait(false);
            if (!TryTakeBatchInternal(maxCount, maxBytes, output))
            {
                // 信号量被唤醒但队列是空的（批量取遗留的计数），
                // 把这个空计数还回去，免得下次又空转
                DrainExtraSignalsIfEmpty();
                return false;
            }
        }

        DrainExtraSignalsIfEmpty();
        return true;
    }

    /// <summary>调用方**写完**一批之后必须调这个，用于恢复「刷新阻塞」和「写入背压」。</summary>
    public void NotifyBatchConsumed()
    {
        ResumeAddingIfLowWatermark();
    }

    private bool TryTakeBatchInternal(int maxCount, long maxBytes, List<T> output)
    {
        if (!_queue.TryDequeue(out var first) || first == null)
            return false;

        output.Add(first);
        Interlocked.Add(ref _queuedBytes, -first.Length);
        long bytes = first.Length;

        while (output.Count < maxCount && bytes < maxBytes)
        {
            if (!_queue.TryDequeue(out var item) || item == null)
                break;
            output.Add(item);
            Interlocked.Add(ref _queuedBytes, -item.Length);
            bytes += item.Length;
        }

        return true;
    }

    /// <summary>队列已空时，把批量取遗留的多余信号量计数逐个消耗掉。</summary>
    private void DrainExtraSignalsIfEmpty()
    {
        while (_queue.IsEmpty)
        {
            if (!_queueConsumeLocker.Wait(0))
                return;
        }
    }

    private void StopAddingIfLimitationExceeded()
    {
        long queued = Interlocked.Read(ref _queuedBytes);
        if (queued <= BufferSize) return;

        _logger?.LogDebug($"写缓冲已达 {queued} 字节（上限 {BufferSize}），暂停入队等待写盘腾出空间");
        StopAdding();
    }

    private void ResumeAddingIfLowWatermark()
    {
        // 2026-12-28：高低水位背压 —— 高水位停、降到 75% 就恢复，不再「全停等空」。
        long queued = Interlocked.Read(ref _queuedBytes);
        long low = _bufferSize == long.MaxValue ? long.MaxValue : _bufferSize * 3 / 4;
        if (queued <= low)
        {
            ResumeAdding();
        }
        if (IsEmpty)
        {
            _flushBlocker.Resume();
        }
    }

    /// <summary>强制放行两个闸门（2026-10-25）。</summary>
    public void ForceResume()
    {
        _flushBlocker.Resume();
        _addingBlocker.Resume();
    }

    public async Task WaitToComplete()
    {
        await _flushBlocker.WaitWhilePausedAsync().ConfigureAwait(false);
    }

    public void StopAdding()
    {
        _logger?.LogDebug("写缓冲已满，暂停接收新数据");
        _addingBlocker.Pause();
    }

    public void ResumeAdding()
    {
        _logger?.LogDebug("写缓冲已腾出空间，恢复接收新数据");
        _addingBlocker.Resume();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        StopAdding();
        _queueConsumeLocker.Dispose();
        _addingBlocker.Resume();
    }
}
