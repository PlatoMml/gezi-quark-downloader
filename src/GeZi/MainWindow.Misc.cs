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

        /// <summary>当前账号的容量（总 / 已用）。</summary>
        private async Task<(long total, long used)> OwnCapacityAsync()
        {
            if (OwnIsQuarkLike)
                return await _panAccount.Client.GetCapacityAsync().ConfigureAwait(true);

            if (_panAccount.OwnProvider == null)
                return (0, 0);
            var space = await _panAccount.OwnProvider.GetSpaceAsync().ConfigureAwait(true);
            PersistProviderToken();      // 取容量会换 access_token，可能轮换 refresh_token
            return space == null ? (0, 0) : (space.Total, space.Used);
        }


        /// <summary>主窗消息钩子，处理两条消息： · ：另一个实例请我把窗口拉起来； · ：剪贴板内容变了 （只在设置里开着「剪贴板自动解析」时才注册，见 ）。</summary>
        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == App.WmActivateMain)
            {
                RestoreFromTray();
                handled = true;
            }
            else if (msg == NativeMethods.WM_CLIPBOARDUPDATE)
            {
                // ⚠️ 不置 handled：这是系统的广播性质通知，本程序只是订阅者之一，
                //    没有理由把它吃掉（也避免将来其它组件想接同一条消息时被拦）。
                OnClipboardChanged();
            }
            return IntPtr.Zero;
        }


        protected override void OnClosed(EventArgs e)
        {
            try { _logFlushTimer?.Stop(); } catch { /* 退出路径停日志刷新定时器；停不掉最多多跑一次空回调，进程随即结束。 */ }
            // 小贴士的 45 秒轮换定时器：主窗生命周期等于进程，这里停掉只是让退出更干净
            // （托盘常驻路径下窗口不关，不受影响）。
            try { _tipTimer?.Stop(); } catch { /* 退出路径停小贴士轮换；停不掉只会多跑一次空回调 */ }
            try { _sleepGuardTimer?.Stop(); } catch { /* 退出路径停睡眠守护定时器；后面 SleepGuard.Release() 是独立的，仍会把「阻止睡眠」交还系统。 */ }
            // 释放保活。其实进程退出时线程级状态会自动释放，这里显式写更清楚，
            // 也避免"关窗后进程还活着"的路径（如托盘常驻）把保活留着。
            try { SleepGuard.Release(); } catch { }
            try { _panAccount.Client?.StopKeepAlive(); } catch { /* StopKeepAlive 失败只让后台保活线程晚一点结束；进程退出时线程与连接由系统一并回收。 */ }
            // 多网盘客户端：不释放会留下未关闭的 HttpClient 与连接池
            try { _share.Provider?.Dispose(); _share.Provider = null; } catch { }
            // ⚠️ 托盘图标必须释放：不释放的话进程退出后图标会留在通知区，
            //    鼠标划过去才消失（最经典的托盘 bug）。
            try { _tray?.Dispose(); _tray = null; } catch { }
            try { _mini?.Shutdown(); } catch { /* 小窗 Shutdown 只停它自己的定时器与集合事件，失败不影响主窗关闭与 Application.Shutdown。 */ }
            // 摘掉剪贴板监听：进程退出时系统也会回收这条注册，但显式摘掉更干净，
            // 且与 SourceInitialized 里的注册成对出现（窗口在托盘常驻期间一直持有它）。
            try
            {
                if (_clipboardHookHwnd != IntPtr.Zero)
                {
                    NativeMethods.RemoveClipboardFormatListener(_clipboardHookHwnd);
                    _clipboardHookHwnd = IntPtr.Zero;
                }
            }
            catch
            {
                // 进程退出时系统会回收 WM_CLIPBOARDUPDATE 注册；这里显式摘是为了与 SourceInitialized 的注册成对出现，失败无残留。
            }
            base.OnClosed(e);
        }


        // ---------------- 解析历史面板（2026-10-09） ----------------

        /// <summary>窗口级按键。**目前只处理 Esc**（关闭浮层面板）。</summary>
        private void OnMainKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape) return;
            // 🚨 2026-11-15 就地改名（解析历史 / 收藏夹里名字原地变输入框）：
            // 窗口比输入框**先**收到 Esc —— 所以必须在这里拦下来，
            if (InlineNameEditor.AnyEditing)
            {
                e.Handled = true;
                return;
            }
            // 🚨 2026-11-15 收藏夹也写了「按 Esc 关闭」，所以两个面板都要认 Esc。
            //   先判收藏夹：它叠在解析历史上层开着的话，先关最上面那个。
            if (FavoriteOpen)
            {
                HideFavoritePanel();
                e.Handled = true;
                return;
            }
            if (!HistoryOpen) return;
            HideHistoryPanel();
            e.Handled = true;
        }


        /// <summary>文件列表的左键点击策略（在 PreviewMouseLeftButtonDown / 隧道阶段统一裁决）： · **Shift+点击 = 离散多选**（只切换点中的这一项），**不做连选**； · **Ctrl+点击 …</summary>
        internal void OnListPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            var mods = Keyboard.Modifiers;
            var item = FindListBoxItem(e.OriginalSource as DependencyObject);
            if (item == null)
                return;   // 点在空白处：交给默认处理（清空选择）

            // ① Shift+点击 = 离散多选（只切换点中的这一项）
            if ((mods & ModifierKeys.Shift) != 0)
            {
                e.Handled = true;                    // 关键：阻止 WPF 的"连选"
                item.IsSelected = !item.IsSelected;
                try { item.Focus(); } catch { /* 选中态已在上一行改好，Focus 只是把键盘操作接到这一行；聚焦失败不影响选择结果。 */ }
                return;
            }

            // ② Ctrl+点击 = **按用户要求关掉**（原来它是"切换单项"）。
            if ((mods & ModifierKeys.Control) != 0)
            {
                e.Handled = true;
                var lb = sender as ListBox;
                if (lb != null) lb.SelectedItems.Clear();
                item.IsSelected = true;
                try { item.Focus(); } catch { /* 同一段逻辑：SelectedItems 已清空并选中本行，Focus 失败只影响键盘焦点。 */ }
                return;
            }

            // 🚨 原版（第三方分支 v2.4）这里是「单击文件夹 = 直接进入」，
        }


        /// <summary>从鼠标命中的可视元素往上找 ListBoxItem。</summary>
        private static ListBoxItem FindListBoxItem(DependencyObject d)
        {
            while (d != null)
            {
                if (d is ListBoxItem it) return it;
                d = System.Windows.Media.VisualTreeHelper.GetParent(d);
            }
            return null;
        }


        /// <summary>工具栏按钮的「图标 + 文字」内容（与 XAML 里手写的结构一致）。</summary>
        private UIElement BuildToolIconText(string iconKey, string text, double strokeThickness)
        {
            var geo = TryFindResource(iconKey) as System.Windows.Media.Geometry;
            var path = new ShapePath
            {
                Data = geo,
                Stretch = Stretch.Uniform,
                Width = 12,
                Height = 12,
                VerticalAlignment = VerticalAlignment.Center,
                StrokeThickness = strokeThickness,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
            };
            var brush = TryFindResource("TextSecondaryBrush") as Brush;
            if (brush != null) path.Stroke = brush;

            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(path);
            sp.Children.Add(new TextBlock
            {
                Text = text,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
            return sp;
        }


        internal void OnClearDone(object sender, RoutedEventArgs e)
        {
            for (int i = _tasks.Count - 1; i >= 0; i--)
            {
                var s = _tasks[i].State;
                // 含 Cancelling：用户点了取消就说明不想要它了，
                // 不该逼他等下载器慢慢退出之后才能清掉。
                if (s == JobState.Completed || s == JobState.Failed
                    || s == JobState.Cancelled || s == JobState.Cancelling
                    || s == JobState.Skipped)
                    RemoveTaskRowAt(i);
            }
            SyncPending();
            UpdatePauseAllButton(force: true);
        }


        /// <summary>从右键菜单的动作里取出**要操作的全部任务**。</summary>
        private List<TaskItem> TasksFromMenu(object sender)
        {
            var list = _tasksPage.TaskList.SelectedItems.OfType<TaskItem>().ToList();
            if (list.Count > 0) return list;
            var one = (sender as System.Windows.Controls.MenuItem)?.Tag as TaskItem;
            return one != null ? new List<TaskItem> { one } : new List<TaskItem>();
        }


        /// <summary>从右键菜单的动作里取出目标任务：优先用选中的，回退按钮 Tag。</summary>
        private TaskItem TaskFromMenu(object sender)
        {
            return (_tasksPage.TaskList.SelectedItem as TaskItem)
                   ?? ((sender as System.Windows.Controls.MenuItem)?.Tag as TaskItem);
        }


        // ⚠️ 2026-11-01（用户要求）：RemoveTaskRecord(TaskItem) 已删除。


        /// <summary>删除本地文件的一轮尝试（删分片路径 + 目标文件 + 占用兜底）。</summary>
        private void DeleteRound(string dest, out int deleted, out int delayed, List<string> failed)
        {
            deleted = 0;
            delayed = 0;

            // 分片目录 + 续传元数据的清理。
            try
            {
                string fragDir = dest + GeZi.DownloadEngine.Storage.FragmentMergeStorage.PartsDirSuffix;
                if (Directory.Exists(fragDir))
                {
                    Directory.Delete(fragDir, true);
                    deleted++;
                }
            }
            catch (Exception ex)
            {
                failed.Add(dest + " 临时分片目录 — " + ex.Message);
            }

            try
            {
                string resumeFile = dest + ".geziresume";
                if (File.Exists(resumeFile))
                {
                    File.Delete(resumeFile);
                    deleted++;
                }
            }
            catch (Exception ex)
            {
                // 🚨 2026-11-06：原来这里 catch{} 静默吞掉，
                // 必须登记失败，让 DeleteLocalFiles 继续重试。
                failed.Add(dest + ".geziresume — " + ex.Message);
            }

            foreach (string p in PartsPaths.EnumeratePartialPaths(dest, AllPartsRoots()))
            {
                try
                {
                    if (Directory.Exists(p))
                    {
                        Directory.Delete(p, true);
                        deleted++;
                    }
                    else if (File.Exists(p))
                    {
                        File.Delete(p);
                        deleted++;
                    }
                }
                catch (Exception ex) { failed.Add(p + " — " + ex.Message); }
            }

            // 目标文件本身
            try
            {
                if (File.Exists(dest))
                {
                    File.Delete(dest);
                    deleted++;
                }
            }
            catch (IOException)
            {
                // 被占用（播放器/预览）：登记重启后删除，比直接失败体验好得多。
                if (NativeMethods.MoveFileEx(dest, null, NativeMethods.MOVEFILE_DELAY_UNTIL_REBOOT))
                    delayed++;
                else
                    failed.Add(dest + " — 被其他程序占用，且登记重启删除失败（可能需要管理员权限）");
            }
            catch (Exception ex) { failed.Add(dest + " — " + ex.Message); }
        }


        /// <summary>「重新检测」—— 探测播放器。</summary>
        /// <remarks>
        /// ⚠️ 必须异步：<see cref="PlayerLocator.Find"/> 除了读注册表、查几个固定路径，
        /// 还会**遍历整个 PATH** 逐个 <c>File.Exists</c>。PATH 里只要有一个网络路径，
        /// 这一步就会卡好几秒 —— 原来是同步调用，等于把整个窗口冻住（点哪都没反应）。
        /// 现在把探测丢到后台线程，按钮就地显示「检测中」+ 转圈。
        /// </remarks>
        internal async void OnRecheckPlayer(object sender, RoutedEventArgs e)
        {
            long t0 = BusyClock();
            if (!BeginBusy(_settingsPage.RecheckPlayerBtn, "检测中")) return;
            try
            {
                // 用户可能刚装/刚卸 VLC：清掉探测缓存再找，并让任务行的「播放」按钮跟着变。
                PlayerLocator.Invalidate();
                LibVlc.Invalidate();
                try { foreach (var t in _tasks) t.RaiseCanPlayChanged(); } catch { }

                PlayerLocator.Player p;
                try
                {
                    p = await Task.Run(() => PlayerLocator.Find());
                }
                catch (Exception ex)
                {
                    // 🚨 2026-11-04：播放器卡拆成「结论 + 路径 + 圆点」三个控件后，
                    // 失败分支不能再只写 _settingsPage.PlayerStatusText（那样圆点还停在旧颜色）。
                    ApplyPlayerStatus(null);
                    if (_settingsPage.PlayerPathText != null)
                    {
                        _settingsPage.PlayerPathText.Text = "检测失败：" + ex.Message;
                        _settingsPage.PlayerPathText.ToolTip = _settingsPage.PlayerPathText.Text;
                    }
                    return;
                }
                ApplyPlayerStatus(p);
            }
            finally
            {
                await EndBusyAsync(_settingsPage.RecheckPlayerBtn, t0);
            }
        }


        internal void OnGetVlc(object sender, RoutedEventArgs e)
        {
            const string url = "https://www.videolan.org/vlc/";
            // 都失败就**弹窗**给用户，并把网址原文显示出来供复制 —— Log 里
            if (!ShellLaunch.OpenUrl(url))
            {
                Log("打不开浏览器，请手动访问：" + url);
                AppDialog.Show(this,
                    "无法启动浏览器。\n\n请手动复制下方地址到浏览器打开：\n\n" + url,
                    "需要手动打开",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Information);
            }
        }


        static MainWindow()
        {
            // 防止"改了核心常量却忘了改 UI 档位"这类不一致再次发生。
            int last = ThreadPresets[ThreadPresets.Length - 1];
            if (last != ConcurrencyCap)
            {
                throw new InvalidOperationException(
                    "并发档位与核心层上限不一致：档位最高 " + last +
                    "，核心上限 " + ConcurrencyCap +
                    "。请同步修改 ThreadPresets 与 XAML 的 ComboBoxItem。");
            }
        }




        /// <summary>应用设置变更。 曾经的实现是无条件 Dispose + new。</summary>
        /// <summary>实际生效的「同时下载任务数」。</summary>
        private int EffectiveConcurrentTasks()
        {
            int user = _settings != null ? _settings.ConcurrentTasks : 3;
            if (user < 1) user = 1;
            if (user > 3) user = 3;

            string dir = _settings != null ? _settings.OutDir : null;
            try
            {
                if (!string.IsNullOrEmpty(dir)
                    && GeZi.DownloadEngine.Storage.DiskMedia.TreatsAsHdd(dir))
                    return 1;
            }
            catch
            {
                // 盘型探测抛异常（罕见）：宁可按机械盘压到 1，也不并发灌一块来路不明的盘
                return 1;
            }
            return user;
        }


        private void RecreateScheduler()
        {
            // 连接上限现在由下载引擎 / QuarkSession 各自显式设定，
            if (_batchRunning)
            {
                // 正在下载：绝不触碰现有 scheduler，避免上面描述的两种事故。
                Log("并发数已保存，将在下一批下载生效（当前批次正在运行，不打断）。");
                return;
            }

            // 空闲：安全地重建
            try { _scheduler?.Dispose(); } catch { }
            _scheduler = new DownloadScheduler(EffectiveConcurrentTasks());
            _scheduler.Log = LogFromWorker;
            _scheduler.Diagnostics = OnDiagnostics;
            ApplyFusionSettingsToScheduler();
        }


        /// <summary>把「落盘方式」等融合引擎相关设置推给调度器。</summary>
        private void ApplyFusionSettingsToScheduler()
        {
            if (_scheduler == null) return;
            // 🚨🚨 2026-11-03：恢复「让用户选落盘方式」（用户明确要求）。
            // 顺序写从未启用过，第一次开放给用户时必须自己实测续传 + MD5。
            _scheduler.FusionStorageMode = null;
            // 0 = 用 SequentialFileStorage 的默认窗口（32 MB）。
            _scheduler.FusionSequentialWindowBytes = 0;
            // 机械盘连接上限：用户可以自己调（设置页「机械盘连接上限」）。
            // 调度器只在 DiskMedia 判定为 HDD 时才用它，固态盘不受影响。
            _scheduler.HddMaxConcurrency = _settings.HddMaxConcurrency;
        }


        /// <summary>把轮询结果翻译成给用户看的过期/失败说明（未识别的码原样展示，不吞信息）。</summary>
        private static string DescribeExpired(QrPollResult r)
        {
            if (r.Status == -1)
                return "扫码超时，二维码可能已失效。";
            if (!string.IsNullOrEmpty(r.Message))
                return "二维码已失效（" + r.Message + "）。";
            return "二维码已失效。";
        }


        /// <summary>取**真实**的账号昵称与头像（登录时、手动刷新时共用这一份）。</summary>
        private async Task<(bool valid, string nick, string avatar)> ResolveAccountInfoAsync(
            QuarkClient client, string cookie,
            bool? knownValid = null, string knownNick = null, bool forceRefresh = false)
        {
            // 外层（ApplyLoginAsync）刚刚已经调过一次 ValidateAsync，这里再调一次等于
            // 白多一次网络往返（实测每次 0.5~1.5 秒，夸克 account/info 还要走 WAF 兜底）。
            bool valid;
            string nick;
            if (knownValid.HasValue)
            {
                valid = knownValid.Value;
                nick = knownNick;
            }
            else
            {
                var r = await client.ValidateAsync();
                valid = r.Item1;
                nick = r.Item2;
            }
            if (!valid) return (false, null, null);

            // 手动刷新（forceRefresh=true）必须真去拿，否则用户改了昵称/头像看不到变化。
            // ⚠️ 2026-12-30：缓存必须按网盘隔离。旧版用全局 _settings.Who/AvatarUrl/WhoAccountKey，
            // 登录阿里后全局 Who 变成「阿里云盘」，再切回夸克会命中这份全局缓存，把阿里昵称/头像写进夸克档案。
            PanKind kind = client.Kind;
            string sig = client.AccountSig ?? "";
            string cachedNick = null, cachedAvatar = null, cachedSig = null;
            _panAccount.PanNick.TryGetValue(kind, out cachedNick);
            _panAccount.PanAvatar.TryGetValue(kind, out cachedAvatar);
            _panAccount.PanAccountKey.TryGetValue(kind, out cachedSig);
            bool sameAccount = !string.IsNullOrEmpty(sig)
                && string.Equals(cachedSig ?? "", sig, StringComparison.Ordinal);
            if (!forceRefresh
                && sameAccount
                && !string.IsNullOrEmpty(cachedNick)
                && cachedNick != FallbackNick
                && !AccountStore.IsNickFromOtherPan(kind, cachedNick)
                && !string.IsNullOrEmpty(cachedAvatar)
                && !AccountStore.IsAvatarFromOtherPan(kind, cachedAvatar))
            {
                client.SetAvatarUrl(cachedAvatar);
                LogDetail("账号昵称/头像命中本家缓存，跳过账号信息请求");
                return (true, cachedNick, cachedAvatar);
            }

            // 昵称是兜底值、或还没有头像 → 借 OpenSSL 桥补真实信息
            if (client.Kind != PanKind.Uc
                && (nick == FallbackNick || string.IsNullOrEmpty(client.AvatarUrl)))
            {
                try
                {
                    var info = await Task.Run(() => PanAccountBridge.FetchAccountInfo(cookie));
                    if (info.HasValue && info.Value.Ok)
                    {
                        if (!string.IsNullOrEmpty(info.Value.Nickname)
                            && !AccountStore.IsNickFromOtherPan(kind, info.Value.Nickname))
                            nick = info.Value.Nickname;
                        if (!string.IsNullOrEmpty(info.Value.Avatar)
                            && !AccountStore.IsAvatarFromOtherPan(kind, info.Value.Avatar))
                            client.SetAvatarUrl(info.Value.Avatar);
                    }
                    else if (info.HasValue && !string.IsNullOrEmpty(info.Value.Error))
                    {
                        LogDetail("取账号昵称/头像失败：" + info.Value.Error);
                    }
                }
                catch (Exception ex)
                {
                    // 拿不到就用兜底值，绝不让它影响登录
                    LogDetail("取账号昵称/头像出错：" + ex.Message);
                }
            }
            // 记下"这份昵称/头像属于哪家网盘的哪个账号"，供下次按 uid 命中本家缓存。
            _panAccount.PanNick[kind] = nick ?? "";
            _panAccount.PanAvatar[kind] = client.AvatarUrl ?? "";
            if (!string.IsNullOrEmpty(sig))
                _panAccount.PanAccountKey[kind] = sig;
            return (true, nick, client.AvatarUrl);
        }


        /// <summary>点账号卡直接去「登录」页 —— 侧栏底部那块地方小，放不了按钮。</summary>
        /// <summary>侧栏品牌区那个「?」按钮：打开「关于」窗口（软件介绍 + 赞赏码）。</summary>
        // 旧的 AboutWindow 弹窗已废弃，但它里面的「赞赏码 / 检查更新 / 链接」功能必须保留。

        private const string AboutRepoUrl = "https://github.com/huaotem-bot/GeZi-downloader";
        private const string AboutBiliUrl = "https://b23.tv/gIoEfQM";

        /// <summary>把版本号填进关于页（页面加载时调用一次）。</summary>
        private void RefreshAboutPage()
        {
            try
            {
                var ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
                string v = "v" + (ver != null ? ver.ToString(3) : "?");
                // 2026-12-21：信息卡里的「版本」项删了（与品牌卡徽章重复），只剩徽章一处。
                if (_aboutPage.AboutVersionBadge != null) _aboutPage.AboutVersionBadge.Text = v;
            }
            catch
            {
                // 版本号取自本程序集，取不到时两个文本控件保持 XAML 里的占位符，关于页其余内容照常显示。
            }
        }

        /// <summary>关于页「检查更新」：复用现有的更新服务。</summary>
        internal void OnAboutCheckUpdate(object sender, RoutedEventArgs e)
        {
            // 🚨🚨 2026-11-02 修「检查更新点击后没有任何效果」：
            // 根因是**反馈只写进了日志区**，而日志区在「任务」页 ——
            var btn = sender as Button;
            if (btn != null && !btn.IsEnabled)
                return;   // 防重复点击
            try
            {
                if (btn != null)
                {
                    btn.IsEnabled = false;
                    btn.Content = "检查中…";
                }
                SetAboutUpdateStatus("正在检查更新…", false);
                Log("正在检查更新…");
                _ = CheckUpdateFromAboutAsync(btn);
            }
            catch (Exception ex)
            {
                if (btn != null) { btn.IsEnabled = true; btn.Content = "检查更新"; }
                SetAboutUpdateStatus("检查更新失败：" + ex.Message, true);
                Log("检查更新失败：" + ex.Message);
            }
        }


        /// <summary>关于页更新状态文字 6 秒自动消失的计时器（2026-12-22 用户要求）。</summary>
        private DispatcherTimer _aboutStatusTimer;

        /// <summary>把检查更新的结果写到关于页上的状态文字（用户能直接看到；6 秒后自动消失）。</summary>
        private void SetAboutUpdateStatus(string text, bool isError)
        {
            try
            {
                if (_aboutPage.AboutUpdateStatusText == null)
                    return;
                _aboutPage.AboutUpdateStatusText.Text = text ?? "";
                bool empty = string.IsNullOrEmpty(text);
                _aboutPage.AboutUpdateStatusText.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
                _aboutPage.AboutUpdateStatusText.SetResourceReference(
                    TextBlock.ForegroundProperty,
                    isError ? "DangerBrush" : "TextTertiaryBrush");
                if (empty)
                {
                    if (_aboutStatusTimer != null) _aboutStatusTimer.Stop();
                    return;
                }
                if (_aboutStatusTimer == null)
                {
                    _aboutStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
                    _aboutStatusTimer.Tick += (s2, e2) =>
                    {
                        _aboutStatusTimer.Stop();
                        if (_aboutPage.AboutUpdateStatusText != null)
                        {
                            _aboutPage.AboutUpdateStatusText.Visibility = Visibility.Collapsed;
                            _aboutPage.AboutUpdateStatusText.Text = "";
                        }
                    };
                }
                // 每次写新状态都重新计时 6 秒。
                _aboutStatusTimer.Stop();
                _aboutStatusTimer.Start();
            }
            catch
            {
                // 状态文字只是可见反馈；检查更新的结果已经在调用点同时写进日志，这里失败不改变结论。
            }
        }

        /// <summary>关于页的检查更新（独立成方法，避免 async void 吞异常）。</summary>
        private async Task CheckUpdateFromAboutAsync(Button btn)
        {
            try
            {
                var m = await UpdateService.CheckNowAsync();
                if (m == null)
                {
                    SetAboutUpdateStatus("检查失败：网络不通或接口异常，请稍后再试。", true);
                    Log("检查更新失败（网络不通或接口异常），稍后再试。");
                    return;
                }
                if (UpdateService.Settings != null)
                    UpdateService.Apply(UpdateService.Settings, m, null);

                // 🚨🚨 2026-11-15 修「点了检查更新不弹窗」（用户原话：「当有新版本的时候
                bool newer = m.Version != null && UpdateService.CurrentVersion != null
                             && m.Version.CompareTo(UpdateService.CurrentVersion) > 0;

                if (newer)
                {
                    // 🚨 2026-11-15：被忽略过的版本**照样弹窗** ——
                    ShowUpdatePrompt(m);

                    if (UpdateService.HasUpdate)
                        SetAboutUpdateStatus("已打开更新窗口 v" + m.Version.ToString() + "。", false);
                    else
                        SetAboutUpdateStatus("已打开 v" + m.Version.ToString()
                            + " 的更新窗口（你之前忽略过这个版本）。", false);
                    return;
                }

                SetAboutUpdateStatus("已是最新版本。", false);
                Log("已是最新版本。");
            }
            catch (Exception ex)
            {
                SetAboutUpdateStatus("检查更新出错：" + ex.Message, true);
                Log("检查更新出错：" + ex.Message);
            }
            finally
            {
                // 无论成败都要恢复按钮，否则用户永远只能看到「检查中…」。
                try
                {
                    if (btn != null) { btn.IsEnabled = true; btn.Content = "检查更新"; }
                }
                catch
                {
                    // btn 是 XAML 里的常驻按钮，正常路径不会抛；真抛只可能是窗口已销毁，那时按钮状态已无意义。
                }
            }
        }

        /// <summary>弹出「更新可用」窗口（版本对比 + 更新说明 + 直接下载 / 前往下载）。</summary>
        private void ShowUpdatePrompt(GitHubRelease m)
        {
            if (m == null) return;
            try
            {
                var prompt = new UpdatePromptWindow(m)
                {
                    Owner = this,
                };
                prompt.ShowDialog();

                if (prompt.IgnoredByUser && UpdateService.Settings != null)
                {
                    UpdateService.IgnoreCurrent(UpdateService.Settings);
                    SettingsStore.Save(UpdateService.Settings);
                    SetAboutUpdateStatus("已忽略 v" + m.Version + " 的更新提醒。", false);
                }
            }
            catch (Exception ex)
            {
                Log("打开更新窗口失败：" + ex.Message);
            }
        }


        /// <summary>关于页「赞赏支持」：**只弹赞赏码**，不打开整个关于窗口。</summary>
        internal void OnAboutReward(object sender, RoutedEventArgs e)
        {
            // 🚨🚨 2026-11-03 修「点赞赏支持弹出了旧版关于界面」：
            try
            {
                AboutWindow.ShowReward(this);
            }
            catch (Exception ex)
            {
                Log("打开赞赏码失败：" + ex.Message);
            }
        }

        /// <summary>关于页「开源地址」（2026-11-03 按用户要求把「GitHub 开源地址」精简为「开源地址」）。</summary>
        internal void OnAboutGithub(object sender, RoutedEventArgs e)
        {
            if (!ShellLaunch.OpenUrl(AboutRepoUrl))
            {
                Log("打不开浏览器，请手动访问：" + AboutRepoUrl);
                AppDialog.Show(this,
                    "无法启动浏览器。\n\n请手动复制下方地址到浏览器打开：\n\n" + AboutRepoUrl,
                    "需要手动打开", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        /// <summary>关于页「作者 B 站」。</summary>
        internal void OnAboutBilibili(object sender, RoutedEventArgs e)
        {
            if (!ShellLaunch.OpenUrl(AboutBiliUrl))
            {
                Log("打不开浏览器，请手动访问：" + AboutBiliUrl);
                AppDialog.Show(this,
                    "无法启动浏览器。\n\n请手动复制下方地址到浏览器打开：\n\n" + AboutBiliUrl,
                    "需要手动打开", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }


        private void OnAboutClick(object sender, RoutedEventArgs e)
        {
            try
            {
                var w = new AboutWindow { Owner = this };
                w.ShowDialog();
            }
            catch (Exception ex)
            {
                LogDetail("打开「关于」窗口失败：" + ex.Message);
            }
        }
    }
}
