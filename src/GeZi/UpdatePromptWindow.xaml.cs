// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Windows;
using System.Windows.Media;
using GeZi.Services;
using GeZi.Providers;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Xunlei;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;

namespace GeZi
{
    /// <summary>「更新详情」窗口（2026-10-18 新一代）。</summary>
    public partial class UpdatePromptWindow : Window
    {
        private readonly GitHubRelease _release;
        private string _downloadedPath;

        /// <summary>用户在详情窗里点了「忽略此版本」。</summary>
        public bool IgnoredByUser { get; private set; }

        public UpdatePromptWindow(GitHubRelease release)
        {
            if (release == null) throw new ArgumentNullException("release");
            _release = release;

            InitializeComponent();

            NewVersionText.Text = "发现新版本 v" + _release.Version;
            CurrentVersionText.Text = "当前版本 v" + (UpdateService.CurrentVersion != null
                ? UpdateService.CurrentVersion.ToString() : "?") + "  [请退出软件再更新]";

            // 徽章：有发布时间就显示日期，否则显示安装包大小，都没有显示版本标签
            if (_release.PublishedAt.HasValue)
                SizeText.Text = _release.PublishedAt.Value.ToLocalTime().ToString("yyyy-MM-dd") + " 发布";
            else if (_release.AssetSize > 0)
                // 🚨 2026-11-04：统一走 Util.FormatSize（1024 进制），不再手写 /1048576.0。
                SizeText.Text = Util.FormatSize(_release.AssetSize);
            else
                SizeText.Text = "v" + _release.TagName;

            // 🚨 2026-12-06：原来把 Markdown 原文塞进 TextBox，界面里全是 ## 与 **。
            // 渲染失败不能让窗口打不开 —— 退回整段纯文本，宁可少排版也不丢内容。
            string body = string.IsNullOrWhiteSpace(_release.Body)
                ? "（这个版本没有写更新说明，可打开 Release 页查看。）"
                : _release.Body.Trim();
            try
            {
                BodyBox.Document = ReleaseNotes.Render(
                    body, 12, BrushOf("TextSecondaryBrush", Brushes.Gray),
                    BrushOf("TextTertiaryBrush", Brushes.Gray),
                    BrushOf("BorderBrushStrong", Brushes.Gainsboro));
            }
            catch
            {
                BodyBox.Document = new System.Windows.Documents.FlowDocument(
                    new System.Windows.Documents.Paragraph(new System.Windows.Documents.Run(body)));
            }



            // 2026-12-27：「夸克下载」走夸克分享，不依赖 GitHub 附件是否存在——始终显示。

            Loaded += (s, e) =>
            {
                PositionOverMainContent();
                DialogChrome.ApplyRoundedCorners(this);
                DialogChrome.AnimateWindowIn(this);
            };
            SourceInitialized += (s, e) => PositionOverMainContent();
            SizeChanged += (s, e) => PositionOverMainContent();
            PositionOverMainContent();

            // 2026-12-27：如果更新包已经在下载（重复打开弹窗），直接显示进度。
            var mw = MainWindowOf();
            if (mw != null && mw.CurrentUpdateDownload != null
                && (mw.CurrentUpdateDownload.Phase == "resolving"
                    || mw.CurrentUpdateDownload.Phase == "downloading"
                    || mw.CurrentUpdateDownload.Phase == "completed"))
            {
                ShowProgressUi();
                mw.SubscribeUpdateDownload(OnUpdateState);
            }

            Closed += (s, e) =>
            {
                // 关闭弹窗后下载继续，进度改由灵动岛显示。
                var owner = MainWindowOf();
                if (owner != null) owner.UnsubscribeUpdateDownload(OnUpdateState);
            };
        }

        private MainWindow MainWindowOf()
        {
            var owner = Owner as MainWindow;
            if (owner != null) return owner;
            var app = Application.Current;
            return app != null ? app.MainWindow as MainWindow : null;
        }

