// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Core.Support;

namespace GeZi.Services
{
    /// <summary>诊断包：把「用户遇到问题时要提供的信息」一次性打成 zip， 免去让用户自己找日志、报环境、截图设置页。</summary>
    public static class DiagnosticsPack
    {
        /// <summary>生成诊断包，返回实际写出的 zip 路径。</summary>
        /// <param name="outZipPath">目标 zip 路径（目录不存在会自动创建）。</param>
        /// <param name="runtimeLog">运行日志文本（UI 的日志框内容即可）。</param>
        /// <param name="extraInfo">额外的键值信息（设置摘要等），调用方负责脱敏。</param>
        public static string Create(string outZipPath, string appName, string appVersion,
            string runtimeLog = null, IEnumerable<KeyValuePair<string, string>> extraInfo = null,
            string detailLog = null)
        {
            if (string.IsNullOrWhiteSpace(outZipPath))
                throw new ArgumentException("诊断包输出路径为空。", nameof(outZipPath));

            string full = Path.GetFullPath(outZipPath);
            string dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            // 先临时文件再改名：中断不留「像正常却打不开」的 zip。
            string tmp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    // 2026-12-28：导出时离线归因，只读日志文本，不参与下载热路径；归因失败也不能影响导出。
                    DiagnosisReport diagnosis;
                    try
                    {
                        diagnosis = DiagnosisClassifier.Analyze(runtimeLog, detailLog, extraInfo);
                    }
                    catch (Exception ex)
                    {
                        diagnosis = DiagnosisClassifier.Fallback(ex.GetType().Name);
                    }
                    // 2026-12-04 T48：所有文本进包前深度脱敏。
                    var entries = new List<KeyValuePair<string, string>>
                    {
                        new KeyValuePair<string, string>("info.txt", BuildInfo(appName, appVersion, extraInfo)),
                        new KeyValuePair<string, string>("runtime.log",
                            string.IsNullOrEmpty(runtimeLog) ? "(无运行日志)" : runtimeLog),
                    };
                    // 2026-12-07：GeZi.log 须进包。原仅带 runtime.log，定位用的验证码/换链/落盘细节只在落盘日志。
                    // 硬约束：① 包须自足；② 隐私不外泄——同样过 PackRedactor（路径、邮箱、手机、IP、签名 token 全抹）。
                    if (!string.IsNullOrEmpty(detailLog))
                    {
                        entries.Add(new KeyValuePair<string, string>("detail.log", detailLog));
                    }

                    entries.Add(new KeyValuePair<string, string>("diagnosis.txt", diagnosis.DetailText));
                    entries.Add(new KeyValuePair<string, string>("summary.txt",
                        BuildSummary(appName, appVersion, extraInfo, entries, diagnosis)));

                    var manifest = new StringBuilder();
                    manifest.Append("{\"app\":\"").Append(JsonEscape(appName ?? "GeZi")).Append("\",");
                    manifest.Append("\"version\":\"").Append(JsonEscape(appVersion ?? "")).Append("\",");
                    manifest.Append("\"createdUtc\":\"").Append(
                        DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)).Append("\",");
                    manifest.Append("\"entries\":[");

                    bool firstEntry = true;
                    foreach (var kv in entries)
                    {
                        string text = PackRedactor.Redact(kv.Value ?? "");
                        WriteText(zip, kv.Key, text);
                        if (!firstEntry) manifest.Append(",");
                        firstEntry = false;
                        manifest.Append("{\"name\":\"").Append(JsonEscape(kv.Key)).Append("\",");
                        manifest.Append("\"bytes\":").Append(Encoding.UTF8.GetByteCount(text)).Append(",");
                        manifest.Append("\"sha256\":\"").Append(Sha256Hex(text)).Append("\"}");
                    }
                    manifest.Append("]}");

                    WriteText(zip, "manifest.json", manifest.ToString());
                    WriteText(zip, "README.txt",
                        "GeZi 诊断包" + Environment.NewLine +
                        "本包包含：summary.txt（一屏摘要，含自动归因）、diagnosis.txt（自动归因证据与建议）、" +
                        "info.txt（环境与设置）、runtime.log（界面日志）、" +
                        "detail.log（落盘详细日志，定位失败原因用）、" +
                        "manifest.json（每个文件的 SHA-256，用于校验是否被改过）。" + Environment.NewLine +
                        "本包不包含：账号 Cookie、登录票据、下载直链、分享口令；" +
                        "路径中间层、邮箱、手机号、IP 已脱敏。" + Environment.NewLine);
                }

