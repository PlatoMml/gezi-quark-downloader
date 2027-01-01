// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// ---- 本文件是 MainWindow 的 partial 之一（代码规范化拆分，2026-10-24） ----

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;   // ToggleButton（续传列表的真复选框）
using System.Windows.Data;                  // Binding（同上）
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;   // RenderTargetBitmap（主题切换的双快照）
using System.Windows.Threading;
using GeZi.Core.Api;
using GeZi.DownloadEngine;
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.DownloadEngine.Storage;
using GeZi.Services;
using System.Text.RegularExpressions;
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;
using SelectionMode = System.Windows.Controls.SelectionMode;
using MessageBox = System.Windows.MessageBox;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Run = System.Windows.Documents.Run;
using TextTrimming = System.Windows.TextTrimming;
using DiagClock = System.Diagnostics.Stopwatch;
using GeZi.Providers;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Xunlei;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;
using ShapePath = System.Windows.Shapes.Path;   // 避免与 System.IO.Path 撞名

namespace GeZi
{
    public partial class MainWindow : Window
    {

        // ---------------- 窗口圆角 ----------------

        /// <summary>给窗口加系统级圆角（实现在 ， 小窗共用同一份）。</summary>
        private void ApplyWindowRoundedCorners()
        {
            DialogChrome.ApplyRoundedCorners(this);
        }

        private void LoadSettingsToUi()
        {
            if (_settingsPage == null)
            {
                if (_settings != null) NetworkOptions.UseSystemProxy = _settings.UseSystemProxy;
                ShellLaunch.Log = Log;
                return;
            }
            // 置位期间控件赋值会触发 SelectionChanged/Click，必须挡住，
            // 否则会用"界面上的默认值"反向覆盖用户已保存的配置。
            _applyingSettings = true;
            try
            {
                // 🚨 2026-11-07：全局并发下拉已从设置页删除（只留「四网盘分别设置」按钮）。
                _settingsPage.HddThreadsBox.SelectedIndex = HddPresetToIndex(_settings.HddMaxConcurrency);
                SyncMemoryBufferRadios();
                // 下拉必须显示**真正生效**的值：机械盘上无论配置写的是几，实际只跑 1 个，
                RefreshConcurrentBoxForDisk();
                _settingsPage.OutDirBox.Text = _settings.OutDir;
                // 启动回填不算「改目录」：先记下来，之后发现变化才弹磁盘检测
                _lastDiskHintDir = _settings.OutDir;
                _settingsPage.AutoCleanCheck.IsChecked = _settings.AutoClean;
                // 严格校验（默认关 = 快速校验）
                _settingsPage.StrictVerifyCheck.IsChecked = _settings.StrictVerify;
                // 2026-11-01（用户拍板方案 B）：设置页「分片/缓存根目录」输入框已整块删除，
                SyncMaxTotalSpeedBox();
                _settingsPage.CloseActionBox.SelectedIndex = (int)_settings.OnCloseButton;
                // 剪贴板自动解析（默认开）。注意这里**只回填控件**：真正的注册在窗口句柄
                // 建好之后由 AttachWindowHooks→ApplyClipboardListener 做。
                _settingsPage.ClipboardAutoParseCheck.IsChecked = _settings.ClipboardAutoParse;
                // 跟随系统代理（默认关 = 直连）
                _settingsPage.UseSystemProxyCheck.IsChecked = _settings.UseSystemProxy;
                // 链接池换链加速（默认关）：AltLinks >= 2 视为开启。
                // 两段单选必须显式各设一次，否则两段都不选中、滑块会停在错误位置。
                if (_settings.AltLinks >= 2)
                    _settingsPage.LinkPoolOnRadio.IsChecked = true;
                else
                    _settingsPage.LinkPoolOffRadio.IsChecked = true;
                // 外观主题：把配置里的选择回填到三个单选（_applyingSettings 已挡掉 Checked）
                SyncThemeRadios();
                // 速度档位（标准/输出/超载）：同样在 _applyingSettings 里回填，不回写配置。
                SyncSpeedTierRadios();
                // 2026-12-20：八段网盘选择器按配置回填显示值（_applyingSettings 已挡掉 Checked）。
                SyncPanThreadRadios();

                // 多网盘凭证回填。明文直接显示在输入框里 —— 它们只在本机、只给本机用户看，
                // 且落盘是加密的；这里再遮成圆点反而会让用户没法核对是否粘对。
                try
                {
                    SyncCredentialBoxesFromSettings();
                }
                catch
                {
                    // 回填的是设置页控件，旧布局里可能不存在；抛了之后各框保持 XAML 默认空值，_settings 本身不受影响，后面的 Refresh* 照常执行。
                }

                // 内嵌登录的可用性（运行时缺失时置灰按钮，不阻塞任何东西）
                RefreshUcRuntimeStatus();
                // 四张网盘卡的状态（已登录 / 凭证已保存 / 未登录）
                RefreshPanCards();
                // 🚨 2026-11-08 修「未登录冷启动时『当前状态』卡下面四行不显示」：
                RefreshPanStateList();
            }
            finally
            {
                _applyingSettings = false;
            }
            // 把「跟随系统代理」告知核心层（静态开关，影响之后新建的所有连接）。
            // ⚠️ 必须在**建 QuarkClient / 起下载之前**写进去，否则首批连接仍按旧值建。
            NetworkOptions.UseSystemProxy = _settings.UseSystemProxy;
            // 把诊断日志接进界面日志框：外部启动是否成功、ShellExecute 返回码多少，
            // 都要能看到 —— 否则每次失败都只能猜。
            ShellLaunch.Log = Log;
            // 探测本机播放器，供设置页展示 + 「打开」按钮选用
            RefreshPlayerStatus();
        }

