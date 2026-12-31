// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System.Threading;
using GeZi.Core.Api;

namespace GeZi.Core.Support
{
    /// <summary>每网盘协议选择：0=自动（按 host 自动识别，默认），1=强制 H1，2=强制 H2。</summary>
    public static class PanProtocolPolicy
    {
        public const int Auto = 0;
        public const int H1 = 1;
        public const int H2 = 2;

        private static readonly int[] _values = new int[8];

        public static int Normalize(int value)
        {
            return value == H1 || value == H2 ? value : Auto;
        }

        public static void Set(PanKind kind, int value)
        {
            int i = (int)kind;
            if (i < 0 || i >= _values.Length) return;
            Volatile.Write(ref _values[i], Normalize(value));
        }

        public static int For(PanKind kind)
        {
            int i = (int)kind;
            if (i < 0 || i >= _values.Length) return Auto;
            return Volatile.Read(ref _values[i]);
        }

        public static string Name(int value)
        {
            int v = Normalize(value);
            if (v == H1) return "H1";
            if (v == H2) return "H2";
            return "自动";
        }
    }
}
