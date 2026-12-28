// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// MainWindow partial（2026-10-24拆分）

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
using GeZi.DownloadEngine.Planning;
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

        /// <summary>取当前账号网盘里这些文件的直链。</summary>
        /// <summary>取当前账号网盘里这些文件的直链。</summary>
        private async Task<IReadOnlyList<DownloadLink>> OwnLinksAsync(IList<PanFileEntry> files)
        {
            if (files == null || files.Count == 0)
                return new List<DownloadLink>();

            var targets = new List<LinkTarget>(files.Count);
            foreach (var f in files)
                targets.Add(new LinkTarget { Fid = f.Fid, Token = f.Token ?? "", Name = f.Name ?? "" });

            if (OwnIsQuarkLike)
                return await LinkFetchGateway.FetchQuarkOwnAsync(_panAccount.Client, targets).ConfigureAwait(true);

            if (_panAccount.OwnProvider == null)
                throw new InvalidOperationException(ActivePanDisplayName + " 客户端未就绪，请重新登录。");
            var links = await LinkFetchGateway
                .FetchProviderOwnAsync(_panAccount.OwnProvider, targets).ConfigureAwait(true);
            PersistProviderToken();      // 同上：取直链同样会走换 token
            return links;
        }

        // ==== 取链水位（2026-12-28：取链批次上限 = 同时下载任务数） ====

        /// <summary>水位满足时由 唤醒等待方。</summary>
        private TaskCompletionSource<bool> _watermarkTcs;

        /// <summary>当前调度器实际允许的同时下载任务数（1/2/3；机械盘可能为 1）。</summary>
        private int CurrentConcurrentTasks()
        {
            var s = _scheduler;
            if (s != null && s.MaxConcurrent > 0) return s.MaxConcurrent;
            return EffectiveConcurrentTasks();
        }

        /// <summary>已取链但还没结束的任务数（排队 + 下载中 + 暂停 + 取消中；暂停仍占调度槽）。</summary>
        private int ActivePipelineCount()
        {
            int n = 0;
            for (int i = 0; i < _tasks.Count; i++)
            {
                var t = _tasks[i];
                if (t == null) continue;
                var st = t.State;
                if (st == JobState.Queued || st == JobState.Downloading
                    || st == JobState.Paused || st == JobState.Cancelling) n++;
            }
            return n;
        }

        /// <summary>还能再取几个文件：并发数 - 已取链未完成数；≤0 表示等槽位。</summary>
        private int WatermarkNeed()
        {
            int conc = CurrentConcurrentTasks();
            if (conc < 1) conc = 1;
            int need = conc - ActivePipelineCount();
            return need > 0 ? need : 0;
        }

        /// <summary>水位满足 = 还有空槽可以取下一批（已取链未完成 &lt; 并发数）。</summary>
        private bool WatermarkSatisfied()
        {
            return WatermarkNeed() > 0;
        }

        /// <summary>兼容旧调用：新水位按实际并发数动态算，不再用固定低水位。</summary>
        private void ResetQueueWatermark()
        {
        }

        /// <summary>进度回调里调一次：水位满足就唤醒正在等的取链循环。</summary>
        private void PumpWatermark()
        {
            var tcs = _watermarkTcs;
            if (tcs == null || tcs.Task.IsCompleted) return;
            if (!WatermarkSatisfied()) return;
            tcs.TrySetResult(true);
        }

        /// <summary>等到出现空槽再返回；严格不提前取下一批（取消可打断）。</summary>
        private async Task WaitForWatermarkAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            while (!WatermarkSatisfied())
            {
                ct.ThrowIfCancellationRequested();
                var tcs = new TaskCompletionSource<bool>();
                _watermarkTcs = tcs;
                try
                {
                    await Task.WhenAny(tcs.Task, Task.Delay(2000, ct)).ConfigureAwait(true);
                }
                finally
                {
                    _watermarkTcs = null;
                }
            }
        }

        // ==== 一次下载=一任务 ====

        /// <summary>一次「点下载」对应的任务分组（ID 决定分组边界，Name 决定显示什么）。</summary>
        private sealed class TaskGroupRef
        {
            public string Id;
            public string Name;
        }

        /// <summary>任务分组的单调自增序号：同时用于唯一 ID 与显示名「下载任务N」。</summary>
        private int _taskGroupSeq;

        /// <summary>为「下载这些文件」造任务分组（按先后顺序显示为 下载任务1、下载任务2…）。</summary>
        private TaskGroupRef MakeTaskGroupFromItems(IList<DownloadItem> items)
        {
            return NewTaskGroupRef();
        }

        /// <summary>造一个任务分组（两条下载入口共用）。</summary>
        private TaskGroupRef NewTaskGroupRef()
        {
            int seq = ++_taskGroupSeq;
            return new TaskGroupRef
            {
                Id = "tg:" + DateTime.Now.Ticks.ToString() + ":" + seq,
                Name = "下载任务" + seq,
            };
        }

        private TaskGroupRef MakeTaskGroup(IList<ShareFileItem> selected)
        {
            return NewTaskGroupRef();
        }

        /// <summary>刷新合并按钮的文案与图标：有任务在跑 → 「⏸ 暂停全部」；否则有暂停的 → 「▶ 恢复全部」； 都没有 → 置灰（点了也没意义）。</summary>
        /// <param name="force">true = 忽略签名缓存强制重建（按钮刚被点击时用）。</param>
        private void UpdatePauseAllButton(bool force = false)
        {
            if (_tasksPage == null || _tasksPage.PauseAllBtn == null) return;

            bool anyRunning = _tasks.Any(t => t.State == JobState.Downloading || t.State == JobState.Queued);
            bool anyPaused = _tasks.Any(t => t.State == JobState.Paused);
            string sig = anyRunning ? "run" : (anyPaused ? "pause" : "idle");
            if (!force && sig == _pauseAllSig) return;
            _pauseAllSig = sig;

            _tasksPage.PauseAllBtn.IsEnabled = anyRunning || anyPaused;
            if (anyRunning)
            {
                _tasksPage.PauseAllBtn.Content = BuildToolIconText("IconPause", "暂停全部", 2.0);
                _tasksPage.PauseAllBtn.ToolTip = "暂停所有正在下载 / 排队的任务";
            }
            else if (anyPaused)
            {
                _tasksPage.PauseAllBtn.Content = BuildToolIconText("IconPlay", "恢复全部", 1.6);
                _tasksPage.PauseAllBtn.ToolTip = "恢复所有已暂停的任务";
            }
            else
            {
                // 无任务置灰；固定「暂停全部」。
                _tasksPage.PauseAllBtn.Content = BuildToolIconText("IconPause", "暂停全部", 2.0);
                _tasksPage.PauseAllBtn.ToolTip = "当前没有任务";
            }
        }

        /// <summary>暂停单个任务（右键菜单与行内按钮共用）。</summary>
        private void PauseTask(TaskItem t)
        {
            if (t == null) return;
            if (t.State == JobState.Downloading || t.State == JobState.Queued)
            {
                t.Job.PauseJob();
                // ⚠️先PauseRequested再改State。
                t.PauseRequested = true;
                t.State = JobState.Paused;
                // 速度归零。
                t.Speed = 0;
                Log("已暂停: " + t.Name);
            }
            else
            {
                Log("该任务当前状态不可暂停（" + t.StatusText + "）");
            }
        }

        /// <summary>取消单个任务（右键菜单可能一次取消多个）。</summary>
        private void CancelTask(TaskItem t)
        {
            if (t == null) return;
            if (t.State == JobState.Downloading || t.State == JobState.Queued
                || t.State == JobState.Paused || t.State == JobState.Cancelling)
            {
                t.Job.CancelJob();
                // 立置「取消中」，否则窗口期清空失效。
                t.State = JobState.Cancelling;
                // 根因不在「丢弃」：被取消任务
                Log("已请求取消: " + t.Name + "（将清理本地未下完的部分）");
                CleanupCanceledTaskAsync(t.Job.Dest, t.Name);
            }
            else
            {
                Log("该任务当前状态不可取消（" + t.StatusText + "）");
            }
        }

        /// <summary>取消任务后清理它的本地残留：分片目录 / 续传元数据 / 未下完的目标文件。</summary>
        private void CleanupCanceledTaskAsync(string dest, string taskName)
        {
            if (string.IsNullOrEmpty(dest)) return;

            // ⚠️AllPartsRoots()须先取_settings。
            var roots = AllPartsRoots();
            string name = taskName ?? "任务";

            var th = new Thread(() =>
            {
                long freed = 0;
                bool ok = false;

                for (int attempt = 0; attempt < 12; attempt++)
                {
                    if (attempt > 0) Thread.Sleep(250);

                    ok = true;
                    try
                    {
                        foreach (string path in PartsPaths.EnumeratePartialPaths(dest, roots))
                        {
                            freed += PathSizeSafe(path);
                            TryDeletePath(path);
                            if (Directory.Exists(path) || File.Exists(path)) ok = false;
                        }

                        // 目标残件（或预分配空洞）。
                        if (File.Exists(dest))
                        {
                            freed += PathSizeSafe(dest);
                            try { File.Delete(dest); } catch { /* 删不掉通常是文件还被占用；紧接的 File.Exists(dest) 复查会把它记成未清干净（ok=false），下次启动的自动清扫再兜底回收。 */ }
                            if (File.Exists(dest)) ok = false;
                        }
                    }
                    catch { ok = false; }

                    if (ok) break;
                }

                try
                {
                    LogFromWorker(ok
                        ? string.Format("已清理「{0}」的本地残留（释放 {1}）。",
                            name, Util.FormatSize(freed))
                        : string.Format("「{0}」的本地残留有文件正被占用，未能全部删除；"
                            + "下次启动的自动清扫会兜底回收。", name));
                }
                catch
                {
                    // LogFromWorker走EnqueueLog/FileLog，各带try/catch。
                }
            })
            {
                IsBackground = true,          // 后台线程：不阻止程序退出
                Name = "GeZi-CancelCleanup",
            };
            th.Start();
        }

        /// <summary>启动时在**后台线程**清扫过期分片残留（移植自 Python Flet 版的 `_sweep_stale_parts`）。</summary>
        /// <summary>浅层探测：这些目录里**有没有任何** `.qparts` 目录（不递归深扫）。</summary>
        private static bool HasAnyQparts(IList<string> roots, string outDir)
        {
            var dirs = new List<string>();
            if (roots != null) dirs.AddRange(roots);
            if (!string.IsNullOrWhiteSpace(outDir)) dirs.Add(outDir);

            foreach (string raw in dirs)
            {
                string dir = (raw ?? "").Trim();
                if (dir.Length == 0) continue;
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    // ① 根即.qparts
                    if (dir.EndsWith(".qparts", StringComparison.OrdinalIgnoreCase))
                        return true;
                    // ② 下层有无.qparts
                    if (Directory.GetDirectories(dir, "*.qparts").Length > 0)
                        return true;
                }
                catch
                {
                    // 权限/占用→下次再试
                }
            }
            return false;
        }

        private void StartPartsSweep()
        {
            var roots = AllPartsRoots();
            string outDir = EffectiveOutDir();

            // 🚨🚨2026-11-04「我没分片为何清扫」：
            var t = new Thread(() =>
            {
                try
                {
                    // 🚨浅层探测：融合引擎不产.qparts，
                    if (!HasAnyQparts(roots, outDir))
                        return;

                    var r = PartsSweeper.Sweep(roots, PartsSweeper.DefaultMaxAgeDays);
                    // 默认.qparts不在roots，单扫下载目录。
                    var d = PartsSweeper.SweepDefault(
                        string.IsNullOrWhiteSpace(outDir) ? null : new[] { outDir },
                        PartsSweeper.DefaultMaxAgeDays);

                    int removed = r.Removed + d.Removed;
                    int skipped = r.Skipped + d.Skipped;
                    long freed = r.FreedBytes + d.FreedBytes;
                    // 🚨真删才记日志。
                    if (removed > 0)
                    {
                        LogFromWorker(string.Format(
                            "已清理历史遗留的临时下载文件 {0} 个（{1}），跳过 {2} 个被占用的。",
                            removed, Util.FormatSize(freed), skipped));
                    }

                    // 上次残留*.gezi-deleting，新进程直接收尾。
                    var sweepRoots = new List<string>();
                    sweepRoots.AddRange(roots);
                    if (!string.IsNullOrWhiteSpace(outDir))
                        sweepRoots.Add(outDir);
                    int pending = PartsPaths.SweepPendingDeletes(sweepRoots);
                    if (pending > 0)
                        LogFromWorker(string.Format(
                            "残留清理：删除了 {0} 个上次未能删除的半成品文件。", pending));
                }
                catch (Exception ex)
                {
                    try { LogFromWorker("临时下载文件清扫失败（已忽略）: " + ex.Message); } catch { /* 包的是 LogFromWorker，日志链路自身已兜底；清扫失败本来就被设计成「下次启动再试」，不影响本次启动。 */ }
                }
            })
            {
                IsBackground = true,             // 后台线程：不阻止程序退出
                Name = "GeZi-PartsSweep",
            };
            t.Start();

            // 🚨2026-11-04：日志已删。
        }

        // 🚨2026-11-07：SelectedThreads()已删。

        /// <summary>当前生效 + 历史用过的**全部分片根目录**，用于清理/统计残留分片。</summary>
        private List<string> AllPartsRoots()
        {
            var outList = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Add(string d)
            {
                d = (d ?? "").Trim();
                if (d.Length == 0) return;
                string k;
                try { k = Path.GetFullPath(d); }
                catch { k = d; }
                if (seen.Add(k)) outList.Add(d);
            }

            // 历史清单仍读，清旧.qparts。
            var policy = UiPolicy;
            Add(policy.PartsRoot);
            foreach (var d in policy.PartsDirsKnown) Add(d);
            return outList;
        }

        // ⚠️2026-11-01（方案B）：两方法已删，
    }
}
