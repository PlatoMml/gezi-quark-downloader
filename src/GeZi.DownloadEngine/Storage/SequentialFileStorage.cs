// GeZi 鸽子下载器 — 多网盘下载器

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Support;
using GeZi.DownloadEngine.Framework;

namespace GeZi.DownloadEngine.Storage;

/// <summary>顺序落盘 —— 乱序到达的数据先进内存重排窗口，再严格按偏移递增刷盘。</summary>
public sealed class SequentialFileStorage : IChunkStorage
{
    /// <summary>默认重排窗口大小：32 MB。</summary>
    public const long DefaultWindowBytes = 32L * 1024 * 1024;

    private readonly object _gate = new object();
    private readonly SortedDictionary<long, byte[]> _pending = new SortedDictionary<long, byte[]>();
    private readonly FileStream _file;
    private readonly string _path;
    private readonly long _maxWindowBytes;

    /// <summary>计划总长；0 表示未知（此时不做「写入是否越界」的断言）。</summary>
    private readonly long _totalBytes;

    private long _flushed;
    private long _pendingBytes;
    private bool _disposed;
    private Exception _fault;

    /// <summary>单次刷盘最多取走多少字节（把大量 64KB 小写合并成少量大块写）。</summary>
    private const int FlushBatchBytes = 4 * 1024 * 1024;

    /// <summary>同一时刻只允许一条线程刷盘，保证磁盘上的写入严格有序。</summary>
    private bool _flushBusy;

    /// <summary>窗口腾出空间时唤醒被阻塞的写入方（替代 10ms 轮询）。</summary>
    private readonly SemaphoreSlim _spaceSignal = new SemaphoreSlim(0, int.MaxValue);

    /// <summary>创建顺序落盘。 为空时退化为内存流（仅测试用）。</summary>
    public SequentialFileStorage(string filename, long totalBytes, long maxWindowBytes = 0,
        bool preserveExisting = false, long preserveFromOffset = -1)
    {
        _path = filename;
        _maxWindowBytes = maxWindowBytes > 0 ? maxWindowBytes : DefaultWindowBytes;
        _totalBytes = totalBytes > 0 ? totalBytes : 0;

        if (string.IsNullOrWhiteSpace(filename))
        {
            _file = null;
            return;
        }

        // 顺序写：大缓冲 + SequentialScan 提示系统做写合并、关掉随机访问假设。
        // 不预分配 SetLength —— 目标是「连续增长」，预分配反而会在文件尾留下零填充的假长度。
        if (preserveExisting)
        {
            // 但「已连续刷盘的前缀」不能直接取文件长度：续传表可能要求把某些**已完成区域重下**
            // 🚨 FileShare.Delete 不能省：项目红线「删不掉 = 句柄没带 FileShare.Delete」。
            _file = SafeFileStream.Open(filename, FileMode.OpenOrCreate, FileAccess.Write,
                FileShare.Read | FileShare.Delete,
                1024 * 1024, FileOptions.SequentialScan);
            long existing = _file.Length;
            if (totalBytes > 0 && existing > totalBytes)
            {
                // 异常残留（比源文件还长）：截断到源大小，否则尾部脏数据会被当成有效内容。
                _file.SetLength(totalBytes);
                existing = totalBytes;
            }

            long flushed = existing;
            if (preserveFromOffset >= 0 && preserveFromOffset < flushed)
            {
                // 信任续传表：它前面的区域要么已完成，要么会被重下覆盖。
                flushed = preserveFromOffset;
            }

            _flushed = flushed;

            // 🚨🚨 2026-11-06：把文件长度裁到「已可信的连续前缀」。
            try
            {
                if (_file.Length != flushed)
                    _file.SetLength(flushed);
            }
            catch (Exception ex)
            {
                // 截断失败不能让整个续传崩掉：退回到「不裁」，靠外层长度校验兜底。
                System.Diagnostics.Debug.WriteLine(
                    "[顺序落盘] 续传截断到可信前缀失败：" + ex.Message);
            }
        }
        else
        {
            _file = SafeFileStream.Open(filename, FileMode.Create, FileAccess.Write,
                FileShare.Read | FileShare.Delete,
                1024 * 1024, FileOptions.SequentialScan);
        }
    }

    public string Name => "sequential";

