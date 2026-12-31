// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using GeZi.Core.Accounts;

namespace GeZi.Services.Accounts
{
    /// <summary>链式保险箱：按顺序尝试多个后端。</summary>
    public sealed class ChainedSecretVault : ISecretVault
    {
        private readonly ISecretVault[] _vaults;
        private readonly Action<string> _log;

        public ChainedSecretVault(ISecretVault[] vaults, Action<string> log = null)
        {
            if (vaults == null || vaults.Length == 0)
                throw new ArgumentException("至少需要一个保险箱后端", "vaults");

            _vaults = vaults;
            _log = log;
        }

        public string Name
        {
            get { return "chained"; }
        }

        public bool TryGet(string reference, out string secret)
        {
            // 2026-12-31：后写入的后端优先（DPAPI 在链尾）。Windows 凭据管理器单条上限
            // 2400 字节，xlrec 这类长凭证写不进去时会留下旧值；旧值若排在前面会一直
            // 盖住 DPAPI 里的新凭证（迅雷启动拿过期 token → 401 → 续期失败）。
            for (int i = _vaults.Length - 1; i >= 0; i--)
            {
                try
                {
                    if (_vaults[i].TryGet(reference, out secret) && !string.IsNullOrEmpty(secret))
                        return true;
                }
                catch (Exception ex)
                {
                    Report(_vaults[i], reference, "读", ex);
                }
            }

            secret = null;
            return false;
        }

        public bool Set(string reference, string secret)
        {
            bool any = false;
            for (int i = 0; i < _vaults.Length; i++)
            {
                try
                {
                    if (_vaults[i].Set(reference, secret))
                    {
                        any = true;
                    }
                    else
                    {
                        // 写不进去的后端必须清掉旧值，否则旧值会留在链里被读到。
                        try { _vaults[i].Delete(reference); }
                        catch (Exception ex) { Report(_vaults[i], reference, "删", ex); }
                    }
                }
                catch (Exception ex)
                {
                    Report(_vaults[i], reference, "写", ex);
                }
            }
            return any;
        }

        public void Delete(string reference)
        {
            for (int i = 0; i < _vaults.Length; i++)
            {
                try { _vaults[i].Delete(reference); }
                catch (Exception ex) { Report(_vaults[i], reference, "删", ex); }
            }
        }

        private void Report(ISecretVault vault, string reference, string action, Exception ex)
        {
            if (_log == null)
                return;
            try { _log("密钥保险箱 " + vault.Name + " " + action + "失败：" + reference + " " + ex.Message); }
            catch { /* 日志出口自己失败：再抛会把「保险箱失败」变成「日志失败」，没有意义 */ }
        }
    }
}
