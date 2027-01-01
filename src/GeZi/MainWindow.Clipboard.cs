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

        // ---------------- 剪贴板自动解析（2026-10-08） ----------------

        /// <summary>把两件**绑在窗口句柄上**的事挂到当前句柄上： ① 跨进程激活消息钩子（再点一次 exe 时由本进程自己把窗口拉起来）； ② 剪贴板监听（按设置，见 ）。</summary>
        private void AttachWindowHooks()
        {
            try
            {
                var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (h == IntPtr.Zero) return;      // 句柄还没建好，等下一次事件
                if (h == _hooksOnHwnd) return;     // 这个句柄已经挂过了

                bool hooked = false;
                try
                {
                    var src = System.Windows.Interop.HwndSource.FromHwnd(h);
                    if (src != null)
                    {
                        src.AddHook(WndProc);
                        hooked = true;
                    }
                }
                catch (Exception ex)
                {
                    // 源已随窗口销毁：**不记账**，句柄重建（SourceInitialized）会重新走这条路径。
                    LogDetail("窗口消息钩子安装失败，句柄重建后重试: " + ex.Message);
                }

                if (!hooked) return;

                _hooksOnHwnd = h;
                ApplyClipboardListener();
            }
            catch (Exception ex)
            {
                LogDetail("窗口消息钩子安装失败: " + ex.Message);
            }
        }


        /// <summary>按设置挂上 / 摘掉剪贴板监听（幂等）。</summary>
        private void ApplyClipboardListener()
        {
            try
            {
                // ⚠️ 注册必须**有窗口句柄之后**（HWND 存在前是 IntPtr.Zero）——
                //    这也是它不能写在构造函数里的原因。
                var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (h == IntPtr.Zero) return;

                bool want = _settings.ClipboardAutoParse;

                // 句柄与设置都没变 → 已经是对的，什么都不用做。
                if (want && _clipboardHookHwnd == h) return;
                if (!want && _clipboardHookHwnd == IntPtr.Zero) return;

                // 先摘掉旧注册。旧句柄若已销毁，这次摘除会失败 —— 无所谓，
                // 注册本来就是随句柄一起消失的。
                if (_clipboardHookHwnd != IntPtr.Zero)
                {
                    NativeMethods.RemoveClipboardFormatListener(_clipboardHookHwnd);
                    _clipboardHookHwnd = IntPtr.Zero;
                }
                if (!want) return;

                if (NativeMethods.AddClipboardFormatListener(h))
                {
                    _clipboardHookHwnd = h;
                }
                else
                {
                    // 基本只会在句柄无效时发生；但既然失败了就说清楚 ——
                    // 让用户知道"复制链接没反应"不是链接的问题。
                    LogDetail("剪贴板监听开启失败（Win32 错误码 " + Marshal.GetLastWin32Error()
                        + "），复制分享链接不会自动解析。");
                }
            }
            catch (Exception ex)
            {
                LogDetail("剪贴板监听设置失败: " + ex.Message);
            }
        }


        /// <summary>设置页「剪贴板」开关。</summary>
        internal void OnClipboardAutoParseChanged(object sender, RoutedEventArgs e)
        {
            // 回填控件时也会触发 Click（走 _applyingSettings 保护，同其它设置项）
            if (_applyingSettings) return;
            if (BlockSettingsWhenBusy(sender)) return;
            try
            {
                bool on = _settingsPage.ClipboardAutoParseCheck.IsChecked == true;
                _settings.ClipboardAutoParse = on;
                SettingsStore.Save(_settings);
                ApplyClipboardListener();
                Log(on ? "已开启剪贴板监听：复制网盘分享链接会自动解析。"
                       : "已关闭剪贴板监听。");

                // 关掉时清掉去重标记：重新打开后，用户再复制同一条链接应该能正常解析，
                // 不该被"上次已经处理过"的记忆挡住。
                if (!on) _clipboardLastPwdId = null;
            }
            catch (Exception ex)
            {
                LogDetail("剪贴板设置保存失败: " + ex.Message);
            }
        }


        /// <summary>收到「剪贴板内容变了」的系统通知。</summary>
        private void OnClipboardChanged()
        {
            try
            {
                // 退出流程里不再处理：这时窗口/托盘可能已经拆掉了。
                if (_exiting) return;

                // 关了开关就不再处理。一般走不到这里（关了就直接摘注册），
                if (!_settings.ClipboardAutoParse) return;

                string text = TryReadClipboardText();
                if (string.IsNullOrEmpty(text)) return;

                // 🚨🚨 2026-11-01（用户要求「自动解析链接只会解析夸克这一个，
                var share = PanUrlParser.Parse(text);
                if (share == null || string.IsNullOrEmpty(share.ShareId))
                {
                    // 发起的动作，为一句"这不能解析"打断他很粗暴 —— 何况口令在聊天记录里
                    return;
                }

                // 去重键要带上网盘类型：不同网盘的分享 ID 可能撞车。
                string dedupKey = share.Kind + ":" + share.ShareId;
                if (string.Equals(dedupKey, _clipboardLastPwdId, StringComparison.Ordinal))
                {
                    // 同一条分享的重复通知 → 不再重复发请求。见 _clipboardLastPwdId 的注释。
                    // （要重新解析，直接点「解析」按钮即可 —— 手动路径不受这个标记影响。）
                    return;
                }
                _clipboardLastPwdId = dedupKey;

                // 提取码已由 PanUrlParser 从**整段文本**里解析好
                // （链接自带 pwd= 的能认，文案里的「提取码：abcd」也能认）。
                FillAndParse(share.RawUrl, share.Passcode);
            }
            catch (Exception ex)
            {
                try { Log("剪贴板自动解析失败: " + ex.Message); } catch { /* Log 走 EnqueueLog、落盘走 FileLog，两者各自带 try/catch，抛不出来；这里只是不让 catch 块自己再抛，真正的失败原因已经进了日志。 */ }
            }
        }


        /// <summary>URL 里合法的字符（RFC 3986 的 unreserved + 保留字 + `%`）。</summary>
        private static bool IsUrlChar(char c)
        {
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
                return true;
            return "-._~:/?#[]@!$&'()*+,;=%".IndexOf(c) >= 0;
        }


        /// <summary>URL 的主机是不是夸克自己（quark.cn / *.quark.cn）。</summary>
        private static bool IsQuarkHost(string url)
        {
            try
            {
                Uri u;
                if (!Uri.TryCreate(url, UriKind.Absolute, out u)) return false;
                if (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) return false;
                string h = u.Host;
                return h.Equals("quark.cn", StringComparison.OrdinalIgnoreCase)
                    || h.EndsWith(".quark.cn", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }


        /// <summary>尽力读一次剪贴板文本：不是文本、或实在抢不到剪贴板时返回 null。</summary>
        private static string TryReadClipboardText()
        {
            for (int attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    if (!Clipboard.ContainsText()) return null;
                    return Clipboard.GetText();
                }
                catch (Exception)
                {
                    Thread.Sleep(20);
                }
            }
            return null;
        }


        /// <summary>把一条分享链接**填进界面并解析**（复用「解析」按钮那套实现，包括按钮加载态与失败提示）。</summary>
        private void FillAndParse(string url, string passcode)
        {
            try
            {
                // ① 必须切回「分享链接」模式 —— 这不只是"让结果看得见"：
                if (_downloadPage.ShareModeRadio.IsChecked != true)
                    _downloadPage.ShareModeRadio.IsChecked = true;

                // 2=设置 3=登录），所以把页面也指过去，否则用户在设置页复制的链接，
                Tabs.SelectedIndex = 0;
            }
            catch
            {
                // 切模式/切页签只为让结果可见；控件还没建好（启动早期）时抛了也无妨，下面照样写入 _downloadPage.LinkBox/_downloadPage.PassBox 并调 OnParseClick，解析按当前模式走。
            }

            _downloadPage.LinkBox.Text = url;
            _downloadPage.LinkBox.CaretIndex = url.Length;

            // 留着它会"用错码"，解析失败时还完全看不出原因。
            _downloadPage.PassBox.Text = passcode ?? "";

            LogDetail("剪贴板里发现网盘分享链接，自动解析…");
            OnParseClick(null, null);
        }
    }
}