    public bool CanWrite => !_disposed && _fault == null;

    /// <summary>已连续刷盘到的偏移 —— 可以直接当续传点。</summary>
    public long Length
    {
        get { lock (_gate) return _flushed; }
    }

    /// <summary>窗口内尚未刷盘的字节数（诊断用）。</summary>
    public long PendingBytes
    {
        get { lock (_gate) return _pendingBytes; }
    }

    /// <summary>完成时的落盘覆盖审计（与 同义）。</summary>
    /// <param name="plannedBytes">计划写入的总字节数。</param>
    /// <param name="trustedRanges">续传命中的已完成区域（本类已把它并入 _flushed，通常传 null 即可）。</param>
    public CompletionAuditResult BuildCompletionAudit(long plannedBytes,
        IReadOnlyList<ByteRange> trustedRanges = null)
    {
        long flushed;
        lock (_gate) flushed = _flushed;

        long fileLength = -1;
        try
        {
            lock (_gate)
            {
                if (_file != null) fileLength = _file.Length;
            }
        }
        catch
        {
            fileLength = -1;
        }

        var covered = flushed > 0
            ? new[] { new ByteRange(0, flushed - 1) }
            : Array.Empty<ByteRange>();

        return CompletionAudit.Evaluate(new CompletionAuditInput
        {
            PlannedBytes = plannedBytes,
            ActualFileLength = fileLength,
            CoverageAvailable = true,
            CoverageOverflowed = false,
            CoveredRanges = covered,
            TrustedRanges = trustedRanges,
        });
    }

    public async Task WriteAsync(long position, byte[] bytes, int length, bool fireAndForget = true)
    {
        if (length <= 0) return;

        // 开发期不变量（T39）：写入偏移必须在 [0, 总长) 之内。
        // Release 版这一行不存在（[Conditional("DEBUG")]），零开销。
        StorageInvariants.EnsureWriteInRange("SequentialFileStorage.WriteAsync", position, length, _totalBytes);

        // 立即复制：调用方（ChunkDownloader）会复用 buffer。
        byte[] copy = ByteArrayPool.Rent(length);
        bool handedOff = false;   // copy 是否已交给 _pending（交了就不归本方法归还）
        try
        {
            Buffer.BlockCopy(bytes, 0, copy, 0, length);

            long waited = 0;
            while (true)
            {
                bool accepted = false;
                lock (_gate)
                {
                    if (_disposed) return;
                    if (_fault != null) throw new IOException("顺序落盘已失败：" + _fault.Message, _fault);

                    // 已经完全在已刷盘区域内的数据 → 丢弃（重复覆盖）
                    if (position + length <= _flushed) return;

                    // 部分重叠：裁掉已刷盘的前缀
                    if (position < _flushed)
                    {
                        int skip = (int)(_flushed - position);
                        position += skip;
                        length -= skip;
                        if (length <= 0) return;
                        byte[] trimmed = ByteArrayPool.Rent(length);
                        Buffer.BlockCopy(copy, skip, trimmed, 0, length);
                        ByteArrayPool.Return(copy);
                        copy = trimmed;
                    }

                    // 🚨 2026-11-22：`position == _flushed` 必须无条件收 —— 它正是能立刻刷出去的
                    if (_pendingBytes + length <= _maxWindowBytes || _pendingBytes == 0
                        || position == _flushed)
                    {
                        byte[] existing;
                        if (_pending.TryGetValue(position, out existing))
                        {
                            _pendingBytes -= existing.Length;
                            ByteArrayPool.Return(existing);
                        }
                        _pending[position] = copy;
                        _pendingBytes += length;
                        accepted = true;
                        handedOff = true;
                    }
                }

            if (accepted) break;

            // 🚨 2026-10-24 实测教训：原来这里 60 秒后抛 IOException，
            // 而 bezzad 的分片超时重试最终会把它补上。抛异常等于把正常等待变成任务失败。
            await _spaceSignal.WaitAsync(200).ConfigureAwait(false);
            waited += 200;
            if (waited > 0 && waited % 10000 == 0)
            {
                // 「头部慢片没到（队头阻塞）」与「真死锁」的关键信息。
                long earliestGap = -1;
                // ⚠️ SortedDictionary 不是线程安全的，读 Keys 必须与
                //    TryFlushDrain 的增删共用 _gate，否则会抛集合被修改的异常。
                try
                {
                    lock (_gate)
                    {
                        foreach (long pos in _pending.Keys) { earliestGap = pos; break; }
                    }
                }
                catch { /* 只为诊断日志取「最早待写偏移」：集合读取失败就打印 -1，写入与背压逻辑不受影响。 */ }
                System.Diagnostics.Debug.WriteLine(
                    "[SequentialFileStorage] 窗口已满 " + (waited / 1000) + " 秒，已刷盘 "
                    + _flushed + " 字节，待写 " + _pendingBytes + " 字节，最早待写偏移 "
                    + earliestGap + "（若为 " + _flushed + " 之外的值，即头部缺口未到）");
            }
        }

            TryFlushDrain();

            if (!fireAndForget)
                await FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            // copy 没交给 _pending（被丢弃/重复/异常）→ 必须还回池，
            // 否则每次重叠裁剪或重复覆盖都会漏掉一块 64KB。
            if (!handedOff)
                ByteArrayPool.Return(copy);
        }
    }