        // 🚨 语义是「**天花板**」不是「预设值」：
        // 🚨 颜色绝不能直接拿主题画刷：主题画刷是共享实例，可能已被 Freeze，
        // 2026-12-25（用户：「用颜色变化区分档位但是感觉这样太突兀了」）：
        // 原来滑块整块饱和金/红，太抢眼。改成柔和 tint 底 + 深色文字（大厂分段控件做法）：
        // 输出 = 浅金底 + 深金字，超载 = 浅红底 + 深红字，标准 = 白/深灰滑块 + 主文字色。
        private static readonly Color SpeedBoostColor = Color.FromRgb(0xF5, 0xE6, 0xB8);      // 浅金
        private static readonly Color SpeedOverloadColor = Color.FromRgb(0xF7, 0xD6, 0xD6);   // 浅红
        private static readonly Color SpeedBoostTextColor = Color.FromRgb(0x8A, 0x6A, 0x0F);   // 深金
        private static readonly Color SpeedOverloadTextColor = Color.FromRgb(0xA3, 0x2A, 0x2A); // 深红

        /// <summary>2026-12-26（用户：「超载的右边增加一个图标，像尺子但不像齿轮，点开之后可手动选择自己是什么盘，默认选择的是软件自动检测出来的盘，更改时要提示用户有风险」）。</summary>
        internal void OnDiskMediaClick(object sender, RoutedEventArgs e)
        {
            if (BlockSettingsWhenBusy(sender)) return;
            try
            {
                string outDir = _settings != null ? _settings.OutDir : "";
                var auto = GeZi.DownloadEngine.Storage.DiskMedia.DetectAutoForPath(outDir);
                string autoText = auto == GeZi.DownloadEngine.Storage.DiskMediaKind.Ssd ? "固态硬盘（SSD）"
                    : auto == GeZi.DownloadEngine.Storage.DiskMediaKind.Hdd ? "机械硬盘（HDD）"
                    : "未知";

                var dlg = new Window
                {
                    Owner = this,
                    Title = "磁盘类型",
                    ResizeMode = ResizeMode.NoResize,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                };
                DialogChrome.StyleWindow(dlg, 420, 268);
                var surface = TryFindResource("SurfaceBrush") as Brush;
                if (surface != null) dlg.Background = surface;

                var root = DialogChrome.DialogRoot();
                root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                var header = new StackPanel { Orientation = Orientation.Horizontal };
                var iconHost = new Border
                {
                    Width = 40,
                    Height = 40,
                    CornerRadius = new CornerRadius(10),
                };
                iconHost.SetResourceReference(Border.BackgroundProperty, "SurfaceSunkenBrush");
                var iconPath = new ShapePath
                {
                    Data = TryFindResource("IconHardDrive") as Geometry,
                    Width = 20,
                    Height = 20,
                    Stretch = Stretch.Uniform,
                    StrokeThickness = 1.7,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                iconPath.SetResourceReference(ShapePath.StrokeProperty, "TextSecondaryBrush");
                iconHost.Child = iconPath;
                header.Children.Add(iconHost);

                var headText = new StackPanel
                {
                    Margin = new Thickness(12, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var headTitle = new TextBlock
                {
                    Text = "磁盘类型",
                    FontSize = 15,
                    FontWeight = FontWeights.SemiBold,
                };
                headTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                var headSub = new TextBlock
                {
                    Text = "自动检测：" + autoText,
                    FontSize = 12,
                    Margin = new Thickness(0, 3, 0, 0),
                };
                headSub.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                headText.Children.Add(headTitle);
                headText.Children.Add(headSub);
                header.Children.Add(headText);
                Grid.SetRow(header, 0);
                root.Children.Add(header);

                var form = new StackPanel { Margin = new Thickness(0, 18, 0, 0) };
                int cur = _settings != null ? _settings.DiskMediaOverride : 0;
                if (cur < 0 || cur > 2) cur = 0;
                string[] labels = { "自动检测（推荐）", "固态硬盘（SSD）", "机械硬盘（HDD）" };
                string[] cardTitles = { "自动检测", "固态硬盘", "机械硬盘" };
                string[] cardSubs = { "按实际磁盘自动判断", "SSD · 高并发", "HDD · 限制并发" };
                string[] cardIcons = { "IconScan", "IconHardDrive", "IconHardDrive" };
                var cardStyle = TryFindResource("DiskTypeCard") as Style;
                var radios = new List<RadioButton>();
                for (int i = 0; i < labels.Length; i++)
                {
                    var rb = new RadioButton
                    {
                        GroupName = "DiskMediaOverride",
                        IsChecked = cur == i,
                    };
                    if (cardStyle != null) rb.Style = cardStyle;

                    var content = new Grid();
                    content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                    var iconBox = new Border
                    {
                        Width = 32,
                        Height = 32,
                        CornerRadius = new CornerRadius(8),
                    };
                    iconBox.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
                    var cardIcon = new ShapePath
                    {
                        Data = TryFindResource(cardIcons[i]) as Geometry,
                        Width = 16,
                        Height = 16,
                        Stretch = Stretch.Uniform,
                        StrokeThickness = 1.7,
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round,
                        StrokeLineJoin = PenLineJoin.Round,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    cardIcon.SetResourceReference(ShapePath.StrokeProperty, "TextSecondaryBrush");
                    iconBox.Child = cardIcon;
                    Grid.SetColumn(iconBox, 0);
                    content.Children.Add(iconBox);

                    var texts = new StackPanel
                    {
                        Margin = new Thickness(10, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    var cardTitle = new TextBlock
                    {
                        Text = cardTitles[i],
                        FontSize = 13,
                        FontWeight = FontWeights.SemiBold,
                    };
                    cardTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                    var cardSub = new TextBlock
                    {
                        Text = cardSubs[i],
                        FontSize = 11.5,
                        Margin = new Thickness(0, 2, 0, 0),
                    };
                    cardSub.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
                    texts.Children.Add(cardTitle);
                    texts.Children.Add(cardSub);
                    Grid.SetColumn(texts, 1);
                    content.Children.Add(texts);

                    rb.Content = content;
                    radios.Add(rb);
                    form.Children.Add(rb);
                }

                Grid.SetRow(form, 1);
                root.Children.Add(form);

                var footer = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
                var divider = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 10) };
                divider.SetResourceReference(Border.BackgroundProperty, "BorderBrushSoft");
                footer.Children.Add(divider);

                var cancelBtn = DialogChrome.SecondaryButton("取消");
                cancelBtn.Click += (s2, e2) => dlg.Close();
                var okBtn = new Button { Content = "确定", MinWidth = 88 };
                var primaryStyle = TryFindResource("PrimaryButton") as Style;
                if (primaryStyle != null) okBtn.Style = primaryStyle;
                okBtn.Click += (s2, e2) =>
                {
                    int chosen = 0;
                    for (int i = 0; i < radios.Count; i++)
                        if (radios[i].IsChecked == true) { chosen = i; break; }
                    if (chosen != cur)
                    {
                        // 2026-12-26 第十九轮（用户：「下方这段小字完全没必要」）：去掉弹窗内小字，改为确定时弹风险确认。
                        if (chosen != 0)
                        {
                            var r = AppDialog.Show(dlg,
                                "手动指定磁盘类型可能与实际不符，\n可能导致并发过高或过低。\n\n确定改为「" + labels[chosen] + "」吗？",
                                "确认磁盘类型",
                                MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                            if (r != MessageBoxResult.OK) return;
                        }
                        _settings.DiskMediaOverride = chosen;
                        GeZi.DownloadEngine.Storage.DiskMedia.Forced = chosen == 1
                            ? GeZi.DownloadEngine.Storage.DiskMediaKind.Ssd
                            : chosen == 2 ? GeZi.DownloadEngine.Storage.DiskMediaKind.Hdd
                            : (GeZi.DownloadEngine.Storage.DiskMediaKind?)null;
                        SettingsStore.Save(_settings);
                        // 2026-12-26 第十九轮（用户：「改成机械硬盘后状态没有立刻刷新，播放器还是能用」）：
                        // 盘型变了要立刻重建策略/调度器并刷新播放器遮罩，不能等重启。
                        RebuildPolicy();
                        RecreateScheduler();
                        RefreshConcurrentBoxForDisk();
                        RefreshPlayerHddMask();
                        Log("磁盘类型：" + labels[chosen]);
                        ShowIslandNotice(chosen == 0
                            ? "磁盘类型：自动检测"
                            : "磁盘类型：" + labels[chosen]);
                    }
                    dlg.Close();
                };
                var btns = DialogChrome.ButtonRow(cancelBtn, okBtn);
                footer.Children.Add(btns);
                Grid.SetRow(footer, 2);
                root.Children.Add(footer);

                dlg.Content = root;
                DialogChrome.FitToContent(dlg, root, 420);
                dlg.ShowDialog();
            }
            catch
            {
                // 弹窗失败不影响设置页
            }
        }

        /// <summary>档位单选被切换。写盘 → 夹掉四家超额值 → 重建调度器 → 动画换色。</summary>
        internal void OnSpeedTierChanged(object sender, RoutedEventArgs e)
        {
            if (_applyingSettings) return;
            if (BlockSettingsWhenBusy(sender)) return;

            int tier;
            if (ReferenceEquals(sender, _settingsPage.SpeedBoostRadio)) tier = SpeedTier.Boost;
            else if (ReferenceEquals(sender, _settingsPage.SpeedOverloadRadio)) tier = SpeedTier.Overload;
            else if (ReferenceEquals(sender, _settingsPage.SpeedStandardRadio)) tier = SpeedTier.Standard;
            else tier = SpeedTier.Normalize(_settings.SpeedTier);   // 不认识的来源 → 保持原档

            int prevTier = SpeedTier.Normalize(_settings.SpeedTier);
            bool changed = prevTier != tier;
            // 2026-12-26 第十八轮（用户：「当我选择的超载档位的时候应用弹窗提示风险」）
            if (changed && tier == SpeedTier.Overload)
            {
                var r = AppDialog.Show(this,
                    "超载档位会把单文件并发上限提到 2048 连接，对网盘压力很大，\n"
                    + "可能触发限速或临时封禁，也可能让机械硬盘明显变慢。\n\n确定切到超载吗？",
                    "切换到超载档位？",
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                if (r != MessageBoxResult.OK)
                {
                    bool was = _applyingSettings;
                    _applyingSettings = true;
                    try
                    {
                        if (prevTier == SpeedTier.Boost) _settingsPage.SpeedBoostRadio.IsChecked = true;
                        else _settingsPage.SpeedStandardRadio.IsChecked = true;
                    }
                    finally { _applyingSettings = was; }
                    ApplySpeedTierVisual(true);
                    return;
                }
            }
            _settings.SpeedTier = tier;
            ApplySpeedTierVisual(true);
            if (!changed) return;

            // 切到更低档位时，四家里**已经配得比新天花板还高**的值必须夹下来，
            // 否则用户会以为「我选了标准，怎么还跑 4096」。
            int ceiling = SpeedTier.Ceiling(tier);
            bool clamped = false;
            if (_settings.ThreadsQuark > ceiling) { _settings.ThreadsQuark = ceiling; clamped = true; }
            if (_settings.ThreadsUc > ceiling) { _settings.ThreadsUc = ceiling; clamped = true; }
            if (_settings.ThreadsAliyun > ceiling) { _settings.ThreadsAliyun = ceiling; clamped = true; }
            if (_settings.ThreadsXunlei > ceiling) { _settings.ThreadsXunlei = ceiling; clamped = true; }
            // 2026-12-20：新四家同样要夹，否则切低档位后它们还会跑超额值。
            if (_settings.ThreadsC139 > ceiling) { _settings.ThreadsC139 = ceiling; clamped = true; }
            if (_settings.ThreadsPan115 > ceiling) { _settings.ThreadsPan115 = ceiling; clamped = true; }
            if (_settings.ThreadsTianyi > ceiling) { _settings.ThreadsTianyi = ceiling; clamped = true; }
            if (_settings.ThreadsPikPak > ceiling) { _settings.ThreadsPikPak = ceiling; clamped = true; }

            // 🚨 不回写 _settings.Threads（2026-11-07 红线）：它只是「未单独配置」时的回落基准，
            //    被 SpeedTier 的 ceiling 通过 MaxParallelFor 再夹一道就够了。

            SettingsStore.Save(_settings);
            // 捕获点 4/4：这条路径**不走** ApplySettings，而且上面刚夹过四个 per-pan 值 ——
            // 不重建快照的话 ThreadsFor 还会拿夹之前的旧值。
            RebuildPolicy();
            RecreateScheduler();
            // 2026-12-20：夹取可能改了新四家的值，胶囊提示也要跟着刷新（此路径不走 ApplySettings）。
            SyncPanThreadRadios();

            Log(string.Format("速度档位：{0}（{1}）", SpeedTier.Name(tier), SpeedTier.Hint(tier)));
            if (clamped)
                ShowIslandNotice(string.Format("已切到「{0}」，并发上限 {1}",
                    SpeedTier.Name(tier), ceiling));
        }

        /// <summary>把当前档位画到滑块上（首次赋值不做动画）。</summary>
        private void ApplySpeedTierVisual(bool animate)
        {
            if (_settingsPage.SpeedThumb == null) return;

            int tier = SpeedTier.Normalize(_settings.SpeedTier);

            // 选中项文字跟着档位走深金/深红（本地值覆盖 SegmentedRadio 的选中 Trigger）。
            try
            {
                _settingsPage.SpeedStandardRadio.ClearValue(Control.ForegroundProperty);
                _settingsPage.SpeedBoostRadio.ClearValue(Control.ForegroundProperty);
                _settingsPage.SpeedOverloadRadio.ClearValue(Control.ForegroundProperty);
                if (tier == SpeedTier.Boost)
                    _settingsPage.SpeedBoostRadio.Foreground = new SolidColorBrush(SpeedBoostTextColor);
                else if (tier == SpeedTier.Overload)
                    _settingsPage.SpeedOverloadRadio.Foreground = new SolidColorBrush(SpeedOverloadTextColor);
            }
            catch
            {
                // 文字色只是档位提示，失败不影响滑块换色
            }

            if (tier != SpeedTier.Boost && tier != SpeedTier.Overload)
            {
                // 标准档：从金/红切回来时先走一次 200ms 过渡，
                // 结束后把 Background 交还给 DynamicResource（之后换肤无需任何回调）。
                Color std = SpeedStandardThumbColor();
                var cur = _settingsPage.SpeedThumb.Background as SolidColorBrush;
                if (animate && cur != null && !cur.IsFrozen && cur.Color != std)
                {
                    cur.BeginAnimation(SolidColorBrush.ColorProperty, null);
                    var fade = new ColorAnimation
                    {
                        From = cur.Color,
                        To = std,
                        Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                        FillBehavior = FillBehavior.Stop,
                    };
                    fade.Completed += (s, e) =>
                    {
                        _settingsPage.SpeedThumb.BeginAnimation(Border.BackgroundProperty, null);
                        _settingsPage.SpeedThumb.SetResourceReference(Border.BackgroundProperty, "SpeedStandardThumbBrush");
                    };
                    cur.BeginAnimation(SolidColorBrush.ColorProperty, fade);
                    return;
                }
                _settingsPage.SpeedThumb.BeginAnimation(Border.BackgroundProperty, null);
                _settingsPage.SpeedThumb.SetResourceReference(Border.BackgroundProperty, "SpeedStandardThumbBrush");
                return;
            }

            Color target = tier == SpeedTier.Boost ? SpeedBoostColor : SpeedOverloadColor;
            Color from = SpeedStandardThumbColor();
            var brush = _settingsPage.SpeedThumb.Background as SolidColorBrush;
            if (brush != null && !brush.IsFrozen) from = brush.Color;

            if (!animate || from == target)
            {
                _settingsPage.SpeedThumb.BeginAnimation(Border.BackgroundProperty, null);
                _settingsPage.SpeedThumb.Background = new SolidColorBrush(target);
                return;
            }

            // 金/红是与主题无关的强调色：自己持有一个可动画的画刷，
            // 动画结束后回写 base value（与原来 FillBehavior=Stop 的理由相同）。
            var own = new SolidColorBrush(from);
            _settingsPage.SpeedThumb.BeginAnimation(Border.BackgroundProperty, null);
            _settingsPage.SpeedThumb.Background = own;
            var anim = new ColorAnimation
            {
                From = from,
                To = target,
                Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                FillBehavior = FillBehavior.Stop,
            };
            anim.Completed += (s, e) =>
            {
                own.BeginAnimation(SolidColorBrush.ColorProperty, null);
                own.Color = target;
            };
            own.BeginAnimation(SolidColorBrush.ColorProperty, anim);
        }

        /// <summary>从主题资源里取“标准”档滑块当前主题的底色（不保留引用）。</summary>
        private Color SpeedStandardThumbColor()
        {
            var b = TryFindResource("SpeedStandardThumbBrush") as SolidColorBrush;
            return b != null ? b.Color : Color.FromRgb(0xFF, 0xFF, 0xFF);
        }

        /// <summary>把配置里的档位回填到三个单选上（不触发 OnSpeedTierChanged）。</summary>
        private void SyncSpeedTierRadios()
        {
            int tier = SpeedTier.Normalize(_settings.SpeedTier);
            bool prev = _applyingSettings;
            _applyingSettings = true;
            try
            {
                _settingsPage.SpeedStandardRadio.IsChecked = tier == SpeedTier.Standard;
                _settingsPage.SpeedBoostRadio.IsChecked = tier == SpeedTier.Boost;
                _settingsPage.SpeedOverloadRadio.IsChecked = tier == SpeedTier.Overload;
            }
            finally
            {
                _applyingSettings = prev;
            }
            // 回填时不做动画：窗口刚起来，动画只会让人以为"刚才变了什么"。
            ApplySpeedTierVisual(false);
        }

        /// <summary>全场总速上限变更（0 = 不限，其余是 KB/s 档位）。</summary>
        internal void OnMaxTotalSpeedChanged(object sender, SelectionChangedEventArgs e)
        {
            // 构造期 XAML 填充 Items 时可能触发 SelectionChanged，那时 _settings 还没加载——
            // 直接返回，等 SyncMaxTotalSpeedBox 回填。
            if (_settings == null) return;
            if (_applyingSettings) return;
            if (BlockSettingsWhenBusy(sender)) return;
            int idx = _settingsPage.MaxTotalSpeedBox.SelectedIndex;
            if (idx < 0 || idx >= MaxTotalSpeedPresets.Length) idx = 0;
            _settings.MaxTotalSpeedKb = MaxTotalSpeedPresets[idx];

            // 🚨 2026-12-04（审计发现）：这里原来**只改内存** —— 既不落盘，也不走
            // 其余设置项都走 ApplySettings → SettingsStore.Save，这里必须自己补。
            try
            {
                SettingsStore.Save(_settings);
                // 捕获点 3/4：这条路径**不走** ApplySettings，漏了就是「限速改了不生效」。
                RebuildPolicy();
                LogDetail("全局限速已保存：" + (MaxTotalSpeedPresets[idx] > 0
                    ? MaxTotalSpeedPresets[idx] + " KB/s" : "不限")
                    + "（对下一批任务生效）");
            }
            catch (Exception ex)
            {
                LogDetail("保存全局限速失败: " + ex.Message);
            }
        }

        /// <summary>把配置里的总速上限回填到下拉框（不触发 OnMaxTotalSpeedChanged）。</summary>
        private void SyncMaxTotalSpeedBox()
        {
            int kb = _settings.MaxTotalSpeedKb;
            int best = 0, bestDiff = int.MaxValue;
            for (int i = 0; i < MaxTotalSpeedPresets.Length; i++)
            {
                int diff = Math.Abs(MaxTotalSpeedPresets[i] - kb);
                if (diff < bestDiff) { bestDiff = diff; best = i; }
            }

            bool prev = _applyingSettings;
            _applyingSettings = true;
            try
            {
                _settingsPage.MaxTotalSpeedBox.SelectedIndex = best;
            }
            finally
            {
                _applyingSettings = prev;
            }
        }

        /// <summary>上一次提示过介质判定的下载目录；null = 还没有记录（启动回填阶段不弹窗）。</summary>
        private string _lastDiskHintDir;

        /// <summary>下载目录变了就告诉用户「这块盘是什么」（用户 2026-11-22 要求）。</summary>
        private void HintDiskMediaIfOutDirChanged()
        {
            string dir = _settings?.OutDir;
            if (string.Equals(_lastDiskHintDir, dir, StringComparison.OrdinalIgnoreCase)) return;

            bool firstTime = _lastDiskHintDir == null;
            _lastDiskHintDir = dir;
            if (firstTime || string.IsNullOrEmpty(dir)) return;

            try
            {
                var kind = DiskMedia.DetectForPath(dir);
                bool usb = DiskMedia.IsUsbAttached(dir);
                string media = DiskMedia.Describe(kind) + (usb ? "，走 USB 总线" : "");

                AppDialog.Show(this,
                    // 2026-12-04（T52）：原来这里写「落盘方式：共写（先按大小预分配，再分段写入）」——
                    "下载目录已改为：" + dir + Environment.NewLine
                        + "检测到：" + media + Environment.NewLine
                        + "写入方式：自动，按文件大小分段写入（不需要选择模式）。",
                    "磁盘检测", MessageBoxButton.OK);
            }
            catch (Exception ex)
            {
                // 提示失败绝不能影响改目录本身
                LogDetail("磁盘检测提示失败：" + ex.Message);
            }
        }

        /// <summary>在一组候选档位里找与 最接近的下标。</summary>
        private static int PresetIndexIn(int[] presets, int value)
        {
            if (presets == null || presets.Length == 0) return 0;
            int best = 0;
            int bestDiff = int.MaxValue;
            for (int i = 0; i < presets.Length; i++)
            {
                int d = Math.Abs(presets[i] - value);
                if (d < bestDiff)
                {
                    bestDiff = d;
                    best = i;
                }
            }
            return best;
        }

        /// <summary>设置改为**即时生效**，不再有「保存设置」按钮。</summary>
        internal void OnSettingChanged(object sender, RoutedEventArgs e)
        {
            if (_settings == null) return;
            if (_applyingSettings) return;
            if (_settingsPage != null && ReferenceEquals(sender, _settingsPage.CloseActionBox)
                && BlockSettingsWhenBusy(sender)) return;
            ApplySettings();
        }

        /// <summary>按当前下载目录的盘型刷新「同时下载任务数」下拉：显示**生效值**（机械盘 = 1）， 机械盘上直接禁用，并把原因写进 ToolTip。</summary>
        private void RefreshConcurrentBoxForDisk()
        {
            bool prev = _applyingSettings;
            _applyingSettings = true;
            try
            {
                int eff = EffectiveConcurrentTasks();
                if (eff < 1) eff = 1;
                if (eff > 3) eff = 3;
                if (_settingsPage.ConcurrentBox != null) _settingsPage.ConcurrentBox.SelectedIndex = eff - 1;

                bool hdd = false;
                try
                {
                    hdd = _settings != null && !string.IsNullOrEmpty(_settings.OutDir)
                        && GeZi.DownloadEngine.Storage.DiskMedia.TreatsAsHdd(_settings.OutDir);
                }
                catch
                {
                    // 探测失败：保持下拉可用，实际调度已由 EffectiveConcurrentTasks 兜底
                }

                if (_settingsPage.ConcurrentBox != null)
                {
                    // 2026-12-05 用户要求：**不要禁用**。一个点不开的下拉会让人以为界面坏了；
                    // 允许展开看选项，选完再改回 1 并用灵动岛说明原因（见 OnGuardedSettingChanged）。
                    _settingsPage.ConcurrentBox.IsEnabled = true;
                    _settingsPage.ConcurrentBox.ToolTip = hdd
                        ? "目标盘是机械硬盘：同时只能跑 1 个任务（磁头在多个文件之间来回寻道，并发越高越慢）。"
                        : "同时跑几个任务。固态盘最多 3 个，再多总速也不会涨。";
                }
            }
            finally
            {
                _applyingSettings = prev;
            }
        }

        /// <summary>机械盘上「同时下载任务数」被锁在 1：下拉可以展开，但选完会被改回去。</summary>
        private bool IsConcurrentLockedToHdd()
        {
            try
            {
                return _settings != null && !string.IsNullOrEmpty(_settings.OutDir)
                    && GeZi.DownloadEngine.Storage.DiskMedia.TreatsAsHdd(_settings.OutDir);
            }
            catch
            {
                // 探测失败按未锁定处理：不要因为一次探测异常就把用户的选择吞掉
                return false;
            }
        }

        /// <summary>2026-12-26：把配置里的内存写缓存档位回填到滑块单选上（不触发 OnMemoryBufferChanged）。</summary>
        private void SyncMemoryBufferRadios()
        {
            int mb = _settings.MemoryBufferMb;
            bool prev = _applyingSettings;
            _applyingSettings = true;
            try
            {
                _settingsPage.MemBufAutoRadio.IsChecked = mb <= 0;
                _settingsPage.MemBuf64Radio.IsChecked = mb == 64;
                _settingsPage.MemBuf128Radio.IsChecked = mb == 128;
                _settingsPage.MemBuf256Radio.IsChecked = mb == 256;
                _settingsPage.MemBuf512Radio.IsChecked = mb == 512;
                if (mb > 0 && mb != 64 && mb != 128 && mb != 256 && mb != 512)
                    _settingsPage.MemBufAutoRadio.IsChecked = true;
            }
            finally { _applyingSettings = prev; }
        }

        /// <summary>2026-12-26：内存写缓存滑块切换 → 立即生效并落盘。</summary>
        internal void OnMemoryBufferChanged(object sender, RoutedEventArgs e)
        {
            if (_applyingSettings) return;
            if (BlockSettingsWhenBusy(sender)) return;
            int mb;
            if (ReferenceEquals(sender, _settingsPage.MemBuf64Radio)) mb = 64;
            else if (ReferenceEquals(sender, _settingsPage.MemBuf128Radio)) mb = 128;
            else if (ReferenceEquals(sender, _settingsPage.MemBuf256Radio)) mb = 256;
            else if (ReferenceEquals(sender, _settingsPage.MemBuf512Radio)) mb = 512;
            else mb = 0;
            if (_settings.MemoryBufferMb == mb) return;
            _settings.MemoryBufferMb = mb;
            GeZi.Core.Support.DownloadSizing.ConfiguredMemoryBudgetBytes =
                mb > 0 ? mb * 1024L * 1024L : 0;
            try { SettingsStore.Save(_settings); } catch { /* 落盘失败只影响重启后，内存已生效 */ }
            // 2026-12-28：运行中任务也同步新上限；新任务同样读取新预算。
            try { _scheduler?.UpdateMemoryBufferLimits(); } catch { /* 运行中同步失败不影响新任务 */ }
            LogDetail("内存写缓冲已改为：" + (mb > 0 ? mb + " MB" : "自动（128 MB，按实际活跃任务平分）")
                + "（运行中任务已同步）");
        }

        /// <summary>把「机械盘连接上限」的字节档位映射成下拉框索引（取最接近的档）。</summary>
        private static int HddPresetToIndex(int threads)
        {
            int best = 3, bestDiff = int.MaxValue;
            for (int i = 0; i < HddThreadPresets.Length; i++)
            {
                int diff = Math.Abs(HddThreadPresets[i] - threads);
                if (diff < bestDiff) { bestDiff = diff; best = i; }
            }
            return best;
        }

        /// <summary>文本框里按回车 = 立刻生效（不必先点别处）。</summary>
        internal void OnSettingKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            if (_applyingSettings) return;
            ApplySettings();
            e.Handled = true;
        }

        /// <summary>从界面读取全部设置项 → 落盘 → 重建调度器。</summary>
        private string _ucCookieBoxLoaded = "";
        private string _aliyunTokenBoxLoaded = "";
        private string _xunleiTokenBoxLoaded = "";

        /// <summary>把配置里的三家凭证同步到设置页输入框，并记下「回填值」当作未改动的基准。</summary>
        private void SyncCredentialBoxesFromSettings()
        {
            if (_settings == null)
                return;
            string uc = _settings.UcCookie ?? "";
            // 回填：优先可续期的 refresh_token；只有短期令牌时带 at: 前缀显示，
            // 让用户一眼看出"这条两小时后会失效"，而不是以为永久有效。
            string ali = !string.IsNullOrEmpty(_settings.AliyunRefreshToken)
                ? _settings.AliyunRefreshToken
                : (!string.IsNullOrEmpty(_settings.AliyunAccessToken)
                    ? "at:" + _settings.AliyunAccessToken
                    : "");
            string xl = _settings.XunleiPanToken ?? "";
            _ucCookieBoxLoaded = uc;
            _aliyunTokenBoxLoaded = ali;
            _xunleiTokenBoxLoaded = xl;
            try { if (_loginPage.UcCookieBox != null) _loginPage.UcCookieBox.Text = uc; } catch { /* 控件未加载/已销毁时跳过，基准值已更新，保存时不会被误判为用户修改。 */ }
            try { if (_loginPage.AliyunTokenBox != null) _loginPage.AliyunTokenBox.Text = ali; } catch { /* 同上 */ }
            try { if (_loginPage.XunleiTokenBox != null) _loginPage.XunleiTokenBox.Text = xl; } catch { /* 同上 */ }
        }

        private void ApplySettings()
        {
            if (_settingsPage == null)
            {
                try { SettingsStore.Save(_settings); } catch { /* 设置页未加载时保存失败不阻塞返回 */ }
                return;
            }
            try
            {
                // 2026-11-02：下拉选择，索引 + 1 = 并发数；空选时回落默认 3。
                int conc = _settingsPage.ConcurrentBox.SelectedIndex >= 0 ? _settingsPage.ConcurrentBox.SelectedIndex + 1 : 3;

                // 🚨 2026-11-07：**不再写 `_settings.Threads`**。

                if (conc < 1) conc = 1;
                if (conc > 3) conc = 3;   // 2026-12-05 用户要求：上限从 6 收到 3
                // 否则用户以后把下载目录换回固态盘，会发现并发莫名其妙变成了 1。
                bool concHdd = false;
                try
                {
                    string probeDir = NormalizeDir(_settingsPage.OutDirBox.Text);
                    concHdd = !string.IsNullOrEmpty(probeDir)
                        && GeZi.DownloadEngine.Storage.DiskMedia.TreatsAsHdd(probeDir);
                }
                catch
                {
                    // 探测失败：按普通路径写入，实际调度已由 EffectiveConcurrentTasks 兜底
                }
                if (!concHdd) _settings.ConcurrentTasks = conc;

                // ⚠️ 必须规范化：用户手输的可能是 `C:/a/b`（正斜杠），
                _settings.OutDir = NormalizeDir(_settingsPage.OutDirBox.Text);
                // 🚨 用户把输入框清空 → 存成空串 → 之后 Path.Combine("", 子目录) 是相对路径，
                if (string.IsNullOrEmpty(_settings.OutDir))
                {
                    _settings.OutDir = Path.Combine(Util.GetDownloadsFolder(), "鸽子下载");
                    _settingsPage.OutDirBox.Text = _settings.OutDir;
                }
                _settings.AutoClean = _settingsPage.AutoCleanCheck.IsChecked == true;
                _settings.StrictVerify = _settingsPage.StrictVerifyCheck.IsChecked == true;
                // 2026-11-01（方案 B）：输入框已删除，这里不再取值、不再改写 PartsRoot，
                int hddIdx = _settingsPage.HddThreadsBox.SelectedIndex;
                if (hddIdx < 0 || hddIdx >= HddThreadPresets.Length) hddIdx = 2;   // 默认 32（数组第 3 项，2026-12-04 拍板）
                _settings.HddMaxConcurrency = HddThreadPresets[hddIdx];
                GeZi.Core.Support.DownloadSizing.ConfiguredMemoryBudgetBytes =
                    _settings.MemoryBufferMb > 0 ? _settings.MemoryBufferMb * 1024L * 1024L : 0;
                // 全场总速上限（0 = 不限）：下拉索引 → KB/s。
                int speedIdx = _settingsPage.MaxTotalSpeedBox.SelectedIndex;
                if (speedIdx < 0 || speedIdx >= MaxTotalSpeedPresets.Length) speedIdx = 0;
                _settings.MaxTotalSpeedKb = MaxTotalSpeedPresets[speedIdx];
                _settings.OnCloseButton = (CloseAction)Math.Max(0,
                    Math.Min(2, _settingsPage.CloseActionBox.SelectedIndex));

                // 多网盘凭证：手动粘贴，落盘时由 SettingsStore 统一 DPAPI 加密。
                // 用 try 兜住 —— 这几个控件在旧布局里可能不存在，不能因为一个 null 就丢掉整次保存。
                try
                {
                    // 2026-12-22：只写「用户真改过」的输入框——登录/续期/切换账号会更新 _settings 里的凭证，
                    // 但输入框还是上次回填的旧值；原来无条件覆盖会把 UC/阿里/迅雷的新凭证回退或清空。
                    if (_loginPage != null && _loginPage.UcCookieBox != null)
                    {
                        string ucText = (_loginPage.UcCookieBox.Text ?? "").Trim();
                        if (!string.Equals(ucText, _ucCookieBoxLoaded, StringComparison.Ordinal))
                        {
                            _settings.UcCookie = ucText;
                            _ucCookieBoxLoaded = ucText;
                        }
                    }
                    if (_loginPage != null && _loginPage.AliyunTokenBox != null)
                    {
                        string aliRaw = (_loginPage.AliyunTokenBox.Text ?? "").Trim();
                        if (!string.Equals(aliRaw, _aliyunTokenBoxLoaded, StringComparison.Ordinal))
                        {
                            // 允许用户在框里贴 at:… （短期令牌）或 rt:… / 裸 refresh_token。
                            if (aliRaw.StartsWith("at:", StringComparison.Ordinal))
                            {
                                _settings.AliyunAccessToken = aliRaw.Substring(3);
                                _settings.AliyunRefreshToken = "";
                            }
                            else
                            {
                                _settings.AliyunRefreshToken = aliRaw.StartsWith("rt:", StringComparison.Ordinal)
                                    ? aliRaw.Substring(3)
                                    : aliRaw;
                                _settings.AliyunAccessToken = "";
                            }
                            _aliyunTokenBoxLoaded = aliRaw;
                        }
                    }
                    if (_loginPage != null && _loginPage.XunleiTokenBox != null)
                    {
                        string xlText = (_loginPage.XunleiTokenBox.Text ?? "").Trim();
                        if (!string.Equals(xlText, _xunleiTokenBoxLoaded, StringComparison.Ordinal))
                        {
                            _settings.XunleiPanToken = xlText;
                            _xunleiTokenBoxLoaded = xlText;
                        }
                    }
                    // x-captcha-token 输入框已删除，这里不再写 _settings.XunleiCaptchaToken：
                    // 自动申请的 token 由 XunleiClient 内部持有，不落盘（临时、5 分钟过期）。
                }
                catch
                {
                    // 注释写明这几个控件在旧布局里可能不存在；读不到时剩余凭证字段保持 Load 出来的旧值，紧接着的 SettingsStore.Save 不会把已存凭证写空。
                }

                SettingsStore.Save(_settings);
                // 捕获点 2/4：绝大多数设置项走这里。
                RebuildPolicy();
                RecreateScheduler();
                // 目录可能刚变（机械盘 ↔ 固态盘），并发下拉要跟着换成新的生效值/禁用态
                RefreshConcurrentBoxForDisk();
                // 2026-12-06：播放器卡的机械盘遮罩也要跟着换盘动 —— 换到固态盘就得立刻恢复可用。
                RefreshPlayerHddMask();
                // 凭证可能刚被粘贴或清空 → 四张网盘卡的状态跟着变
                RefreshPanCards();

                // 🚨 2026-11-07：日志改用**各网盘实际生效值**，不再报那个已被删除的全局值。
                Log(string.Format(
                    "设置已生效（并发：夸克 {0} / UC {1} / 阿里 {2} / 迅雷 {3} / 移动 {4} / 115网盘 {5} / 天翼 {6} / PikPak {7} 路，同时下载 {8} 个）",
                    ThreadsFor(PanKind.Quark), ThreadsFor(PanKind.Uc),
                    ThreadsFor(PanKind.Aliyun), ThreadsFor(PanKind.Xunlei),
                    ThreadsFor(PanKind.C139), ThreadsFor(PanKind.Pan115),
                    ThreadsFor(PanKind.Tianyi), ThreadsFor(PanKind.PikPak), conc));
            }
            catch (Exception ex)
            {
                Log("设置保存失败：" + ex.Message);
            }
        }
    }
}
