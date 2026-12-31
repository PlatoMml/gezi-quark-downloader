// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// MainWindow partial（拆分自 MainWindow.History.cs）：历史列表行、菜单与分组辅助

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
        /// <summary>分组标签：按"距今天多久"给粗粒度分组（今天 / 昨天 / 更早）。</summary>
        private static string HistoryGroupOf(string raw)
        {
            DateTime t;
            if (!DateTime.TryParse(raw, out t)) return "更早";
            DateTime today = DateTime.Today;
            if (t.Date == today) return "今天";
            if (t.Date == today.AddDays(-1)) return "昨天";
            return "更早";
        }

        /// <summary>行里的时间：「今天 11:58」/「昨天 21:03」/「10-06 17:20」。</summary>
        private static string FormatHistoryTime(string raw)
        {
            DateTime t;
            if (!DateTime.TryParse(raw, out t)) return raw ?? "";
            DateTime today = DateTime.Today;
            if (t.Date == today) return "今天 " + t.ToString("HH:mm");
            if (t.Date == today.AddDays(-1)) return "昨天 " + t.ToString("HH:mm");
            return t.ToString("MM-dd HH:mm");
        }

        /// <summary>行里的副行：「夸克网盘 · 今天 11:58 · /s/1f842a86 · 提取码 4k3p」。</summary>
        private static string HistoryMetaOf(ShareHistoryEntry it)
        {
            var sb = new StringBuilder();
            // 2026-12-22：与收藏夹副标题一致，最前面标出网盘名（旧记录 PanKind 默认 0=夸克，
            // HistoryStore 加载时已用 GuessPanKind 修过）。
            sb.Append(PanUrlParser.DisplayNameOf((PanKind)it.PanKind));
            sb.Append(" · ").Append(FormatHistoryTime(it.Time));
            if (!string.IsNullOrEmpty(it.PwdId))
            {
                sb.Append(" · /s/");
                sb.Append(it.PwdId.Length > 8 ? it.PwdId.Substring(0, 8) : it.PwdId);
            }
            if (!string.IsNullOrEmpty(it.Passcode))
                sb.Append(" · 提取码 ").Append(it.Passcode);
            return sb.ToString();
        }

        /// <summary>造一行历史。整行是个 Button，点 = 重新解析那条分享。</summary>
        private UIElement MakeHistoryRow(ShareHistoryEntry it)
        {
            // 图标：文件夹用"警示色的文件夹"（与文件列表里的文件夹图标同一套语言）；
            // 没有文件夹的（根目录只有散文件）用文件图标 + 次要色。
            var icon = new Border
            {
                Width = 34, Height = 34,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center,
            };
            icon.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty,
                "SurfaceSunkenBrush");
            icon.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty,
                "BorderBrushSoft");

            var glyph = new ShapePath
            {
                Data = it.IsFolder
                    ? (Geometry)FindResource("IconFolder")
                    : FileTypeIconConverter.GeometryFor(it.Name),
                Stretch = Stretch.Uniform,
                Width = 17, Height = 17,
                StrokeThickness = 1.8,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            // 用 SetResourceReference（等价 DynamicResource）而不是直接赋 Brush：
            // 换主题时 Brushes.xaml 整份重建，握在手里的旧实例不一定跟着变。
            glyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,
                it.IsFolder ? "WarningBrush" : FileTypeIconConverter.BrushKeyFor(it.Name));
            icon.Child = glyph;

            var meta = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            // 2026-11-15 用户要求「就地改名」：名字这一块平时是文字，
            var nameEditor = InlineNameEditor.Create(
                it.Name ?? "",
                it.Name ?? "",
                "HistoryNameText",
                newName =>
                {
                    // 只改「显示名」，pwd_id / 提取码 / 起始 fid 一律不动 ——
                    // 那是这条记录的身份，改了它就再也点不开了。
                    string oldName = it.Name ?? "";
                    if (!HistoryStore.RenameShareHistory(it.PwdId, newName)) return false;
                    // 同步内存里这条的名字（否则这一行的 ToolTip 一直显示旧名）。
                    it.Name = newName;
                    Log("已重命名：" + oldName + " → " + newName);
                    NoticeFavorite("已重命名为「" + newName + "」");
                    return true;
                },
                null);
            meta.Children.Add(nameEditor);
            meta.Children.Add(new TextBlock
            {
                Text = HistoryMetaOf(it),
                Style = (Style)FindResource("HistoryMetaText"),
            });

            // 右上角的「已失效」小标签：面板打开后在后台逐条校验，**失效的才显示**
            // （校验逻辑见 ProbeHistoryValidityAsync）。默认收起，避免每行先闪一下灰字。
            var badgeText = new TextBlock { Text = "已失效", FontSize = 11 };
            badgeText.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            var badge = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(7, 2, 7, 3),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 2, 0),
                Visibility = Visibility.Collapsed,
                Child = badgeText,
            };
            badge.SetResourceReference(Border.BackgroundProperty, "DangerLightBrush");
            // 本轮探测已有结论就用本轮结论；否则先按落盘结论摆上，等后台复检回来再更新。
            int knownVerdict;
            if (!string.IsNullOrEmpty(it.PwdId) && _historyVerdicts.TryGetValue(it.PwdId, out knownVerdict))
                badge.Visibility = knownVerdict == 2 ? Visibility.Visible : Visibility.Collapsed;
            else if (it.Validity == 2 && it.ValidityVersion >= 2)
                badge.Visibility = Visibility.Visible;
            if (!string.IsNullOrEmpty(it.PwdId))
                _historyBadges[it.PwdId] = badge;

            // ⚠️ 外层用 Grid 而不是横向 StackPanel：名称那个省略号只在**宽度被约束**时才生效，
            //    StackPanel 会用无限宽去量孩子，长名字就直接撑出去、不截断。
            var row = new Grid { VerticalAlignment = VerticalAlignment.Center };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star),
            });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            meta.Margin = new Thickness(12, 0, 0, 0);
            Grid.SetColumn(icon, 0);
            Grid.SetColumn(meta, 1);
            Grid.SetColumn(badge, 2);
            row.Children.Add(icon);
            row.Children.Add(meta);
            row.Children.Add(badge);

            var btn = new Button
            {
                Content = row,
                Style = (Style)FindResource("HistoryRowButton"),
                Tag = it,     // 点击时取回这一条（见 OnHistoryItemClick）
                ToolTip = "重新解析：" + (it.Name ?? ""),
            };
            btn.Click += OnHistoryItemClick;
            btn.ContextMenu = MakeHistoryMenu(it, nameEditor);
            // 告诉名称控件：外面这层按钮就是「整行可点」的那个
            //   （改名期间要把它的点击摘掉，否则改个名会被当成「重新打开这条」）。
            nameEditor.AttachHostButton(btn, OnHistoryItemClick);
            return btn;
        }

        /// <summary>行上右键：置顶 / 取消置顶、重命名、收藏、删除这条记录。</summary>
        private ContextMenu MakeHistoryMenu(ShareHistoryEntry it, InlineNameEditor nameEditor)
        {
            // ⚠️ 菜单项是**每次重建行时新建**的，所以 Header 直接按当前状态定；
            //    操作完都会 RebuildHistoryPanel()，标签跟着刷新（不用做双向绑定）。
            var menu = new ContextMenu();

            // 🚨 2026-11-15 用户指出「这两项左边有一片空白」。
            // 根因：菜单的隐式 MenuItem 样式是**固定 22px 图标列**（给有图标的菜单用），
            var pin = new MenuItem { Header = it.Pinned ? "取消置顶" : "置顶", Style = Application.Current.TryFindResource("TrayMenuItem") as Style };
            pin.Click += (s, e) =>
            {
                try
                {
                    HistoryStore.SetSharePinned(it.PwdId, !it.Pinned);
                    RebuildHistoryPanel(false);
                    Log(it.Pinned ? "已取消置顶：" + it.Name : "已置顶：" + it.Name);
                }
                catch (Exception ex) { Log("置顶操作失败: " + ex.Message); }
            };

            var del = new MenuItem { Header = "删除这条记录", Style = Application.Current.TryFindResource("TrayMenuItem") as Style };
            del.Click += (s, e) =>
            {
                try
                {
                    HistoryStore.RemoveShareHistory(it.PwdId);
                    RebuildHistoryPanel(false);
                    Log("已从解析历史里删除：" + it.Name);
                }
                catch (Exception ex) { Log("删除记录失败: " + ex.Message); }
            };

            // 2026-11-15 用户要求：解析历史里的条目可以右键重命名。
            var rename = new MenuItem { Header = "重命名", Style = Application.Current.TryFindResource("TrayMenuItem") as Style };
            rename.Click += (s, e) =>
            {
                try
                {
                    if (nameEditor == null) return;
                    nameEditor.BeginEdit();
                }
                catch (Exception ex) { Log("重命名失败: " + ex.Message); }
            };

            // 2026-11-15 用户要求：解析历史里的条目可以直接收藏到「收藏夹」里。
            var fav = new MenuItem { Header = "收藏这条分享", Style = Application.Current.TryFindResource("TrayMenuItem") as Style };
            fav.Click += (s, e) =>
            {
                try
                {
                    var entry = new FavoriteEntry
                    {
                        PanKind = it.PanKind,
                        ShareId = it.PwdId ?? "",
                        Passcode = it.Passcode ?? "",
                        StartFid = string.IsNullOrEmpty(it.StartFid) ? "0" : it.StartFid,
                        Url = "",
                        Name = it.Name ?? "",
                        IsFile = false,
                        RelDir = "",
                    };
                    if (FavoriteStore.Add(entry))
                    {
                        NoticeFavorite("已收藏这个分享");
                        Log("已收藏分享：" + it.Name);
                    }
                    else
                    {
                        NoticeFavorite("这个分享已经在收藏夹里了");
                    }
                }
                catch (Exception ex) { Log("收藏失败: " + ex.Message); }
            };

            menu.Items.Add(pin);
            menu.Items.Add(rename);
            menu.Items.Add(fav);
            menu.Items.Add(del);
            return menu;
        }

        /// <summary>文件区工具栏上那个「解析历史」按钮（h 键之外看得见的入口）。</summary>
        internal void OnShareHistoryButtonClick(object sender, RoutedEventArgs e)
        {
            ShowHistoryPanel();
        }

        /// <summary>点历史里的一条 = 重新解析那条分享。</summary>
        private void OnHistoryItemClick(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            var it = btn != null ? btn.Tag as ShareHistoryEntry : null;
            if (it == null || string.IsNullOrEmpty(it.PwdId)) return;

            HideHistoryPanel();

            // 原来那条链接指向某个子目录时，把 fid 也拼回去：OnParseClick 会把它当成
            int historyKind = (it.PanKind >= (int)PanKind.Quark && it.PanKind <= (int)PanKind.PikPak)
                ? it.PanKind : (int)PanKind.Quark;
            // 2026-12-05：原始链接优先。它是用户当时真正能打开的那条，
            // 拼出来的只是老记录的兜底。
            string url = !string.IsNullOrEmpty(it.Url)
                ? it.Url
                : BuildShareUrl((PanKind)historyKind, it.PwdId, it.StartFid);

            LogDetail("从解析历史打开：「" + (it.Name ?? it.PwdId) + "」");
            FillAndParse(url, it.Passcode);
        }

        /// <summary>解析成功后记一条历史（供 h 面板）。</summary>
        private void RecordShareHistory(string pwdId, string passcode, string startFid, string url = null)
        {
            try
            {
                // 名字取"解析后看到的第一个文件夹" —— 这正是用户认这条记录的依据；
                // 分享根目录只有散文件时退化成「（根目录）· N 个文件」。
                var firstDir = _files.FirstOrDefault(f => f.IsDir);
                string name = firstDir != null
                    ? firstDir.Name
                    : "（根目录）· " + _files.Count + " 个文件";
                HistoryStore.AddShareHistory(pwdId, passcode, startFid, name, firstDir != null,
                    (int)_share.Kind, url ?? _share.ShareUrl);
            }
            catch
            {
                // HistoryStore.AddShareHistory 内部已 catch（含 state.json 的 Load/Save），这里不会真的接到异常；记历史失败最多是这条不进列表，解析结果本身不受影响。
            }
        }

        /// <summary>下载历史的行容器样式：整行圆角底 + 悬停 / 选中反馈。</summary>
        private Style BuildHistoryRowStyle(bool handCursor = true, bool selectable = true)
        {
            var style = new Style(typeof(ListBoxItem));
            style.Setters.Add(new Setter(ListBoxItem.PaddingProperty, new Thickness(0)));
            style.Setters.Add(new Setter(ListBoxItem.MarginProperty, new Thickness(0, 0, 0, 6)));
            style.Setters.Add(new Setter(ListBoxItem.BackgroundProperty, TryFindResource("SurfaceBrush") as Brush ?? Brushes.Transparent));
            style.Setters.Add(new Setter(ListBoxItem.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            style.Setters.Add(new Setter(ListBoxItem.FocusVisualStyleProperty, null));
            if (handCursor)
                style.Setters.Add(new Setter(ListBoxItem.CursorProperty, System.Windows.Input.Cursors.Hand));

            var template = new ControlTemplate(typeof(ListBoxItem));
            var box = new FrameworkElementFactory(typeof(Border));
            box.SetValue(Border.CornerRadiusProperty, new CornerRadius(12));
            box.SetValue(Border.PaddingProperty, new Thickness(12, 9, 12, 9));
            box.SetValue(Border.BackgroundProperty,
                new Binding("Background") { RelativeSource = RelativeSource.TemplatedParent });
            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
            content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            box.AppendChild(content);
            template.VisualTree = box;
            style.Setters.Add(new Setter(Control.TemplateProperty, template));

            // 悬停用 Surface（浅色 = 白，深色 = 提亮一档）：弹窗底色已经是 AppBg，
            // 行悬停时浮起来一层才是现代列表的层级感；用 SurfaceAlt 与 AppBg 太近，看不出变化。
            var hoverBrush = TryFindResource("SurfaceAltBrush") as Brush ?? Brushes.Transparent;
            var selectedBrush = TryFindResource("PrimaryLightBrush") as Brush ?? hoverBrush;

            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(ListBoxItem.BackgroundProperty, hoverBrush));
            style.Triggers.Add(hover);

            // 选中排在悬停后面：鼠标停在已选行上时保持选中色，不会被 hover 抢掉。
            if (selectable)
            {
                var selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
                selected.Setters.Add(new Setter(ListBoxItem.BackgroundProperty, selectedBrush));
                style.Triggers.Add(selected);
            }

            return style;
        }

        /// <summary>造一条「下载历史」列表行：文件类型图标 + 文件名 + 时间 · 大小 + 状态圆点。</summary>
        private Border BuildHistoryRow(HistoryRecord r)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });  // 图标
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // 文字
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });  // 行内定位按钮
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });  // 状态

            // ---- 左：文件类型图标（与主界面文件列表同一套）----
            var glyph = new System.Windows.Shapes.Path
            {
                Data = FileTypeIconConverter.GeometryFor(r.Name),
                Stretch = Stretch.Uniform,
                Width = 17,
                Height = 17,
                StrokeThickness = 1.7,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0),
            };
            glyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,
                FileTypeIconConverter.BrushKeyFor(r.Name));
            System.Windows.Controls.Grid.SetColumn(glyph, 0);
            grid.Children.Add(glyph);

            // ---- 中：文件名（主）+ 时间 · 大小（次）----
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var nameText = new TextBlock
            {
                Text = string.IsNullOrEmpty(r.Name) ? "(未命名)" : r.Name,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            stack.Children.Add(nameText);

            var subParts = new List<string>();
            if (!string.IsNullOrEmpty(r.Time)) subParts.Add(r.Time);
            if (!string.IsNullOrEmpty(r.Size)) subParts.Add(r.Size);
            var subText = new TextBlock
            {
                Text = string.Join("  ·  ", subParts),
                FontSize = 12,
                Margin = new Thickness(0, 2, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            subText.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
            stack.Children.Add(subText);

            System.Windows.Controls.Grid.SetColumn(stack, 1);
            grid.Children.Add(stack);

            // ---- 右：状态（圆点 + 文字，不用色块，避免一整排实心标签）----
            string status = (r.Status ?? "").Trim();
            string dotKey = "TextTertiaryBrush";
            string textKey = "TextTertiaryBrush";
            if (status.Contains("完成") || status.Contains("成功"))
            {
                dotKey = "SuccessBrush";
                textKey = "SuccessBrush";
            }
            else if (status.Contains("失败") || status.Contains("错误"))
            {
                dotKey = "DangerBrush";
                textKey = "DangerBrush";
            }
            else if (status.Length == 0)
            {
                status = "未知";
            }

            var badge = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0),
            };
            var dot = new System.Windows.Shapes.Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center };
            dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dotKey);
            badge.Children.Add(dot);
            var badgeText = new TextBlock
            {
                Text = status,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            badgeText.SetResourceReference(TextBlock.ForegroundProperty, textKey);
            badge.Children.Add(badgeText);
            // 状态放最右（用户 2026-12-05：「定位和完成应该互换位置这样才整齐」）：
            // 状态文字长短不一，只有它靠边才能让整列右缘齐平；定位按钮在它左边。
            System.Windows.Controls.Grid.SetColumn(badge, 3);
            grid.Children.Add(badge);

            // 失败行没有文件，不放按钮，免得点了只能弹一句「定位失败」。
            bool finished = status.Contains("完成") || status.Contains("成功");
            if (finished && !string.IsNullOrEmpty(r.Path))
            {
                var locate = new Button
                {
                    Content = "定位",
                    Style = TryFindResource("GhostButton") as Style,
                    FontSize = 11,
                    Padding = new Thickness(8, 2, 8, 3),
                    Margin = new Thickness(0, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Focusable = false,
                };
                locate.SetResourceReference(ForegroundProperty, "TextSecondaryBrush");
                locate.Click += (s2, e2) =>
                {
                    if (!ShellReveal.Reveal(r.Path))
                        Log("定位失败：" + r.Path);
                };
                System.Windows.Controls.Grid.SetColumn(locate, 2);
                grid.Children.Add(locate);
            }

            var row = new Border
            {
                Child = grid,
                Padding = new Thickness(16, 10, 16, 11),
                Background = Brushes.Transparent,
            };
            // 「打开」按钮被删后，打开文件本身的能力留在双击上：不占任何视觉，
            // 也不会让界面变吵（用户 2026-12-05 只要求删按钮，没要求删功能）。
            row.MouseLeftButtonDown += (s2, e2) =>
            {
                if (e2.ClickCount != 2 || string.IsNullOrEmpty(r.Path)) return;
                if (!File.Exists(r.Path)) { Log("文件已不存在：" + r.Path); return; }
                OpenTaskFileByPath(r.Path);
            };
            return row;
        }
    }
}
