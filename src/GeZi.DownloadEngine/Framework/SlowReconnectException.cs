using System;

namespace GeZi.DownloadEngine.Framework;

/// <summary>「连接太慢，主动换一条」专用的异常（2026-11-05 新增）。</summary>
internal sealed class SlowReconnectException : Exception
{
    /// <summary>触发本次重连时的实测速度（字节/秒），仅供日志与诊断。</summary>
    public double MeasuredBps { get; }

    public SlowReconnectException(string message, double measuredBps) : base(message)
    {
        MeasuredBps = measuredBps;
    }
}

/// <summary>限速降并发时，超额 worker 主动让出连接（片回队，等并发升回再领）。</summary>
/// <remarks>
/// 2026-12-28：原来复用 SlowReconnectException("throttle pause")，被 catch 当成慢连接
/// 直接递归重连，且不检查 _shouldPause / 不退避 / 不消耗重连额度，形成重连风暴。
/// 单独类型，由 Download() 在 SlowReconnectException 之前捕获并等待。
/// </remarks>
internal sealed class ThrottlePauseException : Exception
{
    public ThrottlePauseException(string message) : base(message) { }
}
