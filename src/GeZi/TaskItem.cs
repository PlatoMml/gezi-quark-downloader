// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.ComponentModel;
using GeZi.DownloadEngine;
using GeZi.Providers;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Xunlei;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;

using GeZi.Services;
namespace GeZi
{
    /// <summary>任务列表条目（带变更通知，供进度条/状态实时刷新）。</summary>
    public class TaskItem : INotifyPropertyChanged
    {
        public DownloadJob Job { get; private set; }
        public string Name { get; }

        /// <summary>待取链占位行：还没有真实下载任务，不能定位/播放/删除本地。</summary>
        public bool IsPlaceholder { get; internal set; }

        /// <summary>任务所属网盘的中文名（夸克 / UC / 阿里云盘 / 迅雷云盘）。</summary>
        public string PanGroup { get; }

        /// <summary>第二级分组：这条任务属于**哪一次「点下载」**（同一次选中的文件共用一个 ID）。</summary>
        public string TaskGroupId { get; }

        /// <summary>第二级分组的**显示名**（按先后顺序：下载任务1、下载任务2…）。</summary>
        public string TaskGroupName { get; }

        /// <summary>是否已写入下载历史。终态只记一次，防止重复上报把历史刷屏。</summary>
        public bool HistoryRecorded { get; set; }

        public TaskItem(DownloadJob job, string name,
            string taskGroupId = null, string taskGroupName = null)
        {
            Job = job;
            Name = name;

            // 二级分组：未传则本文件自成一组（文件名兜底），不崩成一级。
            TaskGroupId = string.IsNullOrWhiteSpace(taskGroupId)
                ? "single:" + (name ?? "")
                : taskGroupId;
            // 分组头即此字段（CollectionViewGroup.Name），须人话；ID 仅分同名任务。
            TaskGroupName = string.IsNullOrWhiteSpace(taskGroupName)
                ? (name ?? "")
                : taskGroupName;

            // 分组名兜底须同 PanUrlParser.DisplayNameOf，否则同盘裂两组（曾误写「夸克」）。
            string group = PanUrlParser.DisplayNameOf(GeZi.Core.Api.PanKind.Quark);
            try
            {
                if (job != null && job.Pending != null)
                    group = PanUrlParser.DisplayNameOf((GeZi.Core.Api.PanKind)job.Pending.PanKind);
            }
            // 无显示名退回夸克：Pending 空＝刚入队，排序可用
            catch { }
            PanGroup = string.IsNullOrWhiteSpace(group)
                ? PanUrlParser.DisplayNameOf(GeZi.Core.Api.PanKind.Quark)
                : group;
        }

        /// <summary>待取链占位行拿到真实任务后原地接上，不换行、不丢排序。</summary>
        internal void AttachJob(DownloadJob job)
        {
            if (job == null) return;
            IsPlaceholder = false;
            Job = job;
            OnChanged(nameof(Job));
            State = JobState.Queued;
            Phase = "";
            Error = "";
            Done = 0;
            Total = job.ExpectedSize > 0 ? job.ExpectedSize : (job.Pending != null ? job.Pending.Size : 0);
            Percent = 0;
            Speed = 0;
            DisplaySpeed = 0;
            OnChanged(nameof(CanPlay));
            OnChanged(nameof(CanLocate));
        }

        private JobState _state = JobState.Queued;
        public JobState State
        {
            get => _state;
            set
            {
                _state = value;
                // 2026-12-26（用户：「当下载确认完成的时候左边儿的车道还有数字应该都归为零」）：
                // 只在 Completed 时归零（暂停/失败等状态保持原样，用户：「明明我之前只让你改了下载完成之后会变成什么样子你却给我多改了」）。
                if (value == JobState.Completed)
                {
                    _laneShown = 0;
                    OnChanged(nameof(LaneFilled));
                    OnChanged(nameof(LaneText));
                }
                OnChanged(nameof(State)); OnChanged(nameof(StatusText)); OnChanged(nameof(DetailText)); OnChanged(nameof(SpeedText)); OnChanged(nameof(CanPlay));
            }
        }

