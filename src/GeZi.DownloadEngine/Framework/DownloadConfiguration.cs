using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using GeZi.DownloadEngine.Planning;
using GeZi.DownloadEngine.Storage;
using GeZi.DownloadEngine.Resume;
using GeZi.DownloadEngine.Validation;
using GeZi.DownloadEngine.Transport;

namespace GeZi.DownloadEngine.Framework;

public class DownloadConfiguration : ICloneable, INotifyPropertyChanged
{
    private int _bufferBlockSize;
    private int _chunkCount;
    private long _maximumBytesPerSecond;
    private int _maximumTryAgainOnFailover;
    // 2026-12-20：原来是 0（= 不限），磁盘一慢写缓冲就无限涨；32 MB 是「够跑满千兆盘、又不至于吃爆内存」的值。
    private long _maximumMemoryBufferBytes = 32L * 1024 * 1024;
    private bool _checkDiskSizeBeforeDownload;
    private bool _parallelDownload;
    private int _parallelCount;
    private int _timeout;
    private bool _rangeDownload;
    private long _rangeLow;
    private long _rangeHigh;
    private bool _clearPackageOnCompletionWithFailure;
    private long _minimumSizeOfChunking;
    private bool _reserveStorageSpaceBeforeStartingDownload;
    private bool _trustExpectedHash = true;
    private bool _quickVerify;

    // 不挂空委托：OnPropertyChanged 里已经用 `PropertyChanged?.Invoke(...)` 判空，
    // 再挂一个 `delegate { }` 只会让每次无订阅的赋值都白调一次空方法。
    public event PropertyChangedEventHandler PropertyChanged;

    public DownloadConfiguration()
    {
        RequestConfiguration = new RequestConfiguration(); // default requests configuration
        _maximumTryAgainOnFailover = int.MaxValue; // the maximum number of times to fail.
        _parallelDownload = false; // download parts of file as parallel or not
        _parallelCount = 0; // number of parallel downloads
        _chunkCount = 1; // file parts to download
        _timeout = 1000; // timeout (millisecond) per stream block reader
        _bufferBlockSize = 1024; // usually, hosts support max to 8000 bytes
        _maximumBytesPerSecond = ThrottledStream.Infinite; // No-limitation in download speed
        _checkDiskSizeBeforeDownload = true; // check disk size for temp and file path
        _rangeDownload = false; // enable ranged download
        _rangeLow = 0; // starting byte offset
        _rangeHigh = 0; // ending byte offset
        _clearPackageOnCompletionWithFailure = false; // Clear package and downloaded data when download completed with failure
        _minimumSizeOfChunking = 512; // minimum size of chunking to download a file in multiple parts
        _reserveStorageSpaceBeforeStartingDownload = false; // Before starting the download, reserve the storage space of the file as file size.
    }

