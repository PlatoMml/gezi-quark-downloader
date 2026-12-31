// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Serialization;
using GeZi.Core.Api;
using GeZi.Core.Accounts;
using GeZi.Core.Support;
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
    /// <summary>一个「本机保存的账号」档案。</summary>
    public class AccountProfile
    {
        /// <summary>账号稳定标识（夸克接口返回的 uid/account_id）。</summary>
        public string Key { get; set; } = "";

        /// <summary>显示昵称。取不到时回退到账号标识。</summary>
        public string Nick { get; set; } = "";

        /// <summary>登录 Cookie（明文，落盘前由 Store 用 DPAPI 加密）。</summary>
        public string Cookie { get; set; } = "";

        /// <summary>最近使用时间（UTC）。</summary>
        public DateTime LastUsedUtc { get; set; }

        /// <summary>这个档案属于哪个网盘（PanKind 的整数值：Quark=0 / Uc=1 / Aliyun=2 / Xunlei=3）。</summary>
        public int PanKind { get; set; }

        /// <summary>是否是**这家网盘**当前在用的账号（同一家只有一个为 true）。</summary>
        public bool IsPrimary { get; set; }

        /// <summary>用户自己起的备注名（留空则显示昵称）。</summary>
        public string Remark { get; set; } = "";

        /// <summary>账号头像 URL（登录时接口给的；取不到为空）。</summary>
        public string AvatarUrl { get; set; } = "";

        /// <summary>接口给的**真实账号 id**（阿里 user_id / 迅雷 sub）。</summary>
        public string AccountId { get; set; } = "";

        [XmlIgnore]
        public string DisplayName => string.IsNullOrEmpty(Nick) ? Key : Nick;

        /// <summary>档案里有加密凭据，但本机解不开（换了电脑 / 换了 Windows 用户 / 系统重装）。</summary>
        [XmlIgnore]
        public bool CredentialUnreadable { get; set; }

        /// <summary>账号可用状态（账号库持久化；旧 XML 档案默认 Ok）。</summary>
        [XmlIgnore]
        public AccountState State { get; set; } = AccountState.Ok;

        /// <summary>界面上实际显示的名字：有备注用备注，否则用昵称。</summary>
        [XmlIgnore]
        public string Caption => string.IsNullOrEmpty(Remark) ? DisplayName : Remark;

        /// <summary>这份档案是从哪个文件读出来的（不落盘，仅本次进程有效）。</summary>
        [XmlIgnore]
        public string SourcePath { get; set; } = "";
    }

    /// <summary>多账号档案的读写。设计上刻意「失败不抛」——账号档案属于锦上添花的功能， 任何一个文件读坏了都不应该影响主流程（登录、下载）。</summary>
    public static class AccountStore
    {
        private static readonly XmlSerializer Ser = new XmlSerializer(typeof(AccountProfile));
        private static readonly object Locker = new object();

        /// <summary>账号档案目录。与 SettingsStore 同根，保证便携/回退策略一致。</summary>
        public static string AccountsDir
        {
            get
            {
                string root = Path.GetDirectoryName(SettingsStore.FilePath) ?? AppDomain.CurrentDomain.BaseDirectory;
                return Path.Combine(root, "accounts");
            }
        }

        /// <summary>把账号标识转成安全的文件名片段（去掉非法字符并限长），对应 Flet 的 _account_safe。</summary>
        public static string SafeKey(string key)
        {
            if (string.IsNullOrEmpty(key))
                return "account";
            var sb = new StringBuilder(key.Length);
            foreach (char c in key)
            {
                if (c < 0x20 || c == '\\' || c == '/' || c == ':' || c == '*' ||
                    c == '?' || c == '"' || c == '<' || c == '>' || c == '|')
                    continue;
                sb.Append(c);
            }
            var s = sb.ToString().Trim().Trim('.', ' ');
            if (s.Length > 40)
                s = s.Substring(0, 40);
            return s.Length == 0 ? "account" : s;
        }

        /// <summary>档案文件路径（**带网盘前缀**）。</summary>
        /// <summary>网盘子目录名。 🚨 用户 2026-10-25 指定：accounts/ 下按网盘建子目录，名字用 quark / uc / aliyun / xunlei。</summary>
        public static string KindDir(int panKind)
        {
            switch (panKind)
            {
                case 1: return "uc";
                case 2: return "aliyun";
                case 3: return "xunlei";
                case 4: return "c139";
                case 5: return "pan115";
                case 6: return "tianyi";
                case 7: return "pikpak";
                default: return "quark";
            }
        }

        /// <summary>某家网盘的账号目录。</summary>
        public static string KindDirPath(int panKind)
            => Path.Combine(AccountsDir, KindDir(panKind));

        private static string ProfilePath(int panKind, string key)
            => Path.Combine(KindDirPath(panKind), SafeKey(key) + ".xml");

        /// <summary>旧版（根目录 + 数字前缀 {kind}-{key}.xml）的档案路径，只用于迁移。</summary>
        private static string LegacyPrefixedPath(int panKind, string key)
            => Path.Combine(AccountsDir, panKind + "-" + SafeKey(key) + ".xml");

        /// <summary>旧版（根目录 + 无前缀 {key}.xml）的档案路径，只用于读取与迁移。</summary>
        private static string LegacyProfilePath(string key)
            => Path.Combine(AccountsDir, SafeKey(key) + ".xml");

        /// <summary>判断一个文件名是不是旧版无前缀档案（新版是 {数字}-{key}.xml）。</summary>
        private static bool IsLegacyFileName(string fileName)
        {
            string bare = Path.GetFileNameWithoutExtension(fileName);
            int dash = bare.IndexOf('-');
            if (dash <= 0)
                return true;
            for (int i = 0; i < dash; i++)
                if (bare[i] < '0' || bare[i] > '9')
                    return true;
            return false;
        }

        /// <summary>保存/更新一个账号档案。</summary>
        /// <summary>阿里/迅雷：把本家目录里「同一个账号」的历史重复档案收敛成一份。</summary>
        /// <returns>删掉的份数（0 = 没有重复）。</returns>
        /// <summary>启动时收敛阿里/迅雷的历史重复档案（同一昵称只留一份）。</summary>
        /// <returns>收敛掉的份数（0 = 没有重复）。</returns>
        public static int DedupeAllProviderAccounts()
        {
            int removed = 0;
            foreach (var kind in new[] { (int)PanKind.Aliyun, (int)PanKind.Xunlei })
            {
                lock (Locker)
                {
                    try
                    {
                        string dir = KindDirPath(kind);
                        if (!Directory.Exists(dir))
                            continue;

                        var list = new List<AccountProfile>();
                        foreach (var f in Directory.GetFiles(dir, "*.xml"))
                        {
                            var o = LoadRaw(f);
                            if (o != null && !string.IsNullOrEmpty(o.Key))
                                list.Add(o);
                        }

                        var groups = new Dictionary<string, List<AccountProfile>>(StringComparer.Ordinal);
                        foreach (var a in list)
                        {
                            // 昵称空者不归并（无依据勿动）。
                            if (string.IsNullOrEmpty(a.Nick))
                                continue;
                            List<AccountProfile> g;
                            if (!groups.TryGetValue(a.Nick, out g))
                            {
                                g = new List<AccountProfile>();
                                groups[a.Nick] = g;
                            }
                            g.Add(a);
                        }

                        foreach (var g in groups.Values)
                        {
                            if (g.Count <= 1)
                                continue;

                            g.Sort((x, y) =>
                            {
                                int c = (!string.IsNullOrEmpty(y.Remark)).CompareTo(!string.IsNullOrEmpty(x.Remark));
                                if (c != 0) return c;
                                c = (string.IsNullOrEmpty(y.AccountId) ? 0 : 1)
                                    .CompareTo(string.IsNullOrEmpty(x.AccountId) ? 0 : 1);
                                if (c != 0) return c;
                                c = y.IsPrimary.CompareTo(x.IsPrimary);
                                if (c != 0) return c;
                                return y.LastUsedUtc.CompareTo(x.LastUsedUtc);
                            });

                            for (int i = 1; i < g.Count; i++)
                            {
                                try
                                {
                                    File.Delete(ProfilePath(kind, g[i].Key));
                                    removed++;
                                }
                                catch { /* 删除失败的那一份会留到下个启动再试；不影响保留下来的那一份 */ }
                            }
                        }
                    }
                    catch
                    {
                        // 收敛失败仅多留历史档案，不影响登录。
                    }
                }
            }
            return removed;
        }

        public static int DedupeSameAccount(int panKind, string keepKey, string stableId, string nick)
        {
            if (string.IsNullOrEmpty(keepKey))
                return 0;
            int removed = 0;
            lock (Locker)
            {
                try
                {
                    string dir = KindDirPath(panKind);
                    if (!Directory.Exists(dir))
                        return 0;
                    string keepPath = ProfilePath(panKind, keepKey);
                    foreach (var f in Directory.GetFiles(dir, "*.xml"))
                    {
                        if (string.Equals(Path.GetFullPath(f), Path.GetFullPath(keepPath), StringComparison.OrdinalIgnoreCase))
                            continue;
                        var o = LoadRaw(f);
                        if (o == null || string.IsNullOrEmpty(o.Key))
                            continue;
                        // 改过备注的档案不自动删。
                        if (!string.IsNullOrEmpty(o.Remark))
                            continue;

                        bool sameId = !string.IsNullOrEmpty(stableId)
                            && !string.IsNullOrEmpty(o.AccountId)
                            && string.Equals(o.AccountId, stableId, StringComparison.Ordinal);
                        bool legacySame = string.IsNullOrEmpty(o.AccountId)
                            && !string.IsNullOrEmpty(nick)
                            && !string.IsNullOrEmpty(o.Nick)
                            && string.Equals(o.Nick, nick, StringComparison.Ordinal);
                        if (!sameId && !legacySame)
                            continue;

                        File.Delete(f);
                        removed++;
                    }
                }
                catch (Exception ex)
                {
                    WriteAccountErrorLog(panKind, keepKey, "清理重复档案", ex);
                }
            }
            return removed;
        }

        /// <summary>更新已有档案的头像 URL（登录时顺手写；找不到档案就忽略）。</summary>
        public static void UpdateAvatar(int panKind, string key, string avatarUrl)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(avatarUrl))
                return;
            if (IsAvatarFromOtherPan((PanKind)panKind, avatarUrl))
                return;
            lock (Locker)
            {
                try
                {
                    string path = ProfilePath(panKind, key);
                    if (!File.Exists(path))
                    {
                        // 2026-12-31：XML 不在时账号库可能仍有这一行，直接改库。
                        try { AccountMirror.MirrorSetAvatar((PanKind)panKind, key, avatarUrl); }
                        catch { /* 头像回填失败不影响主流程 */ }
                        return;
                    }
                    var p = LoadRaw(path);
                    if (p == null || string.Equals(p.AvatarUrl, avatarUrl, StringComparison.Ordinal))
                        return;
                    p.AvatarUrl = avatarUrl;

                    string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        Ser.Serialize(fs, p);
                        fs.Flush(true);
                    }
                    File.Replace(tmp, path, null);
                    // 账号库优先读取，这里不同步就永远读不到头像。
                    AccountMirror.MirrorSetAvatar((PanKind)panKind, key, avatarUrl);
                }
                catch (Exception ex) { WriteAccountErrorLog(panKind, key, "更新头像", ex); }
            }
        }

        public static void Save(string key, string nick, string cookie)
        {
            Save(key, nick, cookie, 0);
        }

        /// <summary>保存/更新一个账号档案，并记下它属于哪个网盘。</summary>
        public static void Save(string key, string nick, string cookie, int panKind)
        {
            Save(key, nick, cookie, panKind, null);
        }

        /// <summary>同上，并带上**账号 id**（阿里 user_id / 迅雷 sub）。</summary>
        public static void Save(string key, string nick, string cookie, int panKind, string accountId)
        {
            if (IsNickFromOtherPan((PanKind)panKind, nick))
                nick = "";
            // 2026-12-13：key 为空绝不能直接 return。实测：登录成功、界面已登录，但档案未落盘，重启后列表无此人。
            if (string.IsNullOrEmpty(key))
            {
                string fallback = null;
                if (!string.IsNullOrEmpty(accountId))
                    fallback = "id-" + SafeKey(accountId);
                if (string.IsNullOrEmpty(fallback))
                {
                    string fp = StableCookieFingerprint(cookie, accountId);
                    if (!string.IsNullOrEmpty(fp)) fallback = "fp-" + SafeKey(fp);
                }
                if (string.IsNullOrEmpty(fallback))
                    fallback = "acct-" + panKind + "-" + DateTime.Now.ToString("yyyyMMddHHmmssfff");
                key = fallback;
                try
                {
                    WriteAccountErrorLog(panKind, key, "保存",
                        new InvalidOperationException("账号指纹为空，已用兜底 key 建档：" + key));
                }
                catch
                {
                    // 错误日志失败不影响建档。
                }
            }
            lock (Locker)
            {
                try
                {
                    Directory.CreateDirectory(AccountsDir);

                    // 同账号勿重复建档：先按稳定指纹查重，有则沿用 Key 覆盖。
                    string fp = StableCookieFingerprint(cookie, accountId);
                    // 真实账号 id：有则用，无则从凭证串解析（同指纹判据）。
                    string stableId = !string.IsNullOrEmpty(accountId)
                        ? accountId
                        : AccountIdOf(cookie ?? "");
                    if (!string.IsNullOrEmpty(fp))
                    {
                        try
                        {
                            // 仅本家目录查重（跨网盘无意义）。
                            string kindDir = KindDirPath(panKind);
                            if (Directory.Exists(kindDir))
                            {
                                foreach (var f in Directory.GetFiles(kindDir, "*.xml"))
                                {
                                    var old = LoadRaw(f);
                                    if (old == null || string.IsNullOrEmpty(old.Key))
                                        continue;
                                    // ① 先比真实账号 id：阿里/迅雷凭证串无 id，
                                    // 唯此能认出同账号（见 AccountProfile.AccountId）。
                                    if (!string.IsNullOrEmpty(stableId)
                                        && !string.IsNullOrEmpty(old.AccountId)
                                        && string.Equals(old.AccountId, stableId, StringComparison.Ordinal))
                                    {
                                        key = old.Key;
                                        break;
                                    }
                                    string oldPlain = SecretProtector.Unprotect(old.Cookie);
                                    if (StableCookieFingerprint(oldPlain) != fp)
                                        continue;
                                    key = old.Key;      // 沿用旧档案的 Key，覆盖同一份文件
                                    break;
                                }
                            }
                        }
                        // 2026-12-04 T40：原裸 catch，查重失败退化成「同名不同号」，
                        // 是重复账号根因之一；须留日志。
                        catch (Exception ex) { WriteAccountErrorLog(panKind, key, "查重(指纹)", ex); }
                    }

                    Directory.CreateDirectory(KindDirPath(panKind));
                    string profilePath = ProfilePath(panKind, key);
                    // 2026-12-06：阿里/迅雷勿靠凭证指纹区分账号。
                    if ((panKind == (int)PanKind.Aliyun || panKind == (int)PanKind.Xunlei)
                        && !string.IsNullOrEmpty(nick))
                    {
                        try
                        {
                            string mergeDir = KindDirPath(panKind);
                            if (Directory.Exists(mergeDir))
                            {
                                string bestKey = null;
                                bool bestIdMatch = false;
                                foreach (var mf in Directory.GetFiles(mergeDir, "*.xml"))
                                {
                                    var mo = LoadRaw(mf);
                                    if (mo == null || string.IsNullOrEmpty(mo.Key)) continue;
                                    if (!string.IsNullOrEmpty(mo.Nick)
                                        && !string.Equals(mo.Nick, nick, StringComparison.Ordinal))
                                        continue;

                                    bool idMatch = !string.IsNullOrEmpty(stableId)
                                        && !string.IsNullOrEmpty(mo.AccountId)
                                        && string.Equals(mo.AccountId, stableId, StringComparison.Ordinal);
                                    if (idMatch) { bestKey = mo.Key; bestIdMatch = true; break; }
                                    if (bestKey == null || (mo.IsPrimary && !bestIdMatch))
                                        bestKey = mo.Key;
                                }
                                if (!string.IsNullOrEmpty(bestKey))
                                {
                                    key = bestKey;
                                    profilePath = ProfilePath(panKind, key);
                                }
                            }
                        }
                        catch (Exception ex) { WriteAccountErrorLog(panKind, key, "同昵称归并", ex); }
                    }

                    // 2026-10-28：同名不同号须挡住，否则销毁账号。
                    try
                    {
                        if (!string.IsNullOrEmpty(fp) && File.Exists(profilePath))
                        {
                            var exist = LoadRaw(profilePath);
                            if (exist != null)
                            {
                                string existFp = StableCookieFingerprint(
                                    SecretProtector.Unprotect(exist.Cookie));
                                bool sameAccountId = !string.IsNullOrEmpty(stableId)
                                    && !string.IsNullOrEmpty(exist.AccountId)
                                    && string.Equals(exist.AccountId, stableId, StringComparison.Ordinal);
                                if (!sameAccountId && !string.IsNullOrEmpty(existFp) && existFp != fp)
                                {
                                    string suffix = ShortFingerprint(fp);
                                    string candidate = key + "-" + suffix;
                                    int n = 2;
                                    while (File.Exists(ProfilePath(panKind, candidate)))
                                    {
                                        var c = LoadRaw(ProfilePath(panKind, candidate));
                                        // 同账号同凭证→沿用，勿新建
                                        if (c != null && StableCookieFingerprint(
                                                SecretProtector.Unprotect(c.Cookie)) == fp)
                                            break;
                                        candidate = key + "-" + suffix + "-" + n;
                                        n++;
                                    }
                                    key = candidate;
                                    profilePath = ProfilePath(panKind, key);
                                }
                            }
                        }
                    }
                    catch (Exception ex) { WriteAccountErrorLog(panKind, key, "查重(设备号)", ex); }

                    // 2026-11-07 修重复账号第二条根因：
                    if (fp.StartsWith("raw:", StringComparison.Ordinal)
                        && (panKind == (int)PanKind.Aliyun || panKind == (int)PanKind.Xunlei))
                    {
                        try
                        {
                            string kindDir2 = KindDirPath(panKind);
                            if (Directory.Exists(kindDir2))
                            {
                                string bestKey = null;
                                bool bestPrimary = false;
                                foreach (var f2 in Directory.GetFiles(kindDir2, "*.xml"))
                                {
                                    var o = LoadRaw(f2);
                                    if (o == null || string.IsNullOrEmpty(o.Key)) continue;
                                    // 仅 Nick 相同才归并，免并错账号。
                                    if (!string.IsNullOrEmpty(nick) && !string.IsNullOrEmpty(o.Nick)
                                        && !string.Equals(o.Nick, nick, StringComparison.Ordinal))
                                        continue;
                                    if (bestKey == null || (o.IsPrimary && !bestPrimary))
                                    {
                                        bestKey = o.Key;
                                        bestPrimary = o.IsPrimary;
                                    }
                                }
                                if (!string.IsNullOrEmpty(bestKey))
                                {
                                    key = bestKey;
                                    profilePath = ProfilePath(panKind, key);
                                }
                            }
                        }
                        catch
                        {
                            // 扫描失败则按指纹 key 新建，最多多一份，不丢账号
                        }
                    }

                    var p = LoadRaw(profilePath) ?? new AccountProfile { Key = key };
                    p.Key = key;
                    if (!string.IsNullOrEmpty(nick))
                        p.Nick = nick;
                    p.Cookie = SecretProtector.Protect(cookie ?? "");
                    p.PanKind = panKind;
                    if (!string.IsNullOrEmpty(stableId))
                        p.AccountId = stableId;
                    p.LastUsedUtc = DateTime.UtcNow;

                    // 主账号标记：老档案沿用；新档案在本家无主账号时补位。
                    if (!p.IsPrimary && !HasPrimaryFlag(panKind))
                        p.IsPrimary = true;

                    string tmp = profilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        Ser.Serialize(fs, p);
                        fs.Flush(true);
                    }
                    if (File.Exists(profilePath))
                        File.Replace(tmp, profilePath, null);
                    else
                        File.Move(tmp, profilePath);

                    // 落盘后收敛同账号重复档案（凭证轮换残留）；
                    // 须写完再做，keepKey 即刚写那份。
                    if (panKind == (int)PanKind.Aliyun || panKind == (int)PanKind.Xunlei)
                    {
                        int dup = DedupeSameAccount(panKind, key, stableId, nick);
                        if (dup > 0)
                            WriteAccountErrorLog(panKind, key, "重复档案已收敛",
                                new InvalidOperationException("删掉了 " + dup + " 份同一账号的历史档案"));
                    }

                    // 迁移：删同 key 旧版档案（根目录带/无前缀），避免重复。
                    try
                    {
                        foreach (var legacy in new[] { LegacyPrefixedPath(panKind, key), LegacyProfilePath(key) })
                        {
                            if (!File.Exists(legacy))
                                continue;
                            var old = LoadRaw(legacy);
                            if (old == null)
                                File.Delete(legacy);
                            else if (old.PanKind == panKind ||
                                     string.Equals(Path.GetFileName(legacy), panKind + "-" + SafeKey(key) + ".xml",
                                                   StringComparison.OrdinalIgnoreCase))
                                File.Delete(legacy);
                        }
                    }
                    catch
                    {
                        // 旧档案删不掉最多留一份过期文件，新档案已原子落盘
                    }

                    // 第 2 步：镜像写账号库（旧 XML 仍为读路径）；失败只记日志。
                    AccountMirror.MirrorUpsert((PanKind)panKind, key, p.Nick, cookie ?? "",
                        stableId, p.IsPrimary, p.AvatarUrl, p.Remark);
                }
                catch (Exception ex)
                {
                    // 档案写失败不影响登录，但须留痕——
                    LogSaveFailure(panKind, key, ex);
                }
            }
        }

        /// <summary>从 Cookie 里取「账号稳定指纹」。</summary>
        public static string StableCookieFingerprint(string cookie)
        {
            return StableCookieFingerprint(cookie, null);
        }

        /// <summary>同上，但允许调用方**直接给出账号 id**（例如阿里的 user_id —— 它不在凭证串里，只能从接口响应拿）。</summary>
        public static string StableCookieFingerprint(string cookie, string accountId)
        {
            // 2026-11-22：判据仅一份，在 GeZi.Core.Support.AccountIdentity。
            return GeZi.Core.Support.AccountIdentity.Fingerprint(cookie, accountId);
        }

        /// <summary>这个凭证串属于哪个账号（稳定 id）；取不到返回空串。</summary>
        public static string AccountIdOf(string credential)
        {
            string id = GeZi.Core.Support.AccountIdentity.AccountIdFrom(credential);
            return id ?? "";
        }

        /// <summary>从阿里/迅雷的凭证串里提取**稳定的设备标识**（账号指纹用）。</summary>
        /// <summary>供界面层用的设备号提取（用于生成稳定的账号 Key）。</summary>
        public static string ExtractDeviceIdForDisplay(string credential)
            => ExtractDeviceId(credential);

        private static string ExtractDeviceId(string credential)
        {
            // 见 AccountIdentity.DeviceIdFrom：网页凭证为
            // `xlrec:at|rt|sub|dev|cap`，原只认 JSON→恒得空设备号。
            return GeZi.Core.Support.AccountIdentity.DeviceIdFrom(credential);
        }

        /// <summary>从一段 JSON 文本里抠出某个字符串字段（不引序列化器，容错优先）。</summary>

        /// <summary>把稳定指纹压成 8 位十六进制短码，用于「同名不同号」时区分档案文件名。</summary>
        private static string ShortFingerprint(string fingerprint)
        {
            if (string.IsNullOrEmpty(fingerprint))
                return "0";
            unchecked
            {
                uint h = 2166136261u;
                foreach (char ch in fingerprint)
                {
                    h ^= ch;
                    h *= 16777619u;
                }
                return h.ToString("x8");
            }
        }

        private static readonly Dictionary<PanKind, string[]> AvatarHosts = new Dictionary<PanKind, string[]>
        {
            { PanKind.Quark, new[] { "quark.cn", "quark.com" } },
            { PanKind.Uc, new[] { "uc.cn", "ucweb.com", "uczzd.cn" } },
            { PanKind.Aliyun, new[] { "aliyundrive.com", "alipan.com", "aliyuncs.com" } },
            { PanKind.Xunlei, new[] { "xunlei.com", "xunlei.cn", "xlcdn.com", "xlcdn.cn" } },
            { PanKind.C139, new[] { "139.com", "cmecloud.cn" } },
            { PanKind.Pan115, new[] { "115.com", "115cdn.com", "115cdn.net" } },
            { PanKind.Tianyi, new[] { "189.cn", "ctyun.cn" } },
            { PanKind.PikPak, new[] { "pikpak.com", "mypikpak.com", "pikpakdrive.com" } },
        };

        /// <summary>头像域名明显属于另一家网盘（旧版串号留下的污染档案）；八家统一判据。</summary>
        public static bool IsAvatarFromOtherPan(PanKind kind, string avatarUrl)
        {
            if (string.IsNullOrEmpty(avatarUrl)) return false;
            string host = null;
            try { host = new Uri(avatarUrl).Host; } catch { /* 相对路径/非法 URL 走下面的子串兜底。 */ }
            foreach (var kv in AvatarHosts)
            {
                if (kv.Key == kind) continue;
                foreach (var h in kv.Value)
                {
                    if (!string.IsNullOrEmpty(host)
                        && (string.Equals(host, h, StringComparison.OrdinalIgnoreCase)
                            || host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase)))
                        return true;
                    if (string.IsNullOrEmpty(host)
                        && avatarUrl.IndexOf(h, StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }
            return false;
        }

        /// <summary>昵称等于另一家网盘的显示名（旧版串号留下的污染档案）；八家统一判据。</summary>
        public static bool IsNickFromOtherPan(PanKind kind, string nick)
        {
            if (string.IsNullOrWhiteSpace(nick)) return false;
            string n = nick.Trim();
            foreach (PanKind other in new[]
            {
                PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                PanKind.C139, PanKind.Pan115, PanKind.Tianyi, PanKind.PikPak,
            })
            {
                if (other == kind) continue;
                string display = PanUrlParser.DisplayNameOf(other);
                if (!string.IsNullOrEmpty(display)
                    && string.Equals(n, display, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        /// <summary>用「接口返回的真实昵称」修正档案里存的昵称。</summary>
        /// <param name="panKind">网盘（只看这一家的子目录，绝不跨家比对）。</param>
        /// <param name="cookie">刚刚验证通过的那份凭证。</param>
        /// <param name="nick">接口返回的真实昵称；空值不覆盖（接口偶尔不给昵称）。</param>
        /// <param name="avatarUrl">接口返回的真实头像；空值不覆盖。</param>
        public static void UpdateNickByCookie(int panKind, string cookie, string nick, string avatarUrl = null)
        {
            if (IsNickFromOtherPan((PanKind)panKind, nick))
                nick = null;
            if (IsAvatarFromOtherPan((PanKind)panKind, avatarUrl))
                avatarUrl = null;
            if (string.IsNullOrEmpty(cookie) || (string.IsNullOrEmpty(nick) && string.IsNullOrEmpty(avatarUrl)))
                return;
            string fp = StableCookieFingerprint(cookie);
            if (string.IsNullOrEmpty(fp))
                return;
            lock (Locker)
            {
                try
                {
                    string kindDir = KindDirPath(panKind);
                    if (!Directory.Exists(kindDir))
                        return;
                    foreach (var f in Directory.GetFiles(kindDir, "*.xml"))
                    {
                        var p = LoadRaw(f);
                        if (p == null || string.IsNullOrEmpty(p.Key))
                            continue;
                        string plain = SecretProtector.Unprotect(p.Cookie);
                        if (StableCookieFingerprint(plain) != fp)
                            continue;
                        bool changed = false;
                        if (!string.IsNullOrEmpty(nick)
                            && !string.Equals(p.Nick, nick, StringComparison.Ordinal))
                        {
                            p.Nick = nick;
                            changed = true;
                        }
                        if (!string.IsNullOrEmpty(avatarUrl)
                            && !string.Equals(p.AvatarUrl, avatarUrl, StringComparison.Ordinal))
                        {
                            p.AvatarUrl = avatarUrl;
                            changed = true;
                        }
                        if (!changed)
                            return;   // 已经是对的，不重写文件
                        p.PanKind = panKind;
                        string tmp = f + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            Ser.Serialize(fs, p);
                            fs.Flush(true);
                        }
                        File.Replace(tmp, f, null);
                        // 账号库优先读取：只改 XML 不改库，界面仍会显示旧昵称/旧头像。
                        if (!string.IsNullOrEmpty(nick))
                            AccountMirror.MirrorUpsert((PanKind)panKind, p.Key, p.Nick, cookie,
                                p.AccountId, p.IsPrimary, p.AvatarUrl, p.Remark);
                        else
                            AccountMirror.MirrorSetAvatar((PanKind)panKind, p.Key, p.AvatarUrl);
                        return;
                    }
                }
                catch
                {
                    // 昵称修正失败不影响登录
                }
            }
        }

        /// <summary>读取全部账号档案（四家全读），按「最近使用」倒序（最近用的在前）。</summary>
        public static List<AccountProfile> LoadAll()
        {
            return LoadAll(null);
        }

        /// <summary>读取账号档案，按「最近使用」倒序。</summary>
        public static List<AccountProfile> LoadAll(PanKind? only)
        {
            // 账号库优先（单一真相源）；不可用/空/读失败回退旧 XML，
            // 升级首启与库损坏都不丢账号。
            List<AccountProfile> fromRepo = LoadFromRepository(only);
            if (fromRepo != null)
                return fromRepo;

            return LoadLegacyFromDisk(only);
        }

        /// <summary>把账号库记录转成旧的 形状。</summary>
        private static List<AccountProfile> LoadFromRepository(PanKind? only)
        {
            var repo = AccountMirror.Repository;
            if (repo == null || repo.Count == 0)
                return null;

            var list = new List<AccountProfile>();
            try
            {
                IEnumerable<GeZi.Core.Accounts.AccountRecord> records = only.HasValue
                    ? repo.List(only.Value)
                    : repo.ListAll();

                foreach (var r in records)
                {
                    if (r == null || string.IsNullOrEmpty(r.Key))
                        continue;

                    string secret = repo.ReadSecret(r.Kind, r.Key);
                    string avatar = r.AvatarUrl ?? "";
                    string remark = r.Remark ?? "";
                    // 2026-12-20：早先 MirrorUpsert 没写头像/备注，库里这两列是空的；
                    // 读的时候从同 key 的 XML 补一次并写回库，老账号也能立刻显示出头像。
                    if (string.IsNullOrEmpty(avatar) || string.IsNullOrEmpty(remark))
                    {
                        try
                        {
                            var disk = LoadRaw(ProfilePath((int)r.Kind, r.Key));
                            if (disk != null)
                            {
                                if (string.IsNullOrEmpty(avatar) && !string.IsNullOrEmpty(disk.AvatarUrl)
                                    && !IsAvatarFromOtherPan(r.Kind, disk.AvatarUrl))
                                {
                                    avatar = disk.AvatarUrl;
                                    AccountMirror.MirrorSetAvatar(r.Kind, r.Key, avatar);
                                }
                                if (string.IsNullOrEmpty(remark) && !string.IsNullOrEmpty(disk.Remark))
                                {
                                    remark = disk.Remark;
                                    AccountMirror.MirrorSetRemark(r.Kind, r.Key, remark);
                                }
                            }
                        }
                        catch
                        {
                            // 回填只影响列表观感；读失败就保持空值，绝不影响账号本身。
                        }
                    }
                    list.Add(new AccountProfile
                    {
                        Key = r.Key,
                        Nick = r.Nick,
                        Cookie = secret ?? "",
                        PanKind = (int)r.Kind,
                        IsPrimary = r.IsPrimary,
                        Remark = remark,
                        AvatarUrl = avatar,
                        AccountId = r.AccountId,
                        LastUsedUtc = r.LastUsedUtc,
                        State = r.State,
                        // 有引用读不出（换机/凭据清）：标记并提示重登，
                        // 勿当「本来无凭证」。
                        CredentialUnreadable = string.IsNullOrEmpty(secret) && !string.IsNullOrEmpty(r.SecretRef),
                    });
                }
            }
            catch
            {
                // 读库失败回退旧档案（空列表更糟）。
                return null;
            }

            if (list.Count == 0)
                return null;

            list.Sort((a, b) => b.LastUsedUtc.CompareTo(a.LastUsedUtc));
            return list;
        }

        /// <summary>只读旧 XML 档案（首次迁移与回退用）。</summary>
        internal static List<AccountProfile> LoadLegacyFromDisk(PanKind? only)
        {
            var list = new List<AccountProfile>();
            lock (Locker)
            {
                try
                {
                    // 先搬根目录旧档案入子目录，再按目录读。
                    MigrateLegacyFiles();

                    var kinds = new List<int>();
                    if (only.HasValue)
                        kinds.Add((int)only.Value);
                    else
                    {
                        kinds.Add((int)PanKind.Quark);
                        kinds.Add((int)PanKind.Uc);
                        kinds.Add((int)PanKind.Aliyun);
                        kinds.Add((int)PanKind.Xunlei);
                        kinds.Add((int)PanKind.C139);
                        kinds.Add((int)PanKind.Pan115);
                        kinds.Add((int)PanKind.Tianyi);
                        kinds.Add((int)PanKind.PikPak);
                    }

                    foreach (int k in kinds)
                    {
                        string dir = KindDirPath(k);
                        if (!Directory.Exists(dir))
                            continue;
                        foreach (var f in Directory.GetFiles(dir, "*.xml"))
                        {
                            var p = LoadRaw(f);
                            if (p == null)
                                continue;
                            // 密文解不开＝DPAPI 换机/换用户；记下，勿当无凭据。
                            bool hadBlob = !string.IsNullOrEmpty(p.Cookie);
                            p.Cookie = SecretProtector.Unprotect(p.Cookie);
                            if (hadBlob && string.IsNullOrEmpty(p.Cookie))
                                p.CredentialUnreadable = true;
                            if (string.IsNullOrEmpty(p.Cookie) && string.IsNullOrEmpty(p.Key))
                                continue;
                            p.PanKind = k;   // 目录即权威
                            p.SourcePath = f;
                            list.Add(p);
                        }
                    }
                }
                catch
                {
                    // 目录读不到返已收集
                }
            }
            // 去重：(网盘,key) 只留最近使用的（迁移或有两份）。
            var dedup = new List<AccountProfile>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenCred = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in list.OrderByDescending(x => x.LastUsedUtc))
            {
                string id = p.PanKind + "\u0001" + (p.Key ?? "");
                if (!seen.Add(id))
                    continue;
                string credFp = p.PanKind + "\u0001" + StableCookieFingerprint(p.Cookie);
                if (!string.IsNullOrEmpty(p.Cookie) && !seenCred.Add(credFp))
                    continue;
                dedup.Add(p);
            }
            dedup.Sort((a, b) => b.LastUsedUtc.CompareTo(a.LastUsedUtc));

            // 2026-11-03 修「主账号标记停在旧账号」：
            // 根因：SetPrimary 仅在登录成功时调（MainWindow.Account.cs）。
            if (dedup.Count > 1)
            {
                var primary = dedup.FirstOrDefault(x => x.IsPrimary);
                // dedup 按 LastUsedUtc 降序，首份即最近用。
                if (primary != null && !ReferenceEquals(primary, dedup[0]))
                {
                    // 内存先改（界面即刻正确），落盘交 SetPrimary。
                    primary.IsPrimary = false;
                    dedup[0].IsPrimary = true;
                    try { SetPrimary((int)dedup[0].PanKind, dedup[0].Key); } catch { /* 内存里的主账号标记已改对（界面立即正确）；落盘失败时下次 LoadAll 会按最近使用再纠正一次 */ }
                }
                else if (primary == null)
                {
                    dedup[0].IsPrimary = true;
                    try { SetPrimary((int)dedup[0].PanKind, dedup[0].Key); } catch { /* 本家原本没有主账号：内存已补上标记；落盘失败时下次 LoadAll 仍会按最近使用补，界面这次已正确 */ }
                }
            }
            return dedup;
        }

        /// <summary>把根目录下遗留的旧版档案搬进各自网盘子目录。</summary>
        private static void MigrateLegacyFiles()
        {
            string root = AccountsDir;
            if (!Directory.Exists(root))
                return;
            string[] files;
            try { files = Directory.GetFiles(root, "*.xml"); }
            catch { return; }

            foreach (var f in files)
            {
                var p = LoadRaw(f);
                if (p == null)
                    continue;

                string bare = Path.GetFileNameWithoutExtension(f);
                int kind = p.PanKind;
                string key = p.Key ?? "";

                if (!IsLegacyFileName(f))
                {
                    // {kind}-{key}.xml：前缀即归属
                    int dash = bare.IndexOf('-');
                    int parsed;
                    if (int.TryParse(bare.Substring(0, dash), out parsed) &&
                        parsed >= (int)PanKind.Quark && parsed <= (int)PanKind.PikPak)
                        kind = parsed;
                    if (string.IsNullOrEmpty(key))
                        key = bare.Substring(dash + 1);
                }
                else if (string.IsNullOrEmpty(key))
                {
                    key = bare;
                }

                if (string.IsNullOrEmpty(key))
                    continue;

                try
                {
                    string target = ProfilePath(kind, key);
                    if (string.Equals(target, f, StringComparison.OrdinalIgnoreCase))
                        continue;
                    Directory.CreateDirectory(KindDirPath(kind));
                    if (File.Exists(target))
                        File.Delete(f);            // 新档案已存在 → 旧的是重复的，直接清掉
                    else
                        File.Move(f, target);      // 旧档案搬进子目录
                }
                catch
                {
                    // 迁移失败下次启动再试
                }
            }
        }

        /// <summary>按 Cookie 的稳定指纹，在本家网盘的档案目录里反查它属于哪个账号。</summary>
        public static string FindKeyByCookie(int panKind, string cookie)
        {
            string fp = StableCookieFingerprint(cookie);
            if (string.IsNullOrEmpty(fp)) return "";

            try
            {
                string dir = KindDirPath(panKind);
                if (Directory.Exists(dir))
                {
                    foreach (var f in Directory.GetFiles(dir, "*.xml"))
                    {
                        var p = LoadRaw(f);
                        if (p == null || string.IsNullOrEmpty(p.Key)) continue;
                        if (StableCookieFingerprint(SecretProtector.Unprotect(p.Cookie)) == fp)
                            return p.Key;
                    }
                }
            }
            catch
            {
                // 认不出当没找到，调用方不写档案
            }

            // 2026-12-31：账号库优先（XML 可能已不存在/被迁移）；按库里的密钥指纹反查。
            try
            {
                var repo = AccountMirror.Repository;
                if (repo != null)
                {
                    foreach (var r in repo.List((PanKind)panKind))
                    {
                        if (r == null || string.IsNullOrEmpty(r.Key)) continue;
                        string secret = repo.ReadSecret((PanKind)panKind, r.Key);
                        if (!string.IsNullOrEmpty(secret) && StableCookieFingerprint(secret) == fp)
                            return r.Key;
                    }
                }
            }
            catch
            {
                // 库不可用按没找到处理
            }

            return "";
        }

        /// <summary>按凭证片段（旧 access_token / refresh_token）反查它属于本家哪一行；找不到返回空串。</summary>
        public static string FindKeyByCredential(int panKind, string credentialFragment)
        {
            if (string.IsNullOrEmpty(credentialFragment))
                return "";
            try
            {
                foreach (var p in LoadAll((PanKind)panKind))
                {
                    if (p == null || string.IsNullOrEmpty(p.Key) || string.IsNullOrEmpty(p.Cookie))
                        continue;
                    if (p.Cookie.IndexOf(credentialFragment, StringComparison.Ordinal) >= 0)
                        return p.Key;
                }
            }
            catch
            {
                // 查不到由调用方兜底
            }
            return "";
        }

        /// <summary>把迅雷某一行（按旧 pan_token 定位）的 access_token / refresh_token 轮换写回；找不到返回 false。</summary>
        public static bool UpdateXunleiSecretByOldPan(string oldPanToken, string newAccess,
            string newRefresh, bool fromWeb)
        {
            if (string.IsNullOrEmpty(oldPanToken))
                return false;
            try
            {
                foreach (var p in LoadAll(PanKind.Xunlei))
                {
                    if (p == null || string.IsNullOrEmpty(p.Key) || string.IsNullOrEmpty(p.Cookie))
                        continue;
                    string at, rt, sub, dev, cap, appRt;
                    if (!XunleiProtocol.TryParseRecord(p.Cookie, out at, out rt, out sub,
                            out dev, out cap, out appRt))
                        continue;
                    if (!string.Equals(at, oldPanToken, StringComparison.Ordinal))
                        continue;
                    if (!string.IsNullOrEmpty(newAccess))
                        at = newAccess;
                    if (fromWeb)
                    {
                        if (!string.IsNullOrEmpty(newRefresh))
                            rt = newRefresh;
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(newRefresh))
                            appRt = newRefresh;
                    }
                    string updated = XunleiProtocol.BuildRecord(at, rt, sub, dev, cap, appRt);
                    Save(p.Key, p.Nick, updated, (int)PanKind.Xunlei, p.AccountId);
                    return true;
                }
            }
            catch
            {
                // 写回失败由调用方走主账号兜底
            }
            return false;
        }

        /// <summary>标记账号可用状态（账号库持久化；界面账号列表据此显示「登录已失效」）。</summary>
        public static void MarkState(int panKind, string key, AccountState state)
        {
            if (string.IsNullOrEmpty(key))
                return;
            try { AccountMirror.MirrorSetState((PanKind)panKind, key, state); }
            catch
            {
                // 状态标记失败不影响主流程
            }
        }

        /// <summary>按（网盘, 标识）取一个档案（含已解密的 cookie）。</summary>
        public static AccountProfile Get(int panKind, string key)
        {
            if (string.IsNullOrEmpty(key))
                return null;
            lock (Locker)
            {
                var p = LoadRaw(ProfilePath(panKind, key));
                if (p == null)
                    return null;
                p.Cookie = SecretProtector.Unprotect(p.Cookie);
                return p;
            }
        }

        /// <summary>删除档案（带来源文件路径；传了就直接删那个文件，不再拿 Key 拼文件名）。</summary>
        /// <param name="error">删除失败的具体原因（给界面显示用）；删除成功或本来就没有该档案时为 null。</param>
        public static bool Remove(int panKind, string key, string sourcePath, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(sourcePath) || !System.IO.File.Exists(sourcePath))
                return Remove(panKind, key, out error);

            string kindRoot = System.IO.Path.GetFullPath(KindDirPath(panKind));
            string full = System.IO.Path.GetFullPath(sourcePath);
            if (!full.StartsWith(kindRoot, StringComparison.OrdinalIgnoreCase))
                return Remove(panKind, key, out error);

            lock (Locker)
            {
                bool wasPrimary = false;
                try
                {
                    var old = LoadRaw(full);
                    wasPrimary = old != null && old.IsPrimary;
                    File.Delete(full);
                }
                catch (Exception ex)
                {
                    error = DescribeRemoveError(ex);
                    LogRemoveFailure(panKind, key, ex);
                    return false;
                }
                if (!string.IsNullOrEmpty(key))
                {
                    // 清同标识旧版与重复文件，免下次迁回。
                    try
                    {
                        foreach (var legacy in new[] { ProfilePath(panKind, key), LegacyPrefixedPath(panKind, key), LegacyProfilePath(key) })
                        {
                            if (System.IO.File.Exists(legacy)
                                && !string.Equals(System.IO.Path.GetFullPath(legacy), full, StringComparison.OrdinalIgnoreCase))
                                File.Delete(legacy);
                        }
                    }
                    catch (Exception ex) { LogRemoveFailure(panKind, key, ex); }
                    // 2026-12-31：带来源路径删除时也要清账号库记录与密钥，否则库里还留着幽灵账号。
                    AccountMirror.MirrorRemove((PanKind)panKind, key);
                }
                if (wasPrimary)
                {
                    try { EnsurePrimaryForKind(panKind); }
                    catch (Exception ex)
                    {
                        LogRemoveFailure(panKind, key, ex);
                        if (string.IsNullOrEmpty(error))
                            error = "账号已删除，但没能自动指定新的主账号：" + ex.Message;
                    }
                }
                return true;
            }
        }

        /// <summary>删除某个账号档案。手动操作专用 —— 程序不会自己删档案。</summary>
        /// <param name="error">删除失败的具体原因（给界面显示用）；删除成功或本来就没有该档案时为 null。</param>

        public static bool Remove(int panKind, string key, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(key))
            {
                error = "账号标识为空，无法定位要删除的档案。";
                return false;
            }
            lock (Locker)
            {
                bool any = false;
                bool wasPrimary = false;
                bool inRepo = false;
                try
                {
                    // 2026-12-26：账号库优先（LoadAll 从库读），XML 文件可能已不存在；库里存在也要能删。
                    var repo = AccountMirror.Repository;
                    if (repo != null)
                    {
                        try
                        {
                            foreach (var r in repo.List((PanKind)panKind))
                            {
                                if (r != null && string.Equals(r.Key, key, StringComparison.Ordinal))
                                {
                                    inRepo = true;
                                    wasPrimary = r.IsPrimary;
                                    break;
                                }
                            }
                        }
                        catch { /* 库读失败按旧 XML 路径处理 */ }
                    }
                    var p = ProfilePath(panKind, key);
                    if (File.Exists(p))
                    {
                        // 删前看是否主账号：删主账号须立刻补位，
                        // 否则「有账号但无主账号」。
                        var old = LoadRaw(p);
                        wasPrimary = old != null && old.IsPrimary;
                        File.Delete(p);
                        any = true;
                    }
                    // 清根目录同名旧档案，免迁移回来。
                    foreach (var legacy in new[] { LegacyPrefixedPath(panKind, key), LegacyProfilePath(key) })
                    {
                        if (!File.Exists(legacy))
                            continue;
                        var old = LoadRaw(legacy);
                        if (old == null || old.PanKind == panKind)
                        {
                            File.Delete(legacy);
                            any = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    // 带真实原因（权限/占用/路径/磁盘），勿吞。
                    error = DescribeRemoveError(ex);
                    LogRemoveFailure(panKind, key, ex);
                }
                if (any || inRepo)
                {
                    // 删档案同时删库记录与密钥，否则档案删凭证还在。
                    AccountMirror.MirrorRemove((PanKind)panKind, key);
                    any = true;
                }
                if (any && wasPrimary)
                {
                    try { EnsurePrimaryForKind(panKind); }
                    catch (Exception ex)
                    {
                        LogRemoveFailure(panKind, key, ex);
                        if (string.IsNullOrEmpty(error))
                            error = "账号已删除，但没能自动指定新的主账号：" + ex.Message;
                    }
                }
                return any;
            }
        }

        /// <summary>把删除档案时抓到的异常翻译成一句人话（界面直接显示）。</summary>
        private static string DescribeRemoveError(Exception ex)
        {
            if (ex is UnauthorizedAccessException)
                return "没有权限删除这个文件（可能被系统安全软件保护，或文件是只读的）。";
            if (ex is System.IO.DirectoryNotFoundException)
                return "账号档案所在的文件夹已经不存在了。";
            if (ex is System.IO.PathTooLongException)
                return "账号档案的路径太长，Windows 无法处理。";
            if (ex is IOException)
                return "文件正被占用或磁盘出问题：" + ex.Message;
            return ex.Message;
        }

        /// <summary>删除档案失败时留一条日志（写不进日志也不影响主流程）。</summary>
        private static void LogRemoveFailure(int panKind, string key, Exception ex)
        {
            WriteAccountErrorLog(panKind, key, "删除", ex);
        }

        /// <summary>保存档案失败时留一条日志（写不进日志也不影响主流程）。</summary>
        private static void LogSaveFailure(int panKind, string key, Exception ex)
        {
            WriteAccountErrorLog(panKind, key, "保存", ex);
        }

        /// <summary>把账号档案的增删失败统一写进 account-errors.log（与 LogRemoveFailure 共用）。</summary>
        private static void WriteAccountErrorLog(int panKind, string key, string action, Exception ex)
        {
            try
            {
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                    + "  " + action + "账号档案失败 kind=" + panKind + " key=" + key
                    + " : " + ex.GetType().Name + " - " + ex.Message + Environment.NewLine;
                var dir = System.IO.Path.GetDirectoryName(ProfilePath(panKind, key));
                if (!string.IsNullOrEmpty(dir))
                {
                    System.IO.Directory.CreateDirectory(dir);
                    File.AppendAllText(System.IO.Path.Combine(dir, "account-errors.log"), line,
                        System.Text.Encoding.UTF8);
                }
            }
            catch
            {
                // 错误日志最后兜底，再失败无处写，不影响档案操作
            }
        }

        /// <summary>把某个档案设为本家网盘的**主账号**（同家其余档案一律取消标记）。</summary>
        public static void SetPrimary(int panKind, string key)
        {
            if (string.IsNullOrEmpty(key))
                return;
            lock (Locker)
            {
                try
                {
                    string kindDir = KindDirPath(panKind);
                    if (Directory.Exists(kindDir))
                    {
                        foreach (var f in Directory.GetFiles(kindDir, "*.xml"))
                        {
                            var o = LoadRaw(f);
                            if (o == null || string.IsNullOrEmpty(o.Key))
                                continue;
                            bool want = string.Equals(o.Key, key, StringComparison.OrdinalIgnoreCase);
                            if (o.IsPrimary == want)
                                continue;
                            o.IsPrimary = want;
                            WriteRaw(f, o);
                        }
                    }

                    // 镜像：库主账号标记同切（XML 不存在时也要切，账号库才是读路径）。
                    AccountMirror.MirrorSetPrimary((PanKind)panKind, key);
                }
                catch (Exception ex)
                {
                    // GetPrimary 兜底到最近使用；标记未更新须可查。
                    WriteAccountErrorLog(panKind, key, "设主账号", ex);
                }
            }
        }


        /// <summary>取本家网盘的**主账号**。</summary>
        public static AccountProfile GetPrimary(int panKind)
        {
            List<AccountProfile> all;
            try { all = LoadAll((PanKind)panKind); }
            catch { return null; }
            if (all == null || all.Count == 0)
                return null;
            foreach (var p in all)
            {
                if (p.IsPrimary)
                    return p;
            }
            return all[0];
        }


        /// <summary>给某个账号设置备注名（传空串 = 恢复显示昵称）。</summary>
        public static bool SetRemark(int panKind, string key, string remark)
        {
            if (string.IsNullOrEmpty(key))
                return false;
            lock (Locker)
            {
                try
                {
                    string path = ProfilePath(panKind, key);
                    var p = LoadRaw(path);
                    if (p == null)
                    {
                        // 2026-12-31：XML 不在时账号库可能仍有这一行，直接改库。
                        var repo = AccountMirror.InitializedRepository;
                        if (repo != null && repo.Find((PanKind)panKind, key) != null)
                        {
                            AccountMirror.MirrorSetRemark((PanKind)panKind, key, (remark ?? "").Trim());
                            return true;
                        }
                        return false;
                    }
                    p.Remark = (remark ?? "").Trim();
                    WriteRaw(path, p);
                    // 账号库优先读取，备注同样要镜像过去。
                    AccountMirror.MirrorSetRemark((PanKind)panKind, key, p.Remark);
                    return true;
                }
                catch (Exception ex)
                {
                    // 写盘失败 rebuild 读回旧值：须返 false，免报「已改为」。
                    WriteAccountErrorLog(panKind, key, "改备注", ex);
                    return false;
                }
            }
        }


        /// <summary>启动时补一次主账号标记：每家网盘只要有账号却没有主账号， 就把「最近使用」的那一个补成主账号。</summary>
        public static void EnsurePrimaryFlags()
        {
            foreach (PanKind k in new[] { PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                PanKind.C139, PanKind.Pan115, PanKind.Tianyi, PanKind.PikPak })
            {
                try { EnsurePrimaryForKind((int)k); }
                catch
                {
                    // 单家补标记失败不影响其余；GetPrimary 仍按最近使用兜底
                }
            }
        }


        /// <summary>本家网盘是否已经有主账号（读盘扫描，调用时持有 ）。</summary>
        private static bool HasPrimaryFlag(int panKind)
        {
            try
            {
                string kindDir = KindDirPath(panKind);
                if (!Directory.Exists(kindDir))
                    return false;
                foreach (var f in Directory.GetFiles(kindDir, "*.xml"))
                {
                    var o = LoadRaw(f);
                    if (o != null && o.IsPrimary)
                        return true;
                }
            }
            catch
            {
                // 读盘失败当无主账号，调用方补；EnsurePrimaryFlags 下次再校。
            }
            return false;
        }


        /// <summary>某家网盘没有主账号时补一个（调用时持有 ，可重入）。</summary>
        private static void EnsurePrimaryForKind(int panKind)
        {
            List<AccountProfile> all;
            try { all = LoadAll((PanKind)panKind); }
            catch { return; }
            if (all == null || all.Count == 0)
                return;
            foreach (var p in all)
            {
                if (p.IsPrimary)
                    return;
            }
            // LoadAll 按最近使用倒序，首个即主账号。
            SetPrimary(panKind, all[0].Key);
        }


        /// <summary>把档案原样写回（Cookie 仍是加密态，不经过加解密）。</summary>
        private static bool WriteRaw(string path, AccountProfile p)
        {
            try
            {
                string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    Ser.Serialize(fs, p);
                    fs.Flush(true);
                }
                if (File.Exists(path))
                    File.Replace(tmp, path, null);
                else
                    File.Move(tmp, path);
                return true;
            }
            catch { return false; }
        }


        private static AccountProfile LoadRaw(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return null;
                using (var fs = File.OpenRead(path))
                    return Ser.Deserialize(fs) as AccountProfile;
            }
            catch
            {
                return null;
            }
        }
    }
}
