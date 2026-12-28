using GeZi.DownloadEngine.Framework.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace GeZi.DownloadEngine.Framework;

public class ConcurrentStream : TaskStateManagement, IDisposable
{
    private ConcurrentPacketBuffer<Packet> _inputBuffer;
    private volatile bool _disposed;
    private Stream _stream;
    private string _path;
    private CancellationTokenSource _watcherCancelSource;

    /// <summary>保护 的「定位 + 写」与「Flush」互斥。</summary>
    private readonly object _streamLock = new object();

    /// <summary>「刷盘等满 30 秒被强制放行」的累计次数。</summary>
    private int _forcedFlushCount;

    public string Path
    {
        get => _path;
        set
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                Stream replaced;
                lock (_streamLock)
                {
                    replaced = _stream;
                    _path = value;
                    _stream = SafeFileStream.Open(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                        FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.None);
                }

                // 换路径时那个旧句柄后面没人再持有它：漏下去就是「盘没了 →
                // 终结器刷盘抛异常 → 进程被终结器打死」（见 SafeFileStream 的类型注释）。
                SafeFileStream.DisposeQuietly(replaced);
            }
        }
    }
    public byte[] Data
    {
        get
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(_stream));

            if (_stream is MemoryStream mem)
                return mem.ToArray();

            return null;
        }
        set
        {
            if (value != null)
            {
                // Don't pass straight value to MemoryStream,
                // because causes stream to be an immutable array
                _stream = new MemoryStream();
                _stream.Write(value, 0, value.Length);
            }
        }
    }
    public bool CanRead => _stream?.CanRead == true;
    public bool CanSeek => _stream?.CanSeek == true;
    public bool CanWrite => _stream?.CanWrite == true;
    public long Length => _stream?.Length ?? 0;
    public long Position
    {
        get => _stream?.Position ?? 0;
        set => _stream.Position = value;
    }
    public long MaxMemoryBufferBytes
    {
        get => _inputBuffer.BufferSize;
        set => _inputBuffer.BufferSize = value;
    }

    // parameterless constructor for deserialization
    public ConcurrentStream() : this(0, null) { }

    public ConcurrentStream(ILogger logger) : this(0, logger) { }

    public ConcurrentStream(long maxMemoryBufferBytes = 0, ILogger logger = null) : base(logger)
    {
        _stream = new MemoryStream();
        Initial(maxMemoryBufferBytes);
    }

    public ConcurrentStream(Stream stream, long maxMemoryBufferBytes = 0, ILogger logger = null) : base(logger)
    {
        _stream = stream;
        Initial(maxMemoryBufferBytes);
    }

    public ConcurrentStream(string filename, long initSize, long maxMemoryBufferBytes = 0, ILogger logger = null) : base(logger)
    {
        _path = filename;
        // 🚨 大缓冲 + RandomAccess 是必须的（2026-10-24 实测）。
        // 🚨 FileShare.Delete 不能省（项目红线）：否则下载中途取消时，
        _stream = SafeFileStream.Open(filename, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.Read | FileShare.Delete, 1024 * 1024, FileOptions.RandomAccess);

        if (initSize > 0)
            SetLength(initSize);

        Initial(maxMemoryBufferBytes);
    }

    private void Initial(long maxMemoryBufferBytes, ILogger logger = null)
    {
        _inputBuffer = new ConcurrentPacketBuffer<Packet>(maxMemoryBufferBytes, logger);
        _watcherCancelSource = new CancellationTokenSource();

        Task<Task> task = Task.Factory.StartNew(
            function: Watcher,
            cancellationToken: _watcherCancelSource.Token,
            creationOptions: TaskCreationOptions.LongRunning,
            scheduler: TaskScheduler.Default);

        task.Unwrap();
    }

    /// <summary>打开一个**独立的只读流**，用于边下边看与内容校验。</summary>
    public Stream OpenRead()
    {
        if (_stream is MemoryStream mem)
        {
            // 内存模式：给一份快照，读端不能去动 mem.Position
            return new MemoryStream(mem.ToArray(), false);
        }

        if (string.IsNullOrEmpty(_path))
        {
            // 外部传入的 Stream（无路径）：只能退回原行为，但至少不再改 Position
            return _stream;
        }

        // 文件模式：另开一个只读句柄，与写入句柄彻底隔离
        return SafeFileStream.Open(_path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan);
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        var stream = OpenRead();
        try
        {
            return stream.Read(buffer, offset, count);
        }
        finally
        {
            // 只关闭我们自己新开的句柄；_stream 归写入端所有，绝不能在这里 Dispose
            if (!ReferenceEquals(stream, _stream))
                stream.Dispose();
        }
    }

    public async Task WriteAsync(long position, byte[] bytes, int length, bool fireAndForget = true)
    {
        if (bytes.Length < length)
            throw new ArgumentOutOfRangeException(nameof(length));

        if (IsFaulted && Exception is not null)
            throw Exception;

        // 🚨 2026-11-21：这里必须拷贝。
        byte[] copy = GeZi.Core.Support.ByteArrayPool.Rent(length);
        Buffer.BlockCopy(bytes, 0, copy, 0, length);

        bool added = await _inputBuffer.TryAdd(new Packet(position, copy, length) { Pooled = true });
        if (!added)
        {
            // 以前这里直接忽略返回值：包没进缓冲区也没人知道，
            // 最后表现成「进度 100%、长度对、内容缺一截」，而且 errors 里干干净净。
            throw new IOException(
                "写入缓冲区失败：数据包被丢弃（缓冲已关闭或已停止接收）。继续下载会造成文件内容缺失，已中止。");
        }

        if (fireAndForget == false)
        {
            // to ensure that the written packet is actually stored on the stream
            await FlushAsync().ConfigureAwait(false);
        }
    }

    private async Task Watcher()
    {
        // 批量消费缓冲区：一次最多攒 BatchMaxCount 个 packet / BatchMaxBytes 字节，
        // 然后按偏移排序、把相邻的合并成一次大写入。
        var batch = new List<Packet>(_batchMaxCount);
        try
        {
            StartState();
            while (!_watcherCancelSource.IsCancellationRequested)
            {
                // 🚨 2026-10-28 新增：暂停时**不要把已缓冲的数据继续落盘**。
                await WaitWhileWritePausedAsync().ConfigureAwait(false);

                bool got = await _inputBuffer
                    .WaitTryTakeBatchAsync(_watcherCancelSource.Token, _batchMaxCount, _batchMaxBytes, batch)
                    .ConfigureAwait(false);

                if (!got || batch.Count == 0)
                    continue;

                try
                {
                    // 🚨🚨 2026-11-03 修「暂停后文件还在变大」（用户实测确认无效）：
                    await WaitWhileWritePausedAsync().ConfigureAwait(false);
                    await WriteBatchOnFile(batch).ConfigureAwait(false);
                }
                finally
                {
                    // 🚨 必须在写完**之后**才恢复 Flush 阻塞，
                    // 否则 FlushAsync 会在数据落盘前返回（见 NotifyBatchConsumed 注释）
                    _inputBuffer.NotifyBatchConsumed();
                    batch.Clear();
                }
            }
        }
        catch (Exception ex) when (ex is TaskCanceledException || ex is OperationCanceledException)
        {
            // 收尾时 Watcher 被取消是**正常流程**（下载已结束，队列该退了）。
            Logger?.LogDebug("ConcurrentStream: 写线程已退出（" + ex.GetType().Name + "）");
            CancelState();
        }
        catch (Exception ex)
        {
            // T05：写线程的异常就是「写盘失败」，类别单列，别让它和取消混在一起。
            SetException(ex, StreamFaultKind.Write);
            _watcherCancelSource.Cancel(false);
        }
        finally
        {
            // 🚨 2026-10-25 修的真 bug：Watcher 一旦退出（异常或取消），
            _inputBuffer.ForceResume();
            await Task.Yield();
        }
    }

    /// <summary>一批最多攒多少个 packet（默认值）。</summary>
    private const int DefaultBatchMaxCount = 64;

    /// <summary>写盘闸门：IsSet = 允许写（默认），Reset = 暂停写。</summary>
    private readonly ManualResetEventSlim _writeGate = new ManualResetEventSlim(true);

    /// <summary>暂停写盘（worker 仍在跑时由 DownloadService.Pause() 调）。</summary>
    public void PauseWrites()
    {
        try { _writeGate.Reset(); } catch { /* 暂停闸门可能已随流释放（ObjectDisposedException）；暂停语义由 PauseToken 保证，不能因为闸门没了让暂停失败。 */ }
    }

    /// <summary>恢复写盘。</summary>
    public void ResumeWrites()
    {
        try { _writeGate.Set(); } catch { /* 同上：闸门已释放时 Set 会抛；恢复语义由 PauseToken 保证，收尾刷盘还会再放行一次。 */ }
    }

    /// <summary>当前是否处于「暂停写盘」状态。</summary>
    public bool WritesPaused => !_writeGate.IsSet;

    /// <summary>等待写盘闸门打开。 🚨 必须能被取消/强制放行：否则用户「暂停后又取消下载」时， Watcher 会永远卡在这里，收尾的 也就永远不返回 —— 那正是历史上出现过的「停在正在写入磁盘、只能杀进程」。</summary>
    private async Task WaitWhileWritePausedAsync()
    {
        while (!_writeGate.IsSet)
        {
            // 用取消令牌 + 超时双重保险：任一触发都放行，绝不无限阻塞。
            if (_watcherCancelSource.IsCancellationRequested)
                return;

            try
            {
                await Task.Delay(20, _watcherCancelSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>一批最多攒多少字节（默认值）。</summary>
    private const long DefaultBatchMaxBytes = 16L * 1024 * 1024;

    /// <summary>一批最多攒多少个 packet。</summary>
    private int _batchMaxCount = DefaultBatchMaxCount;

    /// <summary>一批最多攒多少字节。见 的说明。</summary>
    private long _batchMaxBytes = DefaultBatchMaxBytes;

    /// <summary>一批最多攒多少个 packet。</summary>
    public int BatchMaxCount
    {
        get => _batchMaxCount;
        set => _batchMaxCount = value > 0 ? value : DefaultBatchMaxCount;
    }

    /// <summary>一批最多攒多少字节。0 或负数表示用默认 16 MB。</summary>
    public long BatchMaxBytes
    {
        get => _batchMaxBytes;
        set => _batchMaxBytes = value > 0 ? value : DefaultBatchMaxBytes;
    }

    /// <summary>合并写入的聚合计数（2026-12-20：逐条调试日志刷屏，改为每 5 秒一条汇总）。</summary>
    private long _mergeBatchCount;
    private long _mergeBytes;
    private long _mergeLastLogTicks;

    /// <summary>把一批 packet 按偏移排序后合并写入。</summary>
    private async Task WriteBatchOnFile(List<Packet> batch)
    {
        if (batch.Count == 1)
        {
            // 低负载时（队列里只有一个）走原路径，零额外开销
            await WritePacketOnFile(batch[0]).ConfigureAwait(false);
            return;
        }

        batch.Sort(ComparePacketByPosition);

        int i = 0;
        while (i < batch.Count)
        {
            Packet head = batch[i];
            long segStart = head.Position;
            long segEnd = head.EndOffset;

            // 把所有与当前段首尾相接或重叠的后续 packet 并入同一段
            int j = i + 1;
            while (j < batch.Count && batch[j].Position <= segEnd)
            {
                if (batch[j].EndOffset > segEnd)
                    segEnd = batch[j].EndOffset;
                j++;
            }

            if (j == i + 1)
            {
                // 孤立的一块，不必复制
                await WriteSegmentAsync(segStart, head.Data, 0, head.Length).ConfigureAwait(false);
            }
            else
            {
                // 🚨 2026-12-04（内存优化的主项）：原来这里是 `new byte[segLen]`，
                long segLen = segEnd - segStart;
                // 2026-12-20：原来每段一条调试日志，高并发下每秒上千行刷屏；改为聚合计数、每 5 秒一条。
                Interlocked.Increment(ref _mergeBatchCount);
                Interlocked.Add(ref _mergeBytes, segLen);
                long nowTicks = Environment.TickCount;
                long lastTicks = Interlocked.Read(ref _mergeLastLogTicks);
                if ((nowTicks - lastTicks >= 5000 || nowTicks < lastTicks)
                    && Interlocked.CompareExchange(ref _mergeLastLogTicks, nowTicks, lastTicks) == lastTicks)
                {
                    long n = Interlocked.Exchange(ref _mergeBatchCount, 0);
                    long b = Interlocked.Exchange(ref _mergeBytes, 0);
                    Logger?.LogDebug($"ConcurrentStream: 合并写入 {n} 批 / {b} 字节（近 5 秒）");
                }

                for (long sliceStart = segStart; sliceStart < segEnd; sliceStart += MergeWriteSliceBytes)
                {
                    int sliceLen = (int)Math.Min(MergeWriteSliceBytes, segEnd - sliceStart);
                    byte[] slice = RentMergeSlice(sliceLen);
                    CopyRunSlice(batch, i, j, sliceStart, sliceLen, slice);
                    await WriteSegmentAsync(sliceStart, slice, 0, sliceLen).ConfigureAwait(false);
                }
            }

            for (int k = i; k < j; k++)
                batch[k].Dispose();

            i = j;
        }
    }

    /// <summary>合并写出的单片上限（见 里关于 LOH 的说明）。</summary>
    private const int MergeWriteSliceBytes = 4 * 1024 * 1024;

    /// <summary>复用片的分配粒度：小合并不必每次都占满 4 MB。</summary>
    private const int MergeWriteSliceStep = 256 * 1024;

    /// <summary>合并写出的复用缓冲。只有 Watcher 线程（ 的唯一调用方） 读写它，所以不需要锁； 时置空，让 4 MB 尽早还给 GC。</summary>
    private byte[] _mergeSliceBuffer;

    private byte[] RentMergeSlice(int size)
    {
        if (_mergeSliceBuffer == null || _mergeSliceBuffer.Length < size)
        {
            int want = Math.Min(MergeWriteSliceBytes,
                (size + MergeWriteSliceStep - 1) / MergeWriteSliceStep * MergeWriteSliceStep);
            _mergeSliceBuffer = new byte[Math.Max(want, MergeWriteSliceStep)];
        }
        return _mergeSliceBuffer;
    }

    /// <summary>把 batch[from..to) 落在 [sliceStart, sliceStart+sliceLen) 里的字节拷进 。</summary>
    internal static void CopyRunSlice(List<Packet> batch, int from, int to,
        long sliceStart, int sliceLen, byte[] dest)
    {
        long sliceEnd = sliceStart + sliceLen;
        for (int k = from; k < to; k++)
        {
            Packet p = batch[k];
            long pStart = p.Position;
            long pEnd = p.EndOffset;
            if (pEnd <= sliceStart || pStart >= sliceEnd)
                continue;

            long copyStart = Math.Max(pStart, sliceStart);
            long copyEnd = Math.Min(pEnd, sliceEnd);
            Buffer.BlockCopy(p.Data, (int)(copyStart - pStart), dest,
                (int)(copyStart - sliceStart), (int)(copyEnd - copyStart));
        }
    }

    private static int ComparePacketByPosition(Packet a, Packet b)
    {
        int cmp = a.Position.CompareTo(b.Position);
        if (cmp != 0) return cmp;
        return a.EndOffset.CompareTo(b.EndOffset);
    }

    private async Task WriteSegmentAsync(long position, byte[] data, int offset, int length)
    {
        // 🚨 _stream（FileStream）不是线程安全的，必须把「定位 + 写」和 FlushAsync 串行化。
        // 锁内不能有 await（Monitor 不能跨 await），所以这里改成同步写：
        lock (_streamLock)
        {
            _stream.Seek(position, SeekOrigin.Begin);
            _stream.Write(data, offset, length);
        }

        return;
    }

    public long Seek(long offset, SeekOrigin origin)
    {
        if (offset != Position && CanSeek)
        {
            _stream.Seek(offset, origin);
        }

        return Position;
    }

    public void SetLength(long value)
    {
        lock (_streamLock)
        {
            _stream.SetLength(value);
        }
    }

    private async Task WritePacketOnFile(Packet packet)
    {
        await WriteSegmentAsync(packet.Position, packet.Data, 0, packet.Length).ConfigureAwait(false);
        packet.Dispose();
    }

    /// <summary>刷盘等待上限（毫秒）。超过就强制放行并告警，绝不无限等。</summary>
    private const int FlushTimeoutMs = 30000;

    /// <summary>刷盘。 🚨🚨 2026-11-03 重大修正：原来这个方法**开头无条件 ResumeWrites()** —— 而它被续传保存器**每 3 秒**调一次。</summary>
    public async Task<bool> FlushAsync(bool force = false)
    {
        // ⚠️ 绝不能在这里 ResumeWrites() —— 那等于把用户的暂停操作作废。
        if (!force && WritesPaused)
            return false;

        // 收尾刷盘必须先放行写盘闸门。
        // 否则「用户暂停 → 取消下载」时 Watcher 卡在 WaitWhileWritePausedAsync，
        if (force)
            ResumeWrites();

        // 🚨 2026-10-25：原来这里是无超时的 await _inputBuffer.WaitToComplete()。
        bool drained = true;
        Task wait = _inputBuffer.WaitToComplete();
        Task done = await Task.WhenAny(wait, Task.Delay(FlushTimeoutMs)).ConfigureAwait(false);
        if (done != wait)
        {
            // 🚨 2026-11-22 节流：一块濒死/掉线的盘会让每次刷盘都等满 30 秒，
            // 把真正有用的日志（换链、分片失败、I/O 错误）全淹了。
            int forced = Interlocked.Increment(ref _forcedFlushCount);
            if (forced == 1 || forced % 50 == 0)
            {
                Logger?.LogWarning("ConcurrentStream: 刷盘等待超过 " + FlushTimeoutMs
                    + " ms，已强制放行（可能有未落盘的包，内容校验会兜住；累计 " + forced + " 次）");
            }
            _inputBuffer.ForceResume();
            try { await wait.ConfigureAwait(false); } catch { /* 强制放行后队列的异常由下面的 IsFaulted / 超时检查重新抛出（FlushTimeoutException），这里只负责 observe。 */ }

            // 🚨 2026-12-03（T07 / 2026-12-04 补 T05）：放行 ≠ 成功。
            // 这里必须把错误抛出去。否则调用方以为"写完且校验通过"，
            if (IsFaulted && Exception != null)
            {
                throw new FlushTimeoutException(
                    "刷盘超时，且写线程已失败（" + FaultKind + "）：" + Exception.Message, Exception);
            }

            // 收尾刷盘（force）超时本身就是失败：队列没排空就宣布成功，
            if (force)
            {
                throw new FlushTimeoutException(
                    "刷盘等待超过 " + FlushTimeoutMs + " ms，写队列仍未排空（累计强制放行 "
                    + forced + " 次）。已下载部分与续传点已保留，重试可接着下。");
            }

            // 周期刷盘超时：队列没排空，但也没坏到要判失败。
            // 对调用方来说这是「这次刷盘不能作为续传点的依据」—— 必须让它知道，
            drained = false;
        }
        else
        {
            await wait.ConfigureAwait(false);
        }

        // 必须与 Watcher 的写串行化（见 _streamLock 注释）
        lock (_streamLock)
        {
            if (_stream?.CanWrite == true)
            {
                // 2026-12-28：收尾/取消（force）真正 fsync 到磁盘；周期刷盘仍只 Flush，避免每片 fsync 拖慢速度。
                if (force && _stream is FileStream fs)
                    fs.Flush(true);
                else
                    _stream.Flush();
            }
        }

        return drained;

        // 🚨 这里原来有一句 GC.Collect()，2026-10-25 删除。
    }

    public void Dispose()
    {
        if (_disposed == false)
        {
            _disposed = true;

            // 的直接原因。正常完成路径在 MarkCompleted 之前已经 FlushAsync(force: true) 排空并校验过
            try
            {
                _inputBuffer.WaitToComplete().Wait(TimeSpan.FromMilliseconds(500));
            }
            catch
            {
                // 排空失败也要继续释放，不能因为一次异常泄漏句柄
            }

            _watcherCancelSource.Cancel(); // request the cancellation

            lock (_streamLock)
            {
                // 🚨 2026-11-22 修的真崩溃：这里原来只给 Flush 加了 try，**Dispose 是裸的**。
                // ① 异常从 Storage.Dispose 一路冒到下载流程（那一轮的失败被这条盖掉）；
                SafeFileStream.DisposeQuietly(_stream);
            }

            _inputBuffer.Dispose();

            // 4 MB 复用片不再需要：留在字段里就是一块一直压着的大对象。
            _mergeSliceBuffer = null;
        }
    }
}
