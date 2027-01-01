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

        /// <summary>主题切换 = 「双快照 + 圆形揭示」。</summary>
        private void PlayThemeReveal(FrameworkElement origin, AppTheme want, Action afterApply)
        {
            var rootEl = RootBorder as FrameworkElement;
            if (rootEl == null || origin == null) { ThemeManager.SetTheme(want); afterApply(); return; }

            double w = rootEl.ActualWidth, h = rootEl.ActualHeight;
            if (w < 1 || h < 1) { ThemeManager.SetTheme(want); afterApply(); return; }

            Point center;
            try
            {
                center = origin.TranslatePoint(
                    new Point(origin.ActualWidth / 2, origin.ActualHeight / 2), rootEl);
            }
            catch
            {
                center = new Point(w / 2, h / 2);
            }

            double maxR = Math.Sqrt(
                Math.Pow(Math.Max(center.X, w - center.X), 2) +
                Math.Pow(Math.Max(center.Y, h - center.Y), 2));

            // ① 旧快照垫底（圆外露出来的就是它）。
            //    ⚠️ 2026-10-18 用户实测不接受模糊 → 必须全分辨率（0.6 倍铺满全窗必糊）。
            ThemeOldSnapshot.Source = CaptureRoot(rootEl);
            ThemeOldSnapshot.Visibility = Visibility.Visible;

            // ② 换肤 + 提示文案 + 强制布局
            ThemeManager.SetTheme(want);
            UpdateThemeHint();
            rootEl.UpdateLayout();

            // ③ 真实界面加圆形 Clip（半径 0 → 圆外立刻露出旧图）
            var clip = new EllipseGeometry(center, 0, 0);
            rootEl.Clip = clip;

            // ④ 动画：只放大裁剪圆
            int my = ++_themeRevealSeq;
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
            var dur = TimeSpan.FromMilliseconds(420);
            var rx = new DoubleAnimation(0, maxR, dur) { EasingFunction = ease };
            var ry = new DoubleAnimation(0, maxR, dur) { EasingFunction = ease };
            rx.Completed += (s, e) =>
            {
                if (my != _themeRevealSeq) return;
                try { afterApply(); } catch { /* afterApply 内部每一步都自带兜底（SettingsStore.Save 全捕获、两个 Refresh 各有 try、Log 走 EnqueueLog），且下一行无条件清 Clip，动画收尾不会停在裁剪态。 */ }
                rootEl.Clip = null;
                ThemeOldSnapshot.Visibility = Visibility.Collapsed;
                ThemeOldSnapshot.Source = null;
            };
            clip.BeginAnimation(EllipseGeometry.RadiusXProperty, rx);
            clip.BeginAnimation(EllipseGeometry.RadiusYProperty, ry);
        }


        /// <summary>设置页「个性化」三选一切换。</summary>
        internal void OnThemeChanged(object sender, RoutedEventArgs e)
        {
            // 加载配置回填控件时也会触发 Checked，必须挡掉（否则会把 System 又写回成具体值）
            if (_applyingSettings) return;
            if (BlockSettingsWhenBusy(sender)) return;

            AppTheme want;
            if (_settingsPage.ThemeDarkRadio.IsChecked == true) want = AppTheme.Dark;
            else if (_settingsPage.ThemeSystemRadio.IsChecked == true) want = AppTheme.System;
            else want = AppTheme.Light;

            try
            {
                // 换肤后的收尾（动画结束时才做：存盘 / 日志 / 提示文案）
                Action persist = () =>
                {
                    _settings.Theme = want;
                    SettingsStore.Save(_settings);
                    UpdateThemeHint();
                    // 「当前状态」四行与四张网盘卡的颜色都是构建时从资源里取的，
                    // 换肤后必须重建一次，否则会停留在旧主题的配色上。
                    try { RefreshPanStateList(); } catch { }
                    try { RefreshPanCards(); } catch { /* 四张网盘卡的颜色是构建时从资源取的；这次没重建只是停留旧主题配色，下次换肤或登录刷新会重建。 */ }
                    Log(ThemeLogText(want));
                };

                // 目标明暗（选「跟随系统」时按当前系统判断）
                bool targetDark = want == AppTheme.Dark
                    || (want == AppTheme.System && ThemeManager.IsSystemDark());

                // 明暗实际没变（例如 浅色 ↔ 跟随系统，而系统本来就是浅色）→ 直接切，不播动画
                if (targetDark == ThemeManager.IsDarkEffective)
                {
                    ThemeManager.SetTheme(want);
                    persist();
                    return;
                }

                // 2026-10-18 用户又反馈「切换时整个界面特别模糊」→ 旧快照改回全分辨率
                PlayThemeReveal(sender as FrameworkElement, want, persist);
            }
            catch (Exception ex)
            {
                Log("切换主题失败：" + ex.Message);
            }
        }


        /// <summary>把配置里的主题回填到单选按钮（加载设置时调用）。</summary>
        private void SyncThemeRadios()
        {
            try
            {
                switch (_settings.Theme)
                {
                    case AppTheme.Dark: _settingsPage.ThemeDarkRadio.IsChecked = true; break;
                    case AppTheme.Light: _settingsPage.ThemeLightRadio.IsChecked = true; break;
                    default: _settingsPage.ThemeSystemRadio.IsChecked = true; break;
                }
                UpdateThemeHint();
            }
            catch
            {
                // 启动时主题已由 App 里的 ThemeManager.Initialize 应用，这里只回填单选按钮；控件异常时按钮停在默认项，实际配色不受影响。
            }
        }


        /// <summary>说明行的文案随选择变化： 选「跟随系统」时要讲清"系统是深色/浅色"以及"改系统会自动跟"， 否则用户会疑惑"我明明选了跟随系统，现在到底是哪个"。</summary>
        private void UpdateThemeHint()
        {
            try
            {
                if (_settingsPage.ThemeHintText == null) return;

                if (_settingsPage.ThemeSystemRadio.IsChecked == true)
                {
                    // 🚨 2026-11-04 用户要求：文案必须**短到一行**。
                    // ⇒ 文案必须和另外两句一样是单行，卡片高度才恒定。
                    _settingsPage.ThemeHintText.Text = "跟随系统自动切换";
                }
                else if (_settingsPage.ThemeDarkRadio.IsChecked == true)
                {
                    _settingsPage.ThemeHintText.Text = "始终使用深色界面，不受系统设置影响。";
                }
                else
                {
                    _settingsPage.ThemeHintText.Text = "始终使用浅色界面，不受系统设置影响。";
                }
            }
            catch
            {
                // 说明行是纯文案，失败时保留上一句；下一次切换主题会重写。
            }
        }


        private static string ThemeLogText(AppTheme t)
        {
            if (t == AppTheme.Dark) return "外观已切换为深色";
            if (t == AppTheme.Light) return "外观已切换为浅色";
            return "外观已设为跟随系统（当前" + (ThemeManager.IsSystemDark() ? "深色" : "浅色") + "）";
        }


        /// <summary>主题切换后重画托盘图标（2026-10-04 新增）。</summary>
        private void OnThemeChangedRedrawTray(bool isDark)
        {
            try
            {
                if (_exiting) return;
                // 保险：跟随系统模式下 ThemeManager 已切回 UI 线程，这里再兜一层。
                if (!Dispatcher.CheckAccess())
                {
                    Dispatcher.BeginInvoke(new Action(() => OnThemeChangedRedrawTray(isDark)));
                    return;
                }
                _tray?.RefreshIcon();
            }
            catch
            {
                // 托盘图标重绘失败只是图标与新主题不一致；下一次主题切换（静态事件还在）或 InitTray 重建托盘时会再刷。
            }
        }
    }
}
