// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;

namespace GeZi.DownloadEngine.Framework
{
    /// <summary>
    /// 整体限速判定器：用本任务实测吞吐的均值/方差做基线，不按网盘写死 KB/s。
    /// 先建立基线，再要求连续两轮系统性偏慢才进入；恢复也要连续两轮，避免启动期和抖动期反复升降。
    /// </summary>
    public sealed class AdaptiveThrottleDetector
    {
        private double _mean;
        private double _variance;
        private long _samples;
        private long _holdUntilMs;
        private bool _logged;
        private int _slowStreak;
        private int _recoverStreak;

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
                _slowStreak = 0;
                _recoverStreak = 0;
                _logged = false;
                return false;
            }

            // 样本不足：不判定限速，但本轮跳过抢占（与旧门控一致，避免启动期误抢）。
            if (sampled < 2)
                return true;

            bool baselineReady = _samples >= 2 && _mean > 0;
            bool systemic = baselineReady
                && AdaptiveTuning.IsSystemicSlow(totalBps, _mean, BaselineStdDev, sampled, slowCount);

            if (systemic)
            {
                _slowStreak++;
                _recoverStreak = 0;
                if (_slowStreak >= 2)
                {
                    int hold = holdMs < 1000 ? 1000 : holdMs;
                    _holdUntilMs = nowMs + hold;
                    if (!_logged)
                    {
                        _logged = true;
                        newlyLogged = true;
                    }
                    Active = true;
                }
            }
            else
            {
                _slowStreak = 0;
                if (Active)
                {
                    bool recovered = totalBps > 0 && _mean > 0 && totalBps >= _mean;
                    if (recovered) _recoverStreak++;
                    else _recoverStreak = 0;
                    if (_recoverStreak >= 2)
                    {
                        Active = false;
                        _recoverStreak = 0;
                    }
                }
            }

            if (!Active && !systemic && totalBps > 0)
                UpdateBaseline(totalBps);
            return Active;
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
            _slowStreak = 0;
            _recoverStreak = 0;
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
