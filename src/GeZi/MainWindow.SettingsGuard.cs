using System;
using System.Linq;
using System.Windows;
using GeZi.DownloadEngine;

namespace GeZi
{
    /// <summary>「有任务在跑时不许改设置」的守卫。</summary>
    public partial class MainWindow
    {
        /// <summary>忙碌提示文案。与用户原话保持一致，别改得"更礼貌"。</summary>
        private const string SettingsBusyHint = "有任务正在进行，暂停任务后再改设置";

        /// <summary>当前是否有任务在跑。 判据与工具栏「暂停全部」按钮完全一致（ 或 ）—— 排队中的任务虽然还没开始下， 但一恢复就要用新的并发数，这时候改设置同样会让口径错乱。</summary>
        private bool HasRunningTasks()
        {
            try
            {
                return _tasks.Any(t => t.State == JobState.Downloading || t.State == JobState.Queued);
            }
            catch
            {
                // 理论上不会进：_tasks 是 UI 线程独占的 ObservableCollection。
                // 万一在窗口关闭中途被访问到，按"不拦"处理，别让守卫本身把程序搞挂。
                return false;
            }
        }

        /// <summary>设置页预览拦截用：当前是否处于「有任务在跑」的忙碌态。</summary>
        internal bool IsSettingsBusy()
        {
            return HasRunningTasks();
        }

        /// <summary>预览阶段拦截：控件状态还没变，只弹灵动岛提示并返回 true。</summary>
        internal bool BlockSettingsInteraction()
        {
            if (!HasRunningTasks()) return false;
            ShowIslandNotice(SettingsBusyHint);
            return true;
        }

        /// <summary>忙碌拦截：忙就弹灵动岛提示、返回 true（调用方立刻 return）。</summary>
        /// <param name="origin">触发拦截的控件。</param>
        private bool BlockSettingsWhenBusy(object origin)
        {
            if (!HasRunningTasks()) return false;

            RevertSettingControl(origin);

            // 但必须走 ShowIslandNotice 这条一次性通道：
            ShowIslandNotice(SettingsBusyHint);
            return true;
        }


        /// <summary>把被改动的控件回滚成配置里的真实值。</summary>
        private void RevertSettingControl(object origin)
        {
            if (origin == null || _settingsPage == null || _settings == null) return;

            bool was = _applyingSettings;
            _applyingSettings = true;
            try
            {
                if (ReferenceEquals(origin, _settingsPage.ConcurrentBox))
                {
                    int conc = _settings.ConcurrentTasks;
                    if (conc < 1) conc = 1;
                    if (conc > 3) conc = 3;
                    _settingsPage.ConcurrentBox.SelectedIndex = conc - 1;
                }
                else if (ReferenceEquals(origin, _settingsPage.HddThreadsBox))
                {
                    _settingsPage.HddThreadsBox.SelectedIndex = HddPresetToIndex(_settings.HddMaxConcurrency);
                }
                else if (ReferenceEquals(origin, _settingsPage.UseSystemProxyCheck))
                {
                    _settingsPage.UseSystemProxyCheck.IsChecked = _settings.UseSystemProxy;
                }
                else if (ReferenceEquals(origin, _settingsPage.AutoCleanCheck))
                {
                    _settingsPage.AutoCleanCheck.IsChecked = _settings.AutoClean;
                }
                else if (ReferenceEquals(origin, _settingsPage.StrictVerifyCheck))
                {
                    _settingsPage.StrictVerifyCheck.IsChecked = _settings.StrictVerify;
                }
                else if (ReferenceEquals(origin, _settingsPage.OutDirBox))
                {
                    _settingsPage.OutDirBox.Text = _settings.OutDir;
                }
                else if (ReferenceEquals(origin, _settingsPage.MaxTotalSpeedBox))
                {
                    SyncMaxTotalSpeedBox();
                }
                else if (ReferenceEquals(origin, _settingsPage.SpeedStandardRadio)
                    || ReferenceEquals(origin, _settingsPage.SpeedBoostRadio)
                    || ReferenceEquals(origin, _settingsPage.SpeedOverloadRadio))
                {
                    SyncSpeedTierRadios();
                }
                else if (ReferenceEquals(origin, _settingsPage.MemBufAutoRadio)
                    || ReferenceEquals(origin, _settingsPage.MemBuf64Radio)
                    || ReferenceEquals(origin, _settingsPage.MemBuf128Radio)
                    || ReferenceEquals(origin, _settingsPage.MemBuf256Radio)
                    || ReferenceEquals(origin, _settingsPage.MemBuf512Radio))
                {
                    SyncMemoryBufferRadios();
                }
                else if (ReferenceEquals(origin, _settingsPage.ThemeLightRadio)
                    || ReferenceEquals(origin, _settingsPage.ThemeDarkRadio)
                    || ReferenceEquals(origin, _settingsPage.ThemeSystemRadio))
                {
                    SyncThemeRadios();
                }
                else if (ReferenceEquals(origin, _settingsPage.LinkPoolOffRadio)
                    || ReferenceEquals(origin, _settingsPage.LinkPoolOnRadio))
                {
                    bool on = _settings.AltLinks >= 2;
                    _settingsPage.LinkPoolOnRadio.IsChecked = on;
                    _settingsPage.LinkPoolOffRadio.IsChecked = !on;
                }
                else if (ReferenceEquals(origin, _settingsPage.CloseActionBox))
                {
                    int idx = (int)_settings.OnCloseButton;
                    if (idx < 0) idx = 0;
                    if (idx > 2) idx = 2;
                    _settingsPage.CloseActionBox.SelectedIndex = idx;
                }
                else if (ReferenceEquals(origin, _settingsPage.ClipboardAutoParseCheck))
                {
                    _settingsPage.ClipboardAutoParseCheck.IsChecked = _settings.ClipboardAutoParse;
                }
                else if (IsPanThreadRadio(origin))
                {
                    ClearPanThreadRadios();
                }
                // 其它 sender（「打开目录」「重新检测」「打开下载页」等只读动作）不改设置，
                // 界面状态也没变，无需回滚。
            }
            // 回滚界面控件失败就跳过：设置值本身已在 _applyingSettings 保护下，界面残留由下次刷新纠正
            catch { }
            finally
            {
                _applyingSettings = was;
            }
        }

