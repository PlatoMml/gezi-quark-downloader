// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;

namespace GeZi.Core.Support
{
    /// <summary>按网盘划分的**连接预算**（纯计算，无 I/O、无静态可变状态）。</summary>
    public static class PanConnBudget
    {
        /// <summary>夸克：测试期全放开到 2048（与 ChunkSplitter.MaxRealConcurrency、 ThreadAllocator.DefaultBudget 同步）。</summary>
        public const int Quark = 2048;

        /// <summary>UC：测试期全放开到 2048。</summary>
        public const int Uc = 2048;

        /// <summary>阿里云盘：测试期全放开到 2048。</summary>
        public const int Aliyun = 2048;

        /// <summary>迅雷云盘：测试期全放开到 2048。</summary>
        public const int Xunlei = 2048;

        /// <summary>移动 139：OBS 预签名直链，测试期全放开到 2048。</summary>
        public const int C139 = 2048;

        /// <summary>115网盘：签名直链，连接预算同档放开（速度由服务端决定）。</summary>
        public const int Pan115 = 2048;

        /// <summary>天翼：签名 CDN 直链，测试期全放开到 2048。</summary>
        public const int Tianyi = 2048;

        /// <summary>PikPak：签名直链，测试期全放开到 2048。</summary>
        public const int PikPak = 2048;

        /// <summary>支持的网盘数量（PanKind: Quark=0 … PikPak=7）。</summary>
        public const int PanCount = 8;

        /// <summary>每个任务开始时**必须阻塞拿到**的连接数下限（保证任务能真正跑起来）。</summary>
        public const int MinBlockingFloor = 16;

        /// <summary>把任意整数归一成合法的 PanKind 下标。</summary>
        public static int NormalizePanKind(int panKind)
        {
            return (panKind < 0 || panKind >= PanCount) ? 0 : panKind;
        }

        /// <summary>这个网盘可用的**总连接预算**。</summary>
        public static int BudgetFor(int panKind)
        {
            switch (NormalizePanKind(panKind))
            {
                case 1: return Uc;
                case 2: return Aliyun;
                case 3: return Xunlei;
                case 4: return C139;
                case 5: return Pan115;
                case 6: return Tianyi;
                case 7: return PikPak;
                default: return Quark;
            }
        }

        /// <summary>兼容旧调用：多任务各自独立，不再按在跑任务数摊薄；返回本网盘单任务上限。</summary>
        public static int SoftCap(int panBudget, int panRunning)
        {
            return panBudget <= 0 ? 1 : panBudget;
        }

        /// <summary>兼容旧调用：多任务各自独立，不再共享租约；返回本网盘单任务上限。</summary>
        public static int BlockingMinimum(int panBudget, int panRunning)
        {
            return panBudget <= 0 ? 1 : panBudget;
        }
    }
}
