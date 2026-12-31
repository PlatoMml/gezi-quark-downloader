// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// MainWindow partial：八网盘凭证轮换落盘（Cookie / refresh_token 轮换后写回本次请求所属的账号行）

using System;
using System.Windows;
using GeZi.Core.Api;
using GeZi.Core.Accounts;
using GeZi.Core.Support;
using GeZi.Providers.Shared;

namespace GeZi
{
    public partial class MainWindow
    {
        /// <summary>Cookie 型网盘（夸克/UC/天翼）Cookie 轮换后写回配置与对应账号行。</summary>
        private void PersistCookieRotation(PanKind kind, string oldCookie, string newCookie)
        {
            if (string.IsNullOrEmpty(newCookie))
                return;
            if (kind != PanKind.Quark && kind != PanKind.Uc && kind != PanKind.Tianyi)
                return;

            string key = "";
            try
            {
                if (!string.IsNullOrEmpty(oldCookie))
                    key = AccountStore.FindKeyByCookie((int)kind, oldCookie);
                if (string.IsNullOrEmpty(key))
                    key = AccountStore.FindKeyByCookie((int)kind, newCookie);
            }
            catch
            {
                key = "";
            }
            if (string.IsNullOrEmpty(key)
                && _panAccount.ActiveKind == kind
                && !string.IsNullOrEmpty(_settings.CurrentAccountKey))
                key = _settings.CurrentAccountKey;

            string current = kind == PanKind.Uc
                ? (_settings.UcCookie ?? "")
                : (kind == PanKind.Tianyi ? (_settings.TianyiCookie ?? "") : (_settings.Cookie ?? ""));
            bool settingsOwns = string.IsNullOrEmpty(oldCookie)
                || string.Equals(current, oldCookie, StringComparison.Ordinal);
            if (settingsOwns)
            {
                if (kind == PanKind.Uc)
                    _settings.UcCookie = newCookie;
                else if (kind == PanKind.Tianyi)
                    _settings.TianyiCookie = newCookie;
                else
                    _settings.Cookie = newCookie;
                try { SettingsStore.Save(_settings); }
                catch (Exception ex) { LogDetail("Cookie 轮换写配置失败：" + ex.Message); }
            }

            if (!string.IsNullOrEmpty(key))
            {
                string nick = "";
                try
                {
                    var p = AccountStore.Get((int)kind, key);
                    if (p != null) nick = p.Nick ?? "";
                    if (string.IsNullOrEmpty(nick))
                    {
                        string ownNick;
                        if (_panAccount.PanNick.TryGetValue(kind, out ownNick))
                            nick = ownNick ?? "";
                    }
                    if (AccountStore.IsNickFromOtherPan(kind, nick))
                        nick = "";
                    AccountStore.Save(key, nick, newCookie, (int)kind, p != null ? p.AccountId : null);
                    LogDetail(PanUrlParser.DisplayNameOf(kind) + " Cookie 已随服务端轮换更新并保存。");
                }
                catch (Exception ex)
                {
                    LogDetail(PanUrlParser.DisplayNameOf(kind) + " Cookie 轮换写账号库失败：" + ex.Message);
                }
            }
            else
            {
                LogDetail(PanUrlParser.DisplayNameOf(kind)
                    + " Cookie 已轮换，但没能确定它属于哪份账号档案（不写档案，避免串号）");
            }

            if (_panAccount.ActiveKind == kind && _panAccount.LoginExpired)
            {
                try
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            _panAccount.LoginExpired = false;
                            UpdateAccountCard(PanLiveNick(kind), 0, 0, kind);
                        }
                        catch
                        {
                            // 仅撤「已过期」红字；失败由下次状态刷新重画。
                        }
                    }));
                }
                catch
                {
                    // Dispatcher 已关闭：无需更新界面。
                }
            }
        }

        /// <summary>阿里 refresh_token 轮换后写回配置与对应账号行。</summary>
        private void PersistAliyunTokenRotation(string oldRefreshToken, string newRefreshToken)
        {
            if (string.IsNullOrEmpty(newRefreshToken))
                return;
            string key = "";
            try
            {
                if (!string.IsNullOrEmpty(oldRefreshToken))
                    key = AccountStore.FindKeyByCredential((int)PanKind.Aliyun, oldRefreshToken);
            }
            catch
            {
                key = "";
            }
            if (string.IsNullOrEmpty(key)
                && _panAccount.ActiveKind == PanKind.Aliyun
                && !string.IsNullOrEmpty(_settings.CurrentAccountKey))
                key = _settings.CurrentAccountKey;

            bool settingsOwns = string.IsNullOrEmpty(oldRefreshToken)
                || string.Equals(_settings.AliyunRefreshToken, oldRefreshToken, StringComparison.Ordinal);
            if (settingsOwns)
            {
                _settings.AliyunRefreshToken = newRefreshToken;
                try { SettingsStore.Save(_settings); }
                catch (Exception ex) { LogDetail("阿里 refresh_token 轮换写配置失败：" + ex.Message); }
            }

            try
            {
                if (!string.IsNullOrEmpty(key))
                {
                    var p = AccountStore.Get((int)PanKind.Aliyun, key);
                    if (p != null)
                    {
                        AccountStore.Save(key, p.Nick, "rt:" + newRefreshToken,
                            (int)PanKind.Aliyun, p.AccountId);
                    }
                    else
                    {
                        AccountMirror.MirrorSecret(PanKind.Aliyun, key,
                            AccountIdentity.Fingerprint("rt:" + newRefreshToken, _settings.AliyunUserId),
                            "rt:" + newRefreshToken);
                    }
                }
                else
                {
                    AccountMirror.MirrorSecret(PanKind.Aliyun, PrimaryKeyOf(PanKind.Aliyun),
                        AccountIdentity.Fingerprint("rt:" + newRefreshToken, _settings.AliyunUserId),
                        "rt:" + newRefreshToken);
                }
                LogDetail("阿里 refresh_token 已轮换，已更新保存。");
            }
            catch (Exception ex)
            {
                LogDetail("阿里 refresh_token 轮换写账号库失败：" + ex.Message);
            }
        }

        /// <summary>PikPak refresh_token 轮换后写回配置与对应账号行。</summary>
        private void PersistPikPakTokenRotation(string oldToken, string newToken)
        {
            if (string.IsNullOrEmpty(newToken))
                return;
            string key = "";
            try
            {
                if (!string.IsNullOrEmpty(oldToken))
                    key = AccountStore.FindKeyByCredential((int)PanKind.PikPak, oldToken);
            }
            catch
            {
                key = "";
            }
            if (string.IsNullOrEmpty(key)
                && _panAccount.ActiveKind == PanKind.PikPak
                && !string.IsNullOrEmpty(_settings.CurrentAccountKey))
                key = _settings.CurrentAccountKey;

            bool settingsOwns = string.IsNullOrEmpty(oldToken)
                || string.Equals(_settings.PikPakRefreshToken, oldToken, StringComparison.Ordinal);
            if (settingsOwns)
            {
                _settings.PikPakRefreshToken = newToken;
                try { SettingsStore.Save(_settings); }
                catch (Exception ex) { LogDetail("PikPak refresh_token 轮换写配置失败：" + ex.Message); }
            }

            try
            {
                if (!string.IsNullOrEmpty(key))
                {
                    var p = AccountStore.Get((int)PanKind.PikPak, key);
                    if (p != null)
                    {
                        AccountStore.Save(key, p.Nick, newToken, (int)PanKind.PikPak, p.AccountId);
                    }
                    else
                    {
                        AccountMirror.MirrorSecret(PanKind.PikPak, key,
                            AccountIdentity.Fingerprint(newToken), newToken);
                    }
                }
                else
                {
                    AccountMirror.MirrorSecret(PanKind.PikPak, PrimaryKeyOf(PanKind.PikPak),
                        AccountIdentity.Fingerprint(newToken), newToken);
                }
                LogDetail("PikPak refresh_token 已轮换，已更新保存。");
            }
            catch (Exception ex)
            {
                LogDetail("PikPak refresh_token 轮换写账号库失败：" + ex.Message);
            }
        }
    }
}