        /// <summary>车道格子总数（固定 20，按比例映射并发数）。</summary>
        public const int LaneSlots = 20;

        private int _activeConns;
        /// <summary>当前活跃连接数（内核 DiagnosticsSnapshot.ActiveConnections）。</summary>
        public int ActiveConnections
        {
            get => _activeConns;
            set
            {
                bool changed = _activeConns != value;
                _activeConns = value;

                // 2026-11-22：换链连接全断重连，诊断快照 5s；真停立刻清零。
                if (value > 0)
                {
                    _laneShown = value;
                    _laneHoldUntilTicks = Environment.TickCount + LaneHoldMs;
                }
                else if (State != JobState.Downloading
                         || Environment.TickCount > _laneHoldUntilTicks)
                {
                    _laneShown = value;
                }

                if (changed)
                {
                    OnChanged(nameof(ActiveConnections));
                    OnChanged(nameof(LaneText));
                }
                OnChanged(nameof(LaneFilled));
            }
        }

        /// <summary>车道显示用的活跃数：换链空窗期内保留上一次的值（见 ActiveConnections）。</summary>
        private int _laneShown;

        /// <summary>保留截止时刻（ 基准）。</summary>
        private long _laneHoldUntilTicks;

        /// <summary>换链空窗里车道最多保留多久（毫秒）。</summary>
        private const int LaneHoldMs = 8000;

        private int _workerCount;
        /// <summary>本次任务实际启用的并发上限（DiagnosticsSnapshot.WorkerCount）。</summary>
        public int WorkerCount
        {
            get => _workerCount;
            set
            {
                if (_workerCount == value) return;
                _workerCount = value;
                OnChanged(nameof(WorkerCount));
                OnChanged(nameof(LaneFilled));
                OnChanged(nameof(LaneText));
            }
        }

        /// <summary>车道格子：长度固定 ，前 N 个为 true（= 点亮）。</summary>
        /// <remarks>
        /// 🚨 2026-10-31：原先这里是个返回 <c>bool[]</c> 的属性，每次读取都新建数组，
        /// 绑到 <c>ItemsControl.ItemsSource</c> 上 → 进度每 500ms 报一次，每个在跑的
        /// 任务就要把 20 个 Border 全部销毁重建（3 个并发 = 每秒 120 个 Border 的创建销毁）。
        /// 现在改成只暴露**点亮的格子数**，由自绘控件 <see cref="LaneStrip"/> 画出来：
        /// 一个元素、零子项、零数据绑定。
        /// </remarks>
        public int LaneFilled
        {
            get
            {
                int wc = _workerCount;
                // 2026-11-22：用 _laneShown 非 _activeConns：换链空窗活跃 0，保上次亮灯免全灰。
                int ac = _laneShown;
                if (ac < 0) ac = 0;
                if (wc > 0 && ac > wc) ac = wc;
                // 小并发四舍五入得 0→全灰；有活跃连接至少亮一格。
                int filled;
                if (wc > 0)
                {
                    filled = (int)System.Math.Round((double)ac / wc * LaneSlots);
                }
                else
                {
                    // 上限未到，有活跃连接→亮一格占位。
                    filled = ac > 0 ? 1 : 0;
                }
                if (ac > 0 && filled < 1) filled = 1;
                if (filled > LaneSlots) filled = LaneSlots;
                return filled;
            }
        }

        /// <summary>车道文字："12/16 连接"。</summary>
        /// <remarks>
        /// 上限没拿到时（内核要等分片规划完才写 workerCountBox，
        /// 刚起步的前几秒确实会是 0），**不要**把整段文字吞掉 —— 有活跃连接就先显示出来。
        /// 这同时是个探针：若长期只看到「12 连接」而永远变不成「12/16 连接」，
        /// 说明是 WorkerCount 没送到（内核侧），而不是任务匹配失败（UI 侧），一眼可辨。
        /// </remarks>
        public string LaneText
        {
            get
            {
                if (_workerCount > 0) return _laneShown + "/" + _workerCount + " 连接";
                return _laneShown > 0 ? _laneShown + " 连接" : "";
            }
        }

        /// <summary>这个任务现在能不能「播放」—— 决定任务行右边那个「播放」按钮显不显示。</summary>
        /// <remarks>
        /// 共写模式已物理删除，落盘方式唯一「独立分片 + 边合并」：
        /// 目标文件不预分配、从 0 连续增长 → 播放器看到的是"被截断但内容连续"的文件，
        /// 这正是能正常边下边播的情况。因此下载中即可播放，无需再按写入方式判断。
        /// </remarks>
        public bool CanPlay
        {
            get
            {
                if (Job == null) return false;
                if (IsPlaceholder || State == JobState.WaitingLink) return false;

                // 2026-12-05：顺序写下架、恒共写，旧「不下完不给播」分支已删。

                // 2026-12-05：机械盘未下完不给播放。
                if (State != JobState.Completed && IsHddTarget)
                    return false;

                // 2026-12-20：播放仅内置窗口（libvlc）/外部 VLC；皆无则入口收起。
                if (!LibVlc.Available && PlayerLocator.Find() == null)
                    return false;

                return true;
            }
        }

        /// <summary>有落盘路径且不是待取链占位行才显示「定位」。</summary>
        public bool CanLocate => Job != null && !IsPlaceholder && !string.IsNullOrEmpty(Job.Dest);

        /// <summary>目标盘是不是机械硬盘。**严格判定**：探不出（USB 桥、网络盘）不算机械盘 —— 这里宁可少提示一句，也不要对着一块固态盘说「机械盘不能边下边看」。</summary>
        private bool IsHddTarget
        {
            get
            {
                if (Job == null || string.IsNullOrEmpty(Job.Dest)) return false;
                return GeZi.DownloadEngine.Storage.DiskMedia.DetectForPath(Job.Dest)
                    == GeZi.DownloadEngine.Storage.DiskMediaKind.Hdd;
            }
        }


        private string _error = "";
        public string Error
        {
            get => _error;
            set { _error = value ?? ""; OnChanged(nameof(Error)); OnChanged(nameof(DetailText)); }
        }

        private double _percent;
        public double Percent
        {
            get => _percent;
            set
            {
                // 2026-10-31：值未变即返（帧上百/秒）
                if (value == _percent) return;
                _percent = value;
                OnChanged(nameof(Percent));
                OnChanged(nameof(PercentText));
            }
        }

        /// <summary>当前阶段说明（来自核心层的 ）。</summary>
        private string _phase = "";
        public string Phase
        {
            get => _phase;
            set
            {
                var v = value ?? "";
                if (v == _phase) return;          // 每 500ms 上报一次，值不变就别刷 UI
                _phase = v;
                OnChanged(nameof(Phase));
                OnChanged(nameof(StatusText));
            }
        }

        private double _speed;
        public double Speed
        {
            get => _speed;
            // SpeedText 据此显速度/0 B/s/留空
            set
            {
                // 值未变不推（暂停/卡住/0 速）
                if (value == _speed) return;
                _speed = value;
                OnChanged(nameof(SpeedText));
                OnChanged(nameof(StatusText));
            }
        }

        /// <summary>界面展示用的**平滑速度**（2 秒滑动平均，来自 Bandwidth.SmoothedSpeed）。</summary>
        private double _displaySpeed = -1;

        /// <summary>「一个字节都没进来」多久之后，界面就承认速度是 0（秒）。</summary>
        /// <remarks>
        /// 2026-11-22：卡在 99.x% 之后引擎不再抛进度帧，界面就冻在最后一帧上 ——
        /// 用户 issue #33 看到的是「13:39:56 和 13:47:56 都显示 320.68 KB/s」，
        /// 一个假速度挂了八分钟。判据复用 <see cref="LastProgressUtc"/>
        /// （<see cref="Done"/> 只在真正变化时才刷它），不要另造时间戳。
        /// </remarks>
        private const int SpeedStallSeconds = 5;

        /// <summary>界面展示速度（2 秒平滑值；2026-12-26 去掉幽灵衰减，避免实际掉速后显示偏高）。</summary>
        public double DisplaySpeed
        {
            get { return _displaySpeed < 0 ? _speed : _displaySpeed; }
            set
            {
                _displaySpeed = value;
                OnChanged(nameof(SpeedText));
            }
        }

        /// <summary>本次任务全程的峰值速度（字节/秒，取平滑速度的历史最大值）。</summary>
        public double PeakBps { get; private set; }

        /// <summary>分链速度明细（字节/秒），只在日志里拼「链1 x / 链2 y / 链3 z」时读。</summary>
        public double[] LinkSpeeds { get; set; }

        /// <summary>用最新的平滑速度喂一次峰值维护（比当前峰值大才更新）。</summary>
        public void TrackPeak(double displaySpeed)
        {
            if (displaySpeed > PeakBps) PeakBps = displaySpeed;
        }

        /// <summary>本次任务是否出现过停滞/风控信号（一旦置 true 就不回退）。</summary>
        public bool StalledOnce { get; set; }

        /// <summary>用户**已经按过暂停**（界面立刻显示「已暂停 / 0 B/s」）， 但下载器内部还在收尾（worker 要跑完手上那一次读）。</summary>
        /// <remarks>
        /// 暂停是**闸门式**的：`PauseToken.WaitIfPausedAsync` 让 worker
        /// 在每次读完之后才阻塞，所以在途的请求要跑完。而核心层的进度上报
        /// `JobProgressAdapter` **永远报 `Downloading`**（见 DownloadScheduler），
        /// 于是 UI 刚设好的 `Paused` 会被下一帧进度覆盖掉 ——
        /// 表现就是用户看到的「图标先变成三角、随后又变回两个竖杠」。
        /// 所以：置位后，<c>OnJobUpdate</c> 会**忽略核心报来的 Downloading**，
        /// 并且**冻结速度**（不收核心上报的残余速度）。
        /// 暂停**即时**生效：不再有「暂停中…」这个渐降中间态，
        /// 一按就是「已暂停 / 0 B/s」（速度由 <c>MainWindow.PauseTask</c> 立刻置 0）。
        /// </remarks>
        private bool _pauseRequested;
        public bool PauseRequested
        {
            get => _pauseRequested;
            set
            {
                _pauseRequested = value;
                OnChanged(nameof(PauseRequested));
                OnChanged(nameof(StatusText));
                OnChanged(nameof(DetailText));
            }
        }

        /// <summary>用户已经点了「删除并移除」，但下载器还没真正停下来。</summary>
        private bool _deletePending;
        public bool DeletePending
        {
            get => _deletePending;
            set
            {
                if (_deletePending == value) return;
                _deletePending = value;
                OnChanged(nameof(DeletePending));
                OnChanged(nameof(StatusText));
                OnChanged(nameof(DetailText));
            }
        }

        /// <summary>「删除本地文件」只移除任务行，**不碰磁盘**。</summary>
        public bool KeepLocalFiles { get; set; }

        private long _done;
        public long Done
        {
            get => _done;
            set
            {
                // 值变才刷时间戳
                if (value != _done)
                {
                    _done = value;
                    LastProgressUtc = DateTime.UtcNow;
                }
                OnChanged(nameof(DoneText));
            }
        }

        /// <summary>最近一次**进度真的前进**的时刻（UTC）。</summary>
        public DateTime LastProgressUtc { get; private set; } = DateTime.UtcNow;

        /// <summary>最近一次进入「失败」的时刻（UTC）。</summary>
        public DateTime FailedAtUtc { get; set; } = DateTime.MinValue;


        private long _total;
        public long Total
        {
            get => _total;
            set
            {
                // 大小恒定，每帧刷 DoneText 浪费
                if (value == _total) return;
                _total = value;
                OnChanged(nameof(DoneText));
            }
        }

        public string StatusText
        {
            get
            {
                // 删除优先：显示「下载中/取消中」会以为没生效；行消失才算删掉。
                if (DeletePending) return "正在删除…";

                switch (State)
                {
                    case JobState.WaitingLink:
                        return string.IsNullOrEmpty(_phase) ? "等待取链" : _phase;
                    case JobState.Queued: return "排队中";
                    case JobState.Downloading:
                        // 收尾（合并分片）：核心层报阶段说明
                        return string.IsNullOrEmpty(_phase) ? "下载中" : _phase;
                    case JobState.Paused:
                        // 2026-12-28：有错误信息 = 可继续/可重试；普通暂停仍显示已暂停。
                        return string.IsNullOrEmpty(Error) ? "已暂停" : "可继续";
                    case JobState.Completed: return "完成";
                    case JobState.Failed: return "可继续";
                    case JobState.Cancelled: return "已取消";
                    // 去重跳过：非失败，同文件已在下
                    case JobState.Skipped: return "已跳过";
                    case JobState.Cancelling: return "取消中…";
                    default: return "";
                }
            }
        }

        /// <summary>状态 + 失败原因，用于任务列表显示，确保错误一眼可见。</summary>
        public string DetailText
        {
            get
            {
                if ((State == JobState.Failed || State == JobState.Paused) && !string.IsNullOrEmpty(Error))
                    return "可继续: " + Error;
                // 「已跳过」须带原因。
                if (State == JobState.Skipped && !string.IsNullOrEmpty(Error))
                    return "已跳过: " + Error;
                if (State == JobState.Completed && !string.IsNullOrEmpty(Error))
                    return StatusText + " · " + Error;
                return StatusText;
            }
        }

        /// <summary>百分比文本。</summary>
        public string PercentText
        {
            get
            {
                if (_percent >= 100.0)
                    return "100.0%";
                double truncated = Math.Floor(_percent * 10.0) / 10.0;
                if (truncated < 0) truncated = 0;
                return truncated.ToString("F1") + "%";
            }
        }

        /// <summary>速度文本。只有在"下载中"才展示速度，其余状态返回空串—— 否则任务完成/暂停后最后一帧的残留速度会一直挂在界面上，看起来像还在跑。</summary>
        public string SpeedText
        {
            get
            {
                // 暂停显示 0 B/s
                if (State == JobState.Paused)
                    return "0 B/s";
                if (State != JobState.Downloading)
                    return "";       // 完成/失败/取消：不留残余速度
                // 2026-11-22：停滞须界面自认，引擎无字节不抛帧
                if (string.IsNullOrEmpty(Phase)
                    && (DateTime.UtcNow - LastProgressUtc).TotalSeconds >= SpeedStallSeconds)
                    return "0 B/s";
                // 2026-11-07：显示 5s 平滑，调度用瞬时 Speed
                double shown = DisplaySpeed;
                if (shown < 1.0)
                    return "…";
                return Util.FormatSize((long)shown) + "/s";
            }
        }

        /// <summary>让 重新求值一次。</summary>
        /// <remarks>
        /// 绑定只在属性变更通知到达时才重读；任务卡住时引擎不再抛进度帧，
        /// 也就没有任何通知 —— 屏幕上的速度会一直停在最后一帧。
        /// MainWindow 用 1 秒节拍对「正在下载但久无进展」的行调这里，
        /// 停滞判据才有机会生效。正常下载时不需要它（帧本身就够密）。
        /// </remarks>
        public void RefreshSpeedText() => OnChanged(nameof(SpeedText));

        public string DoneText => _total > 0
            ? Util.FormatSize(_done) + " / " + Util.FormatSize(_total)
            : Util.FormatSize(_done);

        public event PropertyChangedEventHandler PropertyChanged;
        private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        /// <summary>播放器装了/卸了之后刷新「播放」按钮的可见性。</summary>
        internal void RaiseCanPlayChanged() => OnChanged(nameof(CanPlay));

        /// <summary>磁盘写满已经弹过提示，别每秒弹一次。</summary>
        public bool SpaceWarned { get; set; }
    }
}
