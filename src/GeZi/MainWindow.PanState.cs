// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// MainWindow partial（拆分自 MainWindow.Tasks.cs）：登录页状态、网盘切换、容量与会话校验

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
        /// <summary>「当前状态」卡里正在使用那家网盘的昵称与容量（只有当前那行显示容量）。</summary>
        private string _loginNick = "";
        private PanKind _loginNickKind = PanKind.Quark;

        private long _loginUsed;

        private long _loginTotal;

        /// <summary>同步「登录」页里的网盘状态列表（与侧栏账号卡同源，避免两处状态不一致）。</summary>
        /// <param name="kind">这个昵称/容量**属于哪家网盘**。</param>
        private void SyncLoginPageState(string nick, long used, long total, PanKind? kind = null)
        {
            bool hasUi = _loginPage != null && _loginPage.PanStateList != null;
            if (hasUi)
            {
                // 登录/续期/登出/切换后把设置页的凭证输入框同步成最新值（避免保存设置时把旧值写回）。
                try { SyncCredentialBoxesFromSettings(); } catch { /* 设置页输入框未建好时跳过；保存时按差异判断不会覆盖凭证。 */ }
                // ⚠️须挂此处，非仅 LoadSettingsToUi。
                RefreshPanCards();
                // 四家切换条随账号状态。
                RefreshDrivePanTabs();
            }
            // 🚨延后 2.5 秒再验。
            if (!_panAccount.PanLiveDone && !_panAccount.PanLiveValidating && !_panAccount.PanLiveScheduled)
            {
                _panAccount.PanLiveScheduled = true;
                Dispatcher.BeginInvoke(new Action(async () =>
                {
                    // 2026-12-06：2.5 秒→300ms；四家并发后高峰已无。
                    try { await Task.Delay(300); } catch { /* Task.Delay 没有取消令牌，正常不会抛；即便被取消，下一行仍会按守卫决定是否校验。 */ }
                    _panAccount.PanLiveScheduled = false;
                    if (!_panAccount.PanLiveDone && !_panAccount.PanLiveValidating)
                        ValidatePanSessionsAsync();
                }));
            }

            // 上次崩溃残留临时转存，登录就绪后补删；自带双闸门，重复无碍。
            if (IsLoggedInAny)
                Dispatcher.BeginInvoke(new Action(async () =>
                {
                    // 2026-12-20：有未完成任务就**不清扫**。
                    // 中转副本正是续传要复用的那份，清掉等于逼下次续传重新转存。
                    bool hasPending;
                    try
                    {
                        var pend = HistoryStore.GetPending();
                        hasPending = pend != null && pend.Count > 0;
                    }
                    catch
                    {
                        // 读不出就按「有」处理：宁可不清理，也不要删掉可能还在用的副本。
                        hasPending = true;
                    }
                    if (hasPending)
                    {
                        LogDetail("登录态刷新：存在未完成任务，暂不清理网盘中转副本（保留以便续传复用）");
                        return;
                    }
                    await SweepStaleStoredAsync();
                    // 迅雷中转文件夹：旧版重复转存留下的 (1)(2)(3) 在这里一次清掉（无活任务才清）。
                    await SweepXunleiTempFolderAsync();
                    // 139/天翼/PikPak/115 旧版根目录 GeZi临时转存_<guid>：统一迁到 GeZi 后清掉遗留。
                    await SweepLegacyTempFoldersAsync();
                }));
            // 显式网盘；缺省 ActiveKind。
            PanKind slot = kind.HasValue ? kind.Value : _panAccount.ActiveKind;
            string cleanNick = nick ?? "";
            if (!string.IsNullOrEmpty(cleanNick) && AccountStore.IsNickFromOtherPan(slot, cleanNick))
                cleanNick = "";
            _loginNick = cleanNick;
            _loginNickKind = slot;
            // 🚨昵称须记到本家槽位。
            if (!string.IsNullOrEmpty(cleanNick) && IsLoggedInAny)
                _panAccount.PanNick[slot] = cleanNick;
            _loginUsed = used;
            _loginTotal = total;
            // 🚨2026-12-20：登录/登出/删号后必须**立刻**变状态。
            // 这里原来不带 force，300ms 节流会把关键帧吞掉 ——
            if (hasUi) RefreshPanStateList(force: true);
        }

        /// <summary>重建「当前状态」卡：四家网盘各占一行，各自显示自己的昵称与凭证状态。</summary>
        /// <summary>切换「当前状态」卡右上角的「正在验证登录态…」提示（旋转圈 + 文案）。</summary>
        private void SetPanStateBusy(bool busy)
        {
            if (_loginPage == null || _loginPage.PanStateBusyHint == null || _loginPage.PanStateBusySpinner == null)
                return;

            try
            {
                if (!busy)
                {
                    _loginPage.PanStateBusyHint.Visibility = Visibility.Collapsed;
                    if (_loginPage.PanStateBusySpin != null)
                        _loginPage.PanStateBusySpin.BeginAnimation(RotateTransform.AngleProperty, null);
                    return;
                }

                _loginPage.PanStateBusyHint.Visibility = Visibility.Visible;
                if (_loginPage.PanStateBusySpin == null)
                    return;

                // 30°/帧。
                var spin = new DoubleAnimation
                {
                    From = 0,
                    To = 360,
                    Duration = new Duration(TimeSpan.FromSeconds(1)),
                    RepeatBehavior = RepeatBehavior.Forever,
                };
                _loginPage.PanStateBusySpin.BeginAnimation(RotateTransform.AngleProperty, spin);
            }
            catch
            {
                // 忙态仅提示；失败不影响 ValidatePanSessionsAsync。
            }
        }

        /// <summary>「当前状态」卡上次重建时刻（用于切换/刷新合并，避免频繁读盘重建）。</summary>
        private DateTime _panStateLastRebuildUtc = DateTime.MinValue;

        /// <summary>「当前状态」四行的账号档案缓存。</summary>
        private readonly Dictionary<PanKind, AccountProfile> _panStateAccountCache
            = new Dictionary<PanKind, AccountProfile>();

        private DateTime _panStateAccountCacheUtc = DateTime.MinValue;

        private void RefreshPanStateList(bool force = false)
        {
            if (_loginPage == null || _loginPage.PanStateList == null)
                return;
            // 🚨2026-11-07：切页三处刷新300ms合并；force=true用于关键帧（SyncLoginPageState）。
            DateTime nowUtc = DateTime.UtcNow;
            if (!force && (nowUtc - _panStateLastRebuildUtc) < TimeSpan.FromMilliseconds(300))
                return;
            _panStateLastRebuildUtc = nowUtc;
            try
            {
                _loginPage.PanStateList.Children.Clear();

                // 取本家最近档案（LoadAll 已排序）。
                var byPan = new Dictionary<PanKind, AccountProfile>();
                bool cacheFresh = !force
                    && _panStateAccountCacheUtc != DateTime.MinValue
                    && (nowUtc - _panStateAccountCacheUtc).TotalSeconds < 5;
                if (cacheFresh)
                {
                    foreach (var kv in _panStateAccountCache)
                        byPan[kv.Key] = kv.Value;
                }
                else
                {
                    try
                    {
                        // LoadAll(kind) 只开本家。
                        foreach (var k in new[]
                        {
                            PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                            PanKind.C139, PanKind.Pan115, PanKind.Tianyi, PanKind.PikPak,
                        })
                        {
                            var one = AccountStore.LoadAll(k);
                            if (one.Count > 0)
                                byPan[k] = one[0];
                        }
                    }
                    catch
                    {
                        // 读不到则byPan无它；BuildPanStateRow用HasPanCredential兜底。
                    }
                    _panStateAccountCache.Clear();
                    foreach (var kv in byPan)
                        _panStateAccountCache[kv.Key] = kv.Value;
                    _panStateAccountCacheUtc = nowUtc;
                }

                var kinds = new[]
                {
                    PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                    PanKind.C139, PanKind.Pan115, PanKind.Tianyi, PanKind.PikPak,
                };

                // 2026-12-26（用户：「左右两边中间应该加个竖线作为区分，还有左边应该是夸克 UC 阿里 迅雷」）：
                // 3 列 Grid：左列 4 家 / 竖线 / 右列 4 家。
                _loginPage.PanStateList.RowDefinitions.Clear();
                _loginPage.PanStateList.ColumnDefinitions.Clear();
                _loginPage.PanStateList.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                _loginPage.PanStateList.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                _loginPage.PanStateList.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                for (int r = 0; r < 4; r++)
                    _loginPage.PanStateList.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                for (int i = 0; i < kinds.Length; i++)
                {
                    AccountProfile acc;
                    byPan.TryGetValue(kinds[i], out acc);
                    int col = i < 4 ? 0 : 2;
                    int row = i < 4 ? i : i - 4;
                    var cell = BuildPanStateRow(kinds[i], acc, row == 3);
                    Grid.SetColumn(cell, col);
                    Grid.SetRow(cell, row);
                    _loginPage.PanStateList.Children.Add(cell);
                }

                var divider = new Border
                {
                    Width = 1,
                    Margin = new Thickness(12, 6, 12, 6),
                    Background = (Brush)(TryFindResource("BorderBrushSoft")
                        ?? new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xF0))),
                };
                Grid.SetColumn(divider, 1);
                Grid.SetRow(divider, 0);
                Grid.SetRowSpan(divider, 4);
                _loginPage.PanStateList.Children.Add(divider);
            }
            catch
            {
                // 状态卡每轮清空重建；失败最多部分；下次刷新重建。
            }
        }

        /// <summary>重建「我的网盘」上方的八家网盘切换条。</summary>
        /// <summary>「我的网盘」上方八个页签的引用（首次创建后只更新状态，不再重画）。</summary>
        private sealed class DriveTabEntry
        {
            public PanKind Kind;
            public Button Button;
            public TextBlock Label;
            public bool Active;
        }

        private readonly List<DriveTabEntry> _driveTabs = new List<DriveTabEntry>();

        private void RefreshDrivePanTabs()
        {
            if (_downloadPage.DrivePanTabs == null)
                return;
            try
            {
                var kindsFixed = new[]
                {
                    PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                    PanKind.C139, PanKind.Pan115, PanKind.Tianyi, PanKind.PikPak,
                };

                // 🚨2026-12-06：八页签只建一次。
                if (_driveTabs.Count == kindsFixed.Length)
                {
                    foreach (var entry in _driveTabs)
                    {
                        bool act = IsLoggedInAny && _panAccount.ActiveKind == entry.Kind;
                        bool cred = PanUsable(entry.Kind);
                        entry.Active = act;
                        entry.Label.FontWeight = act ? FontWeights.SemiBold : FontWeights.Normal;
                        entry.Label.SetResourceReference(TextBlock.ForegroundProperty,
                            act ? "TextPrimaryBrush" : "TextSecondaryBrush");
                        entry.Button.Opacity = (!cred && !act) ? 0.45 : 1.0;
                        // 🚨2026-12-06「四家无法点」：页签复用后须显式复位，
                        entry.Button.IsEnabled = true;
                        entry.Button.ToolTip = (!cred && !act) ? "还没登录这家网盘，点了会引导去登录" : null;
                    }
                    PlaceDrivePanThumb(_panThumbAnimate);
                    _panThumbAnimate = false;
                    return;
                }

                _downloadPage.DrivePanTabs.Children.Clear();
                _driveTabs.Clear();
                // hover 仅提亮字色。
                var tabStyle = TryFindResource("DrivePanTabButton") as Style;
                var kinds = new[]
                {
                    PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                    PanKind.C139, PanKind.Pan115, PanKind.Tianyi, PanKind.PikPak,
                };
                for (int i = 0; i < kinds.Length; i++)
                {
                    var kind = kinds[i];
                    bool active = IsLoggedInAny && _panAccount.ActiveKind == kind;
                    // 见 PanUsable。
                    bool hasCred = PanUsable(kind);

                    var stack = new StackPanel { Orientation = Orientation.Vertical };
                    var label = new TextBlock
                    {
                        Text = PanUrlParser.DisplayNameOf(kind),
                        FontSize = 12.5,
                        FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    };
                    label.SetResourceReference(TextBlock.ForegroundProperty,
                        active ? "TextPrimaryBrush" : "TextSecondaryBrush");
                    stack.Children.Add(label);

                    // 选中横条不自绘。
                    var underline = new Border
                    {
                        Height = 2,
                        CornerRadius = new CornerRadius(1),
                        Margin = new Thickness(0, 5, 0, 0),
                        Background = Brushes.Transparent,
                    };
                    stack.Children.Add(underline);

                    var btn = new Button
                    {
                        Content = stack,
                        Tag = kind.ToString(),
                        Style = tabStyle,
                        Padding = new Thickness(13, 6, 13, 3),
                        Margin = new Thickness(0, 0, 2, 0),
                    };
                    if (!hasCred && !active)
                    {
                        // 未登录家淡化（仍可点→登录页）。
                        btn.Opacity = 0.45;
                        btn.ToolTip = "还没登录这家网盘，点了会引导去登录";
                    }
                    // 故挂此处；绝不铺底色。
                    var entry = new DriveTabEntry { Kind = kind, Button = btn, Label = label, Active = active };
                    _driveTabs.Add(entry);
                    btn.MouseEnter += (s2, e2) =>
                        label.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                    btn.MouseLeave += (s2, e2) => label.SetResourceReference(TextBlock.ForegroundProperty,
                        entry.Active ? "TextPrimaryBrush" : "TextSecondaryBrush");
                    btn.Click += OnDrivePanTabClick;
                    _downloadPage.DrivePanTabs.Children.Add(btn);
                }

                // 入视觉树时 Width=0，须等布局；一次性 LayoutUpdated 后退订。
                EventHandler placeThumb = null;
                placeThumb = (s, ev) =>
                {
                    _downloadPage.DrivePanTabs.LayoutUpdated -= placeThumb;
                    // 切网盘走滑动；首次显示/登录变化直接落位。
                    PlaceDrivePanThumb(_panThumbAnimate);
                    _panThumbAnimate = false;
                };
                _downloadPage.DrivePanTabs.LayoutUpdated += placeThumb;
            }
            catch
            {
                // 每轮重建前清空；失败最多部分，下次登录变化或切页重建。
            }
        }

        /// <summary>把「我的网盘」切换条底下的滑块挪到当前选中那一家下面。</summary>
        private void PlaceDrivePanThumb(bool animate)
        {
            if (_downloadPage.DrivePanThumb == null || _downloadPage.DrivePanTabs == null) return;
            Button target = null;
            foreach (var child in _downloadPage.DrivePanTabs.Children)
            {
                var b = child as Button;
                if (b == null) continue;
                PanKind k;
                if (!Enum.TryParse(b.Tag as string, true, out k)) continue;
                if (IsLoggedInAny && _panAccount.ActiveKind == k) { target = b; break; }
            }
            if (target == null || target.ActualWidth <= 0)
            {
                _downloadPage.DrivePanThumb.Width = 0;
                return;
            }
            // 🚨滑块须覆全按钮，相邻相接。
            double x;
            try { x = target.TranslatePoint(new Point(0, 0), _downloadPage.DrivePanTabsRoot).X; }
            catch { return; }
            double w = target.ActualWidth;

            _downloadPage.DrivePanThumb.Width = w;
            if (!animate)
            {
                _downloadPage.DrivePanThumbShift.BeginAnimation(TranslateTransform.XProperty, null);
                _downloadPage.DrivePanThumbShift.X = x;
                return;
            }
            var anim = new DoubleAnimation
            {
                To = x,
                Duration = TimeSpan.FromMilliseconds(160),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            _downloadPage.DrivePanThumbShift.BeginAnimation(TranslateTransform.XProperty, anim);
        }

        /// <summary>点了「我的网盘」上方的某一家网盘：把当前账号切到那一家。</summary>
        private async void OnDrivePanTabClick(object sender, RoutedEventArgs e)
        {
            var fe = sender as FrameworkElement;
            PanKind kind;
            if (fe == null || !Enum.TryParse(fe.Tag as string, true, out kind))
                return;

            if (IsLoggedInAny && _panAccount.ActiveKind == kind)
            {
                // 已在本家：视为回根/重载。
                if (!ShareMode)
                {
                    ResetNav();
                    await LoadDirAsync("0");
                }
                return;
            }

            // 🚨2026-10-25「疯狂切误报未登录」：
            int seq = ++_panSwitchSeq;
            // 2027-01-01：切走前记住当前网盘目录；切换一开始就作废上一家仍在途的目录请求。
            RememberDriveNav();
            InvalidateDirLoad();

            // 此次重建滑块须滑过去（PlaceDrivePanThumb）。
            _panThumbAnimate = true;

            var btn = sender as Button;
            if (btn != null)
            {
                // ⚠️勿改 Content。
                btn.IsEnabled = false;
                btn.Opacity = 0.5;
            }

            // 串行化：并仅一切换，免互改 ActiveKind。
            // 2026-12-27：等待锁加超时——上一个网盘切换卡在网络时，不让其他网盘点击无限排队。
            bool entered = false;
            try
            {
                entered = await _panSwitchGate.WaitAsync(PanSwitchWaitTimeout);
            }
            catch (Exception ex)
            {
                LogDetail("切换网盘排队失败：" + ex.Message);
                RefreshDrivePanTabs();
                return;
            }
            if (!entered)
            {
                // 上一个切换还在跑：放弃本次点击并提示，不排队干等。
                if (btn != null)
                    btn.IsEnabled = true;
                if (seq == _panSwitchSeq)
                    RefreshDrivePanTabs();
                LogDetail("切换网盘等待超时（上一个切换仍在进行），已放弃本次点击");
                ShowIslandNotice("网盘切换中，请稍后再试");
                return;
            }

            bool ok = false;
            try
            {
                // 排队中又点别家→本次过期，放弃。
                if (seq != _panSwitchSeq)
                    return;

                ok = await SwitchToPanAsync(kind);
            }
            catch (Exception ex)
            {
                Log("切换网盘失败：" + ex.Message);
            }
            finally
            {
                _panSwitchGate.Release();
                // 🚨2026-12-06：无条件恢复本按钮。
                if (btn != null)
                    btn.IsEnabled = true;
                // 成功时等 ResetNav 清掉旧列表后再刷新页签，避免新页签下闪出上一家文件。
                if (seq == _panSwitchSeq && !ok)
                {
                    RefreshDrivePanTabs();
                    UpdateEmptyStates();
                }
            }

            // 被后续点击取代：作废，勿弹未登录。
            if (seq != _panSwitchSeq)
                return;

            if (ok)
            {
                // 🚨只写LastBrowsePanKind，勿碰ActivePanKind/Who/AvatarUrl。
                RememberBrowsePan(kind);

                // 2026-12-27：目录加载与容量刷新移到锁外——持锁期间只切指针，其他网盘点击不再排队等网络。
                if (!ShareMode)
                {
                    ResetNav();
                    RestoreDriveNav(kind);
                    RefreshDrivePanTabs();
                    await LoadDirAsync(_curFid);
                }
                else
                {
                    RefreshDrivePanTabs();
                }
                _ = RefreshCapacityAsync();

                // 🚨2026-10-25：容量仅启动查一次。
                if (PanTotalOf(kind) <= 0)
                {
                    await FillPanCapacityAsync(kind);
                    if (seq == _panSwitchSeq)
                        RefreshPanStateList();
                }
                return;
            }

            AppDialog.Show(this,
                "还没有登录 " + PanUrlParser.DisplayNameOf(kind) + " 账号。\n\n"
                + "请到「登录」页点该网盘的卡片登录，登录成功后这里就能直接切过来。",
                "还没登录", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        /// <summary>当前网盘凭证失效时，按「实测通过 → 已缓存 → 有凭证」顺序找一家还能用的网盘切过去。</summary>
        private async Task<bool> TrySwitchToSignedInPanAsync()
        {
            var order = new[]
            {
                PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                PanKind.C139, PanKind.Pan115, PanKind.Tianyi, PanKind.PikPak,
            };
            for (int pass = 0; pass < 3; pass++)
            {
                foreach (var kind in order)
                {
                    if (kind == _panAccount.ActiveKind)
                        continue;
                    if (_panAccount.PanNeedRenew.Contains(kind))
                        continue;
                    bool live;
                    if (_panAccount.PanLive.TryGetValue(kind, out live) && !live)
                        continue;
                    bool candidate = pass == 0 ? PanIsLive(kind)
                        : pass == 1 ? PanSignedIn(kind)
                        : PanUsable(kind);
                    if (!candidate)
                        continue;
                    try
                    {
                        if (await SwitchToPanAsync(kind))
                            return true;
                    }
                    catch (Exception ex)
                    {
                        LogDetail("自动切换 " + PanUrlParser.DisplayNameOf(kind) + " 失败：" + ex.Message);
                    }
                }
            }
            return false;
        }

        /// <summary>把当前账号切到指定网盘（优先用该网盘最近保存的账号，其次用配置里的凭证）。</summary>
        /// <returns>切换后是否确实是这家网盘在用。</returns>
        private async Task<bool> SwitchToPanAsync(PanKind kind)
        {
            if (IsLoggedInAny && _panAccount.ActiveKind == kind)
                return true;

            // 🚨2026-10-25「切网盘又重登
            // 2026-12-27：持锁期间只切指针，目录加载/容量刷新由调用方在锁外做（deferBrowse）。
            if (await ActivateCachedPanAsync(kind, deferBrowse: true))
                return IsLoggedInAny && _panAccount.ActiveKind == kind;

            // 校验改后台，失败才提示。
            if (await ActivateFromCredentialAsync(kind, deferBrowse: true))
                return IsLoggedInAny && _panAccount.ActiveKind == kind;

            // ① 优先本家主账号档案
            AccountProfile acc = null;
            try
            {
                var primary = AccountStore.GetPrimary((int)kind);
                if (primary != null && !string.IsNullOrWhiteSpace(primary.Cookie))
                    acc = primary;
            }
            catch
            {
                // acc=null 则由配置兜底。
            }

            if (acc != null)
            {
                if (LinkRoutePolicy.IsProviderKind(kind))
                    await ApplyProviderLoginAsync(kind, acc.Cookie, deferBrowse: true, keepPanNav: true);
                else
                    await ApplyLoginAsync(acc.Cookie, kind, deferBrowse: true, keepPanNav: true);
                if (IsLoggedInAny && _panAccount.ActiveKind == kind)
                    return true;
            }

            // ② 无档案→配置凭证兜底
            string cred;
            switch (kind)
            {
                case PanKind.Uc:
                    cred = _settings.UcCookie;
                    break;
                case PanKind.Aliyun:
                    cred = !string.IsNullOrWhiteSpace(_settings.AliyunRefreshToken)
                        ? "rt:" + _settings.AliyunRefreshToken
                        : (!string.IsNullOrWhiteSpace(_settings.AliyunAccessToken)
                            ? "at:" + _settings.AliyunAccessToken
                            : "");
                    break;
                case PanKind.Xunlei:
                    cred = _settings.XunleiPanToken;
                    break;
                case PanKind.C139:
                    cred = _settings.C139Cookie;
                    break;
                case PanKind.Pan115:
                    cred = _settings.Pan115Cookie;
                    break;
                case PanKind.Tianyi:
                    cred = _settings.TianyiCookie;
                    break;
                case PanKind.PikPak:
                    cred = _settings.PikPakRefreshToken;
                    break;
                default:
                    cred = _settings.Cookie;
                    break;
            }
            if (string.IsNullOrWhiteSpace(cred))
                return false;

            if (LinkRoutePolicy.IsProviderKind(kind))
                await ApplyProviderLoginAsync(kind, cred, deferBrowse: true, keepPanNav: true);
            else
                await ApplyLoginAsync(cred, kind, deferBrowse: true, keepPanNav: true);
            return IsLoggedInAny && _panAccount.ActiveKind == kind;
        }

        /// <summary>把激活用的凭证写回配置对应网盘的字段（只写该家，不动别家）。</summary>
        private void WriteCredentialBackToSettings(PanKind kind, string cred)
        {
            if (string.IsNullOrEmpty(cred))
                return;
            bool changed = false;
            switch (kind)
            {
                case PanKind.Quark:
                    if (!string.Equals(_settings.Cookie, cred, StringComparison.Ordinal)) { _settings.Cookie = cred; changed = true; }
                    break;
                case PanKind.Uc:
                    if (!string.Equals(_settings.UcCookie, cred, StringComparison.Ordinal)) { _settings.UcCookie = cred; changed = true; }
                    break;
                case PanKind.Aliyun:
                    {
                        string raw = cred;
                        if (raw.StartsWith("at:", StringComparison.Ordinal))
                        {
                            string at = raw.Substring(3);
                            if (!string.Equals(_settings.AliyunAccessToken, at, StringComparison.Ordinal)) { _settings.AliyunAccessToken = at; changed = true; }
                        }
                        else
                        {
                            string rt = raw.StartsWith("rt:", StringComparison.Ordinal) ? raw.Substring(3) : raw;
                            if (!string.Equals(_settings.AliyunRefreshToken, rt, StringComparison.Ordinal)) { _settings.AliyunRefreshToken = rt; changed = true; }
                        }
                    }
                    break;
                case PanKind.Xunlei:
                    {
                        string at, rt, sub, dev, cap, appRt;
                        if (XunleiProtocol.TryParseRecord(cred, out at, out rt, out sub, out dev, out cap, out appRt))
                        {
                            if (!string.IsNullOrEmpty(at) && !string.Equals(_settings.XunleiPanToken, at, StringComparison.Ordinal))
                            { _settings.XunleiPanToken = at; changed = true; }
                            if (!string.IsNullOrEmpty(rt) && !string.Equals(_settings.XunleiWebRefreshToken, rt, StringComparison.Ordinal))
                            { _settings.XunleiWebRefreshToken = rt; changed = true; }
                            if (!string.IsNullOrEmpty(appRt) && !string.Equals(_settings.XunleiRefreshToken, appRt, StringComparison.Ordinal))
                            { _settings.XunleiRefreshToken = appRt; changed = true; }
                            if (!string.IsNullOrEmpty(sub) && !string.Equals(_settings.XunleiWebSub, sub, StringComparison.Ordinal))
                            { _settings.XunleiWebSub = sub; changed = true; }
                            if (!string.IsNullOrEmpty(dev) && !string.Equals(_settings.XunleiWebDeviceId, dev, StringComparison.Ordinal))
                            { _settings.XunleiWebDeviceId = dev; changed = true; }
                            if (!string.IsNullOrEmpty(cap) && !string.Equals(_settings.XunleiCaptchaToken, cap, StringComparison.Ordinal))
                            { _settings.XunleiCaptchaToken = cap; changed = true; }
                        }
                        else if (cred.StartsWith("xlrt:", StringComparison.Ordinal))
                        {
                            string xlrt = cred.Substring(5);
                            if (!string.IsNullOrEmpty(xlrt))
                            {
                                if (string.Equals(xlrt, _settings.XunleiWebRefreshToken, StringComparison.Ordinal))
                                { /* 已是当前网页 refresh_token */ }
                                else if (!string.Equals(_settings.XunleiRefreshToken, xlrt, StringComparison.Ordinal))
                                { _settings.XunleiRefreshToken = xlrt; changed = true; }
                            }
                        }
                        else if (!string.Equals(_settings.XunleiPanToken, cred, StringComparison.Ordinal))
                        {
                            _settings.XunleiPanToken = cred;
                            changed = true;
                        }
                    }
                    break;
                case PanKind.C139:
                    if (!string.Equals(_settings.C139Cookie, cred, StringComparison.Ordinal)) { _settings.C139Cookie = cred; changed = true; }
                    break;
                case PanKind.Pan115:
                    if (!string.Equals(_settings.Pan115Cookie, cred, StringComparison.Ordinal)) { _settings.Pan115Cookie = cred; changed = true; }
                    break;
                case PanKind.Tianyi:
                    if (!string.Equals(_settings.TianyiCookie, cred, StringComparison.Ordinal)) { _settings.TianyiCookie = cred; changed = true; }
                    break;
                case PanKind.PikPak:
                    {
                        string rt = cred.StartsWith("pprt:", StringComparison.Ordinal)
                            || cred.StartsWith("ppw:", StringComparison.Ordinal) ? cred : "pprt:" + cred;
                        if (!string.Equals(_settings.PikPakRefreshToken, rt, StringComparison.Ordinal)) { _settings.PikPakRefreshToken = rt; changed = true; }
                    }
                    break;
            }
            if (changed)
            {
                _settings.ActivePanKind = (int)kind;
                try { SettingsStore.Save(_settings); } catch { /* 写盘失败只影响重启后；内存已更新，本次切换照常使用。 */ }
                try { SyncCredentialBoxesFromSettings(); } catch { /* 设置页输入框同步失败不影响切换。 */ }
            }
        }

        /// <summary>用**已保存的凭证**直接激活一家网盘，不发校验请求。</summary>
        /// <param name="deferBrowse">true = 只切指针，目录加载交给调用方在锁外做。</param>
        private async Task<bool> ActivateFromCredentialAsync(PanKind kind, bool deferBrowse = false)
        {
            string cred = PanCredentialFor(kind);
            if (string.IsNullOrWhiteSpace(cred))
                return false;

            // 2026-12-22：从账号库取到的凭证要写回配置对应字段——
            // 旧版直接激活成功但 _settings 里还是空/旧值，登录卡片就显示「未登录/凭证已保存」不一致。
            WriteCredentialBackToSettings(kind, cred);

            try
            {
                if (LinkRoutePolicy.ChannelOf(kind) == LinkChannel.QuarkLike)
                {
                    var client = new QuarkClient(cred, kind);
                    ParkCurrentPan();
                    _panAccount.Client = client;
                    _panAccount.OwnProvider = null;
                    _panAccount.ActiveKind = kind;
                    client.LoginExpired -= _cachedLoginExpiredHandler;
                    client.LoginExpired += _cachedLoginExpiredHandler;
                    client.CookieChanged -= _cachedCookieChangedHandler;
                    client.CookieChanged += _cachedCookieChangedHandler;
                    client.StartKeepAlive();
                    _panAccount.LoginExpired = false;
                }
                else
                {
                    // 阿里/迅雷走 CreateProviderFor（带极验验证码等旧逻辑）；
                    // 新四家凭证在 Settings 新字段里，用注册表直接建。
                    IPanProvider provider = (kind == PanKind.Aliyun || kind == PanKind.Xunlei)
                        ? CreateProviderFor(kind)
                        : CreateExtendedPanProvider(kind);
                    if (provider == null || !provider.IsLoggedIn)
                    {
                        try { provider?.Dispose(); } catch { /* 建出来但没有登录态的 provider 直接释放，下面回退到完整登录 */ }
                        return false;
                    }
                    ParkCurrentPan();
                    _panAccount.OwnProvider = provider;
                    _panAccount.Client = null;
                    _panAccount.ActiveKind = kind;
                    _panAccount.LoginExpired = false;
                }

                InvalidateAccountCaches(keepPanNav: true);
                UpdateAccountCard(PanAccountName(kind), 0, 0, kind);
                LogDetail("已切换到 " + PanUrlParser.DisplayNameOf(kind) + "（凭证直接激活，不等校验）");
                RememberBrowsePan(kind);

                if (!ShareMode && !deferBrowse)
                {
                    ResetNav();
                    await LoadDirAsync("0");
                }

                // 校验后台：失败仅提示，不阻塞。
                _ = ValidateAfterActivateAsync(kind);
                return true;
            }
            catch (Exception ex)
            {
                LogDetail("按凭证激活 " + PanUrlParser.DisplayNameOf(kind) + " 失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>切换后后台补一次校验（结果只影响「已过期」提示与昵称，不影响已经完成的切换）。</summary>
        private async Task ValidateAfterActivateAsync(PanKind kind)
        {
            try
            {
                var client = _panAccount.Client;
                var provider = _panAccount.OwnProvider;
                bool ok;
                string nick = "";
                string avatar = "";
                string accountKey = "";
                if (client != null && _panAccount.ActiveKind == kind)
                {
                    var r = await client.ValidateAsync();
                    ok = r.Item1;
                    nick = r.Item2;
                    avatar = client.AvatarUrl ?? "";
                    accountKey = client.AccountSig ?? "";
                }
                else if (provider != null && _panAccount.ActiveKind == kind)
                {
                    var r = await provider.ValidateAsync();
                    ok = r.Item1;
                    nick = r.Item2;
                    avatar = provider.AvatarUrl ?? "";
                    accountKey = provider.AccountId ?? "";
                }
                else
                {
                    return;
                }

                if (!ok)
                {
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                        ShowLoginExpired(PanUrlParser.DisplayNameOf(kind) + " 凭证可能已过期")));
                    return;
                }
                if (AccountStore.IsNickFromOtherPan(kind, nick))
                    nick = "";
                if (!string.IsNullOrEmpty(nick))
                {
                    _panAccount.PanNick[kind] = nick;
                    _panAccount.PanAvatar[kind] = avatar ?? "";
                    _panAccount.PanAccountKey[kind] = accountKey ?? "";
                    try
                    {
                        if (!string.Equals(nick, FallbackNick, StringComparison.Ordinal)
                            && !string.Equals(nick, "UC网盘用户", StringComparison.Ordinal))
                            AccountStore.UpdateNickByCookie((int)kind, PanCredentialFor(kind), nick, avatar);
                    }
                    catch
                    {
                        // 昵称/头像写回失败不影响切换后的校验结论。
                    }
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { RefreshPanCards(); } catch { /* 卡片刷新是派生显示，失败不影响校验结论 */ }
                    }));
                }
            }
            catch (Exception ex)
            {
                LogDetail("切换后校验失败：" + ex.Message);
            }
        }

        /// <summary>「当前状态」里的一格：网盘色点 + 名称 + 状态胶囊 + 副标题 + 「切换」。</summary>
        /// <param name="isLast">是否最后一行（2 列布局里最后两格）；非末行留 1px 底部分隔线。</param>
        private Border BuildPanStateRow(PanKind kind, AccountProfile acc, bool isLast)
        {
            bool active = IsLoggedInAny && _panAccount.ActiveKind == kind;
            // 可用/缓存活实例/当前激活=已登录。
            bool live = PanSignedIn(kind);
            bool expired = active && _panAccount.LoginExpired;
            // 2026-12-26：只有令牌型（阿里/迅雷/PikPak）才有真正的续期；Cookie 型 5 家没有续期机制，
            // 校验失败只标「登录已过期」并提示重新登录，不再显示「续期」按钮（点了会清会话重登反而登录不上）。
            bool tokenKind = GeZi.Core.Accounts.CredentialPolicies.IsTokenKind(kind);
            bool needRenew = _panAccount.PanNeedRenew.Contains(kind) && tokenKind;
            bool cookieExpired = _panAccount.PanNeedRenew.Contains(kind) && !tokenKind;
            bool canRenew = true;
            // 🚨昵称按网盘各取，勿用 _loginNick。
            string nick = PanLiveNick(kind);
            if (string.IsNullOrEmpty(nick) && acc != null)
                nick = PanAccountName(kind);
            if (string.IsNullOrEmpty(nick) && active && _loginNickKind == kind
                && _settings.ActivePanKind == (int)kind)
                nick = _loginNick;
            // ⚠️勿只看档案：凭证在配置。
            bool hasCred = acc != null || HasPanCredential(kind);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // 品牌色 8px 圆点。
            // 2026-12-20 用户要求：「当前状态」卡不要头像，头像只留在「账号列表」弹窗里。
            var dot = new Border
            {
                Width = 8,
                Height = 8,
                CornerRadius = new CornerRadius(4),
                Background = PanTintBrush(kind),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 12, 0),
            };
            Grid.SetColumn(dot, 0);
            grid.Children.Add(dot);

            // 首行：网盘名+状态胶囊
            var line1 = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            line1.Children.Add(new TextBlock
            {
                Text = PanUrlParser.DisplayNameOf(kind),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)(TryFindResource("TextPrimaryBrush")
                    ?? new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x1C))),
                VerticalAlignment = VerticalAlignment.Center,
            });

            string pillText;
            string pillColorKey;
            if (expired)
            {
                pillText = "登录已过期";
                pillColorKey = "DangerBrush";
            }
            else if (needRenew)
            {
                pillText = "需续期";
                pillColorKey = "CapacityMidBrush";
            }
            else if (cookieExpired)
            {
                pillText = "登录已过期";
                pillColorKey = "DangerBrush";
            }
            else if (active)
            {
                // 当前家另标「使用中」。
                pillText = "使用中";
                pillColorKey = "PrimaryBrush";
            }
            else if (live)
            {
                pillText = "已登录";
                pillColorKey = "SuccessBrush";
            }
            else if (hasCred)
            {
                pillText = "凭证已保存";
                pillColorKey = "CapacityMidBrush";
            }
            else
            {
                pillText = "未登录";
                pillColorKey = "TextTertiaryBrush";
            }
            var pillFg = (Brush)(TryFindResource(pillColorKey)
                ?? new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)));
            line1.Children.Add(new Border
            {
                Background = WithAlpha(pillFg, 0x1F),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 1, 6, 2),
                Margin = new Thickness(7, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = pillText,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = pillFg,
                },
            });

            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(line1);

            string sub;
            if (expired)
            {
                sub = "请到上方卡片重新登录";
            }
            else if (needRenew)
            {
                sub = "登录已过期，点右侧「续期」自动重新登录";
            }
            else if (cookieExpired)
            {
                sub = "登录已过期，请点上方卡片「登录账号」重新登录";
            }
            else if (live)
            {
                // ⚠️勿再拼「已登录」。
                sub = nick ?? "";

                // 容量八家皆显。
                long capUsed = PanUsedOf(kind);
                long capTotal = PanTotalOf(kind);
                if (capTotal <= 0 && active && _loginTotal > 0)
                {
                    capUsed = _loginUsed;
                    capTotal = _loginTotal;
                }
                if (capTotal > 0)
                    sub += (sub.Length > 0 ? "  ·  " : "")
                         + "已用 " + Util.FormatSize(capUsed)
                         + " / 共 " + Util.FormatSize(capTotal);
                // 当前家胶囊已写「使用中」，
            }
            else if (hasCred)
            {
                sub = string.IsNullOrEmpty(nick) ? "可直接使用" : nick;
            }
            else
            {
                // 八行恒定，右侧「切换」恒在。
                sub = "还没有登录，点上方卡片登录或右侧「切换」";
            }
            if (!string.IsNullOrEmpty(sub))
            {
                texts.Children.Add(new TextBlock
                {
                    Text = sub,
                    FontSize = 11,
                    Margin = new Thickness(0, 3, 0, 0),
                    Foreground = (Brush)(TryFindResource("TextSecondaryBrush")
                        ?? new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66))),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }
            Grid.SetColumn(texts, 1);
            grid.Children.Add(texts);

            // 🚨八行恒画「切换」。
            {
                var actions = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                };

                if (needRenew && canRenew)
                {
                    var renewStyle = TryFindResource("GhostButton") as Style;
                    var renewBtn = new Button
                    {
                        Content = "续期",
                        Padding = new Thickness(10, 3, 10, 3),
                        MinWidth = 48,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 6, 0),
                        Tag = kind.ToString(),
                    };
                    if (renewStyle != null)
                        renewBtn.Style = renewStyle;
                    renewBtn.Click += OnPanRenewClick;
                    actions.Children.Add(renewBtn);
                }

                // 2026-12-20：切换左边加一个「清理中转文件」图标，点开先确认再清。
                {
                    var cleanBtn = new Button
                    {
                        Width = 26,
                        Height = 24,
                        Padding = new Thickness(0),
                        Margin = new Thickness(0, 0, 6, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        Tag = kind.ToString(),
                        ToolTip = "清理这家网盘里由本程序转存的中转文件（不动你自己的文件）",
                    };
                    var cleanStyle = TryFindResource("GhostButton") as Style;
                    if (cleanStyle != null)
                        cleanBtn.Style = cleanStyle;
                    var trashIcon = TryFindResource("IconTrash") as Geometry;
                    if (trashIcon != null)
                    {
                        cleanBtn.Content = new System.Windows.Shapes.Path
                        {
                            Data = trashIcon,
                            Stretch = Stretch.Uniform,
                            Width = 12,
                            Height = 12,
                            Stroke = (Brush)(TryFindResource("TextSecondaryBrush")
                                ?? new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88))),
                            StrokeThickness = 1.4,
                            Fill = Brushes.Transparent,
                        };
                    }
                    else
                    {
                        cleanBtn.Content = "清";
                    }
                    cleanBtn.Click += OnPanCleanupClick;
                    actions.Children.Add(cleanBtn);
                }

                var switchBtn = new Button
                {
                    Content = "切换",
                    Padding = new Thickness(12, 3, 12, 3),
                    MinWidth = 54,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(10, 0, 0, 0),
                    Tag = kind.ToString(),
                };
                // 🎨2026-11-01（去 AI 味）：
                var ghostStyle = TryFindResource("GhostButton") as Style;
                if (ghostStyle != null)
                    switchBtn.Style = ghostStyle;
                switchBtn.Click += OnOpenAccounts;
                Grid.SetColumn(switchBtn, 2);
                // ⚠️勿删 FocusRing（键盘焦点）。
                switchBtn.Margin = new Thickness(0, 0, 4, 0);
                actions.Children.Add(switchBtn);
                Grid.SetColumn(actions, 2);
                grid.Children.Add(actions);
            }

            return new Border
            {
                // 🎨2026-11-01（更简约）：
                Background = Brushes.Transparent,
                BorderBrush = (Brush)(TryFindResource("BorderBrushSoft")
                    ?? new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xF0))),
                BorderThickness = new Thickness(0, 0, 0, isLast ? 0 : 1),
                Padding = new Thickness(2, 9, 14, 9),
                Child = grid,
            };
        }

    }
}
