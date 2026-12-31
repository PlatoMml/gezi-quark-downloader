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

        private void ShowHistoryPanel()
        {
            try
            {
                RebuildHistoryPanel(true);   // 每次打开都重建并全量复检：这中间可能又解析过新分享
                if (HistoryOverlay == null) return;
                HistoryOverlay.Visibility = Visibility.Visible;
                // 把焦点收到浮层自己身上：否则之后随手敲的字母会钻进底下那个**看不见的**
                // 链接框（把链接改脏），或者变成文件列表的首字母跳转。
                HistoryOverlay.Focus();
            }
            catch (Exception ex)
            {
                LogDetail("打开解析历史失败: " + ex.Message);
            }
        }

        /// <summary>解析历史面板右上角的关闭叉号。</summary>
        private void OnHistoryCloseClick(object sender, RoutedEventArgs e)
        {
            HideHistoryPanel();
        }

        private void HideHistoryPanel()
        {
            CancelHistoryProbe();
            _historyGen++;
            try { if (HistoryOverlay != null) HistoryOverlay.Visibility = Visibility.Collapsed; } catch { /* 收起历史面板只改 Visibility；面板没显示时这一步本来就无事可做，下次点开、按 Esc 或点遮罩都会再走同一条路径。 */ }
        }

        /// <summary>点遮罩（面板外的暗色区域）= 关闭。</summary>
        private void OnHistoryOverlayClick(object sender, MouseButtonEventArgs e)
        {
            HideHistoryPanel();
        }

        private void OnHistoryClearClick(object sender, RoutedEventArgs e)
        {
            try
            {
                HistoryStore.ClearShareHistory();
                RebuildHistoryPanel(true);
                Log("已清空解析历史。");
            }
            catch (Exception ex)
            {
                Log("清空解析历史失败: " + ex.Message);
            }
        }

        /// <summary>重建列表：分组标题 + 可点行（都动态生成，见 MakeHistoryRow）。</summary>
        private void RebuildHistoryPanel(bool recheck = true)
        {
            if (HistoryListPanel == null) return;
            HistoryListPanel.Children.Clear();
            _historyBadges.Clear();          // 行是重新造的，旧标签引用全部作废
            if (recheck)
            {
                CancelHistoryProbe();
                _historyVerdicts.Clear();
                _historyGen++;
            }

            var items = HistoryStore.GetShareHistory();
            if (HistoryCountText != null)
                HistoryCountText.Text = items.Count > 0 ? "共 " + items.Count + " 条" : "";

            if (items.Count == 0)
            {
                _historyItems = new List<ShareHistoryEntry>();
                _historyCursor = 0;
                _historyLastGroup = null;
                HistoryListPanel.Children.Add(new TextBlock
                {
                    Text = "还没有解析记录。\n解析过的分享会留在这里，下次点一下就能重新打开。",
                    Style = (Style)FindResource("HistoryEmptyText"),
                });
                return;
            }

            // 🚨 2026-11-01：改成**分批加载**（与目录列表的 RevealNextBatch 同一套思路）。
            _historyItems = items;
            _historyCursor = 0;
            _historyLastGroup = null;
            RevealNextHistoryBatch();

            // 每次打开都全量复检（含已标失效的）；流式铺行不阻塞，结论回来逐行更新徽标。
            if (recheck)
            {
                int probeGen = _historyGen;
                var cts = new CancellationTokenSource();
                _historyProbeCts = cts;
                _ = ProbeHistoryValidityAsync(probeGen, cts.Token);
            }
        }

        // ---------------- 解析历史：分批加载（2026-11-01） ----------------

        /// <summary>历史面板一次铺多少条（与目录列表的 DirRevealSize 同量级）。</summary>
        private const int HistoryRevealSize = 20;

        /// <summary>本次要铺的全部记录（ 每次重建时刷新）。</summary>
        private List<ShareHistoryEntry> _historyItems = new List<ShareHistoryEntry>();

        /// <summary>已经铺到第几条（游标）。</summary>
        private int _historyCursor;

        /// <summary>上一批最后一个分组标题 —— 跨批次续接，避免同一组出现两个标题。</summary>
        private string _historyLastGroup;

        /// <summary>把下一批记录追加到面板尾部（滚动到底部时由 调）。</summary>
        private void RevealNextHistoryBatch()
        {
            if (HistoryListPanel == null) return;
            if (_historyItems == null || _historyCursor >= _historyItems.Count) return;

            int from = _historyCursor;
            int to = Math.Min(from + HistoryRevealSize, _historyItems.Count);
            int stagger = 0;
            for (int i = from; i < to; i++)
            {
                var it = _historyItems[i];
                // 置顶的单独成组排在最前（GetShareHistory 已经把置顶的排到前面了）
                string g = it.Pinned ? "置顶" : HistoryGroupOf(it.Time);
                if (!string.Equals(g, _historyLastGroup, StringComparison.Ordinal))
                {
                    var label = new TextBlock
                    {
                        Text = g,
                        Style = (Style)FindResource("HistoryGroupLabel"),
                    };
                    UiMotion.StaggerInWhenVisible(label, stagger++);
                    HistoryListPanel.Children.Add(label);
                    _historyLastGroup = g;
                }
                var row = MakeHistoryRow(it);
                UiMotion.StaggerInWhenVisible(row as FrameworkElement, stagger++);
                HistoryListPanel.Children.Add(row);
            }
            _historyCursor = to;
        }

        /// <summary>历史面板滚动：快到底部时追加下一批。</summary>
        private void OnHistoryScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            // 只有纵向滚动范围/位置变化才关心，横向（不该出现）直接忽略。
            if (e.VerticalChange == 0 && e.ExtentHeightChange == 0) return;

            var sv = sender as ScrollViewer;
            if (sv == null) return;
            // 还没铺满一屏时 ExtentHeight 可能为 0，此时也允许继续铺（避免首屏就不加载）。
            if (sv.ScrollableHeight <= 0) { RevealNextHistoryBatch(); return; }

            double remain = sv.ExtentHeight - (sv.VerticalOffset + sv.ViewportHeight);
            if (remain <= 120) RevealNextHistoryBatch();
        }

        // ---------------- 解析历史：失效校验 ----------------

        /// <summary>pwd_id → 那一行的「已失效」标签（每次重建面板重填）。</summary>
        private readonly Dictionary<string, Border> _historyBadges = new Dictionary<string, Border>();

        /// <summary>面板重建代次：异步校验回来时代次变了就丢弃结果（行已经不在屏幕上了）。</summary>
        private int _historyGen;

        /// <summary>本轮打开面板后已经拿到的结论：PwdId → 1 有效 / 2 失效。</summary>
        private readonly Dictionary<string, int> _historyVerdicts = new Dictionary<string, int>();

        /// <summary>本轮探测的取消源：关闭面板/重开时取消，避免后台继续打接口。</summary>
        private CancellationTokenSource _historyProbeCts;

        private void CancelHistoryProbe()
        {
            var cts = _historyProbeCts;
            _historyProbeCts = null;
            if (cts == null) return;
            try { cts.Cancel(); } catch { /* 已取消/已释放，忽略。 */ }
        }

        /// <summary>校验解析历史里保存的链接**是否还有效**，失效的在行尾打「已失效」标签。</summary>
        private async Task ProbeHistoryValidityAsync(int gen, CancellationToken ct)
        {
            var todo = new List<ShareHistoryEntry>();
            foreach (var it in HistoryStore.GetShareHistory())
            {
                if (string.IsNullOrEmpty(it.PwdId)) continue;
                // 🚨 2026-11-15 去掉了「只探已经铺出来的行」的限制：
                if (it.PanKind < (int)PanKind.Quark || it.PanKind > (int)PanKind.PikPak) continue;
                // 2026-12-31：每次打开都全量复检（包括已标失效的），不再用 1 小时缓存跳过。
                todo.Add(it);
            }
            if (todo.Count == 0) return;

            // 同一家网盘共用一个临时客户端（复用 TLS 连接），别每条都 new 一个。
            var providers = new Dictionary<int, IPanProvider>();
            var verdicts = new Dictionary<string, int>();
            try
            {
                using (var gate = new SemaphoreSlim(3))
                {
                    var tasks = new List<Task>();
                    foreach (var it in todo)
                    {
                        var entry = it;
                        tasks.Add(Task.Run(async () =>
                        {
                            try { await gate.WaitAsync(ct).ConfigureAwait(false); }
                            catch (OperationCanceledException) { return; }
                            // 0 = 判断不了（网络问题，不落盘、不显示标签）；1 = 有效；2 = 失效。
                            int verdict = 0;
                            try
                            {
                                if (ct.IsCancellationRequested) return;
                                IPanProvider p;
                                lock (providers)
                                {
                                    if (!providers.TryGetValue(entry.PanKind, out p))
                                    {
                                        p = BuildProbeProvider((PanKind)entry.PanKind);
                                        providers[entry.PanKind] = p;
                                    }
                                }
                                if (p == null) return;

                                var shareRef = new PanShareRef
                                {
                                    Kind = (PanKind)entry.PanKind,
                                    ShareId = entry.PwdId,
                                    Passcode = entry.Passcode ?? "",
                                    StartFid = string.IsNullOrEmpty(entry.StartFid) ? "0" : entry.StartFid,
                                };

                                // 八家统一判据：只有服务端明确说分享被删/取消才判失效；
                                // 提取码错/缺、空目录、网络/限流/登录态一律不算失效。
                                verdict = await ProbeShareVerdictAsync(p, shareRef).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                return;
                            }
                            catch (QuarkApiException ex)
                            {
                                // 🚨🚨 2026-10-26 修「明明失效却不显示已失效」：
                                // 2026-12-04：可它同时带着 429/5xx/超时/401 —— 那几种不能再判失效
                                verdict = DeadShareVerdict(ex);
                            }
                            catch
                            {
                                // 剩下的才是真的网络问题（超时 / DNS / 断网 / TLS）。
                                // 这种情况不能算"失效"，否则断网时整列历史都会变红 —— 那是说谎。
                                verdict = 0;
                            }
                            finally
                            {
                                gate.Release();
                            }

                            if (verdict == 0 || ct.IsCancellationRequested) return;
                            lock (verdicts) verdicts[entry.PwdId] = verdict;

                            // 回到 UI 线程改标签：有效=收起旧红标，失效=点亮；代次变了说明面板已经重建，这一行作废。
                            try
                            {
                                // 用 `_ =` 丢掉 DispatcherOperation：它在 .NET 4.5+ 是可 await 的，
                                // 不丢弃的话编译器会报 CS4014（本项目要求 0 警告）。
                                _ = Dispatcher.BeginInvoke(new Action(() =>
                                {
                                    if (gen != _historyGen) return;
                                    _historyVerdicts[entry.PwdId] = verdict;
                                    Border b;
                                    if (_historyBadges.TryGetValue(entry.PwdId, out b) && b != null)
                                        b.Visibility = verdict == 2 ? Visibility.Visible : Visibility.Collapsed;
                                }));
                            }
                            catch
                            {
                                // 这是探测线程里点亮失效徽标的 BeginInvoke；代次 gen 已判过过期结果，窗口关闭时抛了也没有界面可更新，下次打开面板会重建徽标。
                            }
                        }));
                    }
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }

                // 一次探测得出的一批结论统一落盘（只写一次 state.json）。
                // 落盘之后重开面板/重启软件都能立刻看到「已失效」，不用再等网络。
                if (verdicts.Count > 0)
                {
                    try { HistoryStore.SetShareValidity(verdicts); } catch { /* HistoryStore.SetShareValidity 内部整段 try/catch（含 Load/Save），异常到不了这里；结论已显示在面板上，落盘失败下次打开会重新探测。 */ }
                }
            }
            finally
            {
                foreach (var kv in providers)
                {
                    if (kv.Value == null) continue;
                    try { kv.Value.Dispose(); } catch { /* 探测用的临时 provider 只是尽释放义务；Dispose 抛了也没有待回滚的状态，未释放的 HttpClient 最终由进程回收。 */ }
                }
            }
        }

        /// <summary>给「解析历史失效探测」造一个该网盘的临时客户端。</summary>
        private IPanProvider BuildProbeProvider(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Quark:
                    {
                        // 匿名可探：Cookie 空也造一个（QuarkSession 不会因为 Cookie 空而报错）。
                        string cookie = PanCredentialFor(PanKind.Quark) ?? "";
                        return new QuarkProviderAdapter(new QuarkClient(cookie, PanKind.Quark), ownsClient: true);
                    }
                case PanKind.Uc:
                    {
                        string cookie = PanCredentialFor(PanKind.Uc) ?? "";
                        return new QuarkProviderAdapter(new QuarkClient(cookie, PanKind.Uc), ownsClient: true);
                    }
                case PanKind.Aliyun:
                    {
                        // 2026-12-26：账号库优先（凭证只在账号库时旧版拿空串返回 null，历史探测跳过）。
                        string raw = PanCredentialFor(PanKind.Aliyun) ?? "";
                        string at = raw.StartsWith("at:", StringComparison.Ordinal) ? raw.Substring(3) : "";
                        string rt = raw.StartsWith("at:", StringComparison.Ordinal)
                            ? ""
                            : (raw.StartsWith("rt:", StringComparison.Ordinal) ? raw.Substring(3) : raw);
                        if (string.IsNullOrWhiteSpace(at) && string.IsNullOrWhiteSpace(rt)) return null;
                        return string.IsNullOrWhiteSpace(at)
                            ? new AliyunClient(rt, null, null, null,
                                _settings.AliyunDeviceId, _settings.AliyunDevicePrivateKey)
                            : new AliyunClient(null, null, null, at,
                                _settings.AliyunDeviceId, _settings.AliyunDevicePrivateKey);
                    }
                case PanKind.Xunlei:
                    {
                        // 2026-12-26：账号库优先；打包记录（xlrec:）取其中的 access_token。
                        string raw = PanCredentialFor(PanKind.Xunlei) ?? "";
                        string token = raw;
                        string recAt, recRt, recSub, recDev, recCap, recAppRt;
                        if (XunleiProtocol.TryParseRecord(raw, out recAt, out recRt, out recSub, out recDev, out recCap, out recAppRt))
                            token = recAt ?? "";
                        else if (raw.StartsWith("xlrt:", StringComparison.Ordinal))
                            token = "";
                        if (string.IsNullOrWhiteSpace(token)) return null;
                        string webRt = !string.IsNullOrEmpty(recRt)
                            ? recRt : _settings.XunleiWebRefreshToken;
                        string dev = !string.IsNullOrEmpty(recDev)
                            ? recDev : _settings.XunleiDeviceId;
                        string cap = !string.IsNullOrEmpty(recCap)
                            ? recCap : _settings.XunleiCaptchaToken;
                        string appRt = !string.IsNullOrEmpty(recAppRt)
                            ? recAppRt : _settings.XunleiRefreshToken;
                        return AttachXunleiCaptcha(
                            new XunleiClient(token, cap, null,
                                dev,
                                null, appRt, webRt,
                                EnsureXunleiAppDeviceId()));
                    }
                case PanKind.C139:
                case PanKind.Tianyi:
                case PanKind.PikPak:
                case PanKind.Pan115:
                    {
                        // 需要登录态才能探：凭证空就不探（与阿里/迅雷同规矩）。
                        // 凭证取 PanCredentialFor（账号库主账号优先），经注册表建 provider。
                        if (string.IsNullOrWhiteSpace(PanCredentialFor(kind))) return null;
                        return CreateExtendedPanProvider(kind);
                    }
                default:
                    return null;
            }
        }

        // ---------------- 下载历史 ----------------

        /// <summary>「下载历史」：用最简单的窗口列出记录，支持打开/定位/清空。</summary>
        internal void OnOpenHistory(object sender, RoutedEventArgs e)
        {
            var win = new Window
            {
                Title = "下载历史",
                Owner = this,
            };
            DialogChrome.StyleWindow(win, 760, 520);
            // 整窗一色，并且**跟软件主界面同一个底色**（AppBg）。
            DialogChrome.SetWindowSurface(win, "DialogBgBrush", "BorderBrushStrong");

            var grid = DialogChrome.DialogRoot();
            grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // 标题已画在自绘标题栏里（2026-10-26），内容区不再重复。
            var bar = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            bar.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = GridLength.Auto });
            var countText = new TextBlock
            {
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };
            countText.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
            var ghostStyle = TryFindResource("GhostButton") as Style;
            var clearBtn = new Button { Content = "清空记录", Style = ghostStyle };
            var clearDanger = TryFindResource("DangerBrush") as Brush;
            if (clearDanger != null) clearBtn.Foreground = clearDanger;
            System.Windows.Controls.Grid.SetColumn(countText, 0);
            System.Windows.Controls.Grid.SetColumn(clearBtn, 1);
            bar.Children.Add(countText);
            bar.Children.Add(clearBtn);
            System.Windows.Controls.Grid.SetRow(bar, 0);
            grid.Children.Add(bar);

            // 不画卡片边框：一条 1px 分隔线就够交代「工具栏 / 列表」的结构。
            var divider = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 8) };
            divider.SetResourceReference(Border.BackgroundProperty, "BorderBrushSoft");
            System.Windows.Controls.Grid.SetRow(divider, 1);
            grid.Children.Add(divider);

            var list = DialogChrome.StyledList();
            list.FontSize = 12;
            list.Padding = new Thickness(0);
            // 行自己带圆角底 + 悬停/选中反馈：PlainListRow 只把内容原样摆上去，
            // 没有 hover、没有选中态，整列看着像静态日志。
            list.ItemContainerStyle = BuildHistoryRowStyle();
            System.Windows.Controls.Grid.SetRow(list, 2);
            grid.Children.Add(list);

            // "2026-10-25 17:53:36   [失败]   0 B   《你的名字》.jpg"
            var records = new List<HistoryRecord>();

            // 2026-11-01：改成分批追加（与解析历史、目录列表同一套思路）。
            const int HistoryBatch = 30;
            int revealed = 0;

            Action revealMore = () =>
            {
                int to = Math.Min(revealed + HistoryBatch, records.Count);
                for (int i = revealed; i < to; i++)
                {
                    var row = BuildHistoryRow(records[i]);
                    UiMotion.StaggerInWhenVisible(row as FrameworkElement, i - revealed);
                    list.Items.Add(row);
                }
                revealed = to;
            };

            Action reload = () =>
            {
                records = HistoryStore.GetHistory();
                countText.Text = "共 " + records.Count + " 条记录";
                list.Items.Clear();
                revealed = 0;
                if (records.Count == 0)
                {
                    var empty = new TextBlock
                    {
                        Text = "还没有下载记录",
                        FontSize = 12,
                        Margin = new Thickness(16, 18, 16, 18),
                        HorizontalAlignment = HorizontalAlignment.Center,
                    };
                    empty.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
                    list.Items.Add(empty);
                    return;
                }
                revealMore();
            };

            // 滚到底部时追加下一批（阈值 3 条行高，滚动才连续）。
            list.AddHandler(System.Windows.Controls.ScrollViewer.ScrollChangedEvent,
                new System.Windows.Controls.ScrollChangedEventHandler((s2, e2) =>
                {
                    if (e2.VerticalChange == 0 && e2.ExtentHeightChange == 0) return;
                    if (revealed >= records.Count) return;
                    var sv = e2.OriginalSource as System.Windows.Controls.ScrollViewer;
                    if (sv == null) return;
                    if (sv.ScrollableHeight <= 0) { revealMore(); return; }
                    if (sv.ExtentHeight - (sv.VerticalOffset + sv.ViewportHeight) <= 90)
                        revealMore();
                }));

            reload();

            clearBtn.Click += (s2, e2) =>
            {
                var ans = AppDialog.Show(win,
                    "确定清空全部下载记录吗？（不会删除磁盘上的文件）",
                    "清空记录", MessageBoxButton.YesNo, MessageBoxImage.Question,
                    MessageBoxResult.No);
                if (ans != MessageBoxResult.Yes) return;
                HistoryStore.ClearHistory();
                reload();
                Log("已清空下载历史");
            };

            win.Content = grid;
            win.ShowDialog();
        }

        // PartsDirsKnown 字段本身**必须保留**：AllPartsRoots() 仍靠它扫老目录残留。
    }
}
