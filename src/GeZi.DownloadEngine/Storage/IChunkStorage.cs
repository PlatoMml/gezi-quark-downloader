// GeZi 鸽子下载器 — 多网盘下载器

using System;
using System.IO;
using System.Threading.Tasks;

namespace GeZi.DownloadEngine.Storage;

/// <summary>落盘策略接口 —— 决定「下载到的字节如何变成目标文件」。</summary>
public interface IChunkStorage : IDisposable
{
    /// <summary>策略名，用于日志与自检（shared / sequential）。</summary>
    string Name { get; }

    /// <summary>是否还能写入。释放后为 false。</summary>
    bool CanWrite { get; }

    /// <summary>当前「有效长度」。 对顺序策略是已连续刷盘到的偏移（不是文件总长，空洞不计入）， 因此可以直接拿它当续传点用。</summary>
    long Length { get; }

    /// <summary>写入一段数据到指定偏移。</summary>
    /// <param name="position">文件内绝对偏移（已扣除 RangeLow）。</param>
    /// <param name="bytes">数据缓冲。实现必须立即复制，调用方会复用这块内存。</param>
    /// <param name="length">有效字节数。</param>
    /// <param name="fireAndForget">false 表示写完要确保真正落到磁盘（用于收尾）。</param>
    Task WriteAsync(long position, byte[] bytes, int length, bool fireAndForget = true);

    /// <summary>把窗口内可写的数据全部刷盘，并 fsync。</summary>
    /// <param name="force">true = 收尾/取消场景，必须真正落盘（暂停中也要放行）； false = 周期刷盘，暂停时直接跳过。</param>
    /// <summary>把已接收的数据刷到磁盘。</summary>
    Task<bool> FlushAsync(bool force = false);

    /// <summary>打开一个只读流用于校验/读取。</summary>
    Stream OpenRead();

    /// <summary>把文件长度直接设为 （预分配）。</summary>
    void EnsureLength(long totalBytes);

    /// <summary>「旁路写」：把数据直接写到指定偏移，不参与连续前缀的排空逻辑。返回是否真正写入成功。</summary>
    bool WriteBypass(long position, byte[] bytes, int length);
}