    /// <summary>Create the OnPropertyChanged method to raise the event The calling member's name will be used as the paramete…</summary>
    /// <param name="name">changed property name</param>
    protected void OnPropertyChanged([CallerMemberName] string name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private IChunkTransport _transport;
    private bool _applyGlobalServicePointSettings;

    /// <summary>是否在构造时套用 bezzad 原有的全局 ServicePointManager 设置。</summary>
    public bool ApplyGlobalServicePointSettings
    {
        get { return _applyGlobalServicePointSettings; }
        set
        {
            _applyGlobalServicePointSettings = value;
            OnPropertyChanged();
        }
    }

    /// <summary>取流通道。当前固定走 HTTP/2 多路复用通道。</summary>
    public IChunkTransport Transport
    {
        get { return _transport ?? H2ChunkTransport.Instance; }
        set
        {
            _transport = value;
            OnPropertyChanged();
        }
    }

    private IChunkPlanner _planner;
    private bool _enableSlowChunkPreemption;
    private int _retryBaseDelayMs = 150;
    private int _retryMaxDelayMs = 5000;
    private int _preemptIntervalMs = 2000;
    private long _preemptMinBytes = 512L * 1024;
    /// <summary>末段补片的最小切分粒度（默认 64KB，对齐 refs/YunX 的 MIN_ELASTIC_BLOCK）。</summary>
    private long _tailRefillMinBytes = 64L * 1024;
    private int _preemptMaxPerRound = 3;
    private double _preemptSpeedRatio = 0.5;
    private long _lowestSpeedLimit = 0;
    private int _lowestSpeedLimitSeconds = 10;
    private int _maxSpeedReconnects = 3;
    /// <summary>2026-11-05：动态慢阈值（由 DownloadService 监控任务实时更新），见 。</summary>
    private long _dynamicSlowThresholdBps;
    /// <summary>2026-11-05：相对慢阈值比例，默认 0.5（对齐 refs/YunX 的 avgPerConn/2）。</summary>
    private double _dynamicSlowRatio = 0.5;
    /// <summary>整体限速判定的最少样本数（统计下限，不是环境阈值）。</summary>
    private int _overallSlowMinSamples = 2;
    /// <summary>整体限速粘滞时长：运行时由 PreemptIntervalMs 推导，不再写死 30 秒。</summary>
    private int _overallSlowHoldMs = 0;
    /// <summary>2026-11-05：整体限速进行中的实时标记（由 DownloadService 监控任务维护）。</summary>
    private volatile bool _overallSlowActive;
    /// <summary>2026-11-21：整体限速时是否**抑制慢连接重连**（由 DownloadService 维护，只读）。</summary>
    private volatile bool _suppressSlowReconnect;
    /// <summary>2026-11-08：收尾期标志（在飞连接数已很少），由 DownloadService 每轮 PreemptRound 维护，供 ChunkDownloader 放缓慢重连。</summary>
    private volatile bool _endgameNow;
    /// <summary>2026-11-21：本轮生效的「死亡底线」字节/秒，由 DownloadService 每轮按同伴中位数收缩。</summary>
    private long _slowDeathFloorBps = GeZi.Core.Support.SlowWatchdog.DeathFloorBps;
    /// <summary>慢分片判定的绝对下限：运行时由本任务实测中位数动态写入，不再写死 12 KB/s。</summary>
    private long _preemptMinBps = 0;
    /// <summary>2026-11-05：收尾期在飞连接数门槛，默认 3。</summary>
    private int _preemptEndgameInflight = 3;
    /// <summary>2026-11-07：「服务端忽略 Range 回 200」的容忍闸门（每个任务一个实例，可为 null）。</summary>
    private GeZi.Core.Support.RangeDowngradeGate _rangeDowngrade;
    /// <summary>2026-11-07：忽略 Range 的容忍次数，默认 3（对齐 refs/YunX）。</summary>
    private int _rangeDowngradeTolerance = GeZi.Core.Support.RangeDowngradeGate.DefaultTolerance;
    /// <summary>2026-11-07：忽略 Range 的统计窗口，默认 60 秒。</summary>
    private long _rangeDowngradeWindowMs = GeZi.Core.Support.RangeDowngradeGate.DefaultWindowMs;
    /// <summary>2026-11-05：慢启动开关，默认开启。</summary>
    private bool _enableSlowStart = true;
    /// <summary>2026-11-05：慢启动硬超时，默认 10 秒。</summary>
    private int _slowStartMaxWaitMs = 10_000;
    private IResumeStore _resumeStore;
    private IContentValidator _validator;
    /// <summary>2026-11-04：源文件指纹，见 。</summary>
    private string _sourceKey;
    /// <summary>续传快照落盘间隔。2026-11-22 从 3000 降到 1000： 512 路并发跑满时 3 秒就是几 MB 的空白，强杀或断电那几 MB 要重下； 而快照本身只有几十 KB，多写两次的代价远小于用户白等。</summary>
    private int _resumeSaveIntervalMs = 1000;
    private string _expectedSha256;
    private string _expectedSha1;
    private string _expectedMd5;
    private StorageMode _storageMode = StorageMode.Shared;
    private long _sequentialWindowBytes;

    private bool _sequentialFragmentMerge = true;
    private bool _enableMoovFirst = true;
    private int _batchMaxCount;
    private long _batchMaxBytes;

    /// <summary>写合并一批最多攒多少个 packet；0 = 默认 64。</summary>
    public int BatchMaxCount
    {
        get { return _batchMaxCount; }
        set { _batchMaxCount = value; }
    }

    /// <summary>写合并一批最多攒多少字节；0 = 默认 16 MB。</summary>
    public long BatchMaxBytes
    {
        get { return _batchMaxBytes; }
        set { _batchMaxBytes = value; }
    }

    /// <summary>2026-12-28：任务标识（用于每任务重连配额/H2 上下文隔离）。</summary>
    public string TaskId { get; set; } = "";

    /// <summary>2026-12-31：协议选择（0=自动，1=强制 H1，2=强制 H2）。</summary>
    public int ProtocolPreference { get; set; } = 0;

    /// <summary>是否启用「慢连接抢占」（动态再切分）。</summary>
    /// <summary>是否启用「播放优先级」（边下边看）。</summary>
    private bool _enablePlaybackPriority;

    public bool EnablePlaybackPriority
    {
        get { return _enablePlaybackPriority; }
        set
        {
            _enablePlaybackPriority = value;
            OnPropertyChanged();
        }
    }

    public bool EnableSlowChunkPreemption
    {
        get { return _enableSlowChunkPreemption; }
        set
        {
            _enableSlowChunkPreemption = value;
            OnPropertyChanged();
        }
    }

    /// <summary>分片失败后的首次重试间隔（毫秒），之后按 2 倍指数退避。</summary>
    public int RetryBaseDelayMs
    {
        get { return _retryBaseDelayMs; }
        set
        {
            _retryBaseDelayMs = value < 10 ? 10 : value;
            OnPropertyChanged();
        }
    }

    /// <summary>重试退避上限（毫秒）。默认 5000。</summary>
    public int RetryMaxDelayMs
    {
        get { return _retryMaxDelayMs; }
        set
        {
            _retryMaxDelayMs = value < 50 ? 50 : value;
            OnPropertyChanged();
        }
    }

    /// <summary>抢占检测间隔（毫秒）。默认 2000。</summary>
    public int PreemptIntervalMs    {
        get { return _preemptIntervalMs; }
        set
        {
            _preemptIntervalMs = value < 200 ? 200 : value;
            OnPropertyChanged();
        }
    }

    /// <summary>可被抢占的分片至少要剩这么多字节（太小的片切了没意义）。</summary>
    public long PreemptMinBytes
    {
        get { return _preemptMinBytes; }
        set
        {
            _preemptMinBytes = value < 64 * 1024 ? 64 * 1024 : value;
            OnPropertyChanged();
        }
    }

    /// <summary>末段补片的**最小切分粒度**（字节）。</summary>
    public long TailRefillMinBytes
    {
        get { return _tailRefillMinBytes; }
        set
        {
            _tailRefillMinBytes = value < 64 * 1024 ? 64 * 1024 : value;
            OnPropertyChanged();
        }
    }

    /// <summary>每轮最多抢占几个分片（防一次性切太碎）。</summary>
    public int PreemptMaxPerRound
    {
        get { return _preemptMaxPerRound; }
        set
        {
            _preemptMaxPerRound = value < 1 ? 1 : value;
            OnPropertyChanged();
        }
    }

    /// <summary>慢的判定阈值：某分片本轮速度低于「全局平均每连接速度 × 该比例」即视为慢。</summary>
    public double PreemptSpeedRatio
    {
        get { return _preemptSpeedRatio; }
        set
        {
            _preemptSpeedRatio = value <= 0 ? 0.5 : value;
            OnPropertyChanged();
        }
    }

    /// <summary>「慢连接」的绝对速度下限（字节/秒）。</summary>
    public long LowestSpeedLimit
    {
        get { return _lowestSpeedLimit; }
        set
        {
            _lowestSpeedLimit = value < 0 ? 0 : value;
            OnPropertyChanged();
        }
    }

    /// <summary>判定「慢」需要连续观察多少秒。</summary>
    public int LowestSpeedLimitSeconds
    {
        get { return _lowestSpeedLimitSeconds; }
        set
        {
            _lowestSpeedLimitSeconds = value < 3 ? 3 : value;
            OnPropertyChanged();
        }
    }

    /// <summary>同一分片最多因「太慢」重连几次。</summary>
    public int MaxSpeedReconnects
    {
        get { return _maxSpeedReconnects; }
        set
        {
            _maxSpeedReconnects = value < 0 ? 0 : value;
            OnPropertyChanged();
        }
    }

    /// <summary>2026-11-05 新增：**动态慢阈值**（字节/秒）。</summary>
    public long DynamicSlowThresholdBps
    {
        get { return _dynamicSlowThresholdBps; }
        set
        {
            long v = value < 0 ? 0 : value;
            if (v == _dynamicSlowThresholdBps) return;   // 避免每轮都触发 PropertyChanged
            _dynamicSlowThresholdBps = v;
            OnPropertyChanged();
        }
    }

    /// <summary>相对慢阈值的比例：某条连接速度低于「本任务平均单连接速度 × 本值」即视为慢。</summary>
    public double DynamicSlowRatio
    {
        get { return _dynamicSlowRatio; }
        set
        {
            _dynamicSlowRatio = value <= 0 ? 0 : value;
            OnPropertyChanged();
        }
    }

    /// <summary>慢分片判定的**绝对下限**（字节/秒）。</summary>
    public long PreemptMinBps
    {
        get { return _preemptMinBps; }
        set
        {
            _preemptMinBps = value < 0 ? 0 : value;
            OnPropertyChanged();
        }
    }

    /// <summary>当前任务所属网盘（ 的整数值），限速判定按网盘分家。</summary>
    public int PanKind { get; set; }

    /// <summary>用户设置的并发（限速降并发后用它恢复）。</summary>
    public int UserParallelCount { get; set; }

    private int _activeStreamLimit;

    /// <summary>2026-12-28：当前自适应活跃流上限（H2 目标流数用；0=回退 ParallelCount）。</summary>
    public int ActiveStreamLimit
    {
        get => Volatile.Read(ref _activeStreamLimit);
        set => Volatile.Write(ref _activeStreamLimit, value);
    }

    /// <summary>UI 提示回调（限速/恢复时让用户明确感知，不让他以为是 bug）。</summary>
    public Action<string> Notice { get; set; }

    private volatile bool _suppressRetire;

    /// <summary>限速期暂停「连接退役」（服务端限速时退役只会让池子越退越少）。</summary>
    public bool SuppressRetire
    {
        get { return _suppressRetire; }
        set { _suppressRetire = value; }
    }

    /// <summary>「收尾期」的在飞连接数门槛。</summary>
    public int PreemptEndgameInflight
    {
        get { return _preemptEndgameInflight; }
        set
        {
            _preemptEndgameInflight = value < 1 ? 1 : value;
            OnPropertyChanged();
        }
    }

    /// <summary>是否启用「慢启动」（分批放行 worker）。</summary>
    public bool EnableSlowStart
    {
        get { return _enableSlowStart; }
        set
        {
            _enableSlowStart = value;
            OnPropertyChanged();
        }
    }

    /// <summary>慢启动的**硬超时**（毫秒）。</summary>
    public int SlowStartMaxWaitMs
    {
        get { return _slowStartMaxWaitMs; }
        set
        {
            _slowStartMaxWaitMs = value < 500 ? 500 : value;
            OnPropertyChanged();
        }
    }

    /// <summary>「整体限速」判定的最少有效样本数。</summary>
    public int OverallSlowMinSamples
    {
        get { return _overallSlowMinSamples; }
        set
        {
            _overallSlowMinSamples = value < 2 ? 2 : value;
            OnPropertyChanged();
        }
    }

    /// <summary>判定「整体限速」后，暂停慢连接抢占的**粘滞时长**（毫秒）。</summary>
    public int OverallSlowHoldMs
    {
        get { return _overallSlowHoldMs; }
        set
        {
            _overallSlowHoldMs = value < 1000 ? 1000 : value;
            OnPropertyChanged();
        }
    }

    /// <summary>「整体限速」是否正在进行中（由 DownloadService 的监控任务维护，只读）。</summary>
    public bool OverallSlowActive
    {
        get { return _overallSlowActive; }
        set
        {
            if (value == _overallSlowActive) return;
            _overallSlowActive = value;
            OnPropertyChanged();
        }
    }

    /// <summary>「整体限速」进行中时，**抑制因慢而重连**（2026-11-21 新增，只读）。</summary>
    public bool SuppressSlowReconnect
    {
        get { return _suppressSlowReconnect; }
        set
        {
            if (value == _suppressSlowReconnect) return;
            _suppressSlowReconnect = value;
            OnPropertyChanged();
        }
    }

    /// <summary>本轮生效的「死亡底线」（字节/秒），低于它的连接不管同伴多慢都会被断开重连。</summary>
    public long SlowDeathFloorBps
    {
        get { return _slowDeathFloorBps; }
        set
        {
            if (value == _slowDeathFloorBps) return;
            _slowDeathFloorBps = value;
            OnPropertyChanged();
        }
    }

    /// <summary>收尾期标志（2026-11-08 新增）。</summary>
    public bool EndgameNow
    {
        get { return _endgameNow; }
        set
        {
            if (value == _endgameNow) return;
            _endgameNow = value;
            OnPropertyChanged();
        }
    }

    /// <summary>「服务端忽略 Range 回 200」的容忍闸门（2026-11-07 新增）。</summary>
    /// <summary>换链回调（由宿主注入，通常是「重新取一条直链」）。</summary>
    public Func<CancellationToken, Task<string>> LinkRefresher { get; set; }

    /// <summary>单分片因 502/503/504 换链的最大次数（超过改走普通失败退避）。</summary>
    public int MaxTransientLinkRefreshes { get; set; } = 3;

    /// <summary>502/503/504 换链后的退避毫秒数（默认 500）。</summary>
    public int TransientRefreshDelayMs { get; set; } = 500;

    private readonly object _linkRefreshGate = new object();
    private string _cachedFreshLink;
    private DateTime _cachedFreshAt = DateTime.MinValue;
    private Task<string> _linkRefreshInFlight;

    /// <summary>取一条新直链；3 秒内复用同一条，并发调用共享同一个 in-flight 任务（512 路同时撞 403 只取一次），取不到返回 null。</summary>
    public async Task<string> TryRefreshLinkAsync(CancellationToken cancel)
    {
        Func<CancellationToken, Task<string>> refresher = LinkRefresher;
        if (refresher == null) return null;

        Task<string> task;
        lock (_linkRefreshGate)
        {
            if (!string.IsNullOrEmpty(_cachedFreshLink)
                && (DateTime.UtcNow - _cachedFreshAt).TotalSeconds < 3.0)
                return _cachedFreshLink;
            if (_linkRefreshInFlight != null && !_linkRefreshInFlight.IsCompleted)
            {
                task = _linkRefreshInFlight;
            }
            else
            {
                task = RefreshLinkCoreAsync(refresher, cancel);
                _linkRefreshInFlight = task;
            }
        }

        try
        {
            return await task.ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private async Task<string> RefreshLinkCoreAsync(Func<CancellationToken, Task<string>> refresher,
        CancellationToken cancel)
    {
        string fresh = null;
        try
        {
            fresh = await refresher(cancel).ConfigureAwait(false);
        }
        catch
        {
            fresh = null;
        }
        finally
        {
            lock (_linkRefreshGate)
            {
                if (!string.IsNullOrEmpty(fresh))
                {
                    _cachedFreshLink = fresh;
                    _cachedFreshAt = DateTime.UtcNow;
                }
                _linkRefreshInFlight = null;
            }
        }
        return fresh;
    }

    public GeZi.Core.Support.RangeDowngradeGate RangeDowngrade
    {
        get { return _rangeDowngrade; }
        set
        {
            if (ReferenceEquals(value, _rangeDowngrade)) return;
            _rangeDowngrade = value;
            OnPropertyChanged();
        }
    }

    /// <summary>「服务端忽略 Range」的容忍次数（默认 3，对齐 refs/YunX 的 RANGE_IGNORED_TOLERANCE）。</summary>
    public int RangeDowngradeTolerance
    {
        get { return _rangeDowngradeTolerance; }
        set
        {
            _rangeDowngradeTolerance = value;
            OnPropertyChanged();
        }
    }

    /// <summary>「服务端忽略 Range」的统计窗口（毫秒，默认 60 秒）。</summary>
    public long RangeDowngradeWindowMs
    {
        get { return _rangeDowngradeWindowMs; }
        set
        {
            _rangeDowngradeWindowMs = value;
            OnPropertyChanged();
        }
    }

    /// <summary>分片规划器。默认 （bezzad 原生静态等分，向后兼容）。</summary>
    public IChunkPlanner Planner
    {
        get { return _planner ?? StaticChunkPlanner.Instance; }
        set
        {
            _planner = value;
            OnPropertyChanged();
        }
    }

    /// <summary>续传状态存取器。默认 （不落任何盘）。</summary>
    public IResumeStore ResumeStore
    {
        get { return _resumeStore ?? NullResumeStore.Instance; }
        set
        {
            _resumeStore = value;
            OnPropertyChanged();
        }
    }

    /// <summary>内容校验器。默认 （If-Range + Content-Range + 哈希）。</summary>
    public IContentValidator Validator
    {
        get { return _validator ?? IfRangeValidator.Instance; }
        set
        {
            _validator = value;
            OnPropertyChanged();
        }
    }

    /// <summary>2026-11-04：源文件指纹（总长|网盘序号|源文件Fid），写入 .geziresume。</summary>
    public string SourceKey
    {
        get { return _sourceKey ?? ""; }
        set
        {
            _sourceKey = value;
            OnPropertyChanged();
        }
    }

    /// <summary>落盘策略。2026-10-24 起固定为 （预分配 + 共写 + 16 MB 写合并 = 没有合并阶段）。</summary>
    public StorageMode StorageMode
    {
        get { return _storageMode; }
        set
        {
            _storageMode = value;
            OnPropertyChanged();
        }
    }

    /// <summary>顺序落盘的重排窗口大小（字节）。</summary>
    public long SequentialWindowBytes
    {
        get { return _sequentialWindowBytes; }
        set
        {
            _sequentialWindowBytes = value < 0 ? 0 : value;
            OnPropertyChanged();
        }
    }

    /// <summary>顺序写是否用「分片独立落盘 + 流式按序合并」（默认 true，2026-11-22）。</summary>
    /// <remarks>
    /// <para>
    /// false 时退回旧实现 <see cref="GeZi.DownloadEngine.Storage.SequentialFileStorage"/>
    /// （内存重排窗口 + 严格按序追加）。留这个开关是为了出问题能一键回退，
    /// 不是因为旧实现还有场景更优。
    /// </para>
    /// <para>
    /// ⚠️ 只影响顺序写。共写走 <see cref="GeZi.DownloadEngine.Storage.SharedFileStorage"/>，
    /// 这条开关对它没有任何作用。
    /// </para>
    /// </remarks>
    public bool SequentialFragmentMerge
    {
        get { return _sequentialFragmentMerge; }
        set
        {
            _sequentialFragmentMerge = value;
            OnPropertyChanged();
        }
    }

    /// <summary>是否启用「moov 优先」（默认 true）。</summary>
    public bool EnableMoovFirst
    {
        get { return _enableMoovFirst; }
        set
        {
            _enableMoovFirst = value;
            OnPropertyChanged();
        }
    }

    /// <summary>🚨 2026-11-07：由上层注入的「这个任务是不是被用户删除并移除了」查询。</summary>
    public Func<bool> IsDeleteRemoveRequested { get; set; }

    /// <summary>🚨🚨 2026-11-07 修「顺序写文件第一秒就是 45MB、只能看前面一小段」： 顺序写的最大价值是「文件从 0 连续增长、长度＝真实进度」， 但 moov 优先会调 EnsureLength(总长) 把文件预分配…</summary>
    public bool MoovFirstOnSequential { get; set; }

    /// <summary>续传状态的保存间隔（毫秒）。</summary>
    public int ResumeSaveIntervalMs
    {
        get { return _resumeSaveIntervalMs; }
        set
        {
            _resumeSaveIntervalMs = value < 500 ? 500 : value;
            OnPropertyChanged();
        }
    }

    /// <summary>期望的 SHA-256（小写十六进制）。</summary>
    public string ExpectedSha256
    {
        get { return _expectedSha256; }
        set
        {
            _expectedSha256 = value;
            OnPropertyChanged();
        }
    }

    /// <summary>期望的 SHA-1（小写十六进制）。</summary>
    public string ExpectedSha1
    {
        get { return _expectedSha1; }
        set
        {
            _expectedSha1 = value;
            OnPropertyChanged();
        }
    }

    /// <summary>期望的 MD5（小写十六进制）。</summary>
    public string ExpectedMd5
    {
        get { return _expectedMd5; }
        set
        {
            _expectedMd5 = value;
            OnPropertyChanged();
        }
    }

    /// <summary>慢连接换连接之前的等待毫秒数（默认 0 = 零退避）。</summary>
    /// <remarks>
    /// 🚨 2026-11-22：零退避的前提是「换一条新连接可能落到别的快节点」。当所有直链
    /// 都在同一个主机上时这个前提不成立 —— 换连接只是对同一台机器重新握手；
    /// 而慢连接判据是相对的（全局平均 × 比例），高并发下每路本来就低于判据线，
    /// 于是全体被判慢、全体立刻重连，形成重连风暴（实测一轮 706 次）。
    /// 上层在多链只有一个主机时把这里设成 1~2 秒，把风暴降下来。
    /// </remarks>
    public int SlowReconnectDelayMs { get; set; }

    /// <summary>Stream buffer size which is used for size of blocks</summary>
    public int BufferBlockSize
    {
        get
        {
            // 但下限不能没有：限速 8 连接共 64KB/s 时每连接 8KB/s，
            const long MinBlock = 8L * 1024;
            long cap = MaximumSpeedPerChunk;
            if (cap < MinBlock) cap = MinBlock;
            if (cap > _bufferBlockSize) cap = _bufferBlockSize;
            return (int)cap;
        }
        set
        {
            _bufferBlockSize = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Check disk available size for download file before starting the download.</summary>
    /// <summary>备用直链列表。非空且元素多于一个时，分片按 Chunk.Start % Count 分配到不同直链， 每条直链独立享受服务端额度。</summary>
    public IList<string> AlternateUrls { get; set; }

    /// <summary>分链字节计数器（可为 null = 不统计）。</summary>
    public LinkByteCounter LinkCounter { get; set; }

    public bool CheckDiskSizeBeforeDownload
    {
        get => _checkDiskSizeBeforeDownload;
        set
        {
            _checkDiskSizeBeforeDownload = value;
            OnPropertyChanged();
        }
    }

    /// <summary>File chunking parts count</summary>
    public int ChunkCount
    {
        get => _chunkCount;
        set
        {
            _chunkCount = Math.Max(1, value);
            OnPropertyChanged();
        }
    }

    /// <summary>The maximum bytes per second that can be transferred through the base stream.</summary>
    public long MaximumBytesPerSecond
    {
        get => _maximumBytesPerSecond;
        set
        {
            _maximumBytesPerSecond = value <= 0 ? long.MaxValue : value;
            OnPropertyChanged();
        }
    }

    /// <summary>The maximum bytes per second that can be transferred through the base stream at each chunk downloader. This P…</summary>
    public long MaximumSpeedPerChunk => ParallelDownload
        ? MaximumBytesPerSecond / Math.Min(ChunkCount, ParallelCount)
        : MaximumBytesPerSecond;

    /// <summary>How many time try again to download on failed</summary>
    public int MaxTryAgainOnFailover
    {
        get => _maximumTryAgainOnFailover;
        set
        {
            _maximumTryAgainOnFailover = value;
            OnPropertyChanged();
        }
    }

    private int _stalledChunkRounds = 30;

    /// <summary>一片连续多少轮重试**一个字节都没下动**就熔断（2026-11-14，「失败永不判死」配套）。</summary>
    public int StalledChunkRounds
    {
        get => _stalledChunkRounds;
        set
        {
            _stalledChunkRounds = value;
            OnPropertyChanged();
        }
    }

    private int _stalledChunkCooldownSeconds = 30;

    /// <summary>一片连续无进展被熔断后，让路歇多少秒再自动重试（2026-11-22）。</summary>
    public int StalledChunkCooldownSeconds
    {
        get => _stalledChunkCooldownSeconds;
        set
        {
            _stalledChunkCooldownSeconds = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Download file chunks as Parallel or Serial?</summary>
    public bool ParallelDownload
    {
        get => _parallelDownload;
        set
        {
            _parallelDownload = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Count of chunks to download in parallel. If ParallelCount is &lt;=0, then ParallelCount is equal to ChunkCoun…</summary>
    public int ParallelCount
    {
        get => _parallelCount <= 0 ? ChunkCount : _parallelCount;
        set
        {
            _parallelCount = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Download a range of byte</summary>
    public bool RangeDownload
    {
        get => _rangeDownload;
        set
        {
            _rangeDownload = value;
            OnPropertyChanged();
        }
    }

    /// <summary>The starting byte offset for ranged download</summary>
    public long RangeLow
    {
        get => _rangeLow;
        set
        {
            _rangeLow = value;
            OnPropertyChanged();
        }
    }

    /// <summary>The ending byte offset for ranged download</summary>
    public long RangeHigh
    {
        get => _rangeHigh;
        set
        {
            _rangeHigh = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Custom body of your requests</summary>
    public RequestConfiguration RequestConfiguration { get; set; }

    /// <summary>Download timeout per stream file blocks</summary>
    public int Timeout
    {
        get => _timeout;
        set
        {
            _timeout = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Clear package and downloaded data when download completed with failure</summary>
    public bool ClearPackageOnCompletionWithFailure
    {
        get => _clearPackageOnCompletionWithFailure;
        set
        {
            _clearPackageOnCompletionWithFailure = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Minimum size of chunking and multiple part downloading</summary>
    public long MinimumSizeOfChunking
    {
        get => _minimumSizeOfChunking;
        set
        {
            _minimumSizeOfChunking = value;
            OnPropertyChanged();
        }
    }

    /// <summary>是否信任网盘接口给的哈希，进而跑全量哈希比对。</summary>
    public bool TrustExpectedHash
    {
        get => _trustExpectedHash;
        set
        {
            _trustExpectedHash = value;
            OnPropertyChanged();
        }
    }

    /// <summary>快速校验：下载完成后**不跑全量哈希、不跑网络抽样**，只用「分片覆盖 + 长度」判完整。</summary>
    public bool QuickVerify
    {
        get => _quickVerify;
        set
        {
            _quickVerify = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Before starting the download, reserve the storage space of the file as file size. Default value is false.</summary>
    public bool ReserveStorageSpaceBeforeStartingDownload
    {
        get => _reserveStorageSpaceBeforeStartingDownload;
        set
        {
            _reserveStorageSpaceBeforeStartingDownload = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Gets or sets the maximum amount of memory, in bytes, that the Downloader library is allowed to allocate for b…</summary>
    /// <example>
    /// The following example sets the maximum memory buffer to 50 MB, causing the library to release
    /// the memory buffer after each 50 MB of downloaded content:
    /// <code>
    /// MaximumMemoryBufferBytes = 1024 * 1024 * 50
    /// </code>
    /// </example>
    public long MaximumMemoryBufferBytes
    {
        get => _maximumMemoryBufferBytes;
        set
        {
            _maximumMemoryBufferBytes = value;
            OnPropertyChanged();
        }
    }

    public object Clone()
    {
        return MemberwiseClone();
    }
}