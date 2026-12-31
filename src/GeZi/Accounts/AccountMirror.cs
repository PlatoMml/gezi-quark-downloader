// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.IO;
using GeZi.Core.Accounts;
using GeZi.Core.Api;
using GeZi.Core.Support;
using GeZi.Services.Accounts;

namespace GeZi
{
    /// <summary>账号仓库在宿主侧的入口：初始化、首次迁移、以及旧存储的镜像写。</summary>
    internal static class AccountMirror
    {
        private static readonly object Gate = new object();
        private static IAccountRepository _repo;
        private static bool _initialized;
        private static string _initError;

        /// <summary>日志出口（MainWindow 启动时挂上）。</summary>
        public static Action<string> Log { get; set; }

        /// <summary>仓库实例；初始化失败返回 null（调用方必须判空）。</summary>
        public static IAccountRepository Repository
        {
            get { return Ensure(); }
        }

        /// <summary>已初始化的仓库实例；未初始化返回 null（镜像写用，避免在 AccountStore 锁内触发迁移死锁）。</summary>
        public static IAccountRepository InitializedRepository
        {
            get
            {
                lock (Gate)
                {
                    return _initialized ? _repo : null;
                }
            }
        }

        /// <summary>本机账号库路径（诊断用）。</summary>
        public static string DatabasePath
        {
            get
            {
                string dir = Path.GetDirectoryName(SettingsStore.FilePath);
                if (string.IsNullOrEmpty(dir))
                    dir = Environment.CurrentDirectory;
                return Path.Combine(dir, "accounts.db");
            }
        }

        /// <summary>初始化是否失败过（界面可据此提示「账号库不可用」）。</summary>
        public static string InitError
        {
            get { return _initError; }
        }

        /// <summary>取某家网盘**主账号**的凭证原文；库不可用 / 没有主账号 / 密钥读不出时返回 null。</summary>
        public static string PrimarySecret(PanKind kind)
        {
            var repo = Ensure();
            if (repo == null)
                return null;

            try
            {
                AccountRecord primary = repo.FindPrimary(kind);
                if (primary == null)
                    return null;

                return repo.ReadSecret(kind, primary.Key);
            }
            catch (Exception ex)
            {
                Report("读账号库主账号失败（回退旧配置）", ex);
                return null;
            }
        }

        /// <summary>写入或覆盖一个账号（secret 为空时只更新元数据）。</summary>
        /// <remarks>
        /// 2026-12-20：原来不写头像与备注，账号库里的这两列永远是空串；
        /// 而界面「账号列表」读的是账号库优先，于是头像一直退回色块、备注也显示不出来。
        /// 传 null 表示「沿用库里已有的值」，避免只改昵称时把头像抹掉。
        /// </remarks>
        public static void MirrorUpsert(PanKind kind, string key, string nick, string secret,
            string accountId, bool isPrimary, string avatarUrl = null, string remark = null)
        {
            if (string.IsNullOrEmpty(key))
                return;
            if (AccountStore.IsNickFromOtherPan(kind, nick))
                nick = "";
            if (AccountStore.IsAvatarFromOtherPan(kind, avatarUrl))
                avatarUrl = "";

            var repo = InitializedRepository;
            if (repo == null)
                return;

            try
            {
                AccountRecord existing = repo.Find(kind, key);
                var record = new AccountRecord
                {
                    Key = key,
                    Kind = kind,
                    Nick = nick ?? "",
                    AccountId = accountId ?? "",
                    Identity = string.IsNullOrEmpty(secret)
                        ? (existing != null ? existing.Identity : "")
                        : AccountIdentity.Fingerprint(secret, accountId),
                    IsPrimary = isPrimary,
                    SecretRef = AccountRefs.For(kind, key),
                    CreatedUtc = existing != null ? existing.CreatedUtc : DateTime.UtcNow,
                    LastUsedUtc = DateTime.UtcNow,
                    State = string.IsNullOrEmpty(secret) && existing != null
                        ? existing.State
                        : AccountState.Ok,
                    AvatarUrl = !string.IsNullOrEmpty(avatarUrl)
                        ? avatarUrl
                        : (existing != null ? existing.AvatarUrl : ""),
                    Remark = remark ?? (existing != null ? existing.Remark : ""),
                };

                repo.Upsert(record, secret);
            }
            catch (Exception ex)
            {
                Report("镜像写账号失败（旧存储不受影响）", ex);
            }
        }

