// GeZi —— 多网盘下载器 (WPF/net48)

using System;
using System.Collections.Generic;

namespace GeZi.Core.Support
{
    /// <summary>按长度分桶的字节数组池（2026-11-21 新增）。</summary>
    public static class ByteArrayPool
    {
        /// <summary>每种长度最多缓存多少块，超出直接丢弃（避免池本身变成内存泄漏）。</summary>
        private const int MaxPerSize = 32;

        /// <summary>单块超过这个大小就不进池 —— 大数组留在池里占内存，收益不抵风险。</summary>
        private const int MaxPooledSize = 1024 * 1024;

        /// <summary>2026-12-28：池内总字节上限；读大小不固定时不能只按“每种长度 128 块”无限留。</summary>
        private const long MaxTotalBytes = 32L * 1024 * 1024;

        private static readonly object Sync = new object();
        private static readonly Dictionary<int, Stack<byte[]>> Pools = new Dictionary<int, Stack<byte[]>>();
        private static long _totalBytes;

        /// <summary>借一块至少 字节的数组。</summary>
        public static byte[] Rent(int size)
        {
            if (size <= 0) return new byte[0];
            if (size > MaxPooledSize) return new byte[size];

            lock (Sync)
            {
                Stack<byte[]> stack;
                if (Pools.TryGetValue(size, out stack) && stack.Count > 0)
                {
                    _totalBytes -= size;
                    if (_totalBytes < 0) _totalBytes = 0;
                    return stack.Pop();
                }
            }
            return new byte[size];
        }

        /// <summary>归还一块从 借出的数组。</summary>
        public static void Return(byte[] buffer)
        {
            if (buffer == null) return;
            if (buffer.Length == 0 || buffer.Length > MaxPooledSize) return;

            lock (Sync)
            {
                if (_totalBytes + buffer.Length > MaxTotalBytes) return;
                Stack<byte[]> stack;
                if (!Pools.TryGetValue(buffer.Length, out stack))
                {
                    stack = new Stack<byte[]>();
                    Pools[buffer.Length] = stack;
                }
                if (stack.Count < MaxPerSize)
                {
                    stack.Push(buffer);
                    _totalBytes += buffer.Length;
                }
            }
        }

        /// <summary>清空池（自检用）。</summary>
        public static void Clear()
        {
            lock (Sync)
            {
                Pools.Clear();
                _totalBytes = 0;
            }
        }

        /// <summary>当前池里一共缓存了多少块（自检用）。</summary>
        public static int Count
        {
            get
            {
                lock (Sync)
                {
                    int total = 0;
                    foreach (var kv in Pools) total += kv.Value.Count;
                    return total;
                }
            }
        }

        /// <summary>池内当前缓存的总字节数（自检/诊断用）。</summary>
        public static long TotalBytes
        {
            get
            {
                lock (Sync) return _totalBytes;
            }
        }
    }
}
