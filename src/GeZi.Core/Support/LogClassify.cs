// GeZi —— 多网盘下载器 (WPF/net48)

using System;

namespace GeZi.Core.Support
{
    /// <summary>一条日志该出现在哪里。</summary>
    public enum LogLevel
    {
        /// <summary>日常级：用户操作结果、任务结果（「简单」视图可见）。</summary>
        Daily = 0,

        /// <summary>专业级：过程细节（只有「详细」视图可见）。</summary>
        Detail = 1,

        /// <summary>诊断级：只进 GeZi.log 与诊断包，界面上两个视图都不显示。</summary>
        Trace = 2,
    }

    /// <summary>日志分级判据。</summary>
    public static class LogClassify
    {
        /// <summary>这几类前缀只进诊断包，不上面向用户的「简单」「详细」两个视图。</summary>
        private static readonly string[] TracePrefixes =
        {
            "[调试]", "[警告]", "[?]", "[诊断]",
            "[信息] 续传命中", "[信息] 收尾",
            "[卡顿]", "[慢操作]", "[资源]",
        };

        /// <summary>这句是不是「诊断级」—— 只看前缀，与前缀出现的规模无关。</summary>
        public static bool IsDiagnosticOnly(string msg)
        {
            if (string.IsNullOrEmpty(msg)) return false;

            foreach (string p in TracePrefixes)
            {
                if (msg.StartsWith(p, StringComparison.Ordinal)) return true;
            }

            // 「连接租约」不在前缀上，是引擎句子里带的词（实测最吵的一类之一）
            return msg.IndexOf("连接租约", StringComparison.Ordinal) >= 0;
        }

        /// <summary>一条日志最终落在哪一级。</summary>
        public static LogLevel Of(string msg, bool detail)
        {
            if (detail && IsDiagnosticOnly(msg)) return LogLevel.Trace;
            return detail ? LogLevel.Detail : LogLevel.Daily;
        }

        /// <summary>落盘前缀（GeZi.log 里用来区分全量日志的档次）。</summary>
        public static string PrefixOf(LogLevel level)
        {
            switch (level)
            {
                case LogLevel.Trace: return "[诊] ";
                case LogLevel.Detail: return "[详] ";
                default: return "";
            }
        }
    }
}