        private bool IsPanThreadRadio(object origin)
        {
            return ReferenceEquals(origin, _settingsPage.PanThreadQuarkRadio)
                || ReferenceEquals(origin, _settingsPage.PanThreadUcRadio)
                || ReferenceEquals(origin, _settingsPage.PanThreadAliyunRadio)
                || ReferenceEquals(origin, _settingsPage.PanThreadXunleiRadio)
                || ReferenceEquals(origin, _settingsPage.PanThreadC139Radio)
                || ReferenceEquals(origin, _settingsPage.PanThreadPan115Radio)
                || ReferenceEquals(origin, _settingsPage.PanThreadTianyiRadio)
                || ReferenceEquals(origin, _settingsPage.PanThreadPikPakRadio);
        }

        private void ClearPanThreadRadios()
        {
            _settingsPage.PanThreadQuarkRadio.IsChecked = false;
            _settingsPage.PanThreadUcRadio.IsChecked = false;
            _settingsPage.PanThreadAliyunRadio.IsChecked = false;
            _settingsPage.PanThreadXunleiRadio.IsChecked = false;
            _settingsPage.PanThreadC139Radio.IsChecked = false;
            _settingsPage.PanThreadPan115Radio.IsChecked = false;
            _settingsPage.PanThreadTianyiRadio.IsChecked = false;
            _settingsPage.PanThreadPikPakRadio.IsChecked = false;
        }


        // 🚨 守卫必须写在最前面：ApplySettings() 一旦跑起来就已经落盘 + 重建调度器了。

        /// <summary>「同时下载任务数」「机械盘连接上限」两个下拉。</summary>
        internal void OnGuardedSettingChanged(object sender, RoutedEventArgs e)
        {
            if (_settings == null) return;
            if (_applyingSettings) return;
            if (BlockSettingsWhenBusy(sender)) return;

            // 2026-12-05 用户要求：机械盘上允许展开下拉看选项，
            if (ReferenceEquals(sender, _settingsPage.ConcurrentBox) && IsConcurrentLockedToHdd())
            {
                _applyingSettings = true;
                try
                {
                    if (_settingsPage.ConcurrentBox.SelectedIndex != 0) _settingsPage.ConcurrentBox.SelectedIndex = 0;
                }
                finally
                {
                    _applyingSettings = false;
                }
                ShowIslandNotice("机械硬盘只能同时下载一个文件");
                Log("同时下载任务数已改回 1：目标盘是机械硬盘");
                return;
            }

            ApplySettings();
        }



        /// <summary>「转存清理」「严格校验」勾选框。</summary>
        internal void OnGuardedSettingClick(object sender, RoutedEventArgs e)
        {
            if (_applyingSettings) return;
            if (BlockSettingsWhenBusy(sender)) return;
            ApplySettings();
        }


        /// <summary>「跟随 Windows 系统代理」勾选框。</summary>
        internal void OnGuardedProxyChanged(object sender, RoutedEventArgs e)
        {
            if (_applyingSettings) return;
            if (BlockSettingsWhenBusy(sender)) return;
            OnUseSystemProxyChanged(sender, e);
        }


        /// <summary>「浏览…」按钮 —— 选完目录才会 ApplySettings，但开了对话框才发现不让改很气人。</summary>
        internal void OnGuardedBrowseOutDir(object sender, RoutedEventArgs e)
        {
            if (BlockSettingsWhenBusy(sender)) return;
            OnBrowseOutDir(sender, e);
            // 选完目录、ApplySettings 已经跑过 → 再告诉用户这块盘是什么
            HintDiskMediaIfOutDirChanged();
        }
    }
}
