// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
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
    /// <summary>应用内自绘的「气泡通知」（取代 NotifyIcon.ShowBalloonTip）。</summary>
    internal sealed class NotifyToast : Window
    {
        private const int AutoCloseMs = 6000;

        private static NotifyToast _current;

        private readonly DispatcherTimer _timer;
        private readonly TextBlock _title;
        private readonly TextBlock _body;
        private readonly Image _icon;
        private readonly Border _card;
        private bool _closing;

        private NotifyToast()
        {
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Background = Brushes.Transparent;
            FontFamily = (FontFamily)(TryFindResource("AppFontFamily")
                                      ?? new FontFamily("Microsoft YaHei UI, Segoe UI"));
            SnapsToDevicePixels = true;
            UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

            // 跟小窗同一套：WindowChrome（**不是**分层窗口，ClearType 正常）
            System.Windows.Shell.WindowChrome.SetWindowChrome(this,
                new System.Windows.Shell.WindowChrome
                {
                    CaptionHeight = 0,
                    ResizeBorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(0),
                    GlassFrameThickness = new Thickness(0),
                    UseAeroCaptionButtons = false,
                });

            var card = new Border
            {
                BorderThickness = new Thickness(1),
            };
            // 用 SetResourceReference（= 代码版的 DynamicResource）：切主题时会**自己**变色。
            card.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "BorderBrushSoft");

            var grid = new Grid { Width = 320, Margin = new Thickness(14, 12, 14, 12) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _icon = new Image
            {
                Width = 26,
                Height = 26,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 1, 12, 0),
                Stretch = Stretch.Uniform,
            };
            RenderOptions.SetBitmapScalingMode(_icon, BitmapScalingMode.HighQuality);
            Grid.SetColumn(_icon, 0);
            grid.Children.Add(_icon);

            var texts = new StackPanel();
            _title = new TextBlock
            {
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            _title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            _body = new TextBlock
            {
                FontSize = 12,
                LineHeight = 18,
                Margin = new Thickness(0, 4, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            };
            _body.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            texts.Children.Add(_title);
            texts.Children.Add(_body);
            Grid.SetColumn(texts, 1);
            grid.Children.Add(texts);

            card.Child = grid;
            _card = card;
            Content = card;

            _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(AutoCloseMs),
                DispatcherPriority.Background, (s, e) => FadeOutAndClose(), Dispatcher);

            MouseEnter += (s, e) => _timer.Stop();
            MouseLeave += (s, e) => { _timer.Stop(); _timer.Start(); };
            MouseLeftButtonUp += (s, e) => FadeOutAndClose();
            // Esc 关掉：toast 抢了焦点时，键盘用户总得有办法把它弄走，
            // 否则只能等它自己超时（或去够鼠标）。
            PreviewKeyDown += (s, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Escape) { FadeOutAndClose(); e.Handled = true; }
            };
            Loaded += (s, e) =>
            {
                DialogChrome.ApplyRoundedCorners(this);
                // 气泡出现：淡入 + 从下方 8px 滑上来（大厂通知的轻量入场，不触发布局）
                try
                {
                    var shift = new TranslateTransform(0, 8);
                    _card.RenderTransform = shift;
                    _card.Opacity = 0;
                    var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    };
                    var move = new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(180))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    };
                    _card.BeginAnimation(UIElement.OpacityProperty, fade);
                    shift.BeginAnimation(TranslateTransform.YProperty, move);
                }
                catch
                {
                    // 入场动画失败只影响观感，气泡照常显示
                }
            };
            Closed += (s, e) =>
            {
                // 气泡关闭时停不掉动画计时器最多多跑一帧，窗口已 Close，不影响下一次提示
                try { _timer.Stop(); } catch { }
                if (ReferenceEquals(_current, this)) _current = null;
            };
        }

        /// <summary>弹一条通知（同一时刻只保留一条，新的顶掉旧的）。</summary>
        internal static void Show(string title, string text, BitmapSource icon)
        {
            try
            {
                if (_current != null)
                {
                    // 关掉上一条气泡失败就放弃（它可能已被用户点掉）：新气泡仍会替换 _current 正常显示
                    try { _current.Close(); } catch { }
                    _current = null;
                }

                var t = new NotifyToast();
                t._title.Text = title ?? "";
                t._body.Text = text ?? "";
                if (icon != null) t._icon.Source = icon;
                else t._icon.Visibility = Visibility.Collapsed;

                _current = t;
                t.Show();
                t.Place();
                t._timer.Start();
            }
            catch (Exception ex)
            {
                // 通知弹不出来**绝不能**影响主流程（它只是个提示），所以照旧吞掉，
                // 出问题时连"通知失败了"都不知道，只能看到"该有提示的地方没提示"。
                System.Diagnostics.Debug.WriteLine("NotifyToast.Show 失败：" + ex);
            }
        }

        /// <summary>摆到工作区右下角（`WorkArea` 已经扣掉任务栏）。</summary>
        /// <summary>淡出后关闭（120ms）；重复调用只生效一次。</summary>
        private void FadeOutAndClose()
        {
            if (_closing) return;
            _closing = true;
            try
            {
                var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(120))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
                };
                fade.Completed += (_, __) => { try { Close(); } catch { /* 关闭失败忽略，避免动画回调抛异常 */ } };
                _card.BeginAnimation(UIElement.OpacityProperty, fade);
            }
            catch
            {
                try { Close(); } catch { /* 动画失败时直接关闭，关闭异常忽略 */ }
            }
        }

        private void Place()
        {
            UpdateLayout();
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - ActualWidth - 12;
            Top = wa.Bottom - ActualHeight - 12;
        }
    }
}
