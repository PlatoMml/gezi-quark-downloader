// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace GeZi
{
    /// <summary>承载 libvlc 画面的 WinForms 面板。</summary>
    public sealed class VideoSurface : WinForms.Panel
    {
        public VideoSurface()
        {
            SetStyle(WinForms.ControlStyles.StandardClick
                   | WinForms.ControlStyles.StandardDoubleClick, true);
            TabStop = false;
            BackColor = System.Drawing.Color.Black;
        }
    }

    /// <summary>GeZi 自己的播放窗口 —— 引擎是 libvlc（用户装的 VLC），界面是 GeZi 的。</summary>
    public partial class PlayerWindow : Window
    {
        private const int WM_GETMINMAXINFO = 0x0024;

        private readonly string _title;
        private readonly string _target;
        private readonly Action<string> _log;
        private readonly Action<int> _onVolume;
        private readonly TaskItem _item;

        private LibVlc _vlc;
        private DispatcherTimer _tick;
        private DispatcherTimer _singleClick;
        private DispatcherTimer _hold;
        private DispatcherTimer _rewind;
        private PlayerOverlay _overlay;
        private bool _draggingSeek;
        private bool _paused;
        private bool _muted;
        private int _volumeBeforeMute = 80;   // 静音前音量（取消静音恢复）
        private bool _suppressVolumeSync;     // 静音/取消静音时程序改滑块，不反向写 VLC
        private bool _fullScreen;
        private bool _fullScreenBar;      // 全屏下控制栏是否显示（B 站式单击切换）
        private Popup _fsControlPopup;    // 全屏控制栏的浮层宿主（独立 HWND，才能盖住画面）
        private Grid _controlBarParent;   // 控制栏原来的父 Grid（退出全屏放回去）
        private Brush _controlBarBackground; // 控制栏原背景（浮层期间换成半透明黑）
        private readonly Dictionary<Button, Style> _controlBarButtonStyles =
            new Dictionary<Button, Style>();  // 控制栏按钮原样式（浮层期间换成半透明 hover）
        private Popup _fsHintPopup;          // 全屏进入时顶部「按 Esc 退出」提示
        private DispatcherTimer _fsHintTimer;
        private bool _spinnerRunning;    // 转圈动画是否已在跑（重复 BeginAnimation 会让它每次回到 0 度）
        private bool _started;
        private bool _boosting;
        private bool _rewinding;
        private int _holdDir;
        private int _aspectIdx;
        private Rect _restoreBounds = Rect.Empty;
        private WindowState _stateBeforeFullScreen = WindowState.Normal;
        private double _rate = 1.0;
        private DateTime _openedAtUtc;
        private bool _firstPlayingLogged;

        // 卡住检测（2026-12-21）：高码率视频下载追不上播放时，画面冻住但界面毫无反馈。
        private long _lastTickPos = -1;
        private int _stallMs;
        private bool _autoPausedForBuffer;
        private DateTime _autoResumeAtUtc;
        private long _lastDoneBytes = -1;
        private DateTime _lastDoneUtc;
        private double _downloadBps;

        private static readonly double[] Rates = { 0.5, 0.75, 1.0, 1.25, 1.5, 2.0 };

        /// <summary>画面比例的循环顺序：0 = 跟随视频原始比例（libvlc 传 null）。</summary>
        private static readonly string[] AspectNames = { "适应", "16:9", "4:3", "填充" };
        private static readonly string[] AspectValues = { null, "16:9", "4:3", null };

        /// <param name="title">标题栏显示的名字（一般是文件名）。</param>
        /// <param name="target">本地文件路径或 http URL。</param>
        /// <param name="log">写日志。</param>
        /// <param name="volume">上次记住的音量（0~100）。</param>
        /// <param name="onVolume">窗口关闭时把当前音量交回去落盘。</param>
        /// <param name="item">正在下载的任务（本地文件已下完时可以为 null）。</param>
        public PlayerWindow(string title, string target, Action<string> log = null,
                            int volume = 80, Action<int> onVolume = null,
                            TaskItem item = null)
        {
            InitializeComponent();

            _title = string.IsNullOrEmpty(title) ? "播放器" : title;
            _target = target;
            _log = log;
            _onVolume = onVolume;
            _item = item;

            Title = _title;
            TitleText.Text = _title;

            // 记住的音量：滑块的 Value 变更会带出 OnVolumeChanged，
            // 那时 _vlc 还是 null，只是把数字刷一下，不会去碰播放器。
            VolumeBar.Value = volume < 0 ? 0 : (volume > 100 ? 100 : volume);

            Loaded += OnLoaded;
            Closed += OnClosed;
            StateChanged += OnStateChanged;
            PreviewKeyDown += OnPreviewKeyDown;
            PreviewKeyUp += OnPreviewKeyUp;
            Deactivated += OnDeactivated;

            // WinForms 面板会吃掉 WPF 的鼠标事件，点击/双击全屏都挂在面板自己的事件上。
            VideoPanel.MouseClick += OnVideoClick;
            VideoPanel.MouseDoubleClick += OnVideoDoubleClick;

            SetPlayingIcon(true);
            UpdateVolumeText();
            UpdateDownloadProgress();
            UpdateFullScreenIcon();

            VideoArea.SizeChanged += (s, e) => RepositionStatusPopup();
            LocationChanged += (s, e) => RepositionStatusPopup();
        }

        // ------------------------------------------------------------ 生命周期

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            var src = PresentationSource.FromVisual(this) as HwndSource;
            if (src != null)
                src.AddHook(WndProc);
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            TryApplyRoundedCorners();
            DialogChrome.AnimateWindowIn(this);
            EnsureOverlay();

            // WindowsFormsHost 的原生窗口要等布局跑完才存在，推迟一轮再交给 VLC。
            Dispatcher.BeginInvoke(new Action(StartPlayback), DispatcherPriority.Loaded);
        }

        private void EnsureOverlay()
        {
            if (_overlay != null)
                return;

            try
            {
                _overlay = new PlayerOverlay { Owner = this, Opacity = 0 };
                _overlay.Show();
                _overlay.Hide();
            }
            catch
            {
                _overlay = null;
            }
        }

        private void StartPlayback()
        {
            if (_started)
                return;
            _started = true;

            SetStatus("正在加载中…", true);

            IntPtr hwnd = VideoPanel.Handle;
            if (hwnd == IntPtr.Zero)
            {
                SetStatus("画面窗口尚未就绪，请重开一次", false);
                WriteLog("播放窗口：原生画面窗口没创建出来");
                return;
            }

            _vlc = LibVlc.Create();
            if (_vlc == null)
            {
                SetStatus("没有找到 libvlc.dll —— 请确认本机装了 VLC", false);
                WriteLog("播放窗口：libvlc 加载失败（找不到 libvlc.dll 或导出函数不全）");
                return;
            }

            WriteLog("播放窗口：已加载 " + LibVlc.FindLibVlc() + "，开始打开 " + _target);
            _openedAtUtc = DateTime.UtcNow;

            if (!_vlc.Open(_target, hwnd))
            {
                SetStatus("打不开这个文件（或直链已失效）", false);
                WriteLog("播放窗口：libvlc_media_player_play 返回失败");
                return;
            }

            // 把画面区的鼠标/键盘收回来，否则 libvlc 的子窗口会把点击全吃掉。
            _vlc.TakeOverInput();

            _vlc.Volume = (int)VolumeBar.Value;
            _vlc.Rate = (float)_rate;
            if (_muted)
                _vlc.Muted = true;

            if (_aspectIdx > 0)
                ApplyAspect();

            _tick = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(400)
            };
            _tick.Tick += OnTick;
            _tick.Start();
        }

        private void OnClosed(object sender, EventArgs e)
        {
            if (_tick != null)
            {
                _tick.Stop();
                _tick = null;
            }

            if (_singleClick != null)
            {
                _singleClick.Stop();
                _singleClick = null;
            }

            EndHoldSilently();

            if (_onVolume != null)
            {
                try { _onVolume((int)VolumeBar.Value); } catch { }
            }

            CloseStatusPopup();

            if (_overlay != null)
            {
                _overlay.Shutdown();
                _overlay = null;
            }

            if (_vlc != null)
            {
                try { _vlc.Dispose(); } catch { }
                _vlc = null;
            }
        }

        private void TryApplyRoundedCorners()
        {
            // 与主窗一致：交给 DWM 做圆角（Win11 生效，Win10 无效果但不报错）。
            SetCornerPreference(2 /* DWMWCP_ROUND */);
        }

        /// <summary>设置 DWM 圆角偏好（DWMWA_WINDOW_CORNER_PREFERENCE）。</summary>
        private void SetCornerPreference(int pref)
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero)
                    return;
                DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */,
                    ref pref, sizeof(int));
            }
            catch
            {
                // 老系统没有这个属性：保持直角即可。
            }
        }

        // Left/Top/Width/Height 是**逻辑单位**，换算回物理像素时 (.5 之类) 被系统舍入，
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo
        {
            public int cbSize;
            public NativeRect rcMonitor;
            public NativeRect rcWork;
            public uint dwFlags;
        }

        private const int GwlStyle = -16;
        private const long WsCaption = 0x00C00000L;
        private const long WsThickFrame = 0x00040000L;
        private const long WsMinimizeBox = 0x00020000L;
        private const long WsMaximizeBox = 0x00010000L;
        private const long WsSysMenu = 0x00080000L;
        private const long WsBorder = 0x00800000L;
        private const long WsDlgFrame = 0x00400000L;
        private const long WsPopup = 0x80000000L;
        private const uint MonitorDefaultToNearest = 0x00000002;
        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoZOrder = 0x0004;

        /// <summary>进全屏前的窗口样式（GWL_STYLE 原值），退出全屏时整份还原。</summary>
        private long _styleBeforeFullScreen;

        /// <summary>进全屏前的 （全屏期间强制 NoResize，去掉调整边框）。</summary>
        private ResizeMode _resizeBeforeFullScreen = ResizeMode.CanResize;

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

        private static readonly IntPtr HwndTopmost = new IntPtr(-1);
        private const uint SwpShowWindow = 0x0040;
        /// <summary>重算窗口框架（摘/装 WindowChrome 后必须带，否则非客户区仍按旧值裁剪）。</summary>
        private const uint SwpFrameChanged = 0x0020;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        // ------------------------------------------------------------ 窗口尺寸

        [StructLayout(LayoutKind.Sequential)]
        private struct WinPoint
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MinMaxInfo
        {
            public WinPoint ptReserved;
            public WinPoint ptMaxSize;
            public WinPoint ptMaxPosition;
            public WinPoint ptMinTrackSize;
            public WinPoint ptMaxTrackSize;
        }

        /// <summary>修正「最大化盖住任务栏」。</summary>
        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_GETMINMAXINFO)
            {
                try
                {
                    WinForms.Screen screen = WinForms.Screen.FromHandle(hwnd);
                    // 全屏时最大化到**整块屏幕**（含任务栏区）；平时钉在工作区，别盖任务栏。
                    System.Drawing.Rectangle target = _fullScreen ? screen.Bounds : screen.WorkingArea;
                    System.Drawing.Rectangle bounds = screen.Bounds;

                    var mmi = (MinMaxInfo)Marshal.PtrToStructure(lParam, typeof(MinMaxInfo));
                    mmi.ptMaxPosition.X = target.X - bounds.X;
                    mmi.ptMaxPosition.Y = target.Y - bounds.Y;
                    mmi.ptMaxSize.X = target.Width;
                    mmi.ptMaxSize.Y = target.Height;
                    Marshal.StructureToPtr(mmi, lParam, true);

                    handled = true;
                }
                catch
                {
                }
            }

            return IntPtr.Zero;
        }

        // ------------------------------------------------------------ 状态刷新

        private void OnTick(object sender, EventArgs e)
        {
            UpdateDownloadProgress();

            // 下载速度采样（缓冲提示用）：400ms 一跳，按 0.5 秒窗口算。
            long doneNow = _item == null ? 0 : _item.Done;
            DateTime nowUtc = DateTime.UtcNow;
            if (_lastDoneUtc != default(DateTime))
            {
                double dtSec = (nowUtc - _lastDoneUtc).TotalSeconds;
                if (dtSec >= 0.5)
                {
                    long delta = doneNow - _lastDoneBytes;
                    if (delta >= 0)
                        _downloadBps = delta / dtSec;
                    _lastDoneBytes = doneNow;
                    _lastDoneUtc = nowUtc;
                }
            }
            else
            {
                _lastDoneBytes = doneNow;
                _lastDoneUtc = nowUtc;
            }

            if (_vlc == null)
                return;

            long len = _vlc.LengthMs;
            long pos = _vlc.TimeMs;
            int state = _vlc.State;

            // 2026-12-20（起播观测）：第一次进入 Playing（state==3）或拿到时长 = 起播成功。
            if (!_firstPlayingLogged && (state == 3 || len > 0))
            {
                _firstPlayingLogged = true;
                WriteLog("起播完成：打开后 "
                    + (int)(DateTime.UtcNow - _openedAtUtc).TotalMilliseconds + " ms");
            }

            if (len > 0)
            {
                if (!_draggingSeek)
                {
                    SeekBar.Maximum = len;
                    SeekBar.Value = pos < 0 ? 0 : (pos > len ? len : pos);
                }
                TimeText.Text = Fmt(pos) + " / " + Fmt(len);

                if (state == 6)
                    SetPlayingIcon(false);          // 播完了：回到「播放」图标

                // 2026-12-21：卡住检测。高码率视频下载追不上播放时，libvlc 的 state 仍是
                if (state == 3 && !_draggingSeek)
                {
                    if (pos == _lastTickPos)
                        _stallMs += 400;
                    else
                    {
                        _stallMs = 0;
                        _lastTickPos = pos;
                    }
                }
                else
                {
                    _stallMs = 0;
                    _lastTickPos = pos;
                }

                if (_autoPausedForBuffer)
                {
                    if (DateTime.UtcNow >= _autoResumeAtUtc)
                    {
                        _autoPausedForBuffer = false;
                        _stallMs = 0;
                        _paused = false;
                        try { _vlc.Play(); } catch { }
                        SetPlayingIcon(true);
                        HideStatus();
                    }
                    else
                    {
                        SetStatus("缓冲中 " + Math.Max(1, (int)Math.Ceiling((_autoResumeAtUtc - DateTime.UtcNow).TotalSeconds)) + "s", true);
                    }
                    return;
                }

                if (_stallMs >= 5000)
                {
                    // 卡 5 秒：自动暂停等缓冲，避免「播一帧冻住」。
                    _autoPausedForBuffer = true;
                    _autoResumeAtUtc = DateTime.UtcNow.AddSeconds(8);
                    _paused = true;
                    try { _vlc.SetPaused(true); } catch { }
                    SetPlayingIcon(false);
                    SetStatus("缓冲中 8s", true);
                }
                else if (_stallMs >= 2000)
                {
                    SetStatus("缓冲中 " + (_stallMs / 1000) + "s · " + FmtBps(_downloadBps), true);
                }
                else if (StatusBar.Visibility == Visibility.Visible && (state == 3 || state == 4))
                {
                    HideStatus();
                }
            }
            else
            {
                TimeText.Text = "00:00 / 00:00";

                if (state == 7)
                    SetStatus("无法播放：文件解不开或直链失效", false);
                else if (state == 1)
                    SetStatus("正在加载中…", true);
                else if (state == 2)
                    SetStatus("缓冲中…", true);
                else
                {
                    double waited = (DateTime.UtcNow - _openedAtUtc).TotalSeconds;
                    SetStatus(waited > 25
                        ? "打开较慢，可试「VLC」打开"
                        : "正在加载中…", true);
                }
            }
        }

        private static string Fmt(long ms)
        {
            if (ms < 0)
                ms = 0;

            long total = ms / 1000;
            long h = total / 3600;
            long m = (total % 3600) / 60;
            long s = total % 60;

            return h > 0
                ? string.Format("{0}:{1:00}:{2:00}", h, m, s)
                : string.Format("{0:00}:{1:00}", m, s);
        }

        /// <summary>下载速度文案（缓冲提示用）。</summary>
        private static string FmtBps(double bps)
        {
            if (bps <= 0)
                return "0 B/s";
            if (bps >= 1024 * 1024)
                return (bps / (1024 * 1024)).ToString("0.0") + " MB/s";
            if (bps >= 1024)
                return (bps / 1024).ToString("0") + " KB/s";
            return (int)bps + " B/s";
        }

        // ------------------------------------------------------------ 状态浮层

        /// <summary>把转圈+文字浮在画面底部居中：Popup 独立 HWND 才能盖住 WinForms 画面，且不占布局高度。</summary>
        private void RepositionStatusPopup()
        {
            if (StatusPopup == null || StatusBar == null)
                return;
            if (StatusBar.Visibility != Visibility.Visible)
                return;
            try
            {
                StatusBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double w = StatusBar.DesiredSize.Width;
                double h = StatusBar.DesiredSize.Height;
                double vw = VideoArea.ActualWidth;
                double vh = VideoArea.ActualHeight;
                if (vw <= 0 || vh <= 0)
                    return;
                // 2026-12-26：PlacementMode.Relative 在 WindowChrome 窗口里不跟随窗口移动（Popup 停在旧屏幕坐标）；
                // 改成和全屏 Popup 一样的 Absolute + PointToScreen，窗口拖动/缩放时改 offset 会跟着走。
                Point anchor = VideoArea.PointToScreen(new Point(
                    Math.Max(0, (vw - w) / 2),
                    Math.Max(0, vh - h - 24)));
                DpiScale dpi = VisualTreeHelper.GetDpi(this);
                double sx = dpi.DpiScaleX <= 0 ? 1 : dpi.DpiScaleX;
                double sy = dpi.DpiScaleY <= 0 ? 1 : dpi.DpiScaleY;
                StatusPopup.PlacementTarget = null;
                StatusPopup.Placement = PlacementMode.Absolute;
                StatusPopup.HorizontalOffset = anchor.X / sx;
                StatusPopup.VerticalOffset = anchor.Y / sy;
            }
            catch
            {
                // 布局尚未完成时取不到尺寸：留给 SizeChanged 再定位。
            }
        }

        private void ShowStatusPopup()
        {
            StatusBar.Visibility = Visibility.Visible;
            if (StatusPopup == null)
                return;
            RepositionStatusPopup();
            StatusPopup.IsOpen = true;
        }

        private void CloseStatusPopup()
        {
            if (StatusBar != null)
                StatusBar.Visibility = Visibility.Collapsed;
            if (StatusPopup != null)
                StatusPopup.IsOpen = false;
        }

        private void SetStatus(string text, bool busy)
        {
            StatusText.Text = text ?? string.Empty;
            ShowStatusPopup();
            SpinnerIcon.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

            if (busy)
            {
                // **换掉**旧动画，角度从 0 重新开始。VLC 的 Opening/Buffering/Playing 事件很密，
                if (_spinnerRunning) return;
                _spinnerRunning = true;
                var anim = new DoubleAnimation(0, 360, new Duration(TimeSpan.FromSeconds(1.1)))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                };
                SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, anim);
            }
            else
            {
                _spinnerRunning = false;
                SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            }
        }

        private void HideStatus()
        {
            _spinnerRunning = false;
            SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            CloseStatusPopup();
        }

        private void WriteLog(string message)
        {
            if (_log == null || string.IsNullOrEmpty(message))
                return;
            try { _log(message); } catch { }
        }

        // ------------------------------------------------------------ 播放控制

        private void SetPlayingIcon(bool playing)
        {
            PlayPauseIcon.Data = (Geometry)FindResource(playing ? "IconPauseFilled" : "IconPlay");
        }

        private void UpdateFullScreenIcon()
        {
            if (FullScreenIcon == null)
                return;
            FullScreenIcon.Data = (Geometry)FindResource(_fullScreen ? "IconExitFullScreen" : "IconFullScreen");
            string tip = _fullScreen ? "退出全屏" : "全屏";
            if (FullScreenBtn != null)
            {
                FullScreenBtn.ToolTip = tip;
                System.Windows.Automation.AutomationProperties.SetName(FullScreenBtn, tip);
            }
        }

        private void TogglePlayPause()
        {
            if (_vlc == null)
                return;

            _paused = !_paused;
            _vlc.SetPaused(_paused);
            SetPlayingIcon(!_paused);

            // 用户手动操作优先：取消「自动暂停等缓冲」的倒计时，别跟用户抢控制权。
            _autoPausedForBuffer = false;
            _stallMs = 0;

            if (StatusBar.Visibility == Visibility.Visible && _vlc.LengthMs > 0)
                HideStatus();
        }

        private void OnPlayPauseClick(object sender, RoutedEventArgs e)
        {
            TogglePlayPause();
        }

        /// <summary>点画面 = 暂停/继续。</summary>
        private void OnVideoClick(object sender, WinForms.MouseEventArgs e)
        {
            if (e.Button != WinForms.MouseButtons.Left)
                return;

            if (_singleClick != null)
                _singleClick.Stop();

            _singleClick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
            _singleClick.Tick += (s, a) =>
            {
                if (_singleClick != null)
                    _singleClick.Stop();

                // 原来全屏点画面直接暂停 —— 用户想看一眼进度条就变成暂停了。
                if (_fullScreen)
                {
                    if (!_fullScreenBar)
                    {
                        _fullScreenBar = true;
                        ShowFullScreenBar(true);
                    }
                    else
                    {
                        // 2026-12-26（用户：「处于任务栏状态下再点击屏幕不应该是暂停视频吗」）：
                        // 控制栏显示时再点画面 → 收起控制栏 + 暂停/继续。
                        _fullScreenBar = false;
                        ShowFullScreenBar(false);
                        TogglePlayPause();
                        FlashOverlay(!_paused);
                    }
                    return;
                }

                TogglePlayPause();
                FlashOverlay(!_paused);
            };
            _singleClick.Start();
        }

        private void OnVideoDoubleClick(object sender, WinForms.MouseEventArgs e)
        {
            if (e.Button != WinForms.MouseButtons.Left)
                return;

            if (_singleClick != null)
                _singleClick.Stop();

            ToggleFullScreen();
        }

        /// <summary>画面顶部的那段文字在屏幕上的中心点（屏幕 DIP）。</summary>
        private bool TryGetOverlayTextAnchor(out double centerX, out double centerY)
        {
            centerX = 0;
            centerY = 0;

            if (_overlay == null || VideoArea == null)
                return false;

            try
            {
                Point anchor = VideoArea.PointToScreen(
                    new Point(VideoArea.ActualWidth / 2, 34));

                DpiScale dpi = VisualTreeHelper.GetDpi(this);
                double sx = dpi.DpiScaleX <= 0 ? 1 : dpi.DpiScaleX;
                double sy = dpi.DpiScaleY <= 0 ? 1 : dpi.DpiScaleY;

                centerX = anchor.X / sx;
                centerY = anchor.Y / sy;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>画面顶部淡一次文字（长按快退的「««」）。</summary>
        private void FlashOverlayText(string label)
        {
            double x, y;
            if (!TryGetOverlayTextAnchor(out x, out y))
                return;

            try { _overlay.FlashText(label, x, y); } catch { }
        }

        /// <summary>画面顶部**常驻**显示「2x」（按住右键倍速期间一直挂着，松开才消失）。</summary>
        private void HoldOverlayText(string label)
        {
            double x, y;
            if (!TryGetOverlayTextAnchor(out x, out y))
                return;

            try { _overlay.HoldText(label, x, y); } catch { }
        }

        private void HideOverlayText()
        {
            if (_overlay == null)
                return;

            try { _overlay.HideText(); } catch { }
        }

        /// <summary>画面正中淡一个播放/暂停图标。</summary>
        private void FlashOverlay(bool playing)
        {
            if (_overlay == null)
                return;

            try
            {
                Point center = VideoArea.PointToScreen(
                    new Point(VideoArea.ActualWidth / 2, VideoArea.ActualHeight / 2));

                DpiScale dpi = VisualTreeHelper.GetDpi(this);
                double sx = dpi.DpiScaleX <= 0 ? 1 : dpi.DpiScaleX;
                double sy = dpi.DpiScaleY <= 0 ? 1 : dpi.DpiScaleY;

                _overlay.Flash(playing, center.X / sx, center.Y / sy);
            }
            catch
            {
                // 图标只是反馈，不能因为它把播放搞挂。
            }
        }

        private void Skip(long deltaMs)
        {
            if (_vlc == null)
                return;

            long len = _vlc.LengthMs;
            long t = _vlc.TimeMs + deltaMs;
            if (len > 0 && t > len - 1000)
                t = len - 1000;
            if (t < 0)
                t = 0;

            _vlc.SeekTo(t);
            SeekBar.Value = t;
        }

        /// <summary>进度条：**点哪儿跳哪儿**。</summary>
        private void OnSeekDragStart(object sender, MouseButtonEventArgs e)
        {
            _draggingSeek = true;
            SeekToPointer(e.GetPosition(SeekBar));
        }

        private void OnSeekDragMove(object sender, MouseEventArgs e)
        {
            if (!_draggingSeek)
                return;
            SeekToPointer(e.GetPosition(SeekBar));
        }

        private void SeekToPointer(Point p)
        {
            if (_vlc == null)
                return;

            long len = _vlc.LengthMs;
            double width = SeekBar.ActualWidth;
            if (len <= 0 || width <= 0)
                return;

            double ratio = p.X / width;
            if (ratio < 0) ratio = 0;
            if (ratio > 1) ratio = 1;

            long t = (long)(len * ratio);
            SeekBar.Value = t;
            _vlc.SeekTo(t);
        }

        private void OnSeekDragEnd(object sender, MouseButtonEventArgs e)
        {
            _draggingSeek = false;
            if (_vlc != null)
                _vlc.SeekTo((long)SeekBar.Value);
        }

        private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressVolumeSync) return;
            if (_vlc != null)
                _vlc.Volume = (int)e.NewValue;
            // 2026-12-26：拖动音量滑块时自动取消静音（大厂做法：YouTube / B站）。
            if (_muted && e.NewValue > 0 && _vlc != null)
            {
                _muted = false;
                _vlc.Muted = false;
                WaveIcon.Visibility = Visibility.Visible;
                MuteSlashIcon.Visibility = Visibility.Collapsed;
            }
            UpdateVolumeText();
        }

        private void UpdateVolumeText()
        {
            if (VolumeText != null)
                VolumeText.Text = (int)VolumeBar.Value + "%";
        }

        private void OnMuteClick(object sender, RoutedEventArgs e)
        {
            _muted = !_muted;

            if (_vlc != null)
                _vlc.Muted = _muted;

            WaveIcon.Visibility = _muted ? Visibility.Collapsed : Visibility.Visible;
            MuteSlashIcon.Visibility = _muted ? Visibility.Visible : Visibility.Collapsed;

            // 2026-12-26（用户：「我明明静音了但是声音大小显示条却没有归零」）：
            // 静音时滑块归零，取消静音恢复原音量。
            _suppressVolumeSync = true;
            try
            {
                if (_muted)
                {
                    int cur = (int)VolumeBar.Value;
                    if (cur > 0) _volumeBeforeMute = cur;
                    VolumeBar.Value = 0;
                }
                else
                {
                    VolumeBar.Value = _volumeBeforeMute > 0 ? _volumeBeforeMute : 80;
                }
            }
            finally
            {
                _suppressVolumeSync = false;
            }
            UpdateVolumeText();
        }

        private void OnAspectClick(object sender, RoutedEventArgs e)
        {
            _aspectIdx = (_aspectIdx + 1) % AspectNames.Length;
            AspectBtn.Content = AspectNames[_aspectIdx];
            ApplyAspect();
        }

        private void ApplyAspect()
        {
            if (_vlc == null)
                return;

            string ratio = AspectValues[_aspectIdx];

            // 「填充」不是 1:1（那是正方形像素，画面反而被压扁）。
            // 真正的填充 = 把画面拉伸成画面区的宽高比。
            if (_aspectIdx == AspectNames.Length - 1)
            {
                int w = (int)Math.Round(VideoArea.ActualWidth);
                int h = (int)Math.Round(VideoArea.ActualHeight);
                ratio = (w > 0 && h > 0) ? w + ":" + h : "16:9";
            }

            _vlc.SetAspect(ratio);
        }

        private void OnRateClick(object sender, RoutedEventArgs e)
        {
            int idx = 0;
            for (int i = 0; i < Rates.Length; i++)
            {
                if (Math.Abs(Rates[i] - _rate) < 0.01)
                {
                    idx = (i + 1) % Rates.Length;
                    break;
                }
            }

            _rate = Rates[idx];
            RateBtn.Content = _rate.ToString("0.0#") + "x";

            if (_vlc != null)
                _vlc.Rate = (float)_rate;
        }

        // ------------------------------------------------------------ 全屏

        private void OnFullScreenClick(object sender, RoutedEventArgs e)
        {
            ToggleFullScreen();
        }

        private void ToggleFullScreen()
        {
            if (!_fullScreen)
            {
                // 🚨 已经是最大化时必须用 RestoreBounds：Left/Top/ActualWidth 这时是
                _restoreBounds = WindowState == WindowState.Normal
                    ? new Rect(Left, Top, ActualWidth, ActualHeight)
                    : RestoreBounds;
                _stateBeforeFullScreen = WindowState;

                _fullScreen = true;
                _fullScreenBar = false;
                UpdateFullScreenIcon();

                CaptionRow.Height = new GridLength(0);
                CaptionBar.Visibility = Visibility.Collapsed;
                ControlBar.Visibility = Visibility.Collapsed;
                CloseStatusPopup();
                RootBorder.BorderThickness = new Thickness(0);
                Chrome.CaptionHeight = 0;
                Chrome.ResizeBorderThickness = new Thickness(0);
                // 2026-12-20（全屏四边留缝）：WindowChrome 会按系统边框裁剪客户区，
                try { System.Windows.Shell.WindowChrome.SetWindowChrome(this, null); }
                catch
                {
                    // 摘 chrome 失败就保持原样：最坏是四边各 1 px 缝，不影响全屏本身。
                }

                // 全屏期间关掉 DWM 圆角：加载时设的 ROUND 会让 Win11 把四个角裁掉、露出桌面。
                SetCornerPreference(1 /* DWMWCP_DONOTROUND */);

                // 真全屏走**系统最大化**：无边框窗口最大化时客户区天然贴合屏幕边缘
                _resizeBeforeFullScreen = ResizeMode;
                ResizeMode = ResizeMode.NoResize;
                Topmost = true;
                WindowState = WindowState.Maximized;

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    // 个别显卡驱动/DPI 切换下系统给的最大化矩形仍会差 1 px：校验一次，差就补。
                    VerifyFullScreenBounds();
                    ShowFullScreenHint();
                }), DispatcherPriority.Loaded);
            }
            else
            {
                _fullScreen = false;
                _fullScreenBar = false;
                Topmost = false;
                UpdateFullScreenIcon();

                if (_fsHintPopup != null)
                    _fsHintPopup.IsOpen = false;

                // 还原进全屏前的窗口样式（去掉 WS_POPUP，恢复标题栏/调整边框）。
                try
                {
                    IntPtr hwnd = new WindowInteropHelper(this).Handle;
                    if (hwnd != IntPtr.Zero && _styleBeforeFullScreen != 0)
                    {
                        SetWindowLongPtr(hwnd, GwlStyle, new IntPtr(_styleBeforeFullScreen));
                        _styleBeforeFullScreen = 0;
                        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpFrameChanged);
                    }
                }
                catch
                {
                    // 还原样式失败只影响边框交互，播放不受影响；下次打开播放器会重新构建窗口。
                }

                Chrome.CaptionHeight = 44;
                Chrome.ResizeBorderThickness = new Thickness(6);
                // 把全屏时摘掉的 chrome 装回去；失败时窗口仍可用（只是没有拖拽/调整边框）。
                try { System.Windows.Shell.WindowChrome.SetWindowChrome(this, Chrome); }
                catch
                {
                    // 恢复失败只影响窗口边框交互，不影响播放；下次打开播放器会重新构建。
                }
                // 退出全屏恢复 DWM 圆角（与加载时 TryApplyRoundedCorners 一致）。
                SetCornerPreference(2 /* DWMWCP_ROUND */);
                CaptionRow.Height = new GridLength(44);
                CaptionBar.Visibility = Visibility.Visible;
                DetachControlBarFromPopup();
                ControlBar.Visibility = Visibility.Visible;
                RootBorder.BorderThickness = new Thickness(1);

                WindowState = WindowState.Normal;
                ResizeMode = _resizeBeforeFullScreen;

                if (!_restoreBounds.IsEmpty)
                {
                    Left = _restoreBounds.Left;
                    Top = _restoreBounds.Top;
                    Width = _restoreBounds.Width;
                    Height = _restoreBounds.Height;
                }

                if (_stateBeforeFullScreen == WindowState.Maximized)
                    WindowState = WindowState.Maximized;

                CloseStatusPopup();

                // 「填充」是按画面区的宽高比算的，窗口尺寸变了要重算一次。
                ApplyAspect();
            }
        }

        /// <summary>最大化后校验窗口是否真的盖住整块屏幕；差一点就退回普通状态、按显示器物理矩形钉死。</summary>
        private void VerifyFullScreenBounds()
        {
            if (!_fullScreen)
                return;

            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero)
                    return;

                IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
                var mi = new MonitorInfo();
                mi.cbSize = Marshal.SizeOf(typeof(MonitorInfo));
                if (!GetMonitorInfo(monitor, ref mi))
                    return;

                NativeRect actual;
                if (!GetWindowRect(hwnd, out actual))
                    return;

                int wantWidth = mi.rcMonitor.Right - mi.rcMonitor.Left;
                int wantHeight = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                if (actual.Left == mi.rcMonitor.Left && actual.Top == mi.rcMonitor.Top
                    && actual.Right - actual.Left == wantWidth
                    && actual.Bottom - actual.Top == wantHeight)
                    return;

                WindowState = WindowState.Normal;
                PinToMonitor();
            }
            catch
            {
                // 校验失败不影响全屏；最坏是四边各 1 px。
            }
        }

        /// <summary>把窗口钉到它所在显示器的整块屏幕（含任务栏区）。</summary>
        private void PinToMonitor()
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero)
                    return;

                IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
                var mi = new MonitorInfo();
                mi.cbSize = Marshal.SizeOf(typeof(MonitorInfo));
                if (!GetMonitorInfo(monitor, ref mi))
                    return;

                if (_styleBeforeFullScreen == 0)
                    _styleBeforeFullScreen = GetWindowLongPtr(hwnd, GwlStyle).ToInt64();

                long style = _styleBeforeFullScreen
                             & ~(WsCaption | WsThickFrame | WsMinimizeBox | WsMaximizeBox
                                 | WsSysMenu | WsBorder | WsDlgFrame);
                style |= WsPopup;
                SetWindowLongPtr(hwnd, GwlStyle, new IntPtr(style));

                int width = mi.rcMonitor.Right - mi.rcMonitor.Left;
                int height = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                SetWindowPos(hwnd, HwndTopmost, mi.rcMonitor.Left, mi.rcMonitor.Top,
                    width, height, SwpShowWindow | SwpFrameChanged);
            }
            catch
            {
                // 系统调用失败时退回 WPF 自己的 Left/Width 摆放：最坏是四边留 1 px。
            }
        }

        /// <summary>控制栏在浮层里时把按钮换成半透明 hover 样式；退出浮层再换回来。</summary>
        private void SwapControlBarButtonStyles(bool overlay)
        {
            if (!overlay)
            {
                foreach (var kv in _controlBarButtonStyles)
                {
                    if (kv.Key != null)
                        kv.Key.Style = kv.Value;
                }
                _controlBarButtonStyles.Clear();
                ApplyControlBarColors(false);
                return;
            }

            Style style = FindResource("PlayerOverlayButton") as Style;
            if (style == null)
                return;

            foreach (Button button in FindButtons(ControlBar))
            {
                if (!_controlBarButtonStyles.ContainsKey(button))
                    _controlBarButtonStyles[button] = button.Style;
                button.Style = style;
            }
            ApplyControlBarColors(true);
        }

        /// <summary>2026-12-26：全屏浮层（深色半透明底）用白字 + 白色进度条；非全屏回到主题色。</summary>
        private void ApplyControlBarColors(bool overlay)
        {
            try
            {
                Brush primary = overlay ? Brushes.White : (Brush)FindResource("TextPrimaryBrush");
                Brush secondary = overlay
                    ? new SolidColorBrush(Color.FromArgb(0xCC, 255, 255, 255))
                    : (Brush)FindResource("TextSecondaryBrush");
                Style sliderStyle = (Style)FindResource(overlay ? "PlayerSliderOverlay" : "PlayerSlider");
                if (SeekBar != null) SeekBar.Style = sliderStyle;
                if (VolumeBar != null) VolumeBar.Style = sliderStyle;
                if (TimeText != null) TimeText.Foreground = secondary;
                if (VolumeText != null) VolumeText.Foreground = secondary;
                if (PlayPauseIcon != null) PlayPauseIcon.Fill = primary;
                if (SpeakerIcon != null) SpeakerIcon.Fill = primary;
                if (WaveIcon != null) WaveIcon.Stroke = primary;
                if (MuteSlashIcon != null) MuteSlashIcon.Stroke = primary;
                if (DownloadFill != null)
                    DownloadFill.Background = overlay ? Brushes.White : (Brush)FindResource("TextPrimaryBrush");
            }
            catch
            {
                // 颜色切换失败不影响播放
            }
        }

        /// <summary>按逻辑树找按钮：Popup 里的控件在打开前还没有可视子树，只能用逻辑树。</summary>
        private static IEnumerable<Button> FindButtons(DependencyObject root)
        {
            if (root == null)
                yield break;

            foreach (object child in LogicalTreeHelper.GetChildren(root))
            {
                Button button = child as Button;
                if (button != null)
                    yield return button;

                DependencyObject dep = child as DependencyObject;
                if (dep == null)
                    continue;

                foreach (Button nested in FindButtons(dep))
                    yield return nested;
            }
        }

        /// <summary>全屏进入时在顶部闪一条「按 Esc 退出全屏」（B 站式），3 秒后自动收起。</summary>
        private void ShowFullScreenHint()
        {
            try
            {
                if (_fsHintPopup == null)
                {
                    var border = new Border
                    {
                        Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x00, 0x00, 0x00)),
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(16, 9, 16, 9),
                        Child = new TextBlock
                        {
                            Text = "按 Esc 退出全屏",
                            Foreground = Brushes.White,
                            FontSize = 12,
                        },
                    };
                    _fsHintPopup = new Popup
                    {
                        Child = border,
                        Placement = PlacementMode.Absolute,
                        StaysOpen = true,
                        AllowsTransparency = true,
                        PopupAnimation = PopupAnimation.Fade,
                    };
                }

                var host = _fsHintPopup.Child as FrameworkElement;
                if (host == null)
                    return;

                host.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Size size = host.DesiredSize;

                double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
                Point top = VideoArea.PointToScreen(new Point(VideoArea.ActualWidth / 2, 0));
                _fsHintPopup.HorizontalOffset = top.X / scale - size.Width / 2;
                _fsHintPopup.VerticalOffset = top.Y / scale + 24;
                _fsHintPopup.IsOpen = true;

                if (_fsHintTimer == null)
                {
                    _fsHintTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                    _fsHintTimer.Tick += (s, a) =>
                    {
                        _fsHintTimer.Stop();
                        if (_fsHintPopup != null)
                            _fsHintPopup.IsOpen = false;
                    };
                }
                _fsHintTimer.Stop();
                _fsHintTimer.Start();
            }
            catch
            {
                // 提示只是锦上添花：定位失败就不显示，不影响全屏本身。
            }
        }

        /// <summary>全屏时把控制栏挪进 Popup：画面宿主是 WindowsFormsHost（原生子窗口）， WPF 元素压不到它上面，只有 Popup（独立 HWND）能浮在画面上； 挪出去之后视频区不再被控制栏压扁，控制栏也不再用…</summary>
        private void AttachControlBarToPopup()
        {
            if (_fsControlPopup != null)
                return;

            _controlBarParent = ControlBar.Parent as Grid;
            _controlBarBackground = ControlBar.Background;
            if (_controlBarParent != null)
                _controlBarParent.Children.Remove(ControlBar);

            ControlBar.Background = new SolidColorBrush(Color.FromArgb(0xB3, 0x00, 0x00, 0x00));
            ControlBar.BorderThickness = new Thickness(0);
            SwapControlBarButtonStyles(true);

            _fsControlPopup = new Popup
            {
                Child = ControlBar,
                Placement = PlacementMode.Absolute,
                StaysOpen = true,
                AllowsTransparency = true,
                PopupAnimation = PopupAnimation.None,
                IsOpen = false,
            };
        }

        private void DetachControlBarFromPopup()
        {
            if (_fsControlPopup == null)
                return;

            _fsControlPopup.IsOpen = false;
            _fsControlPopup.Child = null;
            _fsControlPopup = null;

            if (_controlBarParent != null && !_controlBarParent.Children.Contains(ControlBar))
            {
                _controlBarParent.Children.Add(ControlBar);
                Grid.SetRow(ControlBar, 3);
            }

            ControlBar.Background = _controlBarBackground;
            ControlBar.BorderThickness = new Thickness(0, 1, 0, 0);
            SwapControlBarButtonStyles(false);
            _controlBarParent = null;
            _controlBarBackground = null;
        }

        /// <summary>全屏下显示/隐藏浮在画面底部的控制栏；非全屏时退化成普通显隐。</summary>
        private void ShowFullScreenBar(bool show)
        {
            if (!_fullScreen)
            {
                ControlBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                return;
            }

            if (!show)
            {
                if (_fsControlPopup != null)
                    _fsControlPopup.IsOpen = false;
                ControlBar.Visibility = Visibility.Collapsed;
                return;
            }

            AttachControlBarToPopup();
            ControlBar.Visibility = Visibility.Visible;

            double width = VideoArea.ActualWidth;
            _fsControlPopup.Width = width;
            ControlBar.Measure(new Size(width, double.PositiveInfinity));
            double height = ControlBar.DesiredSize.Height;

            try
            {
                // PointToScreen 给的是物理像素，Popup 的偏移是 DIP，所以要按 DPI 缩放。
                Point bottom = VideoArea.PointToScreen(new Point(0, VideoArea.ActualHeight));
                double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
                _fsControlPopup.HorizontalOffset = bottom.X / scale;
                _fsControlPopup.VerticalOffset = bottom.Y / scale - height;
            }
            catch
            {
                // 取屏幕坐标失败时 Popup 会落在 (0,0)：位置不好看，但控制栏仍然可点。
            }

            _fsControlPopup.IsOpen = true;
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && _fullScreen)
            {
                ToggleFullScreen();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Space)
            {
                TogglePlayPause();
                FlashOverlay(!_paused);
                e.Handled = true;
                return;
            }

            // 左右键：**点一下**跳 10 秒，**按住不放**临时 2 倍速（哔哩哔哩那样）。
            // 系统会在按住时不停重复 KeyDown，靠 e.IsRepeat 只认第一次。
            if (e.Key == Key.Left || e.Key == Key.Right)
            {
                if (!e.IsRepeat)
                    BeginHold(e.Key == Key.Right ? 1 : -1);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.F)
            {
                ToggleFullScreen();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.M)
            {
                OnMuteClick(sender, null);
                e.Handled = true;
            }
        }

        // ------------------------------------------------------------ 长按倍速

        private void OnPreviewKeyUp(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Left && e.Key != Key.Right)
                return;

            if (_hold == null && !_boosting)
                return;

            CompleteHold();
            e.Handled = true;
        }

        private void OnDeactivated(object sender, EventArgs e)
        {
            // 失焦时收不到 KeyUp，必须自己收尾，否则会一直卡在 2 倍速。
            EndHoldSilently();
        }

        private void BeginHold(int dir)
        {
            EndHoldSilently();

            _holdDir = dir;
            _boosting = false;

            _hold = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
            _hold.Tick += (s, a) =>
            {
                if (_hold != null)
                {
                    _hold.Stop();
                    _hold = null;
                }

                // 不能用倍速（VLC 没有倒放，倍速只会让画面继续往前走）。
                if (_holdDir > 0)
                    StartBoost();
                else
                    StartRewind();
            };
            _hold.Start();
        }

        private void CompleteHold()
        {
            bool boosting = _boosting;
            bool rewinding = _rewinding;

            if (_hold != null)
            {
                _hold.Stop();
                _hold = null;
            }

            if (boosting)
            {
                _boosting = false;
                if (_vlc != null)
                    _vlc.Rate = (float)_rate;
                HideOverlayText();
                return;
            }

            // 长按快退：后退量是按住期间一段段跳出来的，松手不再补跳。
            if (rewinding)
            {
                StopRewind();
                return;
            }

            Skip(_holdDir * 10000L);
        }

        private void EndHoldSilently()
        {
            if (_hold != null)
            {
                _hold.Stop();
                _hold = null;
            }

            if (_boosting)
            {
                _boosting = false;
                if (_vlc != null)
                    _vlc.Rate = (float)_rate;
                HideOverlayText();
            }

            StopRewind();
        }

        private void StartBoost()
        {
            if (_vlc == null)
                return;

            _boosting = true;
            _vlc.Rate = (float)(_rate * 2.0);

            // 常驻：按住期间一直挂着，松手（CompleteHold / EndHoldSilently）才收掉。
            HoldOverlayText("2x");
        }

        /// <summary>左键按住不放时的「快退」：每 220ms 往回跳 3 秒（约 13 倍速退）， 松手就停。</summary>
        private void StartRewind()
        {
            if (_vlc == null)
                return;

            StopRewind();
            _rewinding = true;
            FlashOverlayText("\u00ab\u00ab");

            _rewind = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
            _rewind.Tick += (s, a) => Skip(-3000L);
            _rewind.Start();
        }

        private void StopRewind()
        {
            if (_rewind != null)
            {
                _rewind.Stop();
                _rewind = null;
            }

            _rewinding = false;
        }

        /// <summary>左下角那条「这个视频下了多少」。</summary>
        private void UpdateDownloadProgress()
        {
            if (DownloadPanel == null || DownloadFill == null || DownloadText == null)
                return;

            long total = _item == null ? 0 : _item.Total;
            long done = _item == null ? 0 : _item.Done;

            // 没有任务、或总大小还没探到：整块不显示，别在控制条上留一个空壳。
            if (total <= 0)
            {
                DownloadPanel.Visibility = Visibility.Collapsed;
                return;
            }

            if (done < 0) done = 0;
            if (done > total) done = total;

            const double Track = 120.0;

            DownloadPanel.Visibility = Visibility.Visible;
            DownloadFill.Width = Math.Round(Track * done / total, 1);

            DownloadText.Text = done >= total
                ? "已缓存完 · " + Util.FormatSize(total)
                : (int)(done * 100 / total) + "% · "
                  + Util.FormatSize(done) + " / " + Util.FormatSize(total);
        }

        // ------------------------------------------------------------ 兜底

        /// <summary>画面出不来时，用外部 VLC 播放同一个源（代理 URL 或文件路径）。</summary>
        private void OnOpenExternalClick(object sender, RoutedEventArgs e)
        {
            bool ok = _target.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? ShellLaunch.OpenUrlInPlayer(_target)
                : ShellLaunch.OpenFile(_target);

            SetStatus(ok ? "已用外部 VLC 打开同一份数据" : "外部播放器启动失败", false);
        }

        // ------------------------------------------------------------ 标题栏

        private void OnMinimizeClick(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
            if (_overlay != null)
                _overlay.Hide();
        }

        private void OnMaximizeClick(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }

        private void OnCloseClick(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void OnStateChanged(object sender, EventArgs e)
        {
            if (_fullScreen)
                return;

            // 最大化时去掉外框：WindowChrome 的 resize 边框在最大化状态下会把
            // 内容顶出屏幕（真正的尺寸修正在 WndProc 的 WM_GETMINMAXINFO 里）。
            RootBorder.BorderThickness = WindowState == WindowState.Maximized
                ? new Thickness(0)
                : new Thickness(1);

            if (MaxBtnIcon != null)
            {
                MaxBtnIcon.Data = (Geometry)FindResource(
                    WindowState == WindowState.Maximized ? "IconRestore" : "IconMaximize");
            }

            if (WindowState == WindowState.Minimized && _overlay != null)
                _overlay.Hide();

            RepositionStatusPopup();
        }
    }
}