        /// <summary>账号被删除时同步删掉仓库记录与密钥。</summary>
        public static void MirrorRemove(PanKind kind, string key)
        {
            if (string.IsNullOrEmpty(key))
                return;

            var repo = InitializedRepository;
            if (repo == null)
                return;

            try
            {
                repo.Remove(kind, key);

                // 删掉的若是主账号，把「最近使用」的那一个补成主账号 ——
                // 与旧路径 EnsurePrimaryForKind 的行为保持一致。
                if (repo.FindPrimary(kind) == null)
                {
                    var rest = repo.List(kind);
                    if (rest.Count > 0)
                        repo.SetPrimary(kind, rest[0].Key);
                }
            }
            catch (Exception ex) { Report("镜像删账号失败（旧存储不受影响）", ex); }
        }

        /// <summary>主账号切换时同步标记。</summary>
        public static void MirrorSetPrimary(PanKind kind, string key)
        {
            if (string.IsNullOrEmpty(key))
                return;

            var repo = InitializedRepository;
            if (repo == null)
                return;

            try
            {
                if (repo.Find(kind, key) != null)
                    repo.SetPrimary(kind, key);
            }
            catch (Exception ex)
            {
                Report("镜像设主账号失败（旧存储不受影响）", ex);
            }
        }

        /// <summary>只更新账号库里的头像 URL（登录/刷新拿到新头像时调用）。</summary>
        public static void MirrorSetAvatar(PanKind kind, string key, string avatarUrl)
        {
            if (string.IsNullOrEmpty(key))
                return;
            if (AccountStore.IsAvatarFromOtherPan(kind, avatarUrl))
                return;

            var repo = InitializedRepository;
            if (repo == null)
                return;

            try
            {
                AccountRecord record = repo.Find(kind, key);
                if (record == null || string.Equals(record.AvatarUrl, avatarUrl, StringComparison.Ordinal))
                    return;
                record.AvatarUrl = avatarUrl ?? "";
                repo.Upsert(record, null);
            }
            catch (Exception ex)
            {
                Report("镜像写头像失败（旧存储不受影响）", ex);
            }
        }

        /// <summary>只更新账号库里的备注名（改名按钮调用）。</summary>
        public static void MirrorSetRemark(PanKind kind, string key, string remark)
        {
            if (string.IsNullOrEmpty(key))
                return;

            var repo = InitializedRepository;
            if (repo == null)
                return;

            try
            {
                AccountRecord record = repo.Find(kind, key);
                if (record == null || string.Equals(record.Remark, remark, StringComparison.Ordinal))
                    return;
                record.Remark = remark ?? "";
                repo.Upsert(record, null);
            }
            catch (Exception ex)
            {
                Report("镜像写备注失败（旧存储不受影响）", ex);
            }
        }

        /// <summary>只更新账号可用状态（校验成功=Ok；服务端明确判失效=NeedsRelogin）。</summary>
        public static void MirrorSetState(PanKind kind, string key, AccountState state)
        {
            if (string.IsNullOrEmpty(key))
                return;

            var repo = InitializedRepository;
            if (repo == null)
                return;

            try
            {
                AccountRecord record = repo.Find(kind, key);
                if (record == null || record.State == state)
                    return;
                record.State = state;
                repo.Upsert(record, null);
            }
            catch (Exception ex)
            {
                Report("镜像写账号状态失败（旧存储不受影响）", ex);
            }
        }

