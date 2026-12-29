// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;

namespace GeZi.DownloadEngine.Framework
{
    /// <summary>
    /// 整体限速判定器：用本任务实测吞吐的均值/方差做基线，不按网盘写死 KB/s。
    /// 与旧 OverallSlowGate 并存：旧类保留给历史断言，运行时走本类。
    /// </summary>
    public sealed class AdaptiveThrottleDetector
    {
        private double _mean;
        private double _variance;
        private long _samples;
        private long _holdUntilMs;
        private bool _logged;

        public bool Active { get; private set; }
        public bool Logged { get { return _logged; } }
        public double BaselineMean { get { return _mean; } }
        public double BaselineStdDev { get { return Math.Sqrt(Math.Max(0, _variance)); } }
        public long Samples { get { return _samples; } }

        public bool Evaluate(double totalBps, int sampled, int slowCount, int active,
            long nowMs, int holdMs, out bool newlyLogged)
        {
            newlyLogged = false;
            if (active <= 0)
            {
                Active = false;
                return false;
            }

            // 样本不足：不判定限速，但本轮跳过抢占（与旧门控一致，避免启动期误抢）。
            if (sampled < 2)
            {
                Active = false;
                return true;
            }

            bool systemic = AdaptiveTuning.IsSystemicSlow(
                totalBps, _mean, BaselineStdDev, sampled, slowCount);
            if (systemic)
            {
                int hold = holdMs < 1000 ? 1000 : holdMs;
                _holdUntilMs = nowMs + hold;
                if (!_logged)
                {
                    _logged = true;
                    newlyLogged = true;
                }
            }

            bool activeNow = systemic || nowMs < _holdUntilMs;
            Active = activeNow;
            if (!activeNow && totalBps > 0)
                UpdateBaseline(totalBps);
            return activeNow;
        }

        public bool ClearLogged()
        {
            if (!_logged) return false;
            _logged = false;
            return true;
        }

        public void Reset()
        {
            _mean = 0;
            _variance = 0;
            _samples = 0;
            _holdUntilMs = 0;
            _logged = false;
            Active = false;
        }

        private void UpdateBaseline(double value)
        {
            _samples++;
            double delta = value - _mean;
            _mean += delta / _samples;
            if (_samples > 1)
            {
                double delta2 = value - _mean;
                _variance = ((_variance * (_samples - 1)) + delta * delta2) / _samples;
                if (_variance < 0) _variance = 0;
            }
            else
            {
                _variance = 0;
            }
        }
    }
}
