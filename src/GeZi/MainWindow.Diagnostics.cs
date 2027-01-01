// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// MainWindow partial（拆分自 MainWindow.Log.cs）：诊断包导出、忙碌态与播放器状态显示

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
using GeZi.DownloadEngine.Planning;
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
        /// <summary>导出诊断包：运行日志 + 环境信息 + 设置摘要（已脱敏）。</summary>
        private void OnExportDiagnosticsPack(object sender, RoutedEventArgs e)
        {
            try
            {
                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "导出诊断包",
                    Filter = "ZIP 压缩包|*.zip",
                    FileName = "GeZi-diagnostics-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip",
                    AddExtension = true,
                    OverwritePrompt = true,
                };
                Window ownerWin = sender as Window ?? this;
                if (dlg.ShowDialog(ownerWin) != true)
                    return;

                string logText = null;
                try
                {
                    // 🚨用 _logAll，勿 LogBox.Text（2026-11-01）。
                    var logSb = new StringBuilder();
                    for (int i = 0; i < _logAll.Count; i++)
                    {
                        var l = _logAll[i];
                        if (l == null) continue;
                        if (l.Detail) logSb.Append("[详] ");
                        logSb.Append(l.Text).Append(Environment.NewLine);
                    }
                    logText = logSb.ToString();
                }
                catch { logText = null; }

                // startup-error.log 堆栈入包，界面只显中文。
                try
                {
                    string fatalPath = System.IO.Path.Combine(
                        AppDomain.CurrentDomain.BaseDirectory, "startup-error.log");
                    if (System.IO.File.Exists(fatalPath))
                    {
                        var fatalLines = System.IO.File.ReadAllLines(fatalPath);
                        int take = Math.Min(fatalLines.Length, 400);
                        var fatalSb = new StringBuilder();
                        fatalSb.AppendLine();
                        fatalSb.AppendLine("===== startup-error.log（最近 " + take + " 行）=====");
                        for (int i = fatalLines.Length - take; i < fatalLines.Length; i++)
                            fatalSb.AppendLine(GeZi.Core.Support.PackRedactor.Redact(fatalLines[i]));
                        logText = (logText ?? "") + fatalSb.ToString();
                    }
                }
                catch
                {
                    // 补 startup-error.log 尾部；读不到少一节。
                }

                string version = "";
                try { version = typeof(MainWindow).Assembly.GetName().Version.ToString(); } catch { /* version 初始化为空串，程序集版本取不到时诊断包只是少一个版本号，其余字段照常写。 */ }

                var info = new List<KeyValuePair<string, string>>
                {
                    // 2026-12-28：八家全部列出；每任务独立，不再共享预算。
                    new KeyValuePair<string, string>("单任务并发设置（夸克/UC/阿里/迅雷/移动/115/天翼/PikPak）",
                        string.Format("{0} / {1} / {2} / {3} / {4} / {5} / {6} / {7}",
                            ThreadsFor(PanKind.Quark), ThreadsFor(PanKind.Uc),
                            ThreadsFor(PanKind.Aliyun), ThreadsFor(PanKind.Xunlei),
                            ThreadsFor(PanKind.C139), ThreadsFor(PanKind.Pan115),
                            ThreadsFor(PanKind.Tianyi), ThreadsFor(PanKind.PikPak))),
                    new KeyValuePair<string, string>("协议选择（夸克/UC/阿里/迅雷/移动/115/天翼/PikPak）",
                        string.Format("{0} / {1} / {2} / {3} / {4} / {5} / {6} / {7}",
                            PanProtocolPolicy.Name(PanProtocolPolicy.For(PanKind.Quark)),
                            PanProtocolPolicy.Name(PanProtocolPolicy.For(PanKind.Uc)),
                            PanProtocolPolicy.Name(PanProtocolPolicy.For(PanKind.Aliyun)),
                            PanProtocolPolicy.Name(PanProtocolPolicy.For(PanKind.Xunlei)),
                            PanProtocolPolicy.Name(PanProtocolPolicy.For(PanKind.C139)),
                            PanProtocolPolicy.Name(PanProtocolPolicy.For(PanKind.Pan115)),
                            PanProtocolPolicy.Name(PanProtocolPolicy.For(PanKind.Tianyi)),
                            PanProtocolPolicy.Name(PanProtocolPolicy.For(PanKind.PikPak)))),
                    new KeyValuePair<string, string>("同时下载任务数", EffectiveConcurrentTasks().ToString()),
                    // 2026-12-04（T54）：生效值入包。
                    new KeyValuePair<string, string>("全场限速",
                        _settings.MaxTotalSpeedKb > 0 ? (_settings.MaxTotalSpeedKb + " KB/s") : "不限"),
                    new KeyValuePair<string, string>("慢连接下限（H1.1，夸克/UC/阿里/迅雷/移动/115/天翼/PikPak）",
                        string.Format("{0} / {1} / {2} / {3} / {4} / {5} / {6} / {7}",
                            Util.FormatSize(SlowFloorFor(PanKind.Quark)),
                            Util.FormatSize(SlowFloorFor(PanKind.Uc)),
                            Util.FormatSize(SlowFloorFor(PanKind.Aliyun)),
                            Util.FormatSize(SlowFloorFor(PanKind.Xunlei)),
                            Util.FormatSize(SlowFloorFor(PanKind.C139)),
                            Util.FormatSize(SlowFloorFor(PanKind.Pan115)),
                            Util.FormatSize(SlowFloorFor(PanKind.Tianyi)),
                            Util.FormatSize(SlowFloorFor(PanKind.PikPak)))),
                    new KeyValuePair<string, string>("H2 慢连接下限",
                        Util.FormatSize(GeZi.DownloadEngine.FusionDownloader.H2SlowFloorBps)),
                    new KeyValuePair<string, string>("机械盘并发上限", _settings.HddMaxConcurrency.ToString()),
                    new KeyValuePair<string, string>("下载目录", _settings.OutDir ?? ""),
                    new KeyValuePair<string, string>("下载目录可写", DescribeOutDirWritable()),
                    new KeyValuePair<string, string>("下载目录剩余空间", DescribeOutDirFreeSpace()),
                    // 2026-11-22：介质/落盘入包。
                    new KeyValuePair<string, string>("下载目录磁盘介质", DescribeOutDirMedia()),
                    new KeyValuePair<string, string>("落盘方式", DescribeStorageModeChoice()),
                    // 2026-11-01（B）：根目录框已删，改述历史残留。
                    new KeyValuePair<string, string>("历史分片残留目录",
                        _settings.PartsDirsKnown != null && _settings.PartsDirsKnown.Count > 0
                            ? string.Join("；", _settings.PartsDirsKnown)
                            : "(无)"),
                    new KeyValuePair<string, string>("自动清理", _settings.AutoClean ? "开" : "关"),
                    new KeyValuePair<string, string>("使用系统代理", _settings.UseSystemProxy ? "开" : "关"),
                    new KeyValuePair<string, string>("主题", _settings.Theme.ToString()),
                    new KeyValuePair<string, string>("已登录", string.IsNullOrEmpty(_settings.Who) ? "否" : "是"),
                    new KeyValuePair<string, string>("单任务线程上限（每任务独立，最高 2048）",
                        ThreadAllocator.DefaultBudget.ToString()),
                };

                // 🚨2026-10-26：原仅「已登录」，单网盘时代。
                info.Add(new KeyValuePair<string, string>("当前网盘",
                    IsLoggedInAny ? PanUrlParser.DisplayNameOf(_panAccount.ActiveKind) : "(未登录)"));
                info.Add(new KeyValuePair<string, string>("当前模式", ShareMode ? "分享链接" : "我的网盘"));
                foreach (var k in new[] { PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                    PanKind.C139, PanKind.Pan115, PanKind.Tianyi, PanKind.PikPak })
                {
                    string state;
                    try
                    {
                        bool live = PanIsLive(k);
                        bool cred = HasPanCredential(k);
                        int count = AccountStore.LoadAll(k).Count;
                        state = (live ? "在线" : (cred ? "有凭证" : "未登录"))
                                + " · 账号 " + count + " 个";
                    }
                    catch (Exception ex)
                    {
                        state = "(读取失败: " + ex.Message + ")";
                    }
                    info.Add(new KeyValuePair<string, string>(
                        PanUrlParser.DisplayNameOf(k), state));
                }

                // 2026-12-04：现场快照，补日志所缺状态。
                info.Add(new KeyValuePair<string, string>("资源快照", DiagProbe.DescribeResources()));
                string slow = DiagProbe.DescribeRecentSlowOps();
                info.Add(new KeyValuePair<string, string>("最近慢操作",
                    string.IsNullOrEmpty(slow) ? "(无)" : slow.TrimStart('；')));

                try
                {
                    int index = 0;
                    foreach (var t in _tasks)
                    {
                        if (index >= 30) break;
                        if (t == null) continue;

                        // 2026-12-28：多任务总览列全部任务（最多 30 条），不再只列 interesting。
                        index++;
                        info.Add(new KeyValuePair<string, string>(
                            "任务现场 " + index.ToString("00"),
                            string.Format("{0} | {1} | {2} | {3}/{4} | {5}/s | 设置 {6} | 连接 {7} | 阶段 {8} | {9}",
                                t.Name, t.PanGroup, t.State,
                                Util.FormatSize(t.Done), Util.FormatSize(t.Total),
                                Util.FormatSize((long)t.Speed),
                                t.Job != null ? t.Job.Threads : 0,
                                t.ActiveConnections,
                                string.IsNullOrEmpty(t.Phase) ? "-" : t.Phase,
                                string.IsNullOrEmpty(t.Error) ? "(无)" : t.Error)));
                    }
                }
                catch
                {
                    // 现场尽量采集，失败少几条。
                }

                // 🚨2026-12-07：GeZi.log 入包；runtime.log 仅界面文本，验证码/换链细节只在此；脱敏归 DiagnosticsPack。
                string detailLog = null;
                try
                {
                    var tail = LogStore.LoadTail(5000);
                    if (tail != null && tail.Count > 0)
                        detailLog = string.Join(System.Environment.NewLine, tail);
                }
                catch
                {
                    // 读不到少 detail.log。
                }

                string path = DiagnosticsPack.Create(dlg.FileName, "鸽子下载 GeZi", version, logText, info, detailLog);
                LogDetail("诊断包已导出: " + path);
            }
            catch (Exception ex)
            {
                LogDetail("导出诊断包失败: " + ex.Message);
            }
        }

        /// <summary>诊断包用：下载目录当前是否可写，失败时带具体原因。</summary>
        private string DescribeOutDirWritable()
        {
            try
            {
                string why;
                bool ok = Util.IsWritable(_settings != null ? _settings.OutDir : null, out why);
                return ok ? "是" : "否（" + (string.IsNullOrEmpty(why) ? "未知原因" : why) + "）";
            }
            catch (Exception ex)
            {
                return "(探测失败: " + ex.Message + ")";
            }
        }

        /// <summary>诊断包用：下载目录所在磁盘的可用空间。</summary>
        private string DescribeOutDirFreeSpace()
        {
            try
            {
                string dir = _settings != null ? _settings.OutDir : null;
                if (string.IsNullOrEmpty(dir)) return "(下载目录未设置)";
                string root = Path.GetPathRoot(Path.GetFullPath(dir));
                if (string.IsNullOrEmpty(root)) return "(无法识别盘符)";
                var di = new DriveInfo(root);
                if (!di.IsReady) return "(磁盘未就绪)";
                return "可用 " + Util.FormatSize(di.AvailableFreeSpace) + " / 总 " + Util.FormatSize(di.TotalSize);
            }
            catch (Exception ex)
            {
                return "(探测失败: " + ex.Message + ")";
            }
        }

        /// <summary>诊断包用：下载目录的磁盘介质一句话（含 USB 总线判定）。</summary>
        private string DescribeOutDirMedia()
        {
            try
            {
                string dir = _settings?.OutDir;
                if (string.IsNullOrEmpty(dir)) return "(下载目录未设置)";

                var kind = DiskMedia.DetectForPath(dir);
                bool usb = DiskMedia.IsUsbAttached(dir);
                return DiskMedia.Describe(kind) + (usb ? "，走 USB 总线" : "");
            }
            catch (Exception ex)
            {
                return "(探测失败: " + ex.Message + ")";
            }
        }

        /// <summary>诊断包用：落盘方式当前是「自动」还是「用户固定」、以及最终会走哪个。</summary>
        private string DescribeStorageModeChoice()
        {
            try
            {
                // 2026-11-22：顺序写下架，恒共写。
                return "共写（先按大小预分配、分段写入；落盘方式已无其它选项）";
            }
            catch (Exception ex)
            {
                return "(读取失败: " + ex.Message + ")";
            }
        }

        /// <summary>把「会等网络 / 扫磁盘」的按钮统一置灰，避免请求期间被重复触发。</summary>
        /// <remarks>
        /// ⚠️ 会**跳过正在显示加载态的按钮** —— 那些按钮由 <see cref="BeginBusy"/> 自己管，
        /// 它们要保持原色（加载态要看得清），不能被这里按成 0.45 透明度的"禁用"样子。
        /// </remarks>
        private void SetBusy(bool busy)
        {
            foreach (var b in new[] { _downloadPage.ParseBtn, _downloadPage.DownloadSelBtn, _downloadPage.DownloadAllBtn,
                                      _downloadPage.DriveRefreshBtn, _downloadPage.DriveUpBtn, _downloadPage.FetchLinksBtn })
            {
                if (b == null) continue;
                // 可终止态须可点（SetBusy外不影响IsEnabled）。
                if (_busyButtons.Contains(b)) continue;
                b.IsEnabled = !busy;
            }
        }

        /// <summary>进入加载态前的原始 Content，退出时原样还原（含图标等复杂内容）。</summary>
        private readonly Dictionary<Button, object> _busySavedContent = new Dictionary<Button, object>();

        /// <summary>取一个计时基准，配合 用。</summary>
        private static long BusyClock()
        {
            return DiagClock.GetTimestamp();
        }

        /// <summary>把按钮切成「加载中」：内容换成 小转圈 + 短文案，并阻止重复点击。</summary>
        /// <returns>false = 该按钮已在加载中，本次点击应**直接丢弃**。</returns>
        /// <remarks>
        /// ⚠️ 这里**故意不动 IsEnabled**：按钮样式在 IsEnabled=False 时会把底色压到
        /// 0.45 透明度，那样加载态看起来是"被禁用"而不是"在忙"，转圈也会一起变淡。
        /// 所以改用 `IsHitTestVisible=false` 挡鼠标 + `_busyButtons` 挡键盘（焦点在按钮上
        /// 按空格仍会触发 Click，靠集合兜住）。同时 <see cref="SetBusy"/> 会跳过它。
        /// </remarks>
        private bool BeginBusy(Button btn, string busyText)
        {
            return BeginBusy(btn, busyText, cancelable: false);
        }

        /// <summary>把按钮切成「加载中」（可终止版）。</summary>
        /// <param name="cancelable">true = **保持按钮可点**，用于"入队"这类可能长时间卡住的流程 —— 再点一次即触发终止（见 ）。</param>
        private bool BeginBusy(Button btn, string busyText, bool cancelable)
        {
            if (btn == null) return true;                 // 没有按钮就只当普通执行
            if (_busyButtons.Contains(btn)) return false; // 已在加载 → 拒绝重入

            _busyButtons.Add(btn);
            _busySavedContent[btn] = btn.Content;
            // 冻结最小宽度。
            if (btn.ActualWidth > 0)
                btn.MinWidth = Math.Max(btn.MinWidth, btn.ActualWidth);
            btn.Content = UiBusy.BuildContent(busyText, btn);
            // 可终止仍可点；普通态挡重入。
            btn.IsHitTestVisible = cancelable;
            return true;
        }

        /// <summary>退出加载态、还原按钮内容（并保证加载态至少显示了 ）。</summary>
        private async Task EndBusyAsync(Button btn, long startedTicks)
        {
            if (btn == null) return;

            long elapsedMs = (DiagClock.GetTimestamp() - startedTicks) * 1000L / DiagClock.Frequency;
            int remain = MinBusyMs - (int)elapsedMs;
            if (remain > 0)
                await Task.Delay(remain);

            if (_busySavedContent.TryGetValue(btn, out var saved))
                btn.Content = saved;
            _busySavedContent.Remove(btn);
            _busyButtons.Remove(btn);
            // 还原后可点（含临时收回）。
            btn.IsHitTestVisible = true;
        }

        /// <summary>造一个"小转圈"（缺口圆弧 + 无限旋转）。</summary>
        private static ShapePath MakeSpinner()
        {
            return UiBusy.MakeSpinner();
        }

        /// <summary>窗口不可见（藏在托盘）时用托盘气泡报一句；窗口可见时不弹 —— 界面上本来就能看到结果，再弹气泡是重复打扰。</summary>
        private void NotifyIfHidden(string title, string text)
        {
            try
            {
                if (IsVisible) return;
                _tray?.ShowBalloon(title, text);
            }
            catch
            {
                // _tray 空操作且自带 catch；失败少气泡。
            }
        }

        /// <summary>列表底部那行提示：还有没加载完的就说清楚。</summary>
        private void UpdateDirMoreHint()
        {
            // 删「已显示 N 项」提示，分页保留。
            if (_downloadPage.FileMoreHint != null) _downloadPage.FileMoreHint.Visibility = Visibility.Collapsed;
        }

        /// <summary>把分配结果写进日志（只在"不是所有任务都一样"时打，避免刷屏）。</summary>
        private void LogAllocation(int[] threads)
        {
            if (threads == null || threads.Length <= 1) return;
            bool uniform = true;
            for (int i = 1; i < threads.Length; i++)
                if (threads[i] != threads[0]) { uniform = false; break; }
            if (uniform)
            {
                LogDetail(string.Format("本批 {0} 个文件，每个 {1} 路并发。",
                    threads.Length, threads[0]));
                return;
            }
            var sb = new StringBuilder();
            for (int i = 0; i < threads.Length && i < 12; i++)
            {
                if (i > 0) sb.Append('、');
                sb.Append(threads[i]);
            }
            if (threads.Length > 12) sb.Append("…");
            LogDetail(string.Format(
                "已按网盘设置分配并发（每任务独立，最高 {0}）：{1} —— 实际活跃流由自适应控制器按吞吐/重传/内存调整。",
                DownloadConnBudget, sb));
        }

        private void OnDiagnostics(DiagnosticsSnapshot snap)
        {
            if (snap == null) return;
            // 须先封送 UI。
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action<DiagnosticsSnapshot>(OnDiagnostics), snap);
                return;
            }
            try
            {
                string key = string.IsNullOrEmpty(snap.Name) ? "(未命名)" : snap.Name;
                _diagLatest[key] = snap;

                // 匹配键用完整路径。
                TaskItem hit = null;
                foreach (var t in _tasks)
                {
                    if (t == null || t.Job == null) continue;
                    if (!string.IsNullOrEmpty(snap.Dest)
                        && string.Equals(t.Job.Dest, snap.Dest, StringComparison.OrdinalIgnoreCase))
                    {
                        hit = t;
                        break;
                    }
                }
                if (hit == null && !string.IsNullOrEmpty(snap.Name))
                {
                    foreach (var t in _tasks)
                    {
                        if (t != null && t.Name == snap.Name) { hit = t; break; }
                    }
                }
                if (hit != null)
                {
                    hit.ActiveConnections = snap.ActiveConnections;
                    hit.WorkerCount = snap.WorkerCount;
                    // 快照停滞即永久记一次。
                    if (snap.Stalled) hit.StalledOnce = true;
                }
            }
            catch
            {
                // ActiveConnections/WorkerCount下次覆盖。
            }
        }

        // 2026-11-02：诊断面板已删。



        // ---- 播放器探测 ----

        /// <summary>刷新设置页的播放器状态文案（同步版，供启动阶段调用）。</summary>
        private void RefreshPlayerStatus()
        {
            ApplyPlayerStatus(PlayerLocator.Find());
            // 2026-12-06：还看下载盘类型。
            RefreshPlayerHddMask();
        }

        /// <summary>下载目录在机械盘上时，把播放器卡整块做「不可用」处理。</summary>
        private void RefreshPlayerHddMask()
        {
            if (_settingsPage == null) return;
            if (_settingsPage.PlayerHddVeil == null || _settingsPage.PlayerHddHint == null || _settingsPage.PlayerCardContent == null) return;
            try
            {
                string dir = (_settings != null ? _settings.OutDir : null ?? "").Trim();
                if (dir.Length == 0) dir = EffectiveOutDir();

                // 原判 Hdd，Unknown 不遮；
                bool hdd = GeZi.DownloadEngine.Storage.DiskMedia.TreatsAsHdd(dir);

                _settingsPage.PlayerHddVeil.Visibility = hdd ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
                _settingsPage.PlayerHddHint.Visibility = hdd ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
                if (hdd)
                {
                    _settingsPage.PlayerCardContent.Opacity = 0.35;
                    var blur = _settingsPage.PlayerCardContent.Effect as System.Windows.Media.Effects.BlurEffect;
                    if (blur == null)
                    {
                        blur = new System.Windows.Media.Effects.BlurEffect
                        {
                            KernelType = System.Windows.Media.Effects.KernelType.Gaussian,
                            Radius = 6,
                        };
                        _settingsPage.PlayerCardContent.Effect = blur;
                    }
                    blur.Radius = 6;
                }
                else
                {
                    _settingsPage.PlayerCardContent.Opacity = 1.0;
                    _settingsPage.PlayerCardContent.Effect = null;
                }
            }
            catch
            {
                // 显示层：探测失败按可用，勿封播放器。
            }
        }

        /// <summary>把探测结果落到 UI —— 纯 UI 操作，必须在 UI 线程调用。</summary>
        /// <remarks>
        /// 🚨 2026-11-04 播放器卡重做后，状态拆成三个控件：
        ///   · <c>_settingsPage.PlayerStatusText</c> —— 一句结论（「VLC 已就绪」/「未检测到 VLC」）；
        ///   · <c>_settingsPage.PlayerPathText</c>  —— 路径或补充说明（一行灰字，超长省略号）；
        ///   · <c>_settingsPage.PlayerStatusDot</c> —— 状态圆点（绿=可用，橙=降级）。
        /// 旧版把「结论 + 路径 + 长篇解释」全塞进一个 TextBlock，字号一样、读起来是一坨。
        /// </remarks>
        private void ApplyPlayerStatus(PlayerLocator.Player p)
        {
            try
            {
                if (p == null)
                {
                    // 🚨仅提 VLC（2026-10-04）：余者未适配。
                    _settingsPage.PlayerStatusText.Text = "未检测到 VLC";
                    if (_settingsPage.PlayerPathText != null)
                    {
                        // 2026-12-20（用户）：这句太长，压成一行。
                        _settingsPage.PlayerPathText.Text = "装好 VLC 才能边下边看";
                        _settingsPage.PlayerPathText.ToolTip = _settingsPage.PlayerPathText.Text;
                    }
                    if (_settingsPage.PlayerStatusDot != null)
                    {
                        _settingsPage.PlayerStatusDot.SetResourceReference(
                            System.Windows.Shapes.Shape.FillProperty, "WarningBrush");
                    }
                    if (_settingsPage.PlayerStatusBadge != null)
                    {
                        _settingsPage.PlayerStatusBadge.SetResourceReference(
                            Border.BackgroundProperty, "WarningLightBrush");
                    }
                    _settingsPage.GetVlcBtn.Visibility = System.Windows.Visibility.Visible;
                    if (_settingsPage.PlayerVersionBadge != null) _settingsPage.PlayerVersionBadge.Visibility = System.Windows.Visibility.Collapsed;
                }
                else
                {
                    _settingsPage.PlayerStatusText.Text = "VLC 已就绪";
                    if (_settingsPage.PlayerPathText != null)
                    {
                        _settingsPage.PlayerPathText.Text = p.ExePath ?? "";
                        _settingsPage.PlayerPathText.ToolTip = p.ExePath;
                    }
                    if (_settingsPage.PlayerStatusDot != null)
                    {
                        _settingsPage.PlayerStatusDot.SetResourceReference(
                            System.Windows.Shapes.Shape.FillProperty, "SuccessBrush");
                    }
                    if (_settingsPage.PlayerStatusBadge != null)
                    {
                        _settingsPage.PlayerStatusBadge.SetResourceReference(
                            Border.BackgroundProperty, "SurfaceSunkenBrush");
                    }
                    _settingsPage.GetVlcBtn.Visibility = System.Windows.Visibility.Collapsed;
                    // 2026-12-25：标题行右侧显示 VLC 版本徽章（读 exe 文件版本，取前三段）。
                    if (_settingsPage.PlayerVersionBadge != null && _settingsPage.PlayerVersionText != null)
                    {
                        try
                        {
                            var vi = System.Diagnostics.FileVersionInfo.GetVersionInfo(p.ExePath);
                            // ⚠️ VLC 的 ProductVersion 是逗号分隔的「3,0,24,0」，优先用 FileVersion（3.0.24）。
                            string ver = (vi.FileVersion ?? vi.ProductVersion ?? "").Trim().Replace(',', '.');
                            int cut = ver.IndexOfAny(new[] { ' ', '-', '+' });
                            if (cut > 0) ver = ver.Substring(0, cut);
                            var parts = ver.Split('.');
                            if (parts.Length > 3) ver = parts[0] + "." + parts[1] + "." + parts[2];
                            if (string.IsNullOrEmpty(ver))
                            {
                                _settingsPage.PlayerVersionBadge.Visibility = System.Windows.Visibility.Collapsed;
                            }
                            else
                            {
                                _settingsPage.PlayerVersionText.Text = "VLC " + ver;
                                _settingsPage.PlayerVersionBadge.Visibility = System.Windows.Visibility.Visible;
                            }
                        }
                        catch
                        {
                            _settingsPage.PlayerVersionBadge.Visibility = System.Windows.Visibility.Collapsed;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (_settingsPage.PlayerStatusText != null) _settingsPage.PlayerStatusText.Text = "检测播放器失败";
                if (_settingsPage.PlayerVersionBadge != null) _settingsPage.PlayerVersionBadge.Visibility = System.Windows.Visibility.Collapsed;
                if (_settingsPage.PlayerPathText != null)
                {
                    _settingsPage.PlayerPathText.Text = ex.Message;
                    _settingsPage.PlayerPathText.ToolTip = ex.Message;
                }
                if (_settingsPage.PlayerStatusDot != null)
                {
                    _settingsPage.PlayerStatusDot.SetResourceReference(
                        System.Windows.Shapes.Shape.FillProperty, "DangerBrush");
                }
                if (_settingsPage.PlayerStatusBadge != null)
                {
                    _settingsPage.PlayerStatusBadge.SetResourceReference(
                        Border.BackgroundProperty, "DangerLightBrush");
                }
            }
        }

        /// <summary>把 传入的色值字符串解析成**跟随主题**的画刷。</summary>
        private System.Windows.Media.Brush ResolveStatusBrush(string colorHex)
        {
            string token = null;
            if (!string.IsNullOrEmpty(colorHex))
            {
                string h = colorHex.TrimStart('#').ToUpperInvariant();
                if (h == "333" || h == "333333" || h == "1F2430") token = "TextSecondaryBrush";
                else if (h == "1B6FB8" || h == "4F6BED") token = "PrimaryBrush";
                else if (h == "C0392B" || h == "EF4444") token = "DangerBrush";
                else if (h == "2E7D32" || h == "10B981") token = "SuccessBrush";
            }

            if (token != null)
            {
                var b = TryFindResource(token) as System.Windows.Media.Brush;
                if (b != null) return b;
            }

            try
            {
                var c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter
                    .ConvertFromString(colorHex);
                return new System.Windows.Media.SolidColorBrush(c);
            }
            catch
            {
                // 失败落 TextPrimaryBrush，仍可读。
            }

            return (TryFindResource("TextPrimaryBrush") as System.Windows.Media.Brush)
                   ?? System.Windows.Media.Brushes.Black;
        }

        /// <summary>按文案与颜色推断该用哪个状态图标。</summary>
        private static System.Windows.Media.Geometry PickStatusIcon(
            string text, string colorHex, out System.Windows.Media.Brush brush)
        {
            text = text ?? "";
            bool bad = colorHex != null &&
                       (colorHex.IndexOf("C0392B", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        colorHex.IndexOf("EF4444", StringComparison.OrdinalIgnoreCase) >= 0);
            bool good = colorHex != null &&
                        (colorHex.IndexOf("2E7D32", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         colorHex.IndexOf("10B981", StringComparison.OrdinalIgnoreCase) >= 0);

            bool pending = text.Contains("正在") || text.Contains("等待") ||
                           text.Contains("请用") || text.Contains("获取二维码");

            string key;
            if (good || text.Contains("成功")) { key = "IconCheckCircle"; }
            else if (bad || text.Contains("失败") || text.Contains("失效") || text.Contains("超时"))
            { key = "IconXCircle"; }
            else if (pending) { key = "IconClock"; }
            else if (text.Contains("已扫码") || text.Contains("已确认")) { key = "IconCheck"; }
            else { key = "IconInfo"; }

            brush = (System.Windows.Media.Brush)System.Windows.Application.Current
                .FindResource(good ? "SuccessBrush" : (bad ? "DangerBrush" : "TextSecondaryBrush"));
            return (System.Windows.Media.Geometry)System.Windows.Application.Current.FindResource(key);
        }
    }
}