        /// <summary>把更新窗口居中到主窗口右侧内容区（不含左侧导航栏）。</summary>
        private void PositionOverMainContent()
        {
            var mw = MainWindowOf();
            if (mw == null) return;
            var area = mw.Tabs;
            if (area == null || area.ActualWidth <= 0 || area.ActualHeight <= 0) return;
            try
            {
                Point topLeft = area.PointToScreen(new Point(0, 0));
                Point bottomRight = area.PointToScreen(new Point(area.ActualWidth, area.ActualHeight));
                DpiScale dpi = VisualTreeHelper.GetDpi(area);
                double sx = dpi.DpiScaleX <= 0 ? 1 : dpi.DpiScaleX;
                double sy = dpi.DpiScaleY <= 0 ? 1 : dpi.DpiScaleY;
                double areaLeft = topLeft.X / sx;
                double areaTop = topLeft.Y / sy;
                double areaRight = bottomRight.X / sx;
                double areaBottom = bottomRight.Y / sy;
                double w = ActualWidth > 0 ? ActualWidth : Width;
                double h = ActualHeight > 0 ? ActualHeight : DesiredWindowHeight();
                if (w <= 0 || h <= 0) return;
                double left = areaLeft + (areaRight - areaLeft - w) / 2;
                double top = areaTop + (areaBottom - areaTop - h) / 2;
                if (w <= areaRight - areaLeft)
                    left = Math.Max(areaLeft, Math.Min(left, areaRight - w));
                if (h <= areaBottom - areaTop)
                    top = Math.Max(areaTop, Math.Min(top, areaBottom - h));
                Left = left;
                Top = top;
            }
            catch
            {
                // 取不到主窗口内容区坐标时保留系统默认位置。
            }
        }

        private double DesiredWindowHeight()
        {
            try
            {
                var root = Content as FrameworkElement;
                if (root == null) return 0;
                double maxH = MaxHeight > 0 && !double.IsInfinity(MaxHeight) ? MaxHeight : double.PositiveInfinity;
                root.Measure(new Size(Width, maxH));
                double h = root.DesiredSize.Height;
                if (!double.IsInfinity(maxH) && h > maxH) h = maxH;
                return h;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>「夸克下载」：解析夸克分享里最新版本的安装包并下载（不进任务列表）。</summary>
        private void OnDownloadClick(object sender, RoutedEventArgs e)
        {
            var mw = MainWindowOf();
            if (mw == null)
            {
                OnOpenPageClick(sender, e);
                return;
            }
            ShowProgressUi();
            mw.StartUpdateDownload(_release, OnUpdateState);
        }

        /// <summary>「GitHub下载」：打开 Release 详情页（浏览器下载安装包）。</summary>
        private void OnOpenPageClick(object sender, RoutedEventArgs e)
        {
            string url = _release.HtmlUrl;
            if (string.IsNullOrEmpty(url))
                url = UpdateService.ReleasesPageUrl;
            OpenUrl(url);
            try { Close(); } catch { /* 同上：链接已打开，关闭失败不影响更新提示的其它入口 */ }
        }

        private void OnCancelDownloadClick(object sender, RoutedEventArgs e)
        {
            var mw = MainWindowOf();
            if (mw != null) mw.CancelUpdateDownload();
        }

        private void OnOpenFileClick(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_downloadedPath)) return;
            try
            {
                if (!ShellReveal.Reveal(_downloadedPath))
                    AppDialog.Show(this, "打开文件失败，请手动到下载目录查看：\n\n" + _downloadedPath, "更新");
            }
            catch
            {
                AppDialog.Show(this, "打开文件失败，请手动到下载目录查看：\n\n" + _downloadedPath, "更新");
            }
        }

        private void ShowProgressUi()
        {
            if (NotesPanel != null) NotesPanel.Visibility = Visibility.Collapsed;
            if (ProgressCard != null) ProgressCard.Visibility = Visibility.Visible;
            if (DownloadBtn != null) DownloadBtn.Visibility = Visibility.Collapsed;
            if (OpenPageBtn != null) OpenPageBtn.Visibility = Visibility.Collapsed;
            if (OpenFileBtn != null) OpenFileBtn.Visibility = Visibility.Collapsed;
            if (CancelDownloadBtn != null) CancelDownloadBtn.Visibility = Visibility.Visible;
        }

        private void ShowNotesUi()
        {
            if (NotesPanel != null) NotesPanel.Visibility = Visibility.Visible;
            if (ProgressCard != null) ProgressCard.Visibility = Visibility.Collapsed;
            if (DownloadBtn != null) DownloadBtn.Visibility = Visibility.Visible;
            if (OpenPageBtn != null) OpenPageBtn.Visibility = Visibility.Visible;
            if (OpenFileBtn != null) OpenFileBtn.Visibility = Visibility.Collapsed;
            if (CancelDownloadBtn != null) CancelDownloadBtn.Visibility = Visibility.Collapsed;
        }