                if (File.Exists(full))
                    File.Delete(full);
                File.Move(tmp, full);
                return full;
            }
            catch
            {
                // 清理临时文件失败勿掩盖原异常，原样上抛
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
        }


        /// <summary>一屏摘要：打开 zip 先看这一份，不用在 info.txt 里翻。</summary>
        private static string BuildSummary(string appName, string appVersion,
            IEnumerable<KeyValuePair<string, string>> extraInfo,
            List<KeyValuePair<string, string>> entries,
            DiagnosisReport diagnosis)
        {
            var sb = new StringBuilder();
            sb.Append(appName ?? "GeZi").Append(' ').Append(appVersion ?? "").Append('\n');
            sb.Append("生成: ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("OS: ").Append(Environment.OSVersion).Append(" · 64 位系统 ").Append(Environment.Is64BitOperatingSystem)
              .Append(" · 核心 ").Append(Environment.ProcessorCount).Append('\n');
            if (diagnosis != null && !string.IsNullOrEmpty(diagnosis.SummaryText))
                sb.Append('\n').Append(diagnosis.SummaryText);
            sb.Append('\n').Append("--- 关键项 ---\n");
            if (extraInfo != null)
            {
                foreach (var kv in extraInfo)
                {
                    if (kv.Key.StartsWith("下载目录", StringComparison.Ordinal)
                        || kv.Key.StartsWith("落盘方式", StringComparison.Ordinal)
                        || kv.Key.StartsWith("并发连接数", StringComparison.Ordinal)
                        || kv.Key.StartsWith("全局连接预算", StringComparison.Ordinal)
                        || kv.Key.StartsWith("当前网盘", StringComparison.Ordinal)
                        // 2026-12-04：资源快照置摘要首屏——
                        // 报「内存高/卡」时直接见工作集/句柄/线程。
                        || kv.Key.StartsWith("资源快照", StringComparison.Ordinal)
                        || kv.Key.StartsWith("最近慢操作", StringComparison.Ordinal))
                    {
                        sb.Append(kv.Key).Append(": ").Append(kv.Value ?? "").Append('\n');
                    }
                }
            }
            sb.Append('\n').Append("--- 包内文件 ---\n");
            foreach (var kv in entries)
                sb.Append(kv.Key).Append('\n');
            sb.Append("manifest.json").Append('\n');
            return sb.ToString();
        }

        private static string Sha256Hex(string text)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""));
                var sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        /// <summary>最小 JSON 字符串转义（只处理会破坏结构的字符）。</summary>
        private static string JsonEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length + 8);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        private static void WriteText(ZipArchive zip, string entryName, string content)
        {
            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using (var s = entry.Open())
            using (var w = new StreamWriter(s, new UTF8Encoding(false)))
            {
                w.Write(content ?? "");
            }
        }

        private static string BuildInfo(string appName, string appVersion,
            IEnumerable<KeyValuePair<string, string>> extraInfo)
        {
            var sb = new StringBuilder();
            sb.Append("应用: ").Append(appName ?? "GeZi").Append('\n');
            sb.Append("版本: ").Append(appVersion ?? "unknown").Append('\n');
            sb.Append("生成时间: ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
              .Append(" (本地) / ")
              .Append(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
              .Append(" (UTC)\n");
            sb.Append('\n');

            sb.Append("--- 运行环境 ---\n");
            sb.Append("OS: ").Append(Environment.OSVersion).Append('\n');
            sb.Append("64 位系统: ").Append(Environment.Is64BitOperatingSystem).Append('\n');
            sb.Append("64 位进程: ").Append(Environment.Is64BitProcess).Append('\n');
            sb.Append("CLR: ").Append(Environment.Version).Append('\n');
            sb.Append("CPU 逻辑核心: ").Append(Environment.ProcessorCount).Append('\n');
            sb.Append("长路径(Early-longPaths): ").Append(IsLongPathEnabled() ? "已启用" : "未启用").Append('\n');
            sb.Append("当前目录: ").Append(SafeCurrentDirectory()).Append('\n');

            try
            {
                using (var p = Process.GetCurrentProcess())
                {
                    sb.Append("工作集: ").Append(p.WorkingSet64 / (1024 * 1024)).Append(" MB\n");
                    sb.Append("私有内存: ").Append(p.PrivateMemorySize64 / (1024 * 1024)).Append(" MB\n");
                    sb.Append("线程数: ").Append(p.Threads.Count).Append('\n');
                }
            }
            // 进程内存失败则跳过；GC/线程池/连接照常。
            catch { }
            sb.Append("GC 已用托管内存: ").Append(GC.GetTotalMemory(false) / (1024 * 1024)).Append(" MB\n");
            AppendMemorySection(sb);
            AppendConnectionSection(sb);

            if (extraInfo != null)
            {
                sb.Append('\n').Append("--- 设置摘要（已脱敏） ---\n");
                var list = new List<KeyValuePair<string, string>>(extraInfo);
                list.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
                foreach (var kv in list)
                    sb.Append(kv.Key).Append(": ").Append(kv.Value ?? "").Append('\n');
            }

            return sb.ToString();
        }

        /// <summary>内存分项（2026-11-19 新增，只读诊断，不改变任何行为）。</summary>
        private static void AppendMemorySection(StringBuilder sb)
        {
            try
            {
                if (!AppDomain.MonitoringIsEnabled)
                    AppDomain.MonitoringIsEnabled = true;

                sb.Append("累计分配: ").Append(AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize / (1024 * 1024)).Append(" MB\n");
                sb.Append("存活托管: ").Append(AppDomain.CurrentDomain.MonitoringSurvivedMemorySize / (1024 * 1024)).Append(" MB\n");
            }
            // AppDomain 统计需 MonitoringIsEnabled，取不到跳过。
            catch { }

            try
            {
                sb.Append("GC 回收次数: gen0=").Append(GC.CollectionCount(0))
                  .Append(" gen1=").Append(GC.CollectionCount(1))
                  .Append(" gen2=").Append(GC.CollectionCount(2)).Append('\n');
                sb.Append("GC 模式: ").Append(System.Runtime.GCSettings.IsServerGC ? "Server（按核数建堆，内存 ×核数）" : "Workstation").Append('\n');
            }
            // GC 次数/模式失败跳过（只解释内存占用）。
            catch { }

            try
            {
                int minW, minIo, maxW, maxIo, availW, availIo;
                ThreadPool.GetMinThreads(out minW, out minIo);
                ThreadPool.GetMaxThreads(out maxW, out maxIo);
                ThreadPool.GetAvailableThreads(out availW, out availIo);
                sb.Append("线程池: 活跃 worker≈").Append(maxW - availW).Append('/').Append(maxW)
                  .Append("，最小保留 ").Append(minW).Append('\n');
            }
            // 线程池查询失败跳过（仅供参考）。
            catch { }

            try
            {
                int count = 0;
                long total = 0;
                foreach (var wp in Process.GetProcessesByName("msedgewebview2"))
                {
                    try { count++; total += wp.WorkingSet64; }
                    // WebView2 子进程取不到工作集（退出/权限）则跳过，合计按其余计。
                    catch { }
                    finally { wp.Dispose(); }
                }
                sb.Append("WebView2 子进程: ").Append(count).Append(" 个，合计 ")
                  .Append(total / (1024 * 1024)).Append(" MB（可能含其他应用的 WebView2）\n");
            }
            catch
            {
                // 枚举或遭沙箱拒；失败也留一行，否则像没实现。
                sb.Append("WebView2 子进程: 查询失败（枚举进程被拒绝）\n");
            }

            sb.Append("说明: 工作集含 GC 未归还的页与碎片；累计分配高、存活托管低 = 分配速率大，不是泄漏。\n");
        }

        /// <summary>连接分项（2026-11-21 新增，只读诊断，不改变任何行为）。</summary>
        private static void AppendConnectionSection(StringBuilder sb)
        {
            try
            {
                sb.Append("活跃连接: ").Append(ConnectionCounter.Active).Append(" 条\n");
                sb.Append("累计新建连接: ").Append(ConnectionCounter.TotalOpened).Append(" 条\n");
                sb.Append("每秒新建连接: ").Append(ConnectionCounter.ConnectionsPerSecond().ToString("F1", CultureInfo.InvariantCulture)).Append(" 条/秒\n");
                sb.Append("说明: 活跃连接高 = 占满路由器 NAT 表；每秒新建高 = 连接在反复重建（握手风暴）。\n");
            }
            catch
            {
                sb.Append("活跃连接: 查询失败\n");
            }
        }

        private static string SafeCurrentDirectory()
        {
            try { return Environment.CurrentDirectory; }
            catch { return "(不可用)"; }
        }

        private static bool IsLongPathEnabled()
        {
            try
            {
                object v = Registry.GetValue(
                    @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\FileSystem",
                    "LongPathsEnabled", 0);
                return v is int && (int)v != 0;
            }
            catch
            {
                return false;
            }
        }
    }
}