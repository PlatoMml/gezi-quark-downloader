// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Threading;

namespace GeZi.Controls
{
    /// <summary>横向滚轮选择器（Horizontal Wheel Picker）。</summary>
    public sealed class HorizontalWheelPicker : Grid
    {
        // ── 尺寸：改这几个数就能整体放大缩小 ──
        private const double ItemWidth = 76;
        private const double ItemGap = 8;
        private const double Step = ItemWidth + ItemGap;
        private const double ItemHeight = 44;
        private const double ViewHeight = 56;

        // ⚠️ 所有项字号固定。滚动时**绝不改 FontSize / FontWeight** ——
        private const double BaseFontSize = 15;
        private const double SnapDurationMs = 220;
        private const double DragThreshold = 4;
        private const int IdleSnapDelayMs = 120;

        private readonly ScrollViewer _scroll;
        private readonly StackPanel _panel;
        private readonly Border _headSpacer;
        private readonly Border _tailSpacer;
        private readonly List<Border> _itemBorders = new List<Border>();
        private readonly List<TextBlock> _itemTexts = new List<TextBlock>();

        // 2026-12-26（用户：「横向滚轮的白色滑块改成平滑动画，不要闪现」）：
        // 白底胶囊改成独立滑块，位置每帧平滑跟随选中项（不再在 d<0.5 切换时瞬间跳）。
        private readonly Border _thumb;
        private readonly TranslateTransform _thumbShift;
        private int _thumbIndex = -1;

        private readonly DispatcherTimer _idleTimer;
        private bool _snapTicking;

        private Brush _primaryBrush;
        private Brush _secondaryBrush;
        private Brush _indicatorBrush;
        private Brush _surfaceBrush;

        private int _selected = -1;
        private bool _dragging;
        private bool _programScroll;
        private double _dragStartX;
        private double _dragStartOffset;

        private int _lastTickedIndex = -1;
        private DateTime _lastTickAt = DateTime.MinValue;
        private static bool _soundErrorLogged;
        private MediaPlayer _keepAlive;
        private static string _silencePath;

        private double _snapFrom;
        private double _snapTo;
        private DateTime _snapStart;
        private Action _snapDone;

        /// <summary>吸附完成后触发（点击、键盘、滚轮、拖动松手、设置默认值都走它）。</summary>
        public event EventHandler SelectedIndexChanged;

        public HorizontalWheelPicker()
        {
            ClipToBounds = true;
            Height = ViewHeight;
            Focusable = true;
            FocusVisualStyle = null;
            AutomationProperties.SetName(this, "连接数选择器");

            _scroll = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                CanContentScroll = false,
                PanningMode = PanningMode.HorizontalOnly,
                Focusable = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };

            _panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _headSpacer = new Border();
            _tailSpacer = new Border();
            _scroll.Content = _panel;

            _thumbShift = new TranslateTransform(0, 0);
            _thumb = new Border
            {
                Width = ItemWidth * 1.45,
                Height = ItemHeight * 1.45,
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                RenderTransform = _thumbShift,
                Visibility = Visibility.Collapsed,
            };
            var thumbLayer = new Grid { IsHitTestVisible = false };
            thumbLayer.Children.Add(_thumb);
            Children.Add(thumbLayer);
            Children.Add(_scroll);

            Children.Add(BuildIndicatorLayer());

            _idleTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(IdleSnapDelayMs),
            };
            _idleTimer.Tick += (s, e) =>
            {
                _idleTimer.Stop();
                if (_dragging) return;
                SnapToNearest();
            };

