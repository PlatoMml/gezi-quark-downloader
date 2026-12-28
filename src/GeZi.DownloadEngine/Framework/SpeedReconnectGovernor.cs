// GeZi - 夸克/UC/阿里/迅雷 网盘下载器

using System;
using System.Collections.Concurrent;
using System.Threading;

namespace GeZi.DownloadEngine.Framework;

/// <summary>每任务「慢连接重连」节流器 —— 防止重连风暴，任务间不共享配额。</summary>
internal static class SpeedReconnectGovernor
{
    /// <summary>滚动窗口长度（毫秒）。</summary>
    public const int WindowMs = 10000;

    /// <summary>一个窗口内最多允许几次「因慢而重连」。</summary>
    public const int MaxPerWindow = 4;

    private sealed class WindowState
    {
        public long StartTicks;
        public int Count;
    }

    private static readonly ConcurrentDictionary<string, WindowState> _windows =
        new ConcurrentDictionary<string, WindowState>(StringComparer.Ordinal);

    /// <summary>申请一次「因慢而重连」的许可（按任务独立计数）。</summary>
    public static bool TryAcquire(string taskId = "")
    {
        string key = taskId ?? "";
        WindowState w = _windows.GetOrAdd(key, _ => new WindowState());
        lock (w)
        {
            long now = DateTime.UtcNow.Ticks;
            long elapsedMs = w.StartTicks == 0 ? long.MaxValue : (now - w.StartTicks) / TimeSpan.TicksPerMillisecond;
            if (elapsedMs >= WindowMs)
            {
                w.StartTicks = now;
                w.Count = 0;
            }
            w.Count++;
            return w.Count <= MaxPerWindow;
        }
    }

    /// <summary>任务结束：移除该任务的重连窗口，避免按任务分窗口后跨任务累积。</summary>
    public static void Forget(string taskId)
    {
        WindowState _;
        _windows.TryRemove(taskId ?? "", out _);
    }

    /// <summary>测试/清理用：把所有任务窗口清零。</summary>
    public static void Reset()
    {
        _windows.Clear();
    }
}
