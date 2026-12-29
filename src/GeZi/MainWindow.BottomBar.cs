// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Linq;
using System.Windows.Controls;
using GeZi.DownloadEngine;

namespace GeZi
{
    public partial class MainWindow
    {
        /// <summary>刷新底部仪表扁条：总速度、总进度（波浪条）、速度折线。</summary>
        private void UpdateBottomBar()
        {
            try
            {
                if (_tasksPage == null) return;   // 2026-12-26：任务页延迟创建，未创建前不刷底部栏
                var active = _tasks.Where(t => t != null
                    && (t.State == JobState.Downloading
                        || t.State == JobState.Queued
                        || t.State == JobState.Paused)).ToList();

                // 2026-12-26：总速度只算真正在下载的任务——暂停/排队任务残留的 DisplaySpeed 不能计入。
                double speed = active.Where(t => t.State == JobState.Downloading && string.IsNullOrEmpty(t.Phase))
                                     .Sum(t => t.DisplaySpeed);
                if (speed < 0 || double.IsNaN(speed) || double.IsInfinity(speed)) speed = 0;

                long done = 0;
                long total = 0;
                for (int i = 0; i < active.Count; i++)
                {
                    done += active[i].Done;
                    total += active[i].Total;
                }
                if (done < 0) done = 0;
                if (total < 0) total = 0;

                string speedText = Util.FormatSize((long)speed) + "/s";
                SetBottomText(_tasksPage.BottomTotalSpeedText, speedText);

                double ratio = total > 0 ? Math.Min(100.0, done * 100.0 / total) : 0;
                if (_tasksPage.BottomTotalProgress != null)
                    _tasksPage.BottomTotalProgress.Value = ratio;

                string percentText = total > 0
                    ? (Math.Floor(done * 1000.0 / total) / 10.0).ToString("F1") + "%"
                    : "0.0%";
                SetBottomText(_tasksPage.BottomTotalPercentText, percentText);

                string bytesText = total > 0
                    ? Util.FormatSize(done) + " / " + Util.FormatSize(total)
                    : "—";
                SetBottomText(_tasksPage.BottomTotalBytesText, bytesText);

                int waiting = 0;
                for (int i = 0; i < _tasks.Count; i++)
                {
                    var t = _tasks[i];
                    if (t != null && t.State == JobState.WaitingLink) waiting++;
                }
                string tasksText = active.Count > 0
                    ? "正在下载 " + active.Count + " 个任务" + (waiting > 0 ? " · " + waiting + " 个等待取链" : "")
                    : (waiting > 0 ? waiting + " 个等待取链" : "空闲");
                SetBottomText(_tasksPage.BottomTotalTasksText, tasksText);

                // 2026-12-26（用户：「原本我记得我有个速度折现统计图怎么没了」）：恢复最近 60 秒速度折线。
                if (_tasksPage.BottomSpeedChart != null)
                    _tasksPage.BottomSpeedChart.PushSample(speed);

                if (_tasksPage.BottomStatusDot != null)
                {
                    var dotBrush = TryFindResource(active.Count > 0 ? "SuccessBrush" : "TextTertiaryBrush") as System.Windows.Media.Brush;
                    if (dotBrush != null) _tasksPage.BottomStatusDot.Fill = dotBrush;
                }
            }
            catch
            {
                // 仪表栏只是展示，失败不能影响下载与主流程
            }
        }

        private static void SetBottomText(TextBlock block, string text)
        {
            if (block == null) return;
            if (string.Equals(block.Text, text, StringComparison.Ordinal)) return;
            block.Text = text;
        }
    }
}
