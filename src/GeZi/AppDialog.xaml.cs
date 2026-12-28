// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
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
    /// <summary>统一的自绘对话框，取代系统 。</summary>
    public partial class AppDialog : Window
    {
        private MessageBoxResult _result = MessageBoxResult.None;
        private MessageBoxResult _defaultResult = MessageBoxResult.OK;

        private AppDialog()
        {
            InitializeComponent();
        }

        // ============================================================

        public static MessageBoxResult Show(Window owner, string text)
        {
            return Show(owner, text, "提示", MessageBoxButton.OK,
                        MessageBoxImage.Information, MessageBoxResult.OK);
        }

        public static MessageBoxResult Show(Window owner, string text, string title)
        {
            return Show(owner, text, title, MessageBoxButton.OK,
                        MessageBoxImage.Information, MessageBoxResult.OK);
        }

        public static MessageBoxResult Show(Window owner, string text, string title,
                                            MessageBoxButton button)
        {
            return Show(owner, text, title, button,
                        MessageBoxImage.Information, DefaultFor(button));
        }

        public static MessageBoxResult Show(Window owner, string text, string title,
                                            MessageBoxButton button, MessageBoxImage icon)
        {
            return Show(owner, text, title, button, icon, DefaultFor(button));
        }

        public static MessageBoxResult Show(Window owner, string text, string title,
                                            MessageBoxButton button, MessageBoxImage icon,
                                            MessageBoxResult defaultResult)
        {
            try
            {
                var dlg = new AppDialog();
                if (owner != null && owner.IsVisible)
                {
                    dlg.Owner = owner;
                    dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                }
                else
                {
                    dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                }

                dlg.Configure(text, title, button, icon, defaultResult);
                dlg.ShowDialog();
                return dlg._result;
            }
            catch
            {
                // 2026-12-28：自绘弹窗自身失败时退回系统弹窗，避免异常冒泡成「程序遇到一个内部错误」。
                try
                {
                    if (owner != null && owner.IsVisible)
                        System.Windows.MessageBox.Show(owner, text, title, button, icon);
                    else
                        System.Windows.MessageBox.Show(text, title, button, icon);
                }
                catch
                {
                    // 系统弹窗也失败时不再抛回 UI 线程
                }
                return defaultResult;
            }
        }

        // ============================================================

        /// <summary>显示一个对话框，并在右下角带一个「此后不再提示」勾选框。</summary>
        /// <param name="dontAskAgain">输出：用户是否勾选了「此后不再提示」</param>
        /// <returns>主按钮 = OK，次按钮 = Cancel，右上角 X / Esc = None（没点任何按钮，调用方可区分「反悔」与「点了次按钮」）</returns>
        public static MessageBoxResult ShowWithDontAsk(Window owner, string text, string title,
                                                       string primaryText, string secondaryText,
                                                       MessageBoxImage icon, out bool dontAskAgain)
        {
            dontAskAgain = false;
            try
            {
                var dlg = new AppDialog();
                if (owner != null && owner.IsVisible)
                {
                    dlg.Owner = owner;
                    dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                }
                else
                {
                    dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                }

                dlg.Configure(text, title, MessageBoxButton.OKCancel, icon, MessageBoxResult.OK);

                // ⚠️ 必须认准 AppDialog 内部 OKCancel 的槽位映射（见 SetupButtons）：
                dlg.Btn2.Content = primaryText;
                dlg.Btn1.Content = secondaryText;
                dlg.Btn2.MinWidth = 108;
                dlg.Btn1.MinWidth = 108;
                dlg.DontAskCheck.Visibility = Visibility.Visible;

                dlg.ShowDialog();
                dontAskAgain = dlg.DontAskCheck.IsChecked == true;
                return dlg._result;
            }
            catch
            {
                try
                {
                    if (owner != null && owner.IsVisible)
                        System.Windows.MessageBox.Show(owner, text, title, MessageBoxButton.OKCancel, icon);
                    else
                        System.Windows.MessageBox.Show(text, title, MessageBoxButton.OKCancel, icon);
                }
                catch
                {
                    // 系统弹窗也失败时不再抛回 UI 线程
                }
                return MessageBoxResult.OK;
            }
        }

        private static MessageBoxResult DefaultFor(MessageBoxButton button)
        {
            switch (button)
            {
                case MessageBoxButton.YesNo: return MessageBoxResult.Yes;
                case MessageBoxButton.OKCancel: return MessageBoxResult.OK;
                case MessageBoxButton.YesNoCancel: return MessageBoxResult.Yes;
                default: return MessageBoxResult.OK;
            }
        }

        // ============================================================

        /// <summary>把文案、按钮组合、图标语义铺进界面。</summary>
        private void Configure(string text, string title, MessageBoxButton button,
                               MessageBoxImage icon, MessageBoxResult defaultResult)
        {
            // 窗口标题也要跟着内容变（任务栏 / Alt-Tab / UIA 都读这个），
            // 只改 TitleText 的话，所有对话框在系统层面都叫「提示」。
            this.Title = string.IsNullOrEmpty(title) ? "提示" : title;
            TitleText.Text = this.Title;
            BodyText.Text = text ?? "";
            _defaultResult = defaultResult;

            SetupIcon(icon);
            SetupButtons(button, defaultResult);
        }

        /// <summary>图标按语义分三色：信息=主色、警告=琥珀、错误=红。</summary>
        private void SetupIcon(MessageBoxImage icon)
        {
            string geoKey;
            string bgKey;
            string strokeKey;

            switch (icon)
            {
                case MessageBoxImage.Warning:
                    geoKey = "IconWarning";
                    bgKey = "WarningLightBrush";
                    strokeKey = "WarningBrush";
                    break;
                case MessageBoxImage.Error:
                    geoKey = "IconXCircle";
                    bgKey = "DangerLightBrush";
                    strokeKey = "DangerBrush";
                    break;
                case MessageBoxImage.Question:
                    geoKey = "IconInfo";
                    bgKey = "PrimaryLightBrush";
                    strokeKey = "PrimaryBrush";
                    break;
                default: // Information
                    geoKey = "IconInfo";
                    bgKey = "PrimaryLightBrush";
                    strokeKey = "PrimaryBrush";
                    break;
            }

            try { IconPath.Data = (Geometry)FindResource(geoKey); } catch { /* 取不到几何资源时保留 XAML 里的 IconInfo 默认图标 */ }
            try { IconBox.Background = (Brush)FindResource(bgKey); } catch { /* 取不到底色时保留 XAML 默认圆底，图标仍显示 */ }
            try { IconPath.Stroke = (Brush)FindResource(strokeKey); } catch { /* 取不到描边色时用 Path 默认前景，图标仍看得见 */ }
        }

        /// <summary>按钮按 Windows 习惯排列：主操作在最右（回车默认）、次操作在左。</summary>
        private void SetupButtons(MessageBoxButton button, MessageBoxResult defaultResult)
        {
            switch (button)
            {
                case MessageBoxButton.OK:
                    Btn1.Content = "确定";
                    Btn1.Tag = MessageBoxResult.OK;
                    Btn2.Visibility = Visibility.Collapsed;
                    Btn3.Visibility = Visibility.Collapsed;
                    break;

                case MessageBoxButton.OKCancel:
                    Btn2.Content = "确定";
                    Btn2.Tag = MessageBoxResult.OK;
                    Btn1.Content = "取消";
                    Btn1.Tag = MessageBoxResult.Cancel;
                    Btn3.Visibility = Visibility.Collapsed;
                    break;

                case MessageBoxButton.YesNo:
                    Btn2.Content = "是(Y)";
                    Btn2.Tag = MessageBoxResult.Yes;
                    Btn1.Content = "否(N)";
                    Btn1.Tag = MessageBoxResult.No;
                    Btn3.Visibility = Visibility.Collapsed;
                    break;

                case MessageBoxButton.YesNoCancel:
                    Btn3.Content = "是(Y)";
                    Btn3.Tag = MessageBoxResult.Yes;
                    Btn2.Content = "否(N)";
                    Btn2.Tag = MessageBoxResult.No;
                    Btn1.Content = "取消";
                    Btn1.Tag = MessageBoxResult.Cancel;
                    Btn3.Visibility = Visibility.Visible;
                    break;
            }

            // 默认按钮用主色实心，其余用次要样式 —— 一眼看出回车会触发哪个
            ApplyDefaultHighlight();
        }

        private void ApplyDefaultHighlight()
        {
            var primary = TryFindResource("PrimaryButton") as Style;
            var secondary = TryFindResource("SecondaryButton") as Style;

            foreach (var b in new[] { Btn1, Btn2, Btn3 })
            {
                if (b.Visibility != Visibility.Visible) continue;
                bool isDefault = b.Tag is MessageBoxResult r && r == _defaultResult;
                if (primary != null && secondary != null)
                    b.Style = isDefault ? primary : secondary;
            }
        }

        // ============================================================

        private void OnTitleBarDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { /* 按下与移动之间已松开鼠标时 DragMove 会抛，窗口不移动即可 */ }
            }
        }

        private void OnButton1(object sender, RoutedEventArgs e) { Finish(Btn1); }
        private void OnButton2(object sender, RoutedEventArgs e) { Finish(Btn2); }
        private void OnButton3(object sender, RoutedEventArgs e) { Finish(Btn3); }

        private void Finish(System.Windows.Controls.Button b)
        {
            _result = b.Tag is MessageBoxResult r ? r : MessageBoxResult.None;
            Close();
        }

        private void OnCancel(object sender, RoutedEventArgs e)
        {
            // 点右上角 X / Esc：没点任何按钮 → 返回 None，让调用方有机会区别对待。
            _result = MessageBoxResult.None;

            // 如果是 OK-only 的提示窗，关闭即视为已读
            if (Btn2.Visibility == Visibility.Collapsed && Btn3.Visibility == Visibility.Collapsed)
                _result = MessageBoxResult.OK;
            Close();
        }

        /// <summary>Esc = 取消（或 OK-only 时关闭）；回车 = 默认按钮。</summary>
        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                OnCancel(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Enter)
            {
                foreach (var b in new[] { Btn1, Btn2, Btn3 })
                {
                    if (b.Visibility == Visibility.Visible && b.Tag is MessageBoxResult r
                        && r == _defaultResult)
                    {
                        Finish(b);
                        e.Handled = true;
                        return;
                    }
                }
            }
            base.OnPreviewKeyDown(e);
        }

        /// <summary>入场淡入 + 轻微上移，避免弹窗"啪"地砸出来。</summary>
        protected override void OnContentRendered(EventArgs e)
        {
            base.OnContentRendered(e);
            try
            {
                RootCard.Opacity = 0;
                var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(130));
                RootCard.BeginAnimation(OpacityProperty, fade);
            }
            catch
            {
                // RootCard 已在 XAML 实例化，动画对有效依赖属性不会失败，保留只为入场动画绝不挡住弹窗
            }
        }
    }
}
