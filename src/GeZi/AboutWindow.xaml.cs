// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
    /// <summary>「关于」窗口：软件介绍 + 赞赏码（可点击放大）。</summary>
    public partial class AboutWindow : Window
    {
        /// <summary>作者 B 站主页（沿用 Flet 版那个短链）。</summary>
        private const string BiliUrl = "https://b23.tv/gIoEfQM";

        /// <summary>项目开源地址（GitHub）。</summary>
        private const string RepoUrl = "https://github.com/huaotem-bot/GeZi-downloader";

        /// <summary>功能特性（面向普通用户，一条一句话）。</summary>
        /// <remarks>
        /// 用户提醒「怎么没在简介里写免转存功能，这不是很大的一个特点吗」——
        /// 确实漏了。补上后顺带把「多账号」也加了（也是别人常问的）。
        /// 写法要求：**说清"对你有什么好处"**，别只写功能名。
        /// </remarks>
        /// <remarks>
        /// 改成 **两列小卡**（标题 + 一句说明），
        /// 所以这里从"一行长文字"拆成两项。写法仍是"说清对你有什么好处"。
        /// </remarks>
        private static readonly string[,] Features =
        {
            { "八网盘支持", "夸克 / UC / 阿里 / 迅雷 / 移动 / 115网盘 / 天翼 / PikPak，自动识别链接归属" },
            { "解析分享", "链接、提取码、整段分享文案都能直接粘" },
            { "免转下载", "夸克 / UC / 移动 / 115网盘分享不写中转文件，省空间、不留垃圾" },
            { "高速下载", "单文件最多 512 个连接，支持断点续传" },
            { "扫码登录", "浏览「我的网盘」，支持转存与删除" },
            { "边下边播", "目标文件从 0 连续增长，下载中即可播放" },
            { "导出直链", "纯直链、curl、aria2c 三种格式" },
            { "多账号", "可保存多个账号，随时一键切换" },
            { "托盘常驻", "关掉窗口也在后台继续下，带悬浮小窗" },
        };

        public AboutWindow()
        {
            InitializeComponent();

            // 版本号从程序集读，别再手写一份（写死了迟早对不上）
            try
            {
                var ver = Assembly.GetExecutingAssembly().GetName().Version;
                VersionPillText.Text = "v" + (ver != null ? ver.ToString(3) : "2.0.0");
            }
            catch
            {
                // 读不到程序集版本时保留 XAML 里的 v? 默认文案，窗口照常显示
            }

            BuildFeatureList();
            RefreshUpdateDot();

            // 2026-12-25：窗口打开动画改由内容层淡入上移（DialogChrome.AnimateWindowIn），
            // 不再动 Window.Opacity（分层窗口会吃掉 DWM 圆角）。
            Loaded += (s, e) =>
            {
                DialogChrome.ApplyRoundedCorners(this);
                DialogChrome.AnimateWindowIn(this);
                // 再刷一次：启动检查是异步的，可能刚好在构造之后才完成。
                RefreshUpdateDot();
            };
        }

        // ---------------- 检查更新（2026-10-11 新增） ----------------

        private bool _checkingUpdate;

        /// <summary>按 决定右上角红点显示与否。</summary>
        private void RefreshUpdateDot()
        {
            try
            {
                UpdateDot.Visibility = UpdateService.HasUpdate
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
            catch
            {
                // UpdateDot 由 XAML 实例化，这里只防测试宿主没走 InitializeComponent，红点不显示不影响其它内容
            }
        }

        /// <summary>点「检查更新」：立刻查一次（**不节流**），然后把结果明确告诉用户。</summary>
        private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
        {
            if (_checkingUpdate) return;
            _checkingUpdate = true;
            CheckUpdateBtn.IsEnabled = false;
            try
            {
                var m = await UpdateService.CheckNowAsync();

                // Settings 由主窗口 Attach；正常路径一定有，防御一下免得测试宿主崩
                if (UpdateService.Settings != null)
                    UpdateService.Apply(UpdateService.Settings, m, null);
                RefreshUpdateDot();

                // ① 有新版本、但之前被忽略了 → 先问要不要恢复提醒
                //    （不能装作没有，也不能说"再点一次就好"—— 那样点了还是被忽略）
                if (m != null && UpdateService.CurrentVersion != null
                    && m.Version.CompareTo(UpdateService.CurrentVersion) > 0
                    && UpdateService.IsIgnored(m.Version))
                {
                    var resume = AppDialog.Show(this,
                        "你之前忽略了 v" + m.Version + " 的更新提醒。\n\n是否恢复提醒并查看更新？",
                        "检查更新", MessageBoxButton.YesNo, MessageBoxImage.Information);
                    if (resume != MessageBoxResult.Yes) return;

                    if (UpdateService.Settings != null)
                    {
                        UpdateService.ClearIgnore(UpdateService.Settings);
                        SettingsStore.Save(UpdateService.Settings);
                    }
                    RefreshUpdateDot();
                }

                // ② 有更新（且未被忽略）→ **直接**展示详情，不再多问一层「是否查看更新详情？」
                if (UpdateService.HasUpdate && m != null)
                {
                    OpenUpdatePrompt(m);
                    RefreshUpdateDot();
                }
                else if (UpdateService.Latest != null
                         && UpdateService.Latest.Version.CompareTo(UpdateService.CurrentVersion) > 0)
                {
                    // 有新版本但被用户忽略了 —— 不能谎称"已是最新"，要说清楚是被忽略的
                    AppDialog.Show(this,
                        "你已忽略 v" + UpdateService.Latest.Version + " 的更新提醒。\n"
                        + "当前版本仍是 v" + UpdateService.CurrentVersion + "。\n\n"
                        + "想恢复提醒：再点一次「检查更新」即可。",
                        "检查更新");
                }
                else
                {
                    AppDialog.Show(this,
                        "当前已是最新版本（v" + UpdateService.CurrentVersion + "）。",
                        "检查更新");
                }
            }
            catch (Exception ex)
            {
                AppDialog.Show(this,
                    "检查更新失败：" + ErrorText.Describe(ex)
                    + "。\n\n你也可以手动打开发布页查看：\n" + UpdateService.ReleasesPageUrl,
                    "检查更新", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                _checkingUpdate = false;
                CheckUpdateBtn.IsEnabled = true;
            }
        }

        /// <summary>把 填成两列小卡（FeatureList 是 UniformGrid，Columns=2）。</summary>
        /// <summary>打开「更新详情」窗口。 抽出来是因为有两个入口：「检查更新」按钮，以及启动气泡跳过来的场景。</summary>
        private void OpenUpdatePrompt(GeZi.Services.GitHubRelease m)
        {
            if (m == null) return;

            var prompt = new UpdatePromptWindow(m)
            {
                Owner = this,
            };
            prompt.ShowDialog();

            // 用户在详情窗里**明确**点了「忽略此版本」才落盘
            if (prompt.IgnoredByUser && UpdateService.Settings != null)
            {
                UpdateService.IgnoreCurrent(UpdateService.Settings);
                SettingsStore.Save(UpdateService.Settings);
            }
        }

        private void BuildFeatureList()
        {
            var title = (Brush)FindResource("TextPrimaryBrush");
            var desc = (Brush)FindResource("TextTertiaryBrush");
            var cardBg = (Brush)FindResource("SurfaceAltBrush");
            var cardBorder = (Brush)FindResource("BorderBrushSoft");

            int rows = Features.GetLength(0);
            for (int i = 0; i < rows; i++)
            {
                bool leftCol = (i % 2) == 0;

                var stack = new StackPanel();
                stack.Children.Add(new TextBlock
                {
                    Text = Features[i, 0],
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = title,
                });
                stack.Children.Add(new TextBlock
                {
                    Text = Features[i, 1],
                    FontSize = 11,
                    LineHeight = 15,
                    Margin = new Thickness(0, 3, 0, 0),
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = desc,
                });

                var cell = new Border
                {
                    Child = stack,
                    Background = cardBg,
                    BorderBrush = cardBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(12, 10, 12, 10),
                    Margin = new Thickness(leftCol ? 0 : 4, i < 2 ? 0 : 8, leftCol ? 4 : 0, 0),
                    SnapsToDevicePixels = true,
                };

                FeatureList.Children.Add(cell);
            }
        }

        private void OnCloseClick(object sender, RoutedEventArgs e)
        {
            try { Close(); } catch { /* 关闭按钮：窗口已关闭或正在关闭时再调 Close 无害 */ }
        }

        private void OnBiliClick(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!ShellLaunch.OpenUrl(BiliUrl))
                    AppDialog.Show(this, "打开浏览器失败，请手动访问：\n\n" + BiliUrl, "打开链接");
            }
            catch
            {
                // ShellLaunch.OpenUrl 内部已捕获并返回 false（下一行就是失败提示），这里只防提示框自身创建失败
            }
        }

        /// <summary>点「开源地址」→ 用默认浏览器打开 GitHub 仓库。</summary>
        private void OnRepoClick(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!ShellLaunch.OpenUrl(RepoUrl))
                    AppDialog.Show(this, "打开浏览器失败，请手动访问：\n\n" + RepoUrl, "打开链接");
            }
            catch
            {
                // 同上：OpenUrl 的失败已经由返回值分支处理，外层只兜提示框异常
            }
        }

        /// <summary>点赞赏码 → 弹一个放大的窗口（和 Flet 版的「赞赏支持」弹窗同一个意思）。</summary>
        private void OnQrClick(object sender, RoutedEventArgs e)
        {
            try { ShowReward(this); } catch { /* 赞赏窗只是展示，资源缺失或创建失败时最多不弹窗，不影响主流程 */ }
        }

        /// <summary>只弹「赞赏码」小窗（**不打开整个关于窗口**）。</summary>
        public static void ShowReward(Window owner)
        {
            var win = new Window
            {
                Owner = owner,
                Title = "赞赏支持",
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                SizeToContent = SizeToContent.WidthAndHeight,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                // ⚠️ 静态方法里没有实例 FindResource，统一走 Application.Current。
                Background = (Brush)Application.Current.FindResource("SurfaceBrush"),
                FontFamily = (FontFamily)Application.Current.FindResource("AppFontFamily"),
                SnapsToDevicePixels = true,
                UseLayoutRounding = true,
            };
            TextOptions.SetTextFormattingMode(win, TextFormattingMode.Display);

            // 跟小窗/关于窗一样：WindowChrome（非分层窗口，文字才清晰）+ DWM 圆角
            System.Windows.Shell.WindowChrome.SetWindowChrome(win,
                new System.Windows.Shell.WindowChrome
                {
                    CaptionHeight = 40,
                    ResizeBorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(0),
                    GlassFrameThickness = new Thickness(0),
                    UseAeroCaptionButtons = false,
                });

            var img = new Image
            {
                Source = new BitmapImage(new Uri("pack://application:,,,/Resources/reward-qr.png")),
                Width = 340,
                Height = 340,
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

            var close = new Button
            {
                Content = "关闭",
                MinWidth = 96,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 14, 0, 0),
                Style = Application.Current.FindResource("PrimaryButton") as Style,
            };
            close.Click += (s2, e2) => { try { win.Close(); } catch { /* 赞赏窗关闭按钮：窗口已关闭时再 Close 无害 */ } };

            var panel = new StackPanel { Margin = new Thickness(24) };
            panel.Children.Add(new TextBlock
            {
                Text = "七十鸽 的赞赏码",
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = (Brush)Application.Current.FindResource("TextPrimaryBrush"),
            });
            panel.Children.Add(new TextBlock
            {
                Text = "用微信 / 支付宝扫码即可赞赏支持",
                FontSize = 12,
                Margin = new Thickness(0, 4, 0, 10),
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = (Brush)Application.Current.FindResource("TextTertiaryBrush"),
            });
            panel.Children.Add(img);
            panel.Children.Add(close);

            win.Content = new Border
            {
                BorderBrush = (Brush)Application.Current.FindResource("BorderBrushSoft"),
                BorderThickness = new Thickness(1),
                Child = panel,
            };

            win.Loaded += (s2, e2) => DialogChrome.ApplyRoundedCorners(win);
            win.ShowDialog();
        }
    }
}