    /// <summary>把「起点正好接在已刷盘末尾」的数据块连续刷出去。</summary>
    private void TryFlushDrain()
    {
        if (_file == null) return;

        // 🚨 2026-11-22：原来「取块 + 写盘」整段都在 _gate 里 —— 一次 64KB 物理写期间，
        // 写成功之后才进锁推进 _flushed（红线：进度不能冒充磁盘事实）。
        lock (_gate)
        {
            if (_flushBusy) return;
            _flushBusy = true;
        }

        try
        {
            while (true)
            {
                long start;
                long bytesOut = 0;
                List<byte[]> blocks = null;

                lock (_gate)
                {
                    if (_fault != null || _disposed)
                    {
                        return;
                    }

                    start = _flushed;
                    long cursor = _flushed;
                    long budget = FlushBatchBytes;

                    while (budget > 0)
                    {
                        byte[] block;
                        if (!_pending.TryGetValue(cursor, out block)) break;

                        _pending.Remove(cursor);
                        _pendingBytes -= block.Length;
                        if (blocks == null) blocks = new List<byte[]>(8);
                        blocks.Add(block);
                        cursor += block.Length;
                        bytesOut += block.Length;
                        budget -= block.Length;
                    }
                }

                if (blocks == null)
                {
                    return;
                }

                try
                {
                    _file.Seek(start, SeekOrigin.Begin);
                    for (int i = 0; i < blocks.Count; i++)
                    {
                        _file.Write(blocks[i], 0, blocks[i].Length);
                    }
                }
                catch (Exception ex)
                {
                    lock (_gate) { _fault = ex; }
                    throw new IOException("顺序落盘写盘失败：" + ex.Message, ex);
                }

                lock (_gate)
                {
                    _flushed = start + bytesOut;

                    // 写盘期间可能又收到同位置的数据（那时 _flushed 还没推进）：
                    // 这些块现在整块落在已刷盘区域里，清掉并归还，别让它们白占窗口。
                    if (_pending.Count > 0)
                    {
                        List<long> stale = null;
                        foreach (var kv in _pending)
                        {
                            if (kv.Key >= _flushed) break;
                            if (kv.Key + kv.Value.Length > _flushed) continue;
                            if (stale == null) stale = new List<long>();
                            stale.Add(kv.Key);
                        }

                        if (stale != null)
                        {
                            for (int i = 0; i < stale.Count; i++)
                            {
                                byte[] dup;
                                if (_pending.TryGetValue(stale[i], out dup))
                                {
                                    _pending.Remove(stale[i]);
                                    _pendingBytes -= dup.Length;
                                    ByteArrayPool.Return(dup);
                                }
                            }
                        }
                    }

                    for (int i = 0; i < blocks.Count; i++)
                    {
                        ByteArrayPool.Return(blocks[i]);
                    }
                }

                // 腾出了空间：唤醒一个在窗口上等着的写入方。
                try { _spaceSignal.Release(); } catch (SemaphoreFullException) { }
            }
        }
        finally
        {
            lock (_gate) { _flushBusy = false; }
            try { _spaceSignal.Release(); } catch (SemaphoreFullException) { /* Release 超过容量说明等待方已全部放行（信号量满），这次多余的放行没有语义。 */ }
        }
    }

