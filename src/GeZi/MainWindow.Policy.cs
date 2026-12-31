// GeZi —— 多网盘下载器 (WPF/net48)

// ---- 本文件是 MainWindow 的 partial 之一（2026-12-05 新增） ----

using System;
using System.Collections.Generic;
using System.Threading;
using GeZi.Core.Api;
using GeZi.DownloadEngine.Planning;

namespace GeZi
{
    public partial class MainWindow
    {
        /// <summary>当前配置快照的持有者（字段/版本号/Volatile 读写都在它里面）。</summary>
        private readonly DownloadPolicyProvider _policyProvider = new DownloadPolicyProvider();

        /// <summary>取当前策略快照。没建过就现建一次（启动早期某些路径会先于捕获点调用）。</summary>
        private DownloadPolicy UiPolicy
        {
            get { return _policyProvider.Current(CapturePolicy); }
        }

        /// <summary>重建并发布快照。</summary>
        private void RebuildPolicy()
        {
            try
            {
                var p = _policyProvider.Rebuild(CapturePolicy);

                // 版本号进详细日志：用户报「改了没生效」时，日志里能直接看出用的是哪一版。
                GeZi.DownloadEngine.Transport.H2ChunkTransport.MaxConnections = _settings.H2MaxConnections;

                int tier = GeZi.Core.Support.SpeedTier.Normalize(p.SpeedTier);
                GeZi.DownloadEngine.DownloadScheduler.GlobalRateLimitBytes = p.TotalSpeedCapBytes;

                // 2026-12-31：每网盘协议选择（0=自动/1=H1/2=H2）发布到传输层。
                GeZi.Core.Support.PanProtocolPolicy.Set(PanKind.Quark, p.ProtocolQuark);
                GeZi.Core.Support.PanProtocolPolicy.Set(PanKind.Uc, p.ProtocolUc);
                GeZi.Core.Support.PanProtocolPolicy.Set(PanKind.Aliyun, p.ProtocolAliyun);
                GeZi.Core.Support.PanProtocolPolicy.Set(PanKind.Xunlei, p.ProtocolXunlei);
                GeZi.Core.Support.PanProtocolPolicy.Set(PanKind.C139, p.ProtocolC139);
                GeZi.Core.Support.PanProtocolPolicy.Set(PanKind.Pan115, p.ProtocolPan115);
                GeZi.Core.Support.PanProtocolPolicy.Set(PanKind.Tianyi, p.ProtocolTianyi);
                GeZi.Core.Support.PanProtocolPolicy.Set(PanKind.PikPak, p.ProtocolPikPak);

                LogDetail("策略 v" + p.Revision + "：并发 夸克 " + p.ThreadsFor(PanKind.Quark)
                    + " / UC " + p.ThreadsFor(PanKind.Uc)
                    + " / 阿里 " + p.ThreadsFor(PanKind.Aliyun)
                    + " / 迅雷 " + p.ThreadsFor(PanKind.Xunlei)
                    + " / 移动 " + p.ThreadsFor(PanKind.C139)
                    + " / 115网盘 " + p.ThreadsFor(PanKind.Pan115)
                    + " / 天翼 " + p.ThreadsFor(PanKind.Tianyi)
                    + " / PikPak " + p.ThreadsFor(PanKind.PikPak)
                    + "，同时下载 " + p.ConcurrentTasks
                    + "，限速 " + (p.MaxTotalSpeedKb > 0 ? p.MaxTotalSpeedKb + " KB/s" : "不限")
                    + "，档位 " + GeZi.Core.Support.SpeedTier.Name(p.SpeedTier)
                    + "，协议 夸克 " + GeZi.Core.Support.PanProtocolPolicy.Name(p.ProtocolQuark)
                    + " / UC " + GeZi.Core.Support.PanProtocolPolicy.Name(p.ProtocolUc)
                    + " / 阿里 " + GeZi.Core.Support.PanProtocolPolicy.Name(p.ProtocolAliyun)
                    + " / 迅雷 " + GeZi.Core.Support.PanProtocolPolicy.Name(p.ProtocolXunlei)
                    + " / 移动 " + GeZi.Core.Support.PanProtocolPolicy.Name(p.ProtocolC139)
                    + " / 115网盘 " + GeZi.Core.Support.PanProtocolPolicy.Name(p.ProtocolPan115)
                    + " / 天翼 " + GeZi.Core.Support.PanProtocolPolicy.Name(p.ProtocolTianyi)
                    + " / PikPak " + GeZi.Core.Support.PanProtocolPolicy.Name(p.ProtocolPikPak));
            }
            catch (Exception ex)
            {
                // 快照建不出来时不能把界面拖死：保留上一版（可能为 null，UiPolicy 会再试）。
                LogDetail("重建下载策略失败: " + ex.Message);
            }
        }

        /// <summary>把 里的**配置类**字段抄进快照。</summary>
        private DownloadPolicy CapturePolicy(int revision)
        {
            var s = _settings;
            if (s == null)
            {
                // 构造早期：给一份全零策略（并发 0 会让 ThreadsFor 走默认值，安全）
                return new DownloadPolicy(revision, 3, 0, 0, 0, 0, 0, 32, 0, 1,
                    strictVerify: false, autoClean: true, outDir: "", partsRoot: "",
                    partsDirsKnown: (IEnumerable<string>)null);
            }

            return new DownloadPolicy(
                revision,
                s.ConcurrentTasks,
                s.SpeedTier,
                s.ThreadsQuark,
                s.ThreadsUc,
                s.ThreadsAliyun,
                s.ThreadsXunlei,
                s.HddMaxConcurrency,
                s.MaxTotalSpeedKb,
                s.AltLinks,
                s.StrictVerify,
                s.AutoClean,
                s.OutDir ?? "",
                s.PartsRoot ?? "",
                s.PartsDirsKnown,
                // 新四家的单文件并发覆盖值（0=未配置→回落 DefaultThreadsFor）。
                threadsC139: s.ThreadsC139,
                threadsPan115: s.ThreadsPan115,
                threadsTianyi: s.ThreadsTianyi,
                threadsPikPak: s.ThreadsPikPak,
                protocolQuark: s.ProtocolQuark,
                protocolUc: s.ProtocolUc,
                protocolAliyun: s.ProtocolAliyun,
                protocolXunlei: s.ProtocolXunlei,
                protocolC139: s.ProtocolC139,
                protocolPan115: s.ProtocolPan115,
                protocolTianyi: s.ProtocolTianyi,
                protocolPikPak: s.ProtocolPikPak);
        }
    }
}
