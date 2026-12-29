using System;
using System.Threading;   // 2026-11-05：外部换连接标志用 Interlocked

namespace GeZi.DownloadEngine.Framework;

/// <summary>Chunk data structure</summary>
public class Chunk
{
    /// <summary>Chunk unique identity name</summary>
    public string Id { get; set; }
    
    /// <summary>Start offset of the chunk in the file bytes</summary>
    public long Start { get; set; }

    /// <summary>End offset of the chunk in the file bytes</summary>
    public long End { get; set; }

    /// <summary>Current write offset of the chunk</summary>
    public long Position
    {
        get { return PositionRaw; }
        set { PositionRaw = value; }
    }

    /// <summary>的底层字段，供 原子访问。</summary>
    public long PositionRaw;
    /// <summary>连续多少个采样窗口「一个字节都没读到」（0 B/s）。</summary>
    public int ZeroSpeedWindows;

    /// <summary>How many times to try again after the error</summary>
    public int MaxTryAgainOnFailover { get; set; }

    /// <summary>How many milliseconds to wait for a response from the server?</summary>
    public int Timeout { get; set; }

    /// <summary>How many times has downloading the chunk failed?</summary>
    public int FailoverCount { get; private set; }

    /// <summary>该分片因为「连接太慢」而主动断开重连过几次。</summary>
    public int SpeedReconnectCount { get; set; }

    /// <summary>该分片因 502/503/504 换链的次数（有进展清零，防 503 零退避死循环）。</summary>
    public int TransientRefreshCount;

    /// <summary>2026-11-05 新增：**外部请求换连接**的标志（由 PreemptRound 置位）。</summary>
    private int _externalReconnectRequested;

    /// <summary>外部请求换连接（PreemptRound 调用）。</summary>
    public void RequestExternalReconnect()
    {
        Interlocked.Exchange(ref _externalReconnectRequested, 1);
    }

    /// <summary>读取并**清除**「外部请求换连接」标志（worker 读取时用，读完即复位）。</summary>
    public bool TakeExternalReconnectRequest()
    {
        return Interlocked.Exchange(ref _externalReconnectRequested, 0) != 0;
    }

    /// <summary>2026-12-27：0 B/s 强制换连接标记（绕开限速期抑制与全局限速闸门，仍受每片换连接次数上限约束）。</summary>
    private int _zeroSpeedReconnectRequested;

    /// <summary>0 B/s 强制换连接：由抢占监控在全员 0 B/s 时置位。</summary>
    public void RequestZeroSpeedReconnect()
    {
        Interlocked.Exchange(ref _zeroSpeedReconnectRequested, 1);
    }

    /// <summary>读取并清除 0 B/s 强制换连接标记。</summary>
    public bool TakeZeroSpeedReconnect()
    {
        return Interlocked.Exchange(ref _zeroSpeedReconnectRequested, 0) != 0;
    }

    /// <summary>「换链全断」专用的强制标记：**不受限速期抑制与全局限速闸门约束**。</summary>
    private int _forcedReconnectRequested;

    /// <summary>换链全断：打上标记，worker 读到后必须断流重连。</summary>
    /// <remarks>
    /// 2026-11-22：换链与「这条连接掉队」共用同一个标记时，换链会被限速期的两道闸
    /// （<c>SuppressSlowReconnect</c> 与 <c>SpeedReconnectGovernor</c>）拦掉 ——
    /// 而换链恰恰**只在限速期发生**（低速才触发自愈），于是「一次性全断」实际只断了
    /// 一小部分，其余连接继续挂在旧直链上，用户看到的就是「换了链还是那个速度」。
    /// 换链是用户/引擎主动换整条地址，不是「某条连接自己慢」，必须绕开那两道闸；
    /// 重连次数预算仍由 <see cref="ResetSpeedReconnects"/> 重置，不会无限重连。
    /// </remarks>
    public void RequestForcedReconnect()
    {
        Interlocked.Exchange(ref _forcedReconnectRequested, 1);
        Interlocked.Exchange(ref _externalReconnectRequested, 1);
    }

    /// <summary>读取并清除「换链全断」强制标记。</summary>
    public bool TakeForcedReconnect()
    {
        return Interlocked.Exchange(ref _forcedReconnectRequested, 0) != 0;
    }

    /// <summary>Length of current chunk. When the chunk length is zero, the file is open to receive new bytes until no more b…</summary>
    public long Length => End - Start + 1;

    /// <summary>Unused length of current chunk. When the chunk length is zero, the file is open to receive new bytes until no…</summary>
    public long EmptyLength => Length > 0 ? Length - Position : long.MaxValue;

    /// <summary>Can write more data on this chunk according to the chunk situations?</summary>
    public bool CanWrite => Length > 0 ? Start + Position < End + 1 : true;


    public Chunk()
    {
        Timeout = 1000;
        Id = Guid.NewGuid().ToString("N");
    }

    public Chunk(long start, long end) : this()
    {
        Start = start;
        End = end;
    }

    public bool CanTryAgainOnFailover()
    {
        return FailoverCount++ < MaxTryAgainOnFailover;
    }

    public void Clear()
    {
        Position = 0;
        FailoverCount = 0;
        NoProgressRounds = 0;
        TransientRefreshCount = 0;
        ClearCooldown();
    }

    /// <summary>「这一片连续多少轮一个字节都没下动」的计数（2026-11-14 熔断用）。</summary>
    public int NoProgressRounds;

    /// <summary>重置「慢连接换连接」的额度（2026-11-22）。</summary>
    public void ResetSpeedReconnects()
    {
        SpeedReconnectCount = 0;
    }

    /// <summary>记一次「有进展」：把熔断计数清零。</summary>
    public void TouchProgress()
    {
        NoProgressRounds = 0;
        TransientRefreshCount = 0;
    }

    /// <summary>以当前 为基线记一次「本轮无进展」。</summary>
    public int MarkNoProgress()
    {
        return ++NoProgressRounds;
    }

    /// <summary>本片因连续无进展而「让路歇一会儿」的截止时刻（ 基准）。</summary>
    private long _cooldownUntilTicks;

    /// <summary>让这一片歇 秒再重试（只影响它自己）。</summary>
    public void MarkCooldown(int seconds)
    {
        if (seconds <= 0) return;
        MarkCooldownMs(seconds * 1000L);
    }

    /// <summary>让这一片歇指定毫秒再重试；用于把重试退避从 worker 内睡眠改成回队冷却。</summary>
    public void MarkCooldownMs(long milliseconds)
    {
        if (milliseconds <= 0) return;
        Interlocked.Exchange(ref _cooldownUntilTicks,
            DateTime.UtcNow.AddMilliseconds(milliseconds).Ticks);
    }

    /// <summary>这一片此刻是否还在让路冷却中。</summary>
    public bool IsCoolingDown => Interlocked.Read(ref _cooldownUntilTicks) > DateTime.UtcNow.Ticks;

    /// <summary>还要歇多少毫秒（未在冷却时为 0）。</summary>
    public long CooldownRemainingMs
    {
        get
        {
            long left = Interlocked.Read(ref _cooldownUntilTicks) - DateTime.UtcNow.Ticks;
            if (left <= 0) return 0;
            long ms = left / TimeSpan.TicksPerMillisecond;
            return ms > 0 ? ms : 1;
        }
    }

    /// <summary>冷却结束，清掉标记（worker 放回队列时调用）。</summary>
    public void ClearCooldown()
    {
        Interlocked.Exchange(ref _cooldownUntilTicks, 0L);
    }

    /// <summary>这一片是否真的把数据写满了。</summary>
    public bool IsDownloadCompleted()
    {
        var isNoneEmptyFile = Length > 0;
        var isChunkedFilledWithBytes = Start + Position > End;

        return isNoneEmptyFile && isChunkedFilledWithBytes;
    }

    public bool IsValidPosition()
    {
        return Length == 0 || (Position >= 0 && Position <= Length);
    }
}