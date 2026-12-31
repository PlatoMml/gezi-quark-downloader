// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// MainWindow partial（拆分自 MainWindow.Account.cs）：账号列表对话框与账号行构建

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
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
using GeZi.Core.Accounts;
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
using GeZi.Providers.PikPak;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;
using ShapePath = System.Windows.Shapes.Path;   // 避免与 System.IO.Path 撞名

namespace GeZi
{
    public partial class MainWindow : Window
{
        private void ShowAccountsDialog(PanKind? filter)
        {
            // 判行：Key优先，Cookie兜底。
            string curKey = _settings.CurrentAccountKey ?? "";
            if (string.IsNullOrEmpty(curKey))
                curKey = _panAccount.Client != null ? (_panAccount.Client.AccountSig ?? "") : "";
            // CurrentAccountKey唯一记录当前登录账号，必属ActiveKind家；看别家列表不可比。
            if (filter.HasValue && filter.Value != _panAccount.ActiveKind)
                curKey = "";

            bool allPans = !filter.HasValue;
            string panName = allPans ? "" : PanUrlParser.DisplayNameOf(filter.Value);
            string titleText = allPans ? "账号列表" : panName + " 账号";

            var win = new Window
            {
                Owner = this,
                Title = titleText,
                ResizeMode = ResizeMode.NoResize,
            };
            DialogChrome.StyleWindow(win, 520, 420);

            var root = DialogChrome.DialogRoot();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 说明
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 列表
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 按钮

            // 2026-12-06（讨厌灰包白）：原三层块套块⇒单行文字+窗口底色，1px淡分隔线。
            var hint = DialogChrome.Hint(
                allPans
                    ? "点一行即可切换，不用重新登录。删除会同时清掉本机保存的登录信息。"
                    : "点一行即可切换；删除会清掉本机保存的这份登录信息。",
                0, 12);
            Grid.SetRow(hint, 0);
            root.Children.Add(hint);

            var listPanel = new StackPanel { Margin = new Thickness(0) };
            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Content = listPanel,
                MaxHeight = 420,
                Padding = new Thickness(0, 0, 2, 0),
            };
            Grid.SetRow(scroll, 1);
            root.Children.Add(scroll);

            Action rebuild = null;
            // 折叠态存弹窗层，rebuild不重置。
            var collapsed = new System.Collections.Generic.HashSet<PanKind>();
            rebuild = () =>
            {
                listPanel.Children.Clear();
                var accounts = new List<AccountProfile>();
                try
                {
                    // 本家；filter空读四家。
                    accounts.AddRange(AccountStore.LoadAll(filter));
                }
                catch
                {
                    // 档案读不到⇒accounts空，走空态分支，窗口可开关。
                }

                if (accounts.Count == 0)
                {
                    listPanel.Children.Add(BuildAccountEmpty(allPans ? "" : panName));
                    return;
                }

                if (allPans)
                {
                    foreach (var kind in new[]
                    {
                        PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                        PanKind.C139, PanKind.Pan115, PanKind.Tianyi, PanKind.PikPak,
                    })
                    {
                        var group = accounts.FindAll(x => x.PanKind == (int)kind);
                        if (group.Count == 0) continue;
                        bool folded = collapsed.Contains(kind);
                        var k = kind;
                        listPanel.Children.Add(BuildAccountGroupHeader(kind, group.Count, folded, () =>
                        {
                            if (!collapsed.Remove(k)) collapsed.Add(k);
                            rebuild();
                        }));
                        if (!folded)
                        {
                            for (int i = 0; i < group.Count; i++)
                                listPanel.Children.Add(BuildAccountRow(
                                    group[i], curKey, win, rebuild, false, i == group.Count - 1));
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < accounts.Count; i++)
                        listPanel.Children.Add(BuildAccountRow(
                            accounts[i], curKey, win, rebuild, false, i == accounts.Count - 1));
                }
            };
            rebuild();

            var loginBtn = DialogChrome.PrimaryButton("登录新账号");
            var closeBtn = DialogChrome.SecondaryButton("关闭");
            var btns = DialogChrome.ButtonRow(loginBtn, closeBtn);
            btns.Margin = new Thickness(0, 16, 0, 0);
            Grid.SetRow(btns, 2);
            root.Children.Add(btns);

            loginBtn.Click += (s, ev) =>
            {
                // 收弹窗；夸克扫码，余三家内嵌。
                win.Close();
                Tabs.SelectedIndex = 3;
                if (filter == PanKind.Quark || allPans)
                {
                    OnQrLogin(this, new RoutedEventArgs());
                }
                else
                {
                    OpenWebLoginForNewAccount(filter ?? _panAccount.ActiveKind);
                }
            };
            closeBtn.Click += (s, ev) => win.Close();

            win.Content = root;
            DialogChrome.FitToContent(win, root, 520);
            win.ShowDialog();
        }

        /// <summary>账号列表的空态：居中两行小字，不用灰底块。</summary>
        private StackPanel BuildAccountEmpty(string panName)
        {
            var empty = new StackPanel { Margin = new Thickness(16, 32, 16, 32) };
            empty.Children.Add(new TextBlock
            {
                Text = "还没有保存的" + (string.IsNullOrEmpty(panName) ? "" : panName) + "账号",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = (Brush)(TryFindResource("TextSecondaryBrush")
                                     ?? new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55))),
            });
            empty.Children.Add(new TextBlock
            {
                Text = "登录成功后会自动保存一份，下次可直接切换。",
                FontSize = 12,
                Margin = new Thickness(0, 6, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                Foreground = (Brush)(TryFindResource("TextTertiaryBrush")
                                     ?? new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88))),
            });
            return empty;
        }

        /// <summary>「全部账号」视图里的网盘分节标题（夸克 / UC / 阿里云盘 / 迅雷云盘）。</summary>
        private Border BuildAccountGroupHeader(PanKind kind, int count, bool folded, Action onToggle)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };

            // 展开↓收起→。
            var chevron = new System.Windows.Shapes.Path
            {
                Data = System.Windows.Media.Geometry.Parse(folded ? "M0,0 L4,4 L8,0" : "M0,0 L4,4 L0,8"),
                Stroke = (Brush)(TryFindResource("TextTertiaryBrush")
                                 ?? new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88))),
                StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Width = 8,
                Height = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 7, 0),
            };
            row.Children.Add(chevron);

            // 2026-12-06：去3px竖色条；标题小灰字+数量。
            row.Children.Add(new TextBlock
            {
                Text = PanUrlParser.DisplayNameOf(kind),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)(TryFindResource("TextSecondaryBrush")
                                     ?? new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55))),
            });

            row.Children.Add(new TextBlock
            {
                Text = "  " + count + " 个",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)(TryFindResource("TextTertiaryBrush")
                                     ?? new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88))),
            });

            var header = new Border
            {
                Child = row,
                Padding = new Thickness(6, 12, 6, 6),
                Background = Brushes.Transparent,
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = folded ? "点击展开该网盘的账号" : "点击收起该网盘的账号",
            };
            header.MouseLeftButtonUp += (s, e) =>
            {
                if (onToggle != null) onToggle();
            };
            return header;
        }

        /// <summary>账号列表里的一行：网盘色块 + 昵称/副标题 + 「切换」「删除」。</summary>
        /// <param name="curKey">当前登录账号的 Key（来自 ）。</param>
        /// <param name="showPan">是否在副标题里带上网盘名（「全部账号」视图才需要）。</param>
        /// <summary>从本地缓存文件解码头像；失败保持色块（由 catch / ImageFailed 兜住）。</summary>
        private static void SetAccountAvatarSource(Image img, TextBlock shortName, string path)
        {
            try
            {
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                // 2026-12-26：头像显示尺寸很小，按 64px 解码，避免整张原图常驻内存。
                bmp.DecodePixelWidth = 64;
                bmp.UriSource = new Uri(path, UriKind.Absolute);
                bmp.EndInit();
                img.Source = bmp;
                img.Visibility = Visibility.Visible;
                shortName.Visibility = Visibility.Collapsed;
            }
            catch
            {
                // 缓存文件损坏/格式不识：保持色块缩写，下次重建会重新下载。
            }
        }

        /// <summary>账号列表显示用昵称：串家档案不显示错误昵称。</summary>
        private static string CleanAccountNick(PanKind kind, AccountProfile acc)
        {
            if (acc == null) return "";
            string nick = acc.Nick ?? "";
            return AccountStore.IsNickFromOtherPan(kind, nick) ? "" : nick;
        }

        /// <summary>账号列表显示用名称：备注优先，串家昵称回退 Key。</summary>
        private static string CleanAccountCaption(PanKind kind, AccountProfile acc)
        {
            if (acc == null) return "";
            if (!string.IsNullOrEmpty(acc.Remark)) return acc.Remark;
            string nick = CleanAccountNick(kind, acc);
            if (!string.IsNullOrEmpty(nick)) return nick;
            return acc.Key ?? "";
        }

        /// <summary>账号列表显示用头像：串家头像不加载。</summary>
        private static string CleanAccountAvatar(PanKind kind, AccountProfile acc)
        {
            if (acc == null) return "";
            string url = acc.AvatarUrl ?? "";
            return AccountStore.IsAvatarFromOtherPan(kind, url) ? "" : url;
        }

        /// <summary>同家网盘存在同名（昵称相同、Key 不同）账号时，返回「ID 后四位」用于区分；否则空串。</summary>
        private static string SameNameIdHint(PanKind kind, AccountProfile acc)
        {
            try
            {
                string nick = CleanAccountNick(kind, acc);
                if (string.IsNullOrEmpty(nick))
                    return "";
                var list = AccountStore.LoadAll(kind);
                foreach (var x in list)
                {
                    if (x == null || string.Equals(x.Key, acc.Key, StringComparison.Ordinal))
                        continue;
                    if (!string.Equals(CleanAccountNick(kind, x), nick, StringComparison.Ordinal))
                        continue;
                    string k = acc.Key ?? "";
                    if (k.Length > 4)
                        k = k.Substring(k.Length - 4);
                    return "ID " + k;
                }
            }
            catch
            {
                // 读档失败就不加尾号：列表照常显示，只是少了区分信息。
            }
            return "";
        }

        /// <summary>账号行左边的头像：有 就显示圆形头像， 没有、或图片加载失败（网络/URL 失效）就回退成网盘色块 + 缩写 —— 列表永远有东西可看。</summary>
        private Border BuildAccountAvatar(PanKind kind, AccountProfile acc)
        {
            var shortName = new TextBlock
            {
                Text = PanShortName(kind),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var inner = new Grid();
            inner.Children.Add(shortName);

            string cleanAvatar = CleanAccountAvatar(kind, acc);
            if (!string.IsNullOrEmpty(cleanAvatar))
            {
                string url = cleanAvatar;
                var img = new Image { Stretch = Stretch.UniformToFill, Visibility = Visibility.Collapsed };
                img.ImageFailed += (s2, e2) =>
                {
                    img.Visibility = Visibility.Collapsed;
                    shortName.Visibility = Visibility.Visible;
                    // 静默回退会让人以为「这家没头像」；留一条详细日志能分清是 URL 失效还是网络问题。
                    LogDetail("账号头像加载失败，回退色块：" + url);
                };
                inner.Children.Add(img);

                string cached = AccountAvatarCache.PathFor(url);
                if (!string.IsNullOrEmpty(cached) && File.Exists(cached))
                {
                    SetAccountAvatarSource(img, shortName, cached);
                }
                else
                {
                    // 🚨2026-12-20：外链直接交给 BitmapImage 时，它用 .NET 默认 UA 去拉，
                    AccountAvatarCache.EnsureAsync(url, path =>
                    {
                        if (string.IsNullOrEmpty(path))
                            return;
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            SetAccountAvatarSource(img, shortName, path);
                        }));
                    });
                }
            }

            return new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(14),
                Background = PanTintBrush(kind),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 11, 0),
                Clip = new EllipseGeometry(new Point(14, 14), 14, 14),
                Child = inner,
            };
        }

        private Border BuildAccountRow(AccountProfile acc, string curKey,
            Window owner, Action rebuild, bool showPan, bool isLast)
        {
            // 🚨2026-11-14修「阿里/迅雷不高亮」：兜底Cookie原取夸克（Client?.CookieStr??_settings.Cookie，二家null）⇒不合；按本行取凭证。
            bool isPrimary = acc.IsPrimary;
            var kind = (PanKind)acc.PanKind;
            string curCookie = PanCredentialFor(kind);
            // 兜底比指纹：Cookie常刷新（__puus三小时一换）⇒整串永不相等。
            bool cookieMatch = false;
            if (string.IsNullOrEmpty(curKey)
                && !string.IsNullOrEmpty(curCookie)
                && !string.IsNullOrEmpty(acc.Cookie))
            {
                try
                {
                    cookieMatch = string.Equals(
                        AccountStore.StableCookieFingerprint(acc.Cookie),
                        AccountStore.StableCookieFingerprint(curCookie),
                        StringComparison.Ordinal);
                }
                catch { cookieMatch = false; }
            }
            // 2026-12-22：isCurrent 必须限定「同一家网盘」——原来看别家列表时 curKey 被清空，
            // 退回 cookieMatch 只比凭证指纹，会把别家网盘的账号误判成当前账号；
            // 删除它就会走 DoLogout 把当前激活那家（如夸克）的凭证一起清掉。
            bool sameKind = _panAccount.ActiveKind == kind;
            bool isCurrent = sameKind && (isPrimary
                || (!string.IsNullOrEmpty(curKey)
                    ? string.Equals(acc.Key, curKey, StringComparison.Ordinal)
                    : cookieMatch));


            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 当前账号竖条
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 头像
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // 昵称/副标题
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 动作

            // 有则圆头像，无/失败→色块+缩写；2026-12-06头像/名称须在列表可见。
            // 当前账号左2px主色条；同日弃1px蓝框+浅蓝底。
            var accentBar = new Border
            {
                Width = 2,
                Height = 30,
                CornerRadius = new CornerRadius(1),
                Background = (Brush)(TryFindResource("PrimaryBrush")
                                     ?? new SolidColorBrush(Color.FromRgb(0x4F, 0x6B, 0xED))),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0),
                Visibility = isCurrent ? Visibility.Visible : Visibility.Hidden,
            };
            Grid.SetColumn(accentBar, 0);
            grid.Children.Add(accentBar);

            var badge = BuildAccountAvatar(kind, acc);
            badge.Margin = new Thickness(0, 0, 11, 0);
            Grid.SetColumn(badge, 1);
            grid.Children.Add(badge);

            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

            var nameLine = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            nameLine.Children.Add(new TextBlock
            {
                // 备注优先，无则昵称；串家档案回退 Key。
                Text = CleanAccountCaption(kind, acc),
                FontWeight = FontWeights.SemiBold,
                FontSize = 14,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (isCurrent)
            {
                // 「使用中」淡胶囊，同状态区。
                var primary = (Brush)(TryFindResource("PrimaryBrush")
                                     ?? new SolidColorBrush(Color.FromRgb(0x4F, 0x6B, 0xED)));
                nameLine.Children.Add(new Border
                {
                    Background = WithAlpha(primary, 0x1C),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(6, 1, 6, 2),
                    Margin = new Thickness(7, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = "使用中",
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = primary,
                    },
                });
            }
            texts.Children.Add(nameLine);
            string sub;
            if (acc.CredentialUnreadable) sub = "凭据已失效 · 请重新登录";
            else if (acc.State == AccountState.NeedsRelogin) sub = "登录已失效 · 请重新登录";
            else if (isCurrent) sub = "主账号";   // 「使用中」已经在名字旁边了，这里不重复
            else if (isPrimary) sub = "主账号";   // 这家网盘下次切过去就用它
            else if (acc.LastUsedUtc > DateTime.MinValue)
                sub = "上次登录 " + acc.LastUsedUtc.ToLocalTime().ToString("MM-dd HH:mm");
            else sub = "本机已保存";

            // 2026-12-20：同家同名不同号时补「ID 后四位」——否则两行长得一模一样，
            // 用户不点改名根本分不清哪个是哪个。
            string sameNameHint = SameNameIdHint(kind, acc);
            if (!string.IsNullOrEmpty(sameNameHint))
                sub = sameNameHint + " · " + sub;
            // 有备注并显昵称；串家昵称不显示。
            string cleanNick = CleanAccountNick(kind, acc);
            if (!string.IsNullOrEmpty(acc.Remark) && !string.IsNullOrEmpty(cleanNick))
                sub = cleanNick + "  ·  " + sub;
            if (showPan)
                sub = PanUrlParser.DisplayNameOf(kind) + "  ·  " + sub;
            texts.Children.Add(new TextBlock
            {
                Text = sub,
                FontSize = 12,
                Margin = new Thickness(0, 2, 0, 0),
                // 三级灰：竖条+胶囊已表状态，副标题勿再染绿。
                Foreground = (Brush)(TryFindResource("TextTertiaryBrush")
                    ?? new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88))),
            });
            Grid.SetColumn(texts, 2);
            grid.Children.Add(texts);

            // 三动作一行。2026-12-25（用户：「灰色别人根本不知道这个功能能用」）：
            // 原来整行 Opacity=0.55，深色文字被压成灰色、像禁用态。改成常态不透明，
            // 改名/切换用主文字色、删除用危险红，悬停有浅灰底反馈。
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };

            // 改名：同家同名靠此区分；备注仅显示。
            var ghostStyle = TryFindResource("GhostButton") as Style;
            var renameBtn = new Button
            {
                Content = "改名",
                Padding = new Thickness(9, 3, 9, 3),
                Margin = new Thickness(0, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (ghostStyle != null) renameBtn.Style = ghostStyle;
            // 2026-12-25（用户：「灰色别人根本不知道这个功能能用」）：
            // 改名/切换从灰色改成主文字色（明显可点），删除保持危险红。
            var primaryFg = TryFindResource("TextPrimaryBrush") as Brush;
            if (primaryFg != null) renameBtn.Foreground = primaryFg;
            renameBtn.Click += (s, ev) =>
            {
                string input = PromptText(owner, "给账号起个名字",
                    "当前昵称：" + CleanAccountCaption(kind, acc) + "（留空 = 恢复显示昵称）", acc.Remark ?? "");
                if (input == null)
                    return;
                if (AccountStore.SetRemark(acc.PanKind, acc.Key, input))
                {
                    Log("账号「" + CleanAccountCaption(kind, acc) + "」的备注已改为「" +
                        (string.IsNullOrEmpty(input.Trim()) ? CleanAccountCaption(kind, acc) : input.Trim()) + "」");
                }
                else
                {
                    // 写盘失败勿报成功；rebuild读旧值。
                    Log("账号「" + CleanAccountCaption(kind, acc) + "」的备注没能保存（写盘失败），已保留原备注");
                }
                rebuild();
            };
            actions.Children.Add(renameBtn);

            var switchBtn = new Button
            {
                Content = "切换",
                Padding = new Thickness(9, 3, 9, 3),
                Margin = new Thickness(0, 0, 2, 0),
                IsEnabled = !isCurrent,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = isCurrent ? Visibility.Collapsed : Visibility.Visible,
            };
            // 原SecondaryButton白底描边，旁为幽灵按钮⇒统一幽灵。
            if (ghostStyle != null) switchBtn.Style = ghostStyle;
            if (primaryFg != null) switchBtn.Foreground = primaryFg;
            switchBtn.Click += async (s, ev) =>
            {
                // 换机/换用户后凭据解不开（DPAPI绑机器+用户）⇒须明说。
                if (acc.CredentialUnreadable)
                {
                    AppDialog.Show(owner,
                        "账号「" + CleanAccountCaption(kind, acc) + "」的登录凭据是加密保存的，"
                        + "只能在同一台电脑、同一个 Windows 用户下解密。\n\n"
                        + "现在解不开了（换了电脑、重装过系统，或换了 Windows 用户），"
                        + "请重新登录一次，登录后会重新生成一份本机可用的凭据。",
                        "凭据已失效", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                switchBtn.IsEnabled = false;
                switchBtn.Content = "切换中…";
                // 🚨2026-10-28：须分流两入口；ApplyLoginAsync总new QuarkClient、只认夸克/UC，provider系必败、刷「未登录」⇒切换点不动。
                PanKind accKind = (PanKind)acc.PanKind;
                try
                {
                    if (LinkRoutePolicy.IsProviderKind(accKind))
                        await ApplyProviderLoginAsync(accKind, acc.Cookie, true, accountKey: acc.Key);
                    else
                        await ApplyLoginAsync(acc.Cookie, accKind, accountKey: acc.Key);
                }
                catch (Exception ex)
                {
                    Log("切换到账号「" + CleanAccountCaption(kind, acc) + "」失败：" + ex.Message);
                }
                owner.Close();
            };
            actions.Children.Add(switchBtn);

            var delBtn = new Button
            {
                Content = "删除",
                Padding = new Thickness(9, 3, 9, 3),
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (ghostStyle != null) delBtn.Style = ghostStyle;
            var dangerBrush = TryFindResource("DangerBrush") as Brush;
            if (dangerBrush != null) delBtn.Foreground = dangerBrush;
            delBtn.Click += (s, ev) =>
            {
                string tip = "将删除本机保存的账号「" + CleanAccountCaption(kind, acc) + "」的登录信息，" +
                             "之后要切回它需要重新登录。";
                // 属实：旧版只删accounts/{key}.xml，当前账号Cookie仍留GeZi.config.xml；现删当前账号并退出登录。
                if (isCurrent)
                    tip += "\n（这是当前账号：删除后会同时退出登录，需要重新登录才能再用。）";
                var r = AppDialog.Show(owner, tip + "\n\n确定删除吗？", "删除账号",
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                if (r != MessageBoxResult.OK)
                    return;
                string removeError;
                if (AccountStore.Remove(acc.PanKind, acc.Key, acc.SourcePath, out removeError))
                {
                    Log("已删除本机保存的账号「" + CleanAccountCaption(kind, acc) + "」");
                    // 2026-12-20：本家无余档⇒清配置凭证；旧版仅删当前网盘才DoLogout，余者仍旧。
                    try
                    {
                        if (AccountStore.LoadAll((PanKind)acc.PanKind).Count == 0)
                        {
                            switch ((PanKind)acc.PanKind)
                            {
                                case PanKind.Uc: _settings.UcCookie = ""; break;
                                case PanKind.Aliyun:
                                    _settings.AliyunRefreshToken = "";
                                    _settings.AliyunAccessToken = "";
                                    _settings.AliyunDeviceId = "";
                                    _settings.AliyunDevicePrivateKey = "";
                                    break;
                                case PanKind.Xunlei: _settings.XunleiPanToken = ""; break;
                                case PanKind.C139: _settings.C139Cookie = ""; break;
                                case PanKind.Pan115: _settings.Pan115Cookie = ""; break;
                                case PanKind.Tianyi: _settings.TianyiCookie = ""; break;
                                case PanKind.PikPak:
                                    _settings.PikPakRefreshToken = "";
                                    // 设备指纹是「这台机器」的标识，不是凭证，保留（同阿里设备身份的处理）。
                                    break;
                                default: _settings.Cookie = ""; break;
                            }
                            SettingsStore.Save(_settings);
                            Log("这家网盘已经没有保存的账号，配置里的登录凭证已清除。");
                            // 2026-12-22：删的是别家网盘也要清掉该家的实测标记/缓存，
                            // 否则「当前状态」还会显示已登录；不动当前激活网盘。
                            try { DropCachedPan((PanKind)acc.PanKind); } catch { /* 清缓存失败只是晚一点释放连接，界面状态由下面刷新重算。 */ }
                            if (_panAccount.ActiveKind != (PanKind)acc.PanKind)
                                InvalidatePanLive((PanKind)acc.PanKind);
                        }
                    }
                    catch (Exception ex) { LogDetail("清理删号后的配置凭证失败：" + ex.Message); }
                    // 🚨2026-12-04（T68）：删号须清直链缓存（旧链仍可下，key仅fid、换号命中）；低频，整体清。
                    _linkCache.Clear();

                    // 续传任务属已删账号，必因无凭据失败⇒须先告知。
                    try
                    {
                        string deletedTag = AccountStore.StableCookieFingerprint(acc.Cookie);
                        if (!string.IsNullOrEmpty(deletedTag))
                        {
                            int affected = 0;
                            foreach (var pt in HistoryStore.GetPending())
                            {
                                if (pt != null
                                    && string.Equals(pt.AccountTag, deletedTag, StringComparison.Ordinal))
                                {
                                    affected++;
                                }
                            }
                            if (affected > 0)
                            {
                                Log("注意：有 " + affected + " 个续传任务属于刚删除的账号，"
                                    + "重新登录该账号后才能继续（下载进度记录都还在）。");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        LogDetail("统计删号影响的续传任务失败：" + ex.Message);
                    }
                    // 删当前账号⇒同清配置Cookie。
                    if (isCurrent)
                    {
                        DoLogout("已删除当前账号，同时退出登录。", (PanKind)acc.PanKind);
                        owner.Close();
                        return;
                    }
                    // 🚨2026-12-13：isCurrent依Key/Cookie指纹可失配（旧档Key空/Cookie轮换）；删后复核本家账号，无则退出。
                    if (_panAccount.ActiveKind == (PanKind)acc.PanKind
                        && (string.IsNullOrEmpty(_settings.CurrentAccountKey)
                            || AccountStore.Get(acc.PanKind, _settings.CurrentAccountKey) == null))
                    {
                        DoLogout("已删除正在使用的账号，同时退出登录。", (PanKind)acc.PanKind);
                        owner.Close();
                        return;
                    }
                    // 🚨2026-12-13：删同家他号亦须重画四卡+「当前状态」；旧版仅rebuild()弹窗。
                    try { RefreshPanCards(); } catch { /* 派生显示，刷新失败不影响删除结果 */ }
                    try { RefreshPanStateList(force: true); } catch { /* 同上 */ }
                    rebuild();
                }
                else
                {
                    // 🚨2026-11-14：勿写死「占用」，见AccountStore.Remove。
                    AppDialog.Show(owner,
                        "删除失败：" + (string.IsNullOrEmpty(removeError) ? "没有找到这个账号档案。" : removeError),
                        "删除账号", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };
            actions.Children.Add(delBtn);

            Grid.SetColumn(actions, 3);
            grid.Children.Add(actions);

            // 2026-12-06：原白底圆角1px卡片套灰Card⇒行无底/角/边，直铺底色。
            var cardBg = (Brush)(TryFindResource("SurfaceBrush") ?? Brushes.White);
            var rowBorder = new Border
            {
                Child = grid,
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 6),
                CornerRadius = new CornerRadius(12),
                Background = cardBg,
                BorderThickness = new Thickness(0),
                Cursor = System.Windows.Input.Cursors.Arrow,
            };

            Brush hoverBg = (Brush)(TryFindResource("SurfaceAltBrush") ?? Brushes.WhiteSmoke);
            rowBorder.MouseEnter += (s2, e2) =>
            {
                rowBorder.Background = hoverBg;
                actions.Opacity = 1.0;
            };
            rowBorder.MouseLeave += (s2, e2) =>
            {
                rowBorder.Background = cardBg;
                actions.Opacity = 0.55;
            };
            return rowBorder;
        }

        /// <summary>一个极简的「输入一行文字」弹窗（项目里原来没有输入框对话框）。</summary>
        private string PromptText(Window owner, string title, string hint, string initial)
        {
            var win = new Window
            {
                Owner = owner,
                Title = title,
                ResizeMode = ResizeMode.NoResize,
            };
            // 高40+26+42+48+44≈200，留10px。
            DialogChrome.StyleWindow(win, 420, 210);

            var root = DialogChrome.DialogRoot();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 标题
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 说明
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 输入框
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 按钮

            // 自绘标题栏已有标题（2026-10-26）。
            var hintText = DialogChrome.Hint(hint, 4, 0);
            Grid.SetRow(hintText, 1);
            root.Children.Add(hintText);

            var box = new TextBox
            {
                Text = initial ?? "",
                Height = 34,
                MaxLength = 24,
                Margin = new Thickness(0, 12, 0, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            Grid.SetRow(box, 2);
            root.Children.Add(box);

            string result = null;
            var ok = DialogChrome.PrimaryButton("保存");
            var cancel = DialogChrome.SecondaryButton("取消");
            ok.IsDefault = true;
            cancel.IsCancel = true;
            var row = DialogChrome.ButtonRow(ok, cancel);
            row.Margin = new Thickness(0, 12, 0, 0);
            row.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetRow(row, 3);
            root.Children.Add(row);

            ok.Click += (s, ev) => { result = box.Text ?? ""; win.Close(); };
            cancel.Click += (s, ev) => win.Close();
            win.Loaded += (s, ev) => { box.Focus(); box.SelectAll(); };

            win.Content = root;
            win.ShowDialog();
            return result;
        }
    }
}