        /// <summary>续期/轮换后把新密钥写回账号记录 —— **这正是旧代码缺的那一步**。</summary>
        public static void MirrorSecret(PanKind kind, string key, string identity, string secret)
        {
            if (string.IsNullOrEmpty(secret))
                return;

            var repo = InitializedRepository;
            if (repo == null)
                return;

            try
            {
                AccountRecord target = null;
                if (!string.IsNullOrEmpty(key))
                    target = repo.Find(kind, key);

                if (target == null && !string.IsNullOrEmpty(identity))
                {
                    foreach (var r in repo.List(kind))
                    {
                        if (string.Equals(r.Identity, identity, StringComparison.Ordinal))
                        {
                            target = r;
                            break;
                        }
                    }
                }

                if (target == null)
                    return;   // 还没建档：登录保存那条路会补上

                repo.RotateSecret(kind, target.Key, secret);
            }
            catch (Exception ex)
            {
                Report("续期密钥写回账号库失败", ex);
            }
        }

        /// <summary>仓库首次可用时，把旧 XML 档案一次性搬进来（幂等）。</summary>
        private static int MigrateLegacyIfNeeded(IAccountRepository repo)
        {
            if (repo == null || repo.Count > 0)
                return 0;

            var legacy = new List<LegacyAccount>();
            foreach (PanKind kind in new[]
            {
                PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                PanKind.C139, PanKind.Pan115, PanKind.Tianyi, PanKind.PikPak,
            })
            {
                List<AccountProfile> list;
                try { list = AccountStore.LoadLegacyFromDisk(kind); }
                catch (Exception ex)
                {
                    Report("读旧档案失败（" + kind + "）", ex);
                    continue;
                }

                if (list == null)
                    continue;

                foreach (var p in list)
                {
                    if (p == null || string.IsNullOrEmpty(p.Key) || string.IsNullOrEmpty(p.Cookie))
                        continue;

                    legacy.Add(new LegacyAccount
                    {
                        Kind = kind,
                        Key = p.Key,
                        Nick = p.Nick,
                        Secret = p.Cookie,
                        AccountId = p.AccountId,
                        Remark = p.Remark,
                        AvatarUrl = p.AvatarUrl,
                        IsPrimary = p.IsPrimary,
                    });
                }
            }

            int imported = AccountMigration.Import(repo, legacy, DateTime.UtcNow);
            if (imported > 0)
                Report("旧账号档案已迁入账号库：" + imported + " 条");
            return imported;
        }

        private static IAccountRepository Ensure()
        {
            bool first = false;
            lock (Gate)
            {
                if (_initialized)
                    return _repo;

                _initialized = true;
                first = true;
                try
                {
                    string dir = Path.GetDirectoryName(SettingsStore.FilePath);
                    if (string.IsNullOrEmpty(dir))
                        dir = Environment.CurrentDirectory;

                    var vault = new ChainedSecretVault(new ISecretVault[]
                    {
                        new WindowsCredentialVault(),
                        new DpapiSecretVault(dir),
                    }, Log);

                    _repo = new LiteDbAccountRepository(Path.Combine(dir, "accounts.db"), vault, Log);
                }
                catch (Exception ex)
                {
                    _initError = ex.Message;
                    Report("账号库初始化失败，继续使用旧档案", ex);
                    _repo = null;
                    return null;
                }
            }

            if (first)
            {
                // 迁移必须在 Gate 之外：它要读旧档案（AccountStore.Locker），
                // 两个锁同时在手会形成锁环 —— 登录保存与账号列表并发时直接死锁。
                MigrateLegacyIfNeeded(_repo);
            }

            return _repo;
        }

        private static void Report(string message, Exception ex)
        {
            try
            {
                Action<string> log = Log;
                if (log != null)
                    log(message + "：" + (ex == null ? "" : ex.GetType().Name + " " + ex.Message));
            }
            catch
            {
                // 日志通道坏了不能反过来影响账号流程
            }
        }

        private static void Report(string message)
        {
            Report(message, null);
        }
    }
}