    /// <summary>预分配文件长度。用于「moov 优先」：索引表在文件末尾，必须先有长度才能写到那里。</summary>
    public void EnsureLength(long totalBytes)
    {
        if (totalBytes <= 0) return;
        lock (_gate)
        {
            if (_disposed || _file == null) return;
            if (_file.Length >= totalBytes) return;
            try
            {
                _file.SetLength(totalBytes);
                // SetLength 不改 Position（.NET 语义），但保险起见复位到 _flushed
                _file.Seek(_flushed, SeekOrigin.Begin);
            }
            catch (Exception ex)
            {
                _fault = ex;
                throw new IOException("预分配文件长度失败：" + ex.Message, ex);
            }
        }
    }

    /// <summary>旁路写：直接定位写入，不参与连续前缀排空。</summary>
    public bool WriteBypass(long position, byte[] bytes, int length)
    {
        if (length <= 0 || bytes == null) return false;
        lock (_gate)
        {
            if (_disposed || _file == null) return false;
            if (_fault != null) return false;
            if (position < 0) return false;

            // 已经落在已刷盘区域里 → 正常流程已经写过，别碰
            if (position + length <= _flushed) return true;

            long save = _flushed;
            try
            {
                _file.Seek(position, SeekOrigin.Begin);
                _file.Write(bytes, 0, length);
                _file.Flush();
                return true;
            }
            catch (Exception ex)
            {
                _fault = ex;
                return false;
            }
            finally
            {
                // 复位到连续前缀，保证后续 TryFlushDrain 的顺序追加不错位
                try { _file.Seek(save, SeekOrigin.Begin); } catch { }
            }
        }
    }

    /// <summary>刷盘。顺序写**没有独立写线程**（worker 自己同步写）， 所以暂停时 worker 一停就没有新数据进来，不需要闸门概念。</summary>
    public async Task<bool> FlushAsync(bool force = false)
    {
        // 反复排空：刷掉一块后可能又有新块接上，直到没有可刷的为止。
        // 下载完成时所有分片都已写入，这里必然能排空。
        long lastPending = -1;
        int idleRounds = 0;

        while (true)
        {
            TryFlushDrain();

            long pending;
            lock (_gate) pending = _pendingBytes;

            if (pending == 0) break;

            // 没有进展说明还有空洞未到（正常：别的分片还在下）。
            // 给几轮机会，之后不再空转 —— 调用方（下载完成路径）会再次调用。
            if (pending == lastPending)
            {
                idleRounds++;
                if (idleRounds >= 20) break;
            }
            else
            {
                idleRounds = 0;
                lastPending = pending;
            }

            await Task.Delay(5).ConfigureAwait(false);
        }

        if (_file != null)
        {
            _file.Flush(true);
        }

        // 是否真的排空：顺序写的「待写」只有连续前缀能刷出去，遇到空洞就会停下 ——
        // 那时返回 false，续传快照才能判断「这一刻的位置能不能当真」（见 IChunkStorage 的说明）。
        lock (_gate)
        {
            return _pendingBytes == 0;
        }
    }

    public Stream OpenRead()
    {
        if (string.IsNullOrWhiteSpace(_path) || !File.Exists(_path))
            return new MemoryStream(Array.Empty<byte>(), false);

        return SafeFileStream.Open(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            1024 * 1024, FileOptions.SequentialScan);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        try
        {
            // 尽力把能刷的刷完，但不阻塞太久
            TryFlushDrain();
        }
        catch
        {
            // Dispose 不应抛
        }

        if (_file != null)
        {
            try { _file.Flush(true); } catch { /* Dispose 收尾：Flush(true) 失败已无法上报，数据由完成时的长度 + 哈希校验兜底。 */ }
            try { _file.Dispose(); } catch { /* 同上：文件句柄释放失败无补救，Dispose 不应抛。 */ }
        }

        lock (_gate)
        {
            // 清空前把还没刷盘的数据块还回池，否则每次取消/失败都会漏一批 64KB。
            foreach (var kv in _pending)
                ByteArrayPool.Return(kv.Value);
            _pending.Clear();
            _pendingBytes = 0;
        }
    }
}