            _scroll.ScrollChanged += OnScrollChanged;
            _scroll.PreviewMouseLeftButtonDown += OnMouseDown;
            _scroll.PreviewMouseMove += OnMouseMove;
            _scroll.PreviewMouseLeftButtonUp += OnMouseUp;
            _scroll.PreviewMouseWheel += OnWheel;
            _scroll.PreviewKeyDown += OnKeyDown;
            SizeChanged += (s, e) => { UpdateSpacers(); };
            Loaded += (s, e) =>
            {
                RefreshBrushes();
                UpdateSpacers();
                UpdateVisuals();
                Focus();
                StartAudioKeepAlive();
            };
            Unloaded += (s, e) => StopAudioKeepAlive();
        }

        /// <summary>是否播放选择音效（默认开）。</summary>
        public bool SoundEnabled { get; set; } = true;

        /// <summary>当前选中项（吸附完成后才更新）。</summary>
        public int SelectedIndex
        {
            get { return _selected; }
            set
            {
                if (_itemBorders.Count == 0) { _selected = value; return; }
                int v = Math.Max(0, Math.Min(_itemBorders.Count - 1, value));
                if (v == _selected) return;
                AnimateTo(v * Step, () => SetSelected(v, true));
            }
        }

        /// <summary>填充选项并定位到 （不做动画）。</summary>
        public void SetItems(IList<string> labels, int selectedIndex)
        {
            if (labels == null) labels = new string[0];

            _panel.Children.Clear();
            _itemBorders.Clear();
            _itemTexts.Clear();

            _panel.Children.Add(_headSpacer);

            for (int i = 0; i < labels.Count; i++)
            {
                var text = new TextBlock
                {
                    Text = labels[i] ?? "",
                    TextAlignment = TextAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = BaseFontSize,
                    SnapsToDevicePixels = true,
                };

                var border = new Border
                {
                    Width = ItemWidth,
                    Height = ItemHeight,
                    Margin = new Thickness(ItemGap / 2, 0, ItemGap / 2, 0),
                    Background = Brushes.Transparent,
                    CornerRadius = new CornerRadius(8),
                    VerticalAlignment = VerticalAlignment.Center,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = new ScaleTransform(1, 1),
                    Child = text,
                };

                _panel.Children.Add(border);
                _itemBorders.Add(border);
                _itemTexts.Add(text);
            }

            _panel.Children.Add(_tailSpacer);

            _selected = Math.Max(0, Math.Min(_itemBorders.Count - 1, selectedIndex));
            _lastTickedIndex = _selected;
            _thumbIndex = _selected;
            _thumbShift.X = 0;
            RefreshBrushes();
            UpdateSpacers();

            // 首次定位要等内容 measure 完才有 ViewportWidth / ScrollableWidth。
            Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdateSpacers();
                _programScroll = true;
                try { _scroll.ScrollToHorizontalOffset(_selected * Step); }
                finally { _programScroll = false; }
                UpdateVisuals();
                UpdateAutomationValue();
            }), DispatcherPriority.Loaded);
        }

        // ────────────────────────── 布局 ──────────────────────────

        private Grid BuildIndicatorLayer()
        {
            // 2027-01-01：选中项由白底胶囊 + 放大数字表示，不再画左右竖线（旧竖线像输入框光标）。
            return new Grid { IsHitTestVisible = false };
        }

        private void RefreshBrushes()
        {
            _primaryBrush = TryFindResource("TextPrimaryBrush") as Brush ?? Brushes.Black;
            _secondaryBrush = TryFindResource("TextSecondaryBrush") as Brush ?? Brushes.Gray;
            _indicatorBrush = TryFindResource("BorderBrush") as Brush
                ?? TryFindResource("TextTertiaryBrush") as Brush
                ?? Brushes.LightGray;
            // 2026-12-26：选中项白底胶囊（像 iOS 滚轮选中条）。
            _surfaceBrush = TryFindResource("SurfaceBrush") as Brush ?? Brushes.White;
            if (_thumb != null)
            {
                _thumb.Background = _surfaceBrush;
                _thumb.BorderBrush = TryFindResource("BorderBrushSoft") as Brush ?? _indicatorBrush;
            }

            // 指示线不是普通 child（在 slot 里），遍历一次给它上色即可。
            foreach (var overlay in Children)
            {
                var g = overlay as Grid;
                if (g == null || ReferenceEquals(g, _scroll)) continue;
                foreach (var child in g.Children)
                {
                    var slot = child as Grid;
                    if (slot == null) continue;
                    foreach (var lineObj in slot.Children)
                    {
                        var line = lineObj as Border;
                        if (line != null) line.Background = _indicatorBrush;
                    }
                }
            }
        }

        private void UpdateSpacers()
        {
            double vw = _scroll.ViewportWidth;
            if (vw <= 0) vw = ActualWidth;
            if (vw <= 0) return;

            double w = Math.Max(0, (vw - Step) / 2);
            if (Math.Abs(_headSpacer.Width - w) < 0.5) return;

            _headSpacer.Width = w;
            _tailSpacer.Width = w;

            // 宽度变了，保持当前选中项仍在中心。
            if (_selected >= 0)
            {
                _programScroll = true;
                try { _scroll.ScrollToHorizontalOffset(_selected * Step); }
                finally { _programScroll = false; }
                UpdateVisuals();
            }
        }

        // ────────────────────────── 视觉 ──────────────────────────

        private void UpdateVisuals()
        {
            if (_itemTexts.Count == 0) return;

            double vw = _scroll.ViewportWidth;
            if (vw <= 0) vw = ActualWidth;
            if (vw <= 0) return;

            double center = vw / 2;
            double spacer = _headSpacer.Width > 0 ? _headSpacer.Width : Math.Max(0, (vw - Step) / 2);
            double offset = _scroll.HorizontalOffset;

            for (int i = 0; i < _itemTexts.Count; i++)
            {
                double itemCenter = spacer + i * Step + Step / 2 - offset;
                double d = Math.Abs(itemCenter - center) / Step;

                double opacity = d >= 2.5 ? 0 : Math.Max(0, 1 - 0.40 * d);
                // 字号基准 15px × 1.45 = 中心约 21.8px，两侧逐降到 0.85（12.8px）。
                double scale = d >= 2 ? 0.85 : 1.45 - 0.30 * d;

                var border = _itemBorders[i];
                var text = _itemTexts[i];

                if (Math.Abs(border.Opacity - opacity) > 0.005)
                    border.Opacity = opacity;

                var st = border.RenderTransform as ScaleTransform;
                if (st != null && Math.Abs(st.ScaleX - scale) > 0.002)
                {
                    st.ScaleX = scale;
                    st.ScaleY = scale;
                }

                // 只改颜色（重绘不重排）；且只在真正变化时赋值。
                var brush = d < 0.5 ? _primaryBrush : _secondaryBrush;
                if (!ReferenceEquals(text.Foreground, brush))
                    text.Foreground = brush;
            }

            // 2026-12-26 第十八轮（用户：「滑块动画怎么不跟手，应该同时」）：
            // 白底胶囊直接跟着吸附目标项走（和数字同步移动，不再插值滞后）。
            if (_thumb != null)
            {
                if (_thumb.Visibility != Visibility.Visible) _thumb.Visibility = Visibility.Visible;
                int sel = _thumbIndex >= 0 ? _thumbIndex : (_selected >= 0 ? _selected : 0);
                _thumbShift.X = spacer + sel * Step + Step / 2 - offset - center;
            }
        }

        private void UpdateAutomationValue()
        {
            string v = _selected >= 0 && _selected < _itemTexts.Count
                ? _itemTexts[_selected].Text
                : "";
            AutomationProperties.SetHelpText(this, string.IsNullOrEmpty(v) ? "" : v + " 条");
        }

        // ────────────────────────── 滚动与吸附 ──────────────────────────

        private int NearestIndex()
        {
            if (_itemBorders.Count == 0) return 0;
            int idx = (int)Math.Round(_scroll.HorizontalOffset / Step);
            return Math.Max(0, Math.Min(_itemBorders.Count - 1, idx));
        }

        private void SnapToNearest()
        {
            if (_itemBorders.Count == 0) return;
            int idx = NearestIndex();
            AnimateTo(idx * Step, () => SetSelected(idx, true));
        }

        private void SetSelected(int index, bool raise)
        {
            bool changed = index != _selected;
            _selected = index;

            // 2026-12-26（用户：「每次切换档位的时候数字的粗细会变粗，这就造成了一种以为是卡顿的感觉」）：
            // 不再改字重（固定 Normal），选中项靠颜色 + 放大 + 白底胶囊区分。
            UpdateVisuals();
            UpdateAutomationValue();
            if (raise && changed)
                SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>2026-12-26（用户：「一直按着左键或右键切换的速度就会变快」）：
        /// 键盘按住连发时直接跳到目标档位（无 220ms 吸附动画），单次按键仍走吸附动画。</summary>
        public void StepBy(int delta, bool fast)
        {
            if (_itemBorders.Count == 0) return;
            int v = Math.Max(0, Math.Min(_itemBorders.Count - 1, _selected + delta));
            if (v == _selected) return;
            if (fast)
            {
                StopSnapTicking();
                _snapDone = null;
                _programScroll = true;
                try { _scroll.ScrollToHorizontalOffset(v * Step); }
                finally { _programScroll = false; }
                _thumbIndex = v;
                SetSelected(v, true);
                UpdateVisuals();
            }
            else
            {
                AnimateTo(v * Step, () => SetSelected(v, true));
            }
        }

        private void AnimateTo(double target, Action done)
        {
            if (double.IsNaN(target) || double.IsInfinity(target)) { done?.Invoke(); return; }

            // 打断上一次没跑完的吸附时，它的回调也一并丢掉 ——
            // 否则新动画跑完时会调到旧回调，把选中项设回上一次的位置。
            StopSnapTicking();
            _snapDone = null;
            _snapFrom = _scroll.HorizontalOffset;
            _snapTo = target;
            _thumbIndex = (int)Math.Round(target / Step);
            _snapStart = DateTime.UtcNow;
            _snapDone = done;

            if (Math.Abs(_snapTo - _snapFrom) < 0.5)
            {
                _programScroll = true;
                try { _scroll.ScrollToHorizontalOffset(_snapTo); }
                finally { _programScroll = false; }
                var d0 = _snapDone;
                _snapDone = null;
                d0?.Invoke();
                UpdateVisuals();
                return;
            }

            StartSnapTicking();
        }

        /// <summary>用 CompositionTarget.Rendering 而不是 16ms 的 DispatcherTimer 驱动吸附动画。</summary>
        private void StartSnapTicking()
        {
            if (_snapTicking) return;
            _snapTicking = true;
            CompositionTarget.Rendering += OnSnapFrame;
        }

        private void StopSnapTicking()
        {
            if (!_snapTicking) return;
            _snapTicking = false;
            CompositionTarget.Rendering -= OnSnapFrame;
        }

        private void OnSnapFrame(object sender, EventArgs e)
        {
            double t = (DateTime.UtcNow - _snapStart).TotalMilliseconds / SnapDurationMs;
            if (t >= 1) t = 1;

            double ease = 1 - Math.Pow(1 - t, 3);   // OutCubic
            double v = _snapFrom + (_snapTo - _snapFrom) * ease;

            _programScroll = true;
            try { _scroll.ScrollToHorizontalOffset(v); }
            finally { _programScroll = false; }

            UpdateVisuals();

            if (t >= 1)
            {
                StopSnapTicking();
                var done = _snapDone;
                _snapDone = null;
                done?.Invoke();
            }
        }

        private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            UpdateVisuals();

            // 跨过一项就响一声：拖动、惯性、滚轮、吸附都走这里，
            // 所以声音天然与「选中框滚过一个数字」同步。
            int nowIndex = NearestIndex();
            if (nowIndex != _lastTickedIndex)
            {
                _lastTickedIndex = nowIndex;
                PlayTick();
            }

            // 程序滚动 / 正在拖动时不排吸附；其余（触摸惯性、滚轮、代码滚动）停下后吸附。
            if (_programScroll || _dragging) return;
            _idleTimer.Stop();
            _idleTimer.Start();
        }

        // ────────────────────────── 输入 ──────────────────────────

        private void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            // 触摸不走自己的拖拽：WPF 把触摸提升成鼠标事件时，
            // 一旦这里 CaptureMouse，ScrollViewer 的 Panning（惯性滑动）就失效了。
            if (e.StylusDevice != null) return;
            Focus();
            StopSnapTicking();
            _idleTimer.Stop();
            _dragStartX = e.GetPosition(_scroll).X;
            _dragStartOffset = _scroll.HorizontalOffset;
            _dragging = false;
            _scroll.CaptureMouse();
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (!_scroll.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;

            double dx = e.GetPosition(_scroll).X - _dragStartX;
            if (!_dragging && Math.Abs(dx) > DragThreshold)
            {
                _dragging = true;
                StopSnapTicking();
            }
            if (!_dragging) return;

            _programScroll = true;
            try { _scroll.ScrollToHorizontalOffset(_dragStartOffset - dx); }
            finally { _programScroll = false; }

            e.Handled = true;
        }

        private void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (!_scroll.IsMouseCaptured) return;
            _scroll.ReleaseMouseCapture();

            if (_dragging)
            {
                _dragging = false;
                SnapToNearest();
                return;
            }

            // 没拖动 = 点击：点哪一项就滚到哪一项。
            int idx = HitTestIndex(e.GetPosition(_panel).X);
            if (idx >= 0) AnimateTo(idx * Step, () => SetSelected(idx, true));
        }

        private int HitTestIndex(double contentX)
        {
            if (_itemBorders.Count == 0) return -1;
            double spacer = _headSpacer.Width;
            int idx = (int)Math.Round((contentX - spacer - Step / 2) / Step);
            if (idx < 0 || idx >= _itemBorders.Count) return -1;
            return idx;
        }

        private void OnWheel(object sender, MouseWheelEventArgs e)
        {
            if (_itemBorders.Count == 0) return;
            e.Handled = true;

            int dir = e.Delta > 0 ? -1 : 1;
            int target = Math.Max(0, Math.Min(_itemBorders.Count - 1, NearestIndex() + dir));
            AnimateTo(target * Step, () => SetSelected(target, true));
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (HandleNavigationKey(e.Key)) e.Handled = true;
        }

        /// <summary>处理一个导航按键；返回 true 表示已被选择器吃掉。</summary>
        public bool HandleNavigationKey(Key key)
        {
            if (_itemBorders.Count == 0) return false;

            int idx = NearestIndex();
            int target;
            switch (key)
            {
                case Key.Left:
                case Key.Up: target = idx - 1; break;
                case Key.Right:
                case Key.Down: target = idx + 1; break;
                case Key.Home: target = 0; break;
                case Key.End: target = _itemBorders.Count - 1; break;
                case Key.PageUp: target = idx - 5; break;
                case Key.PageDown: target = idx + 5; break;
                default: return false;
            }

            target = Math.Max(0, Math.Min(_itemBorders.Count - 1, target));
            AnimateTo(target * Step, () => SetSelected(target, true));
            return true;
        }

        // ────────────────────────── 选择音效 ──────────────────────────


        private const uint SndNoDefault = 0x0002;
        private const uint SndMemory = 0x0004;

        /// <summary>直接用 winmm 的 PlaySound 播内存 WAV。</summary>
        [DllImport("winmm.dll", EntryPoint = "PlaySoundW", SetLastError = true)]
        private static extern bool PlaySound(IntPtr data, IntPtr hmod, uint flags);

        /// <summary>音频字节必须放在**固定的非托管内存**里。</summary>
        private static readonly IntPtr TickWavPtr = AllocTickWav();

        private static IntPtr AllocTickWav()
        {
            try
            {
                // ⚠️ 不能用另一个静态字段：C# 静态字段按**声明顺序**初始化，
                var bytes = BuildTickWav();
                if (bytes == null || bytes.Length == 0) return IntPtr.Zero;
                var ptr = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, ptr, bytes.Length);
                return ptr;   // 1KB，跟进程同生命，不释放
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        private void PlayTick()
        {
            if (!SoundEnabled) return;

            // 限流：快速甩动时一屏可能跨好几项，每个都响会变成「哒哒哒」的噪音，
            // 而且 WPF 重复播放会互相打断。
            var now = DateTime.UtcNow;
            if ((now - _lastTickAt).TotalMilliseconds < 45) return;
            _lastTickAt = now;

            if (TickWavPtr == IntPtr.Zero) return;

            // 2026-12-06：改成**后台线程同步播放**。
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    if (!PlaySound(TickWavPtr, IntPtr.Zero, SndMemory | SndNoDefault))
                    {
                        int err = Marshal.GetLastWin32Error();
                        LogSoundProblem("同步播放失败 win32=" + err);
                    }
                }
                catch (Exception ex)
                {
                    LogSoundProblem("播放异常 " + ex.GetType().Name + " " + ex.Message);
                }
            });
        }

        // ────────────────────────── 音频设备保活 ──────────────────────────

        /// <summary>选择器显示期间保持音频设备处于「活动」状态。</summary>
        private void StartAudioKeepAlive()
        {
            try
            {
                if (_keepAlive != null) return;

                if (string.IsNullOrEmpty(_silencePath))
                {
                    _silencePath = Path.Combine(Path.GetTempPath(), "gezi-picker-silence.wav");
                    if (!File.Exists(_silencePath) || new FileInfo(_silencePath).Length < 1024)
                        File.WriteAllBytes(_silencePath, BuildSilenceWav());
                }

                var mp = new MediaPlayer { Volume = 0.01 };
                mp.MediaEnded += (s2, e2) =>
                {
                    try { mp.Position = TimeSpan.Zero; mp.Play(); }
                    catch
                    {
                        // 循环失败就到此为止：保活只是提高短音效的可闻率，失败不影响选择器本身。
                    }
                };
                mp.MediaFailed += (s2, e2) =>
                {
                    // 打不开静音文件（临时目录被清、编码器缺失）时静默放弃，不打扰用户。
                };
                mp.Open(new Uri(_silencePath, UriKind.Absolute));
                mp.Play();
                _keepAlive = mp;
            }
            catch
            {
                // 保活失败不影响音效与选择器；最多回到「设备休眠时听不到」的原始表现。
            }
        }

        private void StopAudioKeepAlive()
        {
            try
            {
                if (_keepAlive == null) return;
                _keepAlive.Stop();
                _keepAlive.Close();
                _keepAlive = null;
            }
            catch
            {
                // 释放失败的播放器会被 GC 收掉，下一次 StartAudioKeepAlive 会新建一个。
            }
        }

        /// <summary>1 秒静音 WAV（幅度给 1 而不是 0 —— 有些音频栈会把纯静音优化掉，那样就保不了活）。</summary>
        private static byte[] BuildSilenceWav()
        {
            const int rate = 44100;
            int count = rate;
            var samples = new short[count];
            for (int i = 0; i < count; i++) samples[i] = 1;

            var stream = new MemoryStream();
            var w = new BinaryWriter(stream);
            int dataBytes = samples.Length * 2;

            w.Write(new[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' });
            w.Write(36 + dataBytes);
            w.Write(new[] { (byte)'W', (byte)'A', (byte)'V', (byte)'E' });
            w.Write(new[] { (byte)'f', (byte)'m', (byte)'t', (byte)' ' });
            w.Write(16);
            w.Write((short)1);
            w.Write((short)1);
            w.Write(rate);
            w.Write(rate * 2);
            w.Write((short)2);
            w.Write((short)16);
            w.Write(new[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' });
            w.Write(dataBytes);
            foreach (short sm in samples) w.Write(sm);
            w.Flush();
            return stream.ToArray();
        }

        private static void LogSoundProblem(string detail)
        {
            try
            {
                if (_soundErrorLogged) return;
                _soundErrorLogged = true;
                GeZi.FileLog.Write(GeZi.Core.Support.LogLevel.Detail, "[picker] " + detail);
            }
            catch
            {
                // 连日志都写不进就算了；声音是装饰，不能反过来影响选择器。
            }
        }

        /// <summary>诊断用：**同步**播放一次选择音，返回底层 PlaySound 的结果。</summary>
        public static bool SelfTestSound(out int error)
        {
            error = 0;
            try
            {
                if (TickWavPtr == IntPtr.Zero) return false;
                if (!PlaySound(TickWavPtr, IntPtr.Zero, SndMemory | SndNoDefault))
                {
                    error = Marshal.GetLastWin32Error();
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.HResult;
                return false;
            }
        }

        /// <summary>合成选择音（16 位 PCM WAV，不依赖任何外部音频文件）。</summary>
        private static byte[] BuildTickWav()
        {
            const int rate = 44100;
            const int ms = 8;
            int count = rate * ms / 1000;

            // 2026-12-06（用户反馈「太刺耳」）：上一版噪声只过了一级低通（系数 0.35），
            var random = new Random(0x6765);
            var samples = new short[count];
            double lp1 = 0;
            double lp2 = 0;

            for (int i = 0; i < count; i++)
            {
                double t = (double)i / rate;
                double env = Math.Exp(-t * 560.0);
                double attack = Math.Min(1.0, i / 3.0);
                double noise = random.NextDouble() * 2 - 1;
                lp1 += (noise - lp1) * 0.16;
                lp2 += (lp1 - lp2) * 0.16;

                // 两级低通把能量砍掉约 5.5 倍，增益要补回来（60000 是补偿后的等效系数），
                // 实测峰值约 10000（-10dBFS）、RMS 2300 —— 与上一版同样「听得见」，但高频只剩四分之一。
                double v = lp2 * env * attack * 60000.0;
                if (v > 32767) v = 32767;
                else if (v < -32767) v = -32767;
                samples[i] = (short)v;
            }

            var stream = new MemoryStream();
            var w = new BinaryWriter(stream);
            int dataBytes = samples.Length * 2;

            w.Write(new[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' });
            w.Write(36 + dataBytes);
            w.Write(new[] { (byte)'W', (byte)'A', (byte)'V', (byte)'E' });
            w.Write(new[] { (byte)'f', (byte)'m', (byte)'t', (byte)' ' });
            w.Write(16);
            w.Write((short)1);
            w.Write((short)1);
            w.Write(rate);
            w.Write(rate * 2);
            w.Write((short)2);
            w.Write((short)16);
            w.Write(new[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' });
            w.Write(dataBytes);
            foreach (short sm in samples) w.Write(sm);
            w.Flush();
            return stream.ToArray();
        }
    }
}