        /// <summary>更新包下载状态回调（MainWindow 保证在 UI 线程）。</summary>
        private void OnUpdateState(UpdateDownloadState s)
        {
            if (s == null) return;
            if (s.Phase == "resolving")
            {
                ShowProgressUi();
                ProgressTitle.Text = "正在查找最新版本…";
                ProgressPercent.Text = "";
                ProgressDetail.Text = "";
                ProgressSpeed.Text = "";
                ProgressBar.Value = 0;
                return;
            }
            if (s.Phase == "downloading")
            {
                ShowProgressUi();
                int pct = s.Total > 0 ? (int)(s.Done * 100 / s.Total) : 0;
                if (pct < 0) pct = 0;
                if (pct > 100) pct = 100;
                ProgressTitle.Text = string.IsNullOrEmpty(s.FileName) ? "正在下载更新包…" : s.FileName;
                ProgressPercent.Text = pct + "%";
                ProgressBar.Value = pct;
                ProgressDetail.Text = s.Total > 0
                    ? Util.FormatSize(s.Done) + " / " + Util.FormatSize(s.Total)
                    : Util.FormatSize(s.Done);
                ProgressSpeed.Text = s.Speed > 0 ? Util.FormatSize((long)s.Speed) + "/s" : "";
                return;
            }
            if (s.Phase == "completed")
            {
                _downloadedPath = s.Dest;
                ShowProgressUi();
                ProgressTitle.Text = "更新包已下载完成";
                ProgressPercent.Text = "100%";
                ProgressBar.Value = 100;
                ProgressDetail.Text = string.IsNullOrEmpty(s.FileName) ? (s.Dest ?? "") : s.FileName;
                ProgressSpeed.Text = "";
                if (CancelDownloadBtn != null) CancelDownloadBtn.Visibility = Visibility.Collapsed;
                if (OpenFileBtn != null) OpenFileBtn.Visibility = Visibility.Visible;
                return;
            }
            if (s.Phase == "failed")
            {
                ShowProgressUi();
                ProgressTitle.Text = "更新包未完成，可重试";
                ProgressPercent.Text = "";
                ProgressDetail.Text = s.Message ?? "";
                ProgressSpeed.Text = "";
                if (CancelDownloadBtn != null) CancelDownloadBtn.Visibility = Visibility.Collapsed;
                if (DownloadBtn != null) DownloadBtn.Visibility = Visibility.Visible;
                if (OpenPageBtn != null) OpenPageBtn.Visibility = Visibility.Visible;
                return;
            }
            if (s.Phase == "cancelled")
            {
                ShowNotesUi();
            }
        }

        /// <summary>用默认浏览器打开一个地址；失败就把地址摆出来让用户手动复制。</summary>
        private void OpenUrl(string url)
        {
            try
            {
                if (!ShellLaunch.OpenUrl(url))
                    AppDialog.Show(this, "打开浏览器失败，请手动访问：\n\n" + url, "更新");
            }
            catch (Exception)
            {
                // 两种失败（ShellLaunch 返回 false / 抛异常）给同一句可操作的话：
                // 直接把网址摆出来让用户手动复制，不再贴异常原文。
                AppDialog.Show(this, "打开浏览器失败，请手动访问：\n\n" + url, "更新");
            }
        }

        /// <summary>「忽略此版本」：记下标记，由调用方落盘（之后不再提示这个版本）。</summary>
        private void OnIgnoreClick(object sender, RoutedEventArgs e)
        {
            IgnoredByUser = true;
            try { Close(); } catch { /* 忽略标记已记在内存，关窗失败不影响下次启动的判断 */ }
        }

        /// <summary>取主题画笔；资源缺失（设计期 / 无主题宿主）时用给定兜底色。</summary>
        private Brush BrushOf(string key, Brush fallback)
        {
            try
            {
                var b = FindResource(key) as Brush;
                if (b != null) return b;
            }
            catch
            {
                // 资源字典没加载（设计期、测试宿主）→ 用兜底色，渲染不能因此中断
            }
            return fallback;
        }

        private void OnCloseClick(object sender, RoutedEventArgs e)
        {
            try { Close(); } catch { /* 关闭提示窗，失败时窗口已不存在 */ }
        }
    }
}
