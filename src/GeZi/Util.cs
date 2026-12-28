// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.IO;
using System.Runtime.InteropServices;
using GeZi.Providers;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Xunlei;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;

using GeZi.Services;
namespace GeZi
{
    public static class Util
    {
        /// <summary>**全程序唯一**的字节数格式化（2026-11-04 用户拍板统一）。</summary>
        public static string FormatSize(long n)
        {
            if (n < 0) n = 0;
            double v = n;
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            int i = 0;
            while (v >= 1024 && i < units.Length - 1)
            {
                v /= 1024.0;
                i++;
            }
            return i == 0 ? n + " B" : v.ToString("F2") + " " + units[i];
        }

        /// <summary>速度专用的紧凑格式（字节/秒）。</summary>
        public static string FormatSpeed(long bytesPerSecond)
        {
            if (bytesPerSecond <= 0) return "0 B/s";
            double v = bytesPerSecond;
            string[] units = { "B/s", "KB/s", "MB/s", "GB/s" };
            int i = 0;
            while (v >= 1024 && i < units.Length - 1)
            {
                v /= 1024.0;
                i++;
            }
            if (i == 0) return bytesPerSecond + " B/s";
            return v.ToString(v >= 100 ? "F0" : "F1") + " " + units[i];
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out string ppszPath);

        /// <summary>取 Windows「下载」文件夹的真实路径（可能被重定向到别的盘/OneDrive），与原版 _downloads_dir 一致。</summary>
        public static string GetDownloadsFolder()
        {
            try
            {
                // FOLDERID_Downloads
                var fid = new Guid("374DE290-123F-4565-9164-39C4925E467B");
                int hres = SHGetKnownFolderPath(ref fid, 0, IntPtr.Zero, out string path);
                if (hres == 0 && !string.IsNullOrEmpty(path) && Directory.Exists(path))
                    return path;
            }
            // SHGetKnownFolderPath 失败（老系统/权限）就退回 UserProfile\Downloads，调用方仍拿到可用目录
            catch { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }

        /// <summary>尝试创建目录并写入一个测试文件，判断该目录是否真的可写。</summary>
        public static bool IsWritable(string dir)
        {
            string ignored;
            return IsWritable(dir, out ignored);
        }

        /// <summary>2026-12-28：可写检测并给出失败原因（权限/受控文件夹访问/磁盘/路径）。</summary>
        public static bool IsWritable(string dir, out string reason)
        {
            reason = "";
            if (string.IsNullOrEmpty(dir))
            {
                reason = "路径为空";
                return false;
            }
            try
            {
                Directory.CreateDirectory(dir);
                string test = Path.Combine(dir, ".w_" + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllText(test, "1");
                File.Delete(test);
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                reason = "没有写入权限（可能是 Windows「受控文件夹访问」/杀软拦截，或目录 ACL 不允许当前用户写入）";
                return false;
            }
            catch (IOException ex)
            {
                reason = "磁盘或路径不可写：" + ex.Message;
                return false;
            }
            catch (Exception ex)
            {
                reason = "目录不可写：" + ex.Message;
                return false;
            }
        }

        /// <summary>应用本地数据目录（%LOCALAPPDATA%，系统保证可写、不受「受控文件夹访问」保护）。</summary>
        public static string GetLocalAppDataDir()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "鸽子下载");
        }
    }
}
