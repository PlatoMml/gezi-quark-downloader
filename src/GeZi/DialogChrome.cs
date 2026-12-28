// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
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
    /// <summary>手写弹窗（诊断面板 / 下载历史 / 直链 / 账号管理 / 启动待处理）的统一样式脚手架。</summary>
    internal static class DialogChrome
    {
        // 一次调用即可，且由系统裁剪内容、不留锯齿。Win10 上调用会失败，静默忽略。

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        /// <summary>DWMWA_WINDOW_CORNER_PREFERENCE</summary>
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;

        /// <summary>DWMWA_BORDER_COLOR —— Windows 11 窗口 1px 边框颜色；DWMWA_COLOR_DEFAULT 用系统默认色。</summary>
        private const int DWMWA_BORDER_COLOR = 34;
        private const int DWMWA_COLOR_DEFAULT = unchecked((int)0xFFFFFFFF);
        private const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);

        /// <summary>DWMWA_USE_IMMERSIVE_DARK_MODE —— 让 **Windows 自己画的原生标题栏** 变深色。</summary>
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19;
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

        /// <summary>按当前主题设置窗口的**原生标题栏**深浅。</summary>
        public static bool ApplyDarkTitleBar(Window w, bool dark)
        {
            try
            {
                if (w == null) return false;
                var h = new WindowInteropHelper(w).Handle;
                if (h == IntPtr.Zero) return false;

                int v = dark ? 1 : 0;
                int hr = DwmSetWindowAttribute(h, DWMWA_USE_IMMERSIVE_DARK_MODE, ref v, sizeof(int));
                if (hr != 0)
                    hr = DwmSetWindowAttribute(h, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref v, sizeof(int));

                // 有些系统改完要"重画"标题栏才生效 → 轻微改一下窗口大小再改回来
                // （这是社区通用做法；不做的话个别版本上要等窗口被激活才刷新）
                try
                {
                    NativeMethods.SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE |
                        NativeMethods.SWP_NOZORDER | NativeMethods.SWP_FRAMECHANGED);
                }
                catch
                {
                    // 只是让标题栏立即重绘；SetWindowPos 失败时等窗口激活后系统自己刷，返回值仍按 DwmSetWindowAttribute 判定
                }

                return hr == 0;
            }
            catch { return false; }
        }

        /// <summary>给窗口加系统级圆角。**必须在 Loaded（或之后）调用** —— 那时窗口句柄才存在； 写在构造函数里拿到的是 `IntPtr.Zero`，函数会静默返回（曾经因此排查了很久）。</summary>
        public static void ApplyRoundedCorners(Window w)
        {
            try
            {
                if (w == null) return;
                var h = new WindowInteropHelper(w).Handle;
                if (h == IntPtr.Zero) return;

                // DWMWCP_ROUND = 2（标准圆角 8px，Windows 11 顶级窗口/对话框的标准半径）
                // 原来用 DWMWCP_ROUNDSMALL = 3（约 4px），圆角太小看着不够圆。
                int pref = 2;
                DwmSetWindowAttribute(h, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));

                // 2026-12-26（用户：「窗口四个角边框缺失」）：
                // 上一轮把 DWMWA_BORDER_COLOR 设成 NONE 去掉了 DWM 的 1px 边框，
                // 而窗口内容 Border 是直角（被 DWM 圆角裁掉）→ 圆角处没有描边，看起来「缺一块」。
                // 恢复 DWM 默认边框（沿圆角描一圈），圆角完整。
                int def = DWMWA_COLOR_DEFAULT;
                DwmSetWindowAttribute(h, DWMWA_BORDER_COLOR, ref def, sizeof(int));
            }
            catch
            {
                // Win10 没有圆角属性，DWM 返回失败就保持方角，窗口功能与标题栏深浅都不受影响
            }

            // 标题栏深浅。取 IsDarkEffective 而不是 Current：Current 是用户偏好
            // （可能是「跟随系统」），IsDarkEffective 才是这一刻真实生效的那个。
            try { ApplyDarkTitleBar(w, ThemeManager.IsDarkEffective); } catch { }
        }

        /// <summary>按 key 取主题资源，取不到时用 fallback。</summary>
        internal static T Res<T>(string key, T fallback) where T : class
        {
            try
            {
                var v = System.Windows.Application.Current?.TryFindResource(key);
                return v as T ?? fallback;
            }
            catch { return fallback; }
        }

        // ---------------- 自绘标题栏 ----------------

        /// <summary>自绘标题栏高度（只有右侧窗口按钮，没有图标和标题文字）。</summary>
        private const double CaptionHeight = 40;

        /// <summary>已经装过自绘标题栏的窗口（防止重复包装）。</summary>
        private static readonly System.Collections.Generic.HashSet<Window> CaptionInstalled =
            new System.Collections.Generic.HashSet<Window>();


        /// <summary>把弹窗高度收到内容的自然高度（不留底部空白）。</summary>
        public static void FitToContent(Window w, FrameworkElement content, double width)
        {
            if (w == null || content == null) return;
            try
            {
                double innerWidth = Math.Max(0, width - content.Margin.Left - content.Margin.Right);
                content.Measure(new Size(innerWidth, double.PositiveInfinity));
                double h = content.DesiredSize.Height;
                if (h <= 0) return;
                // 2026-12-06：再加 10px 余量。DesiredSize 是**布局**高度，
                double total = Math.Ceiling(h + CaptionHeight) + 10;

                // 测量值太小（字体 / 资源尚未应用）就不采用 —— 宁可保留
                // StyleWindow 给的高度，也不要把弹窗压成一条缝。
                if (total < 140) return;
                w.Height = total;
            }
            catch
            {
                // 测量失败就用 StyleWindow 给的高度，内容被裁切还能看出来，不会静默变成一个空窗。
            }
        }

        /// <summary>给窗口套上主题：背景色、字体、尺寸习惯。</summary>
        public static void StyleWindow(Window w, double width, double height)
        {
            // ⚠️ 高度要多给 CaptionHeight：自绘标题栏在**客户区内部**
            w.Width = width;
            w.Height = height + CaptionHeight;
            w.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            w.ShowInTaskbar = false;
            w.WindowStyle = WindowStyle.None;
            w.FontFamily = Res<FontFamily>("AppFontFamily", new FontFamily("Microsoft YaHei UI, Segoe UI"));
            // 弹窗底色用 DialogBg（介于 AppBg 与 Surface 之间）：
            w.Background = Res<Brush>("DialogBgBrush", Brushes.White);
            w.SnapsToDevicePixels = true;
            w.UseLayoutRounding = true;

            // ⚠️ ResizeMode 必须在这里就读到（各弹窗都在构造函数初始化器里设好，早于本方法）。
            bool resizable = w.ResizeMode == ResizeMode.CanResize || w.ResizeMode == ResizeMode.CanResizeWithGrip;
            System.Windows.Shell.WindowChrome.SetWindowChrome(w, new System.Windows.Shell.WindowChrome
            {
                CaptionHeight = CaptionHeight,
                ResizeBorderThickness = resizable ? new Thickness(6) : new Thickness(0),
                CornerRadius = new CornerRadius(0),
                GlassFrameThickness = new Thickness(0),
                UseAeroCaptionButtons = false,
            });

            // ⚠️ 圆角要在 Loaded 之后（那时窗口句柄才存在）。
            w.Loaded += (s, e) =>
            {
                ApplyRoundedCorners(w);
                InstallCaption(w);
                AnimateWindowIn(w);
            };
        }

        /// <summary>
        /// 窗口打开动画：内容层淡入 + 轻微上移（150ms，WinUI FastOutSlowIn）。
        /// ⚠️ 2026-12-25（用户：「日志窗口打开黑屏」「有些窗口圆角缺一块」）：
        /// 绝不能动 Window.Opacity —— 非 AllowsTransparency 窗口改 Opacity 会让 WPF 启用分层窗口
        /// （WS_EX_LAYERED），DWM 圆角（DWMWCP_ROUND）随之失效、首帧还会黑一瞬。
        /// 现在只动窗口内容（w.Content）的 Opacity 与 TranslateTransform：
        /// 窗口背景立即显示、圆角保持完整，内容淡入上移。
        /// </summary>
        public static void AnimateWindowIn(Window w)
        {
            if (w == null) return;
            try
            {
                var content = w.Content as FrameworkElement;
                if (content == null) return;
                if (!UiMotion.Enabled)
                {
                    content.BeginAnimation(UIElement.OpacityProperty, null);
                    content.Opacity = 1;
                    return;
                }
                content.Opacity = 0;
                var fade = new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150))
                {
                    EasingFunction = UiMotion.EaseOut,
                };
                fade.Completed += (s, e) =>
                {
                    try
                    {
                        content.BeginAnimation(UIElement.OpacityProperty, null);
                        content.Opacity = 1;
                    }
                    catch
                    {
                        // 窗口已关闭：无需恢复
                    }
                };
                content.BeginAnimation(UIElement.OpacityProperty, fade);

                var tt = content.RenderTransform as TranslateTransform;
                if (tt == null)
                {
                    tt = new TranslateTransform();
                    content.RenderTransform = tt;
                }
                var slide = new System.Windows.Media.Animation.DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(180))
                {
                    EasingFunction = UiMotion.EaseOut,
                };
                tt.BeginAnimation(TranslateTransform.YProperty, slide);
            }
            catch
            {
                try
                {
                    var c = w.Content as FrameworkElement;
                    if (c != null) c.Opacity = 1;
                }
                catch { /* 动画失败时恢复不透明度，恢复失败不影响窗口显示 */ }
            }
        }

        /// <summary>把整个弹窗换成「一整张纸」：窗口底色 + Loaded 时套上的外壳边框同色。</summary>
        public static void SetWindowSurface(Window w, string brushKey = "SurfaceBrush", string borderKey = null)
        {
            if (w == null) return;
            w.SetResourceReference(Window.BackgroundProperty, brushKey);
            w.Loaded += (s, e) =>
            {
                try
                {
                    var shell = w.Content as Border;
                    if (shell != null)
                    {
                        shell.SetResourceReference(Border.BackgroundProperty, brushKey);
                        // 弹窗负载在同色内容区上时，1px 淡描边看不出边界 ——
                        // 传 borderKey 换成更强的描边，窗口才“浮”得起来。
                        if (!string.IsNullOrEmpty(borderKey))
                            shell.SetResourceReference(Border.BorderBrushProperty, borderKey);
                    }
                }
                catch
                {
                    // 外壳换色失败只影响观感，弹窗照常可用
                }
            };
        }


        /// <summary>把窗口内容包进「自绘标题栏 + 原内容」两行网格。</summary>
        private static void InstallCaption(Window w)
        {
            try
            {
                if (w == null || CaptionInstalled.Contains(w)) return;
                var content = w.Content as UIElement;
                if (content == null) return;
                CaptionInstalled.Add(w);
                w.Closed += (s, e) => CaptionInstalled.Remove(w);

                var host = new Grid();
                host.RowDefinitions.Add(new RowDefinition { Height = new GridLength(CaptionHeight) });
                host.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

                System.Windows.Shapes.Path maxPath;
                host.Children.Add(BuildCaption(w, out maxPath));   // 第 0 行

                w.Content = null;                                  // 先摘下来，否则会报「元素已有父级」
                Grid.SetRow(content, 1);
                host.Children.Add(content);

                var shell = new Border
                {
                    BorderThickness = new Thickness(1),
                    Child = host,
                    Tag = maxPath,
                };
                shell.SetResourceReference(Border.BorderBrushProperty, "BorderBrushSoft");
                shell.SetResourceReference(Border.BackgroundProperty, "DialogBgBrush");
                w.Content = shell;

                // 最大化后窗口会顶到屏幕边缘、把这条 1px 描边吃掉 → 留 7px
                // （与主窗 RootPadding() 的处理一致）。
                w.StateChanged += (s, e) =>
                {
                    try
                    {
                        shell.Margin = w.WindowState == WindowState.Maximized
                            ? new Thickness(7) : new Thickness(0);
                        var p = shell.Tag as System.Windows.Shapes.Path;
                        if (p != null)
                            p.Data = Res<Geometry>(w.WindowState == WindowState.Maximized
                                ? "IconRestore" : "IconMaximize", null);
                    }
                    catch
                    {
                        // 只是最大化后重排边距与图标；状态切换已生效，失败最多留 1px 描边被吃掉
                    }
                };
            }
            catch
            {
                // 标题栏装不上时窗口仍由 WindowChrome 提供拖动与缩放，Alt+F4 可关，不能让弹窗因此打不开
            }
        }


        /// <summary>标题栏本体：透明背景，右侧一排窗口按钮。</summary>
        private static UIElement BuildCaption(Window w, out System.Windows.Shapes.Path maxPath)
        {
            maxPath = null;

            var bar = new Grid { Height = CaptionHeight, Background = Brushes.Transparent };

            // ---- 左侧：窗口标题 ----
            var titleText = new TextBlock
            {
                Text = w.Title ?? "",
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(20, 0, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            titleText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(titleText, false);
            bar.Children.Add(titleText);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0),
            };
            // 标题栏本身是「拖动区」，按钮必须显式声明才点得动。
            System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(buttons, true);

            bool resizable = w.ResizeMode == ResizeMode.CanResize || w.ResizeMode == ResizeMode.CanResizeWithGrip;
            if (resizable)
            {
                var max = CaptionIconButton("IconMaximize", 11, "最大化或还原", "最大化 / 还原", "CaptionButton");
                maxPath = max.Tag as System.Windows.Shapes.Path;
                max.Click += (s, e) =>
                {
                    try
                    {
                        w.WindowState = w.WindowState == WindowState.Maximized
                            ? WindowState.Normal : WindowState.Maximized;
                    }
                    catch
                    {
                        // 最大化按钮：状态切换失败时保持原状态，用户可再点一次或拖边缘
                    }
                };
                buttons.Children.Add(max);
            }

            var close = CaptionIconButton("IconClose", 12, "关闭窗口", "关闭", "CaptionCloseButton");
            close.Click += (s, e) => { try { w.Close(); } catch { /* 关闭按钮：窗口已关闭时再 Close 无害 */ } };
            buttons.Children.Add(close);

            bar.Children.Add(buttons);
            return bar;
        }


        /// <summary>标题栏里那种「只有一个描边图标」的按钮。</summary>
        private static Button CaptionIconButton(string iconKey, double size,
            string automationName, string tooltip, string styleKey)
        {
            var path = new System.Windows.Shapes.Path
            {
                Data = Res<Geometry>(iconKey, null),
                Stretch = Stretch.Uniform,
                Width = size,
                Height = size,
                StrokeThickness = 1.4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
            };
            path.SetBinding(System.Windows.Shapes.Shape.StrokeProperty,
                new System.Windows.Data.Binding(nameof(Control.Foreground))
                {
                    RelativeSource = new System.Windows.Data.RelativeSource(
                        System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1)
                });

            var b = new Button
            {
                Content = path,
                Tag = path,
                ToolTip = tooltip,
                // 34×30 的热区偏小（比 Windows 标准标题栏按钮窄一圈），
                // 鼠标稍微偏一点就点不中，深色下尤其难瞄。放大到 38×32。
                Width = 38,
                Height = 32,
            };
            var s = Res<Style>(styleKey, null);
            if (s != null) b.Style = s;
            System.Windows.Automation.AutomationProperties.SetName(b, automationName);
            return b;
        }

        /// <summary>内容区大标题。 🚨 2026-10-26 起：`StyleWindow` 的窗口**标题已经画在自绘标题栏里**， 内容区再调本方法就会出现两遍标题。</summary>
        public static TextBlock PageTitle(string text)
        {
            var t = new TextBlock
            {
                Text = text,
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 2),
            };
            var b = Res<Brush>("TextPrimaryBrush", null);
            if (b != null) t.Foreground = b;
            return t;
        }

        /// <summary>弹窗根容器：四周统一 20 的内边距。</summary>
        public static Grid DialogRoot()
        {
            return new Grid { Margin = new Thickness(24) };
        }

        /// <summary>次级说明文字（12px，行高 19，二级灰）。</summary>
        public static TextBlock Hint(string text, double top = 0, double bottom = 0)
        {
            var t = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                LineHeight = 19,
                Margin = new Thickness(0, top, 0, bottom),
            };
            // 原来是三级灰（最淡那一档）。12px 的三级灰在浅底上偏"虚"，
            // 弹窗里的说明是用户唯一能读到操作含义的地方，提到二级灰。
            var b = Res<Brush>("TextSecondaryBrush", null);
            if (b != null) t.Foreground = b;
            return t;
        }

        /// <summary>说明提示条：把一段说明收进浅底圆角块。</summary>
        public static Border Tip(string text, double top = 0, double bottom = 0)
        {
            return new Border
            {
                Child = Hint(text),
                Background = Res<Brush>("SurfaceAltBrush", Brushes.WhiteSmoke),
                BorderBrush = Res<Brush>("BorderBrushSoft", Brushes.LightGray),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, top, 0, bottom),
            };
        }

        /// <summary>卡片内的小标题（13px 半粗，二级灰）。</summary>
        public static TextBlock SectionLabel(string text)
        {
            var t = new TextBlock
            {
                Text = text,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 8),
            };
            var b = Res<Brush>("TextSecondaryBrush", null);
            if (b != null) t.Foreground = b;
            return t;
        }

        /// <summary>主色实心按钮。</summary>
        /// <summary>主动作按钮。 「除主界面外的小窗口按钮全部改成背景透明」。</summary>
        public static Button PrimaryButton(string text, RoutedEventHandler onClick = null)
        {
            var b = new Button { Content = text };
            var s = Res<Style>("PrimaryButton", null);
            if (s != null) { b.Style = s; b.Padding = new Thickness(16, 8, 16, 8); }
            if (onClick != null) b.Click += onClick;
            return b;
        }


        /// <summary>白底描边按钮（次要操作）。</summary>
        public static Button SecondaryButton(string text, RoutedEventHandler onClick = null)
        {
            var b = new Button { Content = text };
            var s = Res<Style>("GhostButton", null);
            if (s != null) b.Style = s;
            // 2026-12-26：暗色模式下 GhostButton 的 Foreground 没跟随主题（文字看不清），显式绑主题画刷。
            b.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");
            if (onClick != null) b.Click += onClick;
            return b;
        }

        /// <summary>危险操作按钮（删除类）。</summary>
        public static Button DangerButton(string text, RoutedEventHandler onClick = null)
        {
            var b = new Button { Content = text };
            var s = Res<Style>("GhostButton", null);
            if (s != null) b.Style = s;
            var fg = Res<System.Windows.Media.Brush>("DangerBrush", null);
            if (fg != null) b.Foreground = fg;
            if (onClick != null) b.Click += onClick;
            return b;
        }

        /// <summary>圆角白卡片容器（带淡阴影）。</summary>
        public static Border Card(UIElement child)
        {
            var bd = new Border { Child = child };
            var s = Res<Style>("Card", null);
            if (s != null)
            {
                bd.Style = s;
            }
            else
            {
                // ⚠️ 兜底不能写死白色：深色主题下 `Card` 样式一旦取不到（资源字典加载失败、
                bd.Background = Res<Brush>("SurfaceBrush", Brushes.Transparent);
                bd.CornerRadius = new CornerRadius(12);
                bd.Padding = new Thickness(18);
            }
            return bd;
        }

        /// <summary>套主题的列表（用于直链 / 历史 / 账号列表）。</summary>
        public static ListBox StyledList()
        {
            var lb = new ListBox();
            var s = Res<Style>("PlainListBox", null);
            if (s != null) lb.Style = s;
            lb.BorderThickness = new Thickness(0);
            // 去掉 WPF 默认 ListBoxItem 的「系统蓝」：
            var item = Res<Style>("PlainListRow", null);
            if (item != null) lb.ItemContainerStyle = item;
            return lb;
        }




        /// <summary>底部按钮条：浅灰底圆角条 + 右对齐按钮（大厂弹窗的底部操作区）。</summary>
        public static Border ButtonRow(params UIElement[] buttons)
        {
            var sp = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            for (int i = 0; i < buttons.Length; i++)
            {
                var fe = (FrameworkElement)buttons[i];
                if (i > 0) fe.Margin = new Thickness(8, 0, 0, 0);
                if (double.IsNaN(fe.Width) && fe.MinWidth == 0) fe.MinWidth = 92;
                if (double.IsNaN(fe.Height)) fe.Height = 30;
                sp.Children.Add(fe);
            }
            // 2026-12-25（用户：「下方的两个按钮连在一起还以为只有一个功能」）：
            // 原来整行包在 SurfaceAlt 灰底圆角条里，两个透明底按钮看起来像连在一起。
            // 去掉灰底容器，按钮各自独立、中间留 8px 间距。
            // 2026-12-26（用户：「下方就俩按钮为什么他的背景会占上下这么宽的空间」）：按钮 34 → 30、上边距 16 → 10。
            var bar = new Border
            {
                Child = sp,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 10, 0, 0),
            };
            return bar;
        }

    }
}
