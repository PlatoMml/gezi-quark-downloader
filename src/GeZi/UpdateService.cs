// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using GeZi.Services;
using GeZi.Providers;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Xunlei;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;

namespace GeZi
{
    /// <summary>「检查更新」的 UI 层编排。</summary>
    internal static class UpdateService
    {
        /// <summary>两次检查之间的最小间隔（分钟）。</summary>
        public const double MinCheckIntervalMinutes = 10.0;

        /// <summary>GitHub Releases 列表页（查询失败时给用户的手动入口）。</summary>
        public const string ReleasesPageUrl = GitHubReleaseChecker.ReleasesPageUrl;

        static UpdateService()
        {
            try
            {
                var v = Assembly.GetExecutingAssembly().GetName().Version;
                CurrentVersion = UpdateVersion.FromVersion(v);
            }
            catch
            {
                CurrentVersion = null;
            }
        }

        /// <summary>当前程序版本（从程序集读，不再手写一份）。</summary>
        public static UpdateVersion CurrentVersion { get; private set; }

        /// <summary>最近一次**实际查询**得到的发布信息（下载页地址、更新说明都要用）。</summary>
        public static GitHubRelease Latest { get; private set; }

        /// <summary>当前是否有（未被忽略的）新版本。</summary>
        public static bool HasUpdate { get; private set; }

        /// <summary>由主窗口在启动时注入的配置对象。</summary>
        public static AppSettings Settings { get; private set; }

        /// <summary>主窗口启动时调用：注入配置并立即恢复红点状态。</summary>
        public static void Attach(AppSettings s)
        {
            Settings = s;
            Load(s);
        }

        // ---------------- 纯逻辑（不碰网络，可单测） ----------------

        /// <summary>距上次检查是否已超过最小间隔。</summary>
        public static bool ShouldCheck(long lastTicks, DateTime now)
        {
            if (lastTicks <= 0) return true;
            DateTime last;
            try { last = new DateTime(lastTicks); }
            catch { return true; }

            double minutes = (now - last).TotalMinutes;
            if (minutes < 0) return true;      // 时钟被改过，别卡住
            return minutes >= MinCheckIntervalMinutes;
        }

        /// <summary>判定"算不算有更新"。三条同时成立才算：解析得出版本 &gt; 当前版本，且没被忽略。</summary>
        public static bool ComputeHasUpdate(string latestText, string ignoredText, UpdateVersion current)
        {
            UpdateVersion v;
            if (!UpdateVersion.TryParse(latestText, out v) || v == null) return false;
            if (current == null) return false;
            if (v.CompareTo(current) <= 0) return false;

            UpdateVersion ignored;
            if (UpdateVersion.TryParse(ignoredText, out ignored) && ignored != null && ignored.Equals(v))
                return false;                  // 用户明确忽略过这个版本

            return true;
        }

        /// <summary>启动时调用：用**上次落盘的版本号**恢复红点状态。</summary>
        public static void Load(AppSettings s)
        {
            if (s == null) return;
            HasUpdate = ComputeHasUpdate(s.UpdateLatestVersion, s.UpdateIgnoredVersion, CurrentVersion);
        }

        /// <summary>用户点了「忽略此版本」。</summary>
        public static void IgnoreCurrent(AppSettings s)
        {
            if (s == null) return;
            s.UpdateIgnoredVersion = s.UpdateLatestVersion ?? "";
            HasUpdate = false;
        }

        /// <summary>这个版本是不是被用户忽略过。</summary>
        public static bool IsIgnored(UpdateVersion v)
        {
            if (v == null || Settings == null) return false;
            UpdateVersion ignored;
            if (!UpdateVersion.TryParse(Settings.UpdateIgnoredVersion, out ignored) || ignored == null)
                return false;
            return ignored.Equals(v);
        }

        /// <summary>取消忽略（用户又想看到提醒了）。</summary>
        public static void ClearIgnore(AppSettings s)
        {
            if (s == null) return;
            s.UpdateIgnoredVersion = "";
            HasUpdate = ComputeHasUpdate(s.UpdateLatestVersion, s.UpdateIgnoredVersion, CurrentVersion);
        }

        // ---------------- 检查 ----------------

        /// <summary>记录一次检查尝试（成功或失败都算），供启动节流使用。</summary>
        private static void RecordCheckAttempt(AppSettings s)
        {
            if (s == null) return;
            s.UpdateLastCheckTicks = DateTime.Now.Ticks;
            try { SettingsStore.Save(s); } catch { /* 记录尝试时间失败不影响本次检查 */ }
        }

        /// <summary>启动检查。失败一律静默。</summary>
        /// <param name="onNewUpdate">确认有新版本时回调（UI 线程），用来弹气泡。</param>
        public static async Task RunStartupCheckAsync(AppSettings s, Action<GitHubRelease> onNewUpdate)
        {
            if (s == null) return;
            if (!ShouldCheck(s.UpdateLastCheckTicks, DateTime.Now)) return;

            // 2027-01-01：先记尝试时间再请求；失败也落盘，避免限流/断网时每次打开都重打 API。
            RecordCheckAttempt(s);

            GitHubRelease found = null;
            try
            {
                // 🚨
                var checker = new GitHubReleaseChecker();
                found = await checker.FindLatestAsync();
                if (found == null)
                {
                    FileLog.Write(GeZi.Core.Support.LogLevel.Detail,
                        "[更新] 查询最新版本失败: " + (checker.LastError ?? "未知原因"));
                    return;
                }
            }
            catch (Exception ex)
            {
                // 断网 / 接口改版 —— 启动检查对用户静默（不弹窗），但落一条 Detail：
                // 否则「更新提示长期不出现」在日志里完全无痕。
                FileLog.Write(GeZi.Core.Support.LogLevel.Detail,
                    "[更新] 查询最新版本失败: " + ex.GetType().Name + " " + ex.Message);
                return;
            }

            Apply(s, found, onNewUpdate);
        }

        /// <summary>用户手动点「检查更新」：不做节流，失败也如实抛出（他是真的想知道结果）；同样记录尝试时间。</summary>
        public static async Task<GitHubRelease> CheckNowAsync()
        {
            RecordCheckAttempt(Settings);
            var checker = new GitHubReleaseChecker();
            var found = await checker.FindLatestAsync();
            if (found == null)
                throw new InvalidOperationException(
                    checker.LastError ?? "无法读取 GitHub Releases（网络不通或仓库地址有变）。");
            return found;
        }

        /// <summary>把一次检查结果落到设置与内存状态里。</summary>
        public static void Apply(AppSettings s, GitHubRelease found, Action<GitHubRelease> onNewUpdate)
        {
            if (s == null) return;

            s.UpdateLastCheckTicks = DateTime.Now.Ticks;
            if (found != null && found.IsValid)
            {
                Latest = found;
                s.UpdateLatestVersion = Latest.Version.ToString();
            }
            else
            {
                // 2026-12-27：查询失败（断网/超时）时保留上次已知的最新版本——
                // 旧版会把 UpdateLatestVersion 清空并落盘，下次启动就没缓存可提示了。
                Latest = null;
            }
            HasUpdate = ComputeHasUpdate(s.UpdateLatestVersion, s.UpdateIgnoredVersion, CurrentVersion);

            // 🚨 2026-11-15 修「启动检查找到新版本后从不落盘」：
            // ⚠️ 必须在 UI 线程调用（本类约定：改 AppSettings 的方法只走 UI 线程）。
            try { SettingsStore.Save(s); } catch { }

            if (HasUpdate && onNewUpdate != null && Latest != null)
                onNewUpdate(Latest);
        }
    }
}
