// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace GeZi.Services
{
    /// <summary>一条诊断命中：哪类问题、哪条规则、日志原文、来自哪个文件第几行。</summary>
    public sealed class DiagnosisHit
    {
        public string Category;
        public string Rule;
        public string Evidence;
        public string Source;
        public int Line;
        public int Weight;
        public string Advice;
    }

    /// <summary>诊断包自动归因结果（导出时离线分析，不参与下载热路径）。</summary>
    public sealed class DiagnosisReport
    {
        public string PrimaryCategory;
        public string PrimaryTitle;
        public string Confidence;
        public int PrimaryScore;
        public List<DiagnosisHit> Hits = new List<DiagnosisHit>();
        public Dictionary<string, int> Scores = new Dictionary<string, int>();
        public string SummaryText;
        public string DetailText;
        public bool ScanTruncated;
    }

    /// <summary>
    /// 把日志按「账号 / 网络 / 网盘服务端 / 电脑本地 / 软件自身 / 下载引擎」归类。
    /// 只在导出诊断包时调用；规则只读日志文本，不改变任何下载行为。
    /// </summary>
    public static class DiagnosisClassifier
    {
        public const string Account = "账号/登录";
        public const string Network = "网络/代理";
        public const string Service = "网盘服务端/分享";
        public const string Local = "电脑本地/权限/磁盘";
        public const string Software = "软件自身/崩溃";
        public const string Engine = "下载引擎/限速/卡99";
        public const string Unknown = "未命中已知模式";

        private static readonly string[] Categories =
        {
            Account, Network, Service, Local, Software, Engine
        };

        // 同分时优先判「软件自身/本地」，再账号、网络、服务端、下载引擎。
        private static readonly string[] Priority =
        {
            Software, Local, Account, Network, Service, Engine
        };

        private sealed class Rule
        {
            public string Category;
            public string Name;
            public Regex Pattern;
            public int Weight;
            public string Advice;
        }

        private static readonly Rule[] Rules = BuildRules();

        // 导出诊断包时最多分析 8000 行/来源、800ms；到上限就停，绝不拖住导出。
        private const int MaxScanLines = 8000;
        private const int MaxScanMs = 800;

        private static Rule[] BuildRules()
        {
            var r = new List<Rule>();

            // ---------- 账号 / 登录 ----------
            Add(r, Account, "file_invisible",
                @"file_invisible|INVISIBLE_FILE|文件不可见", 5,
                "先查当前网盘账号：空间是否满、登录态是否失效、分享文件是否被删/移动/违规；再试重新登录或换分享。");
            Add(r, Account, "login_invalid",
                @"invalid_grant|refresh_token.*(失效|过期|invalid)|登录态.*(失效|过期)|登录已失效|Cookie.*(失效|过期)|token.*(失效|过期)|HTTP\s*401|Unauthorized", 4,
                "重新登录当前网盘；若仍 401/403，检查账号是否被风控或登录态被其他端顶掉。");
            Add(r, Account, "account_risk",
                @"invalid captcha_sign|captcha.*(失败|错误|invalid|超时)|验证码.*(失败|错误|超时)|风控|账号.*(异常|冻结|限制)|空间不足|容量不足|quota|storage full|空间已满|容量已满", 4,
                "检查账号空间/容量、验证码/风控、设备号；清理空间或稍后重试。");
            Add(r, Account, "not_logged_in",
                @"未登录|已登录:\s*否", 2,
                "先在软件里登录对应网盘，再重试。");
            Add(r, Account, "http_403",
                @"HTTP\s*403|Forbidden|没有权限访问", 3,
                "检查账号权限/分享权限；重新登录后再试。");
            Add(r, Account, "c139_expired",
                @"1809111401|200000401|200000413|1909011501|200050432|1010010002|200000415|01000003|01000002|04510001|响应不是 JSON（会话可能已过期）|移动云盘.*(登录|会话).*(失效|过期)|139.*(登录|会话).*(失效|过期)", 5,
                "移动云盘登录态失效：重新登录移动云盘后再试。");
            Add(r, Account, "pan115_login",
                @"115 登录已失效|115 返回了验证页面|115 请求受限|990001|115.*验证.*(失败|超时)|115.*风控", 5,
                "115 登录态失效/需要验证：重新网页登录 115，完成验证后再试。");
            Add(r, Account, "tianyi_login",
                @"InvalidSessionKey|CommonInvalidSessionKey|SafeAccessLoginTimeout|InvalidAccessToken|AccessTokenHasExpired|AccessTokenHasExired|FamilyAccessTokenInvalid|UserNotLogin|InvalidDeviceStatus|天翼会话已过期|天翼响应不是 JSON|check ip error|天翼登录 IP 与当前请求 IP 不一致", 5,
                "天翼登录态失效/IP 不一致：关闭代理或换同一网络出口后重新登录天翼。");
            Add(r, Account, "pikpak_login",
                @"invalid_refresh_token|unauthenticated|4126|PikPak 登录态失效|PikPak 未登录|PikPak 续期失败|PikPak 校验失败|PikPak 登录失败|PikPak 未返回 refresh_token", 5,
                "PikPak 登录态失效：重新网页登录 PikPak；若走代理，确认 mypikpak.com 走代理。");
            Add(r, Account, "pikpak_captcha",
                @"captcha_required|captcha_invalid|captcha_token_invalid|PikPak 验证码校验失败|PikPak 要求人机验证|PikPak 需人机验证|PikPak 验证码申请失败", 4,
                "PikPak 要求人机验证：在网页登录完成验证，或换网络/代理后重试。");

            // ---------- 网络 / 代理 ----------
            Add(r, Network, "dns",
                @"NameResolutionFailure|ProxyNameResolutionFailure|HostNotFound|域名解析失败|无法解析.*(域名|主机|远程名称)|remote name could not be resolved|不知道这样的主机", 5,
                "检查 DNS/代理设置；尝试关闭或切换系统代理后重试。");
            Add(r, Network, "connect",
                @"ConnectFailure|无法连接到远程服务器|Unable to connect to the remote server|连接被拒绝|actively refused|ConnectionRefused|NetworkUnreachable|HostUnreachable|网络不通|网络不可达", 5,
                "检查网络是否通、代理/防火墙是否拦截；换网络或关闭代理再试。");
            Add(r, Network, "timeout",
                @"TimeoutException|TaskCanceledException|timed out|操作超时|请求超时|连接超时|没有正确答复|did not properly respond", 4,
                "检查网络/代理稳定性；若只有某网盘超时，可能是服务端限流，稍后重试。");
            Add(r, Network, "tls",
                @"SecureChannelFailure|TrustFailure|TLS.*(失败|错误|握手|证书|中断)|SSL.*(失败|错误|握手|证书|中断)|证书.*(失败|错误|无效)|加密连接.*(失败|中断)|基础连接已经关闭|underlying connection was closed", 4,
                "检查系统时间、代理是否劫持 HTTPS、证书是否被拦截；关闭代理或换网络再试。");
            Add(r, Network, "proxy",
                @"代理.*(失败|无法|拒绝|认证|超时)|Proxy.*(fail|error|timeout|refused)|HTTP\s*407|ProxyNameResolutionFailure", 4,
                "检查系统代理地址/端口/认证；关闭代理或改用直连再试。");
            Add(r, Network, "reset",
                @"An error occurred while sending the request|远程主机强迫关闭|connection reset|连接被重置|连接中断", 4,
                "连接被重置：检查代理/防火墙/运营商拦截；换网络或稍后重试。");
            Add(r, Network, "pikpak_proxy",
                @"PikPak 代理检测|mypikpak\.com 走了直连|代理规则.*直连|mypikpak.*直连", 5,
                "PikPak 代理规则把 mypikpak.com 走了直连：在代理软件切「全局」，或在规则里让 mypikpak.com 走代理。");

            // ---------- 网盘服务端 / 分享 ----------
            Add(r, Service, "http_5xx",
                @"HTTP\s*5\d\d|服务器暂时不可用|服务端故障|Bad Gateway|Service Unavailable|Gateway Timeout", 4,
                "网盘服务端暂时故障/限流；稍后重试，不要反复重连。");
            Add(r, Service, "rate_limit",
                @"HTTP\s*429|Too Many Requests|请求太频繁|限流", 3,
                "请求太频繁：暂停一会儿再试；降低并发或减少同时任务。");
            Add(r, Service, "share",
                @"分享.*(失效|被删|删除|取消|违规|过期)|链接.*(失效|过期)|直链.*(失效|过期)|签名.*(过期)|HTTP\s*412|HTTP\s*404|HTTP\s*410|文件不存在|文件在服务器上找不到", 4,
                "分享/直链可能失效或被删；重新复制分享链接，确认提取码和有效期。");
            Add(r, Service, "passcode",
                @"PasscodeRequiredException|需要提取码|提取码.*(错误|失败)|密码错误", 3,
                "确认提取码正确；重新输入提取码后再试。");
            Add(r, Service, "23018",
                @"23018", 3,
                "网盘接口 23018：直链大小受限或容量不足；检查账号容量/换分享。");
            Add(r, Service, "c139_transfer",
                @"139 转存任务失败|139 部分文件转存失败|139 转存任务超时|139 转存未确认文件|139 转存后未返回下载地址|139 临时目录创建失败|139 转存未返回任务 ID|139 转存副本未就绪|异步任务失败|异步任务超时未完成|分享未返回直链（redrUrl 为空）|未返回下载地址", 4,
                "移动云盘转存/取链失败：检查账号空间、分享是否失效、稍后重试；保留 detail.log。");
            Add(r, Service, "c139_passcode",
                @"9188|139.*提取码", 4,
                "移动云盘提取码错误/缺失：重新输入提取码。");
            Add(r, Service, "pan115_share",
                @"115 提取码错误或缺失|115 文件或分享已失效|115 未返回可用下载地址|115 下载标识缺失|115 未返回下载信息|115 创建临时文件夹失败|115 无法创建 GeZi 中转文件夹|115 转存未确认文件|115 请求未成功|115 请求被重定向但未返回结果|115 请求失败|4100001|4100008|4100002|4100012", 4,
                "115 分享/转存/取链失败：检查提取码、分享是否失效、账号空间；4100001 需先在 115 官网同意分享协议。");
            Add(r, Service, "tianyi_share",
                @"ShareNotFound|ShareInfoNotFound|ShareExpired|ShareExpiredError|ShareCanceled|ShareNotFoundFlatDir|AccessCodeError|ShareAccessCodeError|ShareAccessCodeNotMatch|ShareAuditWaiting|天翼分享未返回 shareId|天翼转存副本未就绪|天翼未返回 taskId|天翼批量任务部分失败|天翼批量任务未全部成功|天翼目标目录有同名文件|天翼批量任务失败|天翼批量任务超时|天翼未返回直链|天翼临时目录创建失败", 4,
                "天翼分享/转存/取链失败：检查提取码、分享是否失效、目标目录同名文件；稍后重试。");
            Add(r, Service, "pikpak_share",
                @"PikPak 分享打不开|PikPak 转存失败|PikPak 转存任务超时|PikPak 转存副本未就绪|PikPak 未返回直链|PikPak 临时目录创建失败|PikPak 未选中可转存的文件", 4,
                "PikPak 分享/转存/取链失败：检查提取码、分享是否失效、账号空间；稍后重试。");

            // ---------- 电脑本地 / 权限 / 磁盘 ----------
            Add(r, Local, "access",
                @"UnauthorizedAccessException|拒绝访问|Access denied|受控文件夹访问|Controlled Folder Access|低完整性|沙盒|杀软|杀毒|Defender", 5,
                "检查目录写入权限、Windows 受控文件夹访问/杀软拦截；换普通目录（如 D:\\GeZi\\Downloads）。");
            Add(r, Local, "win32",
                @"Win32Exception|COMException|系统拒绝了操作|系统组件调用失败", 4,
                "系统拒绝操作：检查权限/杀软/受控文件夹访问；把程序放到普通目录再试。");
            Add(r, Local, "disk",
                @"磁盘空间不足|磁盘已满|not enough space|No space left|可用空间不足|磁盘.*(满|不足)", 5,
                "磁盘空间不足：清理磁盘或换下载目录。");
            Add(r, Local, "path",
                @"路径太长|路径无效|路径不存在|文件名太长|非法路径", 4,
                "路径过长/非法：换短路径或普通目录。");
            Add(r, Local, "locked",
                @"文件被占用|being used by another process|Sharing violation|另一个程序正在使用|句柄.*(占用|无效)", 4,
                "文件被其他程序占用：关闭占用程序后重试。");
            Add(r, Local, "webview2",
                @"WebView2.*(缺少|未安装|失败|崩溃|无法)|缺少 WebView2|WebView2 Runtime", 4,
                "WebView2 运行时缺失/异常：重新安装 WebView2 Runtime 或重新解压完整包。");
            Add(r, Local, "player",
                @"VLC.*(失败|错误|崩溃|无法|缺少)|LibVlc.*(失败|错误|崩溃|无法)|播放器.*(失败|崩溃|无法)|显卡.*(失败|不支持)", 3,
                "播放器/显卡组件异常：更新显卡驱动或换播放器；不影响下载。");

            // ---------- 软件自身 / 崩溃 ----------
            Add(r, Software, "exception",
                @"NullReferenceException|IndexOutOfRangeException|ArgumentNullException|InvalidOperationException|StackOverflowException|OutOfMemoryException|未处理异常|程序遇到一个内部错误|startup-error\.log|崩溃|闪退|无法启动", 5,
                "软件自身异常：保留诊断包，重启软件；若反复出现，把 startup-error.log 发给维护者。");
            Add(r, Software, "install",
                @"XamlParseException|界面资源加载失败|DllNotFoundException|缺少运行库", 5,
                "安装包/运行库不完整：重新解压完整安装包，检查 WebView2/VC 运行库。");
            Add(r, Software, "config",
                @"配置.*(损坏|读取失败|无法读取)|state\.json.*(损坏|失败)|accounts\.db.*(损坏|失败)|LiteDB.*(损坏|失败)|数据库.*(损坏|失败)|更新.*失败|版本.*不匹配", 4,
                "配置/状态/账号库损坏：备份后删除对应文件让软件重建，或恢复备份。");
            Add(r, Software, "dispatcher",
                @"DispatcherUnhandledException|空引用|索引越界", 4,
                "界面线程异常：重启软件；若反复出现，导出诊断包。");
            Add(r, Software, "c139_construct",
                @"9530|请求构造错误|分享响应无法解析", 4,
                "移动云盘请求构造/响应解析异常：更新软件或把 detail.log 发给维护者。");

            // ---------- 下载引擎 / 限速 / 卡 99 ----------
            Add(r, Engine, "severe",
                @"低速中止|极端低速|卡\s*99|卡99|自愈.*上限|换链.*上限|重连风暴|连接在反复重建", 5,
                "下载引擎低速/卡 99：先看是否所有任务都这样；全部查网络/代理，单个查该网盘限流/账号风控/换链上限。");
            Add(r, Engine, "zero",
                @"0\s*B/s|零速|速度为\s*0", 3,
                "0 B/s：先看是否所有任务都 0；全部查网络/代理，单个查该网盘/连接；日志里找「低速中止」「换链」。");
            Add(r, Engine, "chunk",
                @"分片.*(失败|超时)|校验.*(失败|不符)|合并.*(失败|超时)|预分配.*(失败|超时)|落盘.*(失败|超时)|收尾长度核对.*(不符|失败)", 4,
                "分片/校验/合并失败：检查磁盘空间/权限，保留 detail.log 和任务现场。");
            Add(r, Engine, "throttle",
                @"限速|降并发|慢连接|自愈|换链|重连", 1,
                "限速/降并发/慢连接：确认是否触发全场限速或网盘限速；看「限速中」「低速中止」上下文。");

            return r.ToArray();
        }

        private static void Add(List<Rule> list, string category, string name, string pattern, int weight, string advice)
        {
            list.Add(new Rule
            {
                Category = category,
                Name = name,
                Pattern = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant),
                Weight = weight,
                Advice = advice,
            });
        }

        /// <summary>分析日志与诊断包附加信息，返回主因、证据、建议和可直接写入诊断包的文本。</summary>
        public static DiagnosisReport Analyze(string runtimeLog, string detailLog,
            IEnumerable<KeyValuePair<string, string>> extraInfo)
        {
            var report = new DiagnosisReport();
            foreach (var c in Categories) report.Scores[c] = 0;

            var hits = new List<DiagnosisHit>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ruleCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var sw = Stopwatch.StartNew();
            bool truncated = false;

            Scan(detailLog, "detail.log", hits, seen, ruleCounts, report.Scores, sw, ref truncated);
            Scan(runtimeLog, "runtime.log", hits, seen, ruleCounts, report.Scores, sw, ref truncated);

            if (extraInfo != null && !truncated)
            {
                foreach (var kv in extraInfo)
                {
                    if (kv.Key == null) continue;
                    if (kv.Key.StartsWith("任务现场", StringComparison.Ordinal)
                        || kv.Key.StartsWith("下载目录可写", StringComparison.Ordinal)
                        || kv.Key.StartsWith("最近慢操作", StringComparison.Ordinal)
                        || kv.Key.StartsWith("资源快照", StringComparison.Ordinal))
                    {
                        Scan(kv.Key + ": " + (kv.Value ?? ""), "info.txt", hits, seen, ruleCounts, report.Scores, sw, ref truncated);
                    }
                }
            }
            report.ScanTruncated = truncated;

            string best = Unknown;
            int bestScore = 0;
            foreach (var c in Priority)
            {
                int s;
                report.Scores.TryGetValue(c, out s);
                if (s > bestScore)
                {
                    bestScore = s;
                    best = c;
                }
            }
            if (bestScore < 2)
            {
                best = Unknown;
                bestScore = 0;
            }

            report.PrimaryCategory = best;
            report.PrimaryScore = bestScore;
            report.PrimaryTitle = TitleOf(best);
            report.Confidence = bestScore >= 8 ? "高" : (bestScore >= 4 ? "中" : (bestScore > 0 ? "低" : "无"));
            report.Hits = hits;
            report.SummaryText = BuildSummary(report, extraInfo);
            report.DetailText = BuildDetail(report, extraInfo);
            return report;
        }

        /// <summary>归因失败时的兜底：诊断包照常导出，不因归因异常卡住或失败。</summary>
        public static DiagnosisReport Fallback(string reason)
        {
            var report = new DiagnosisReport
            {
                PrimaryCategory = Unknown,
                PrimaryTitle = "未命中已知模式",
                Confidence = "无",
                PrimaryScore = 0,
            };
            foreach (var c in Categories) report.Scores[c] = 0;
            string why = string.IsNullOrEmpty(reason) ? "未知原因" : reason;
            report.SummaryText = "=== 自动归因（导出时分析，仅供快速定位） ===\n"
                + "结论：自动归因未完成（" + why + "）\n"
                + "说明：诊断包其余文件仍完整，请直接看 detail.log。\n";
            report.DetailText = "GeZi 自动诊断报告\n结论：自动归因未完成（" + why + "）\n";
            return report;
        }

        private static void Scan(string text, string source, List<DiagnosisHit> hits,
            HashSet<string> seen, Dictionary<string, int> ruleCounts, Dictionary<string, int> scores,
            Stopwatch sw, ref bool truncated)
        {
            if (string.IsNullOrEmpty(text) || truncated) return;
            var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            int start = Math.Max(0, lines.Length - MaxScanLines);
            for (int i = start; i < lines.Length; i++)
            {
                if ((i & 63) == 0 && sw.ElapsedMilliseconds > MaxScanMs)
                {
                    truncated = true;
                    break;
                }
                string line = lines[i];
                if (string.IsNullOrWhiteSpace(line)) continue;
                string normalized = NormalizeEvidence(line);
                if (normalized.Length == 0) continue;

                for (int ri = 0; ri < Rules.Length; ri++)
                {
                    Rule rule = Rules[ri];
                    if (!rule.Pattern.IsMatch(line)) continue;

                    string key = rule.Category + "|" + rule.Name + "|" + normalized;
                    if (!seen.Add(key)) continue;

                    string countKey = rule.Category + "|" + rule.Name;
                    int count;
                    ruleCounts.TryGetValue(countKey, out count);
                    ruleCounts[countKey] = count + 1;

                    // 同一规则最多计 3 次分，避免刷屏日志把分数拉爆；证据仍保留。
                    if (count < 3)
                    {
                        int old;
                        scores.TryGetValue(rule.Category, out old);
                        scores[rule.Category] = old + rule.Weight;
                    }

                    hits.Add(new DiagnosisHit
                    {
                        Category = rule.Category,
                        Rule = rule.Name,
                        Evidence = Clip(normalized, 180),
                        Source = source,
                        Line = i + 1,
                        Weight = rule.Weight,
                        Advice = rule.Advice,
                    });
                }
            }
        }

        private static string NormalizeEvidence(string line)
        {
            string s = (line ?? "").Trim();
            if (s.Length >= 8 && s[2] == ':' && s[5] == ':')
                s = s.Substring(8).Trim();
            return s;
        }

        private static string Clip(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= max ? s : s.Substring(0, max) + "…";
        }

        private static string TitleOf(string category)
        {
            if (category == Account) return "账号/登录问题";
            if (category == Network) return "网络/代理问题";
            if (category == Service) return "网盘服务端/分享问题";
            if (category == Local) return "电脑本地/权限/磁盘问题";
            if (category == Software) return "软件自身/崩溃问题";
            if (category == Engine) return "下载引擎/限速/卡99问题";
            return "未命中已知模式";
        }

        private static List<DiagnosisHit> TopHits(DiagnosisReport report, string category, int max)
        {
            var list = new List<DiagnosisHit>();
            if (report.Hits == null) return list;
            for (int i = 0; i < report.Hits.Count; i++)
            {
                var h = report.Hits[i];
                if (h != null && h.Category == category) list.Add(h);
            }
            list.Sort((a, b) =>
            {
                int w = b.Weight.CompareTo(a.Weight);
                if (w != 0) return w;
                int s = string.CompareOrdinal(a.Source, b.Source);
                if (s != 0) return s;
                return a.Line.CompareTo(b.Line);
            });
            if (list.Count > max) list.RemoveRange(max, list.Count - max);
            return list;
        }

        private static List<string> DistinctAdvice(List<DiagnosisHit> hits, int max)
        {
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (hits == null) return list;
            for (int i = 0; i < hits.Count && list.Count < max; i++)
            {
                string a = hits[i] != null ? hits[i].Advice : null;
                if (string.IsNullOrEmpty(a)) continue;
                if (seen.Add(a)) list.Add(a);
            }
            return list;
        }

        private static string BuildSummary(DiagnosisReport report, IEnumerable<KeyValuePair<string, string>> extraInfo)
        {
            var sb = new StringBuilder();
            sb.AppendLine("=== 自动归因（导出时分析，仅供快速定位） ===");
            if (report.PrimaryCategory == Unknown)
            {
                sb.AppendLine("结论：未命中已知错误模式（置信度：低）");
                sb.AppendLine("说明：日志里没有明显的账号/网络/本地/服务端/崩溃/下载引擎关键词；请结合「任务现场」「最近慢操作」「资源快照」和 detail.log 最后 100 行排查。");
            }
            else
            {
                sb.Append("结论：更像【").Append(report.PrimaryTitle).Append("】（置信度：")
                  .Append(report.Confidence).Append("；得分 ").Append(report.PrimaryScore).Append("）\n");
                var top = TopHits(report, report.PrimaryCategory, 5);
                if (top.Count > 0)
                {
                    sb.AppendLine("证据：");
                    for (int i = 0; i < top.Count; i++)
                    {
                        var h = top[i];
                        sb.Append("  ").Append(i + 1).Append(". [").Append(h.Category).Append("] ")
                          .Append(h.Source).Append(':').Append(h.Line).Append("  ").Append(h.Evidence).Append('\n');
                    }
                }
                var advice = DistinctAdvice(top, 3);
                if (advice.Count > 0)
                {
                    sb.AppendLine("建议：");
                    for (int i = 0; i < advice.Count; i++)
                        sb.Append("  ").Append(i + 1).Append(". ").Append(advice[i]).Append('\n');
                }
            }

            sb.Append("其他命中：");
            bool any = false;
            foreach (var c in Categories)
            {
                if (c == report.PrimaryCategory) continue;
                int s;
                report.Scores.TryGetValue(c, out s);
                if (s <= 0) continue;
                if (any) sb.Append("；");
                sb.Append(c).Append(' ').Append(s);
                any = true;
            }
            if (!any) sb.Append("无");
            sb.Append('\n');

            if (report.ScanTruncated)
                sb.AppendLine("注意：归因扫描达到时间/行数上限，仅分析了部分日志；完整日志仍在 detail.log。");
            string ctx = BuildContextLine(extraInfo);
            if (!string.IsNullOrEmpty(ctx))
                sb.Append("上下文：").Append(ctx).Append('\n');
            return sb.ToString();
        }

        private static string BuildDetail(DiagnosisReport report, IEnumerable<KeyValuePair<string, string>> extraInfo)
        {
            var sb = new StringBuilder();
            sb.AppendLine("GeZi 自动诊断报告");
            sb.Append("生成时间: ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("结论: ").Append(report.PrimaryTitle).Append("（置信度：").Append(report.Confidence)
              .Append("；得分 ").Append(report.PrimaryScore).Append("）\n");
            sb.AppendLine();
            sb.AppendLine("--- 分类得分 ---");
            foreach (var c in Categories)
            {
                int s;
                report.Scores.TryGetValue(c, out s);
                sb.Append(c).Append(": ").Append(s).Append('\n');
            }

            sb.AppendLine();
            sb.AppendLine("--- 命中证据（按类别） ---");
            bool any = false;
            foreach (var c in Categories)
            {
                var list = TopHits(report, c, 20);
                if (list.Count == 0) continue;
                any = true;
                sb.Append('[').Append(c).Append("] ").Append(list.Count).Append(" 条\n");
                for (int i = 0; i < list.Count; i++)
                {
                    var h = list[i];
                    sb.Append("  ").Append(h.Source).Append(':').Append(h.Line).Append("  ").Append(h.Evidence).Append('\n');
                }
            }
            if (!any) sb.AppendLine("(无)");

            sb.AppendLine();
            sb.AppendLine("--- 建议 ---");
            var advice = new List<string>();
            var seenAdvice = new HashSet<string>(StringComparer.Ordinal);
            var ordered = new List<DiagnosisHit>(report.Hits);
            ordered.Sort((a, b) => b.Weight.CompareTo(a.Weight));
            for (int i = 0; i < ordered.Count && advice.Count < 6; i++)
            {
                string a = ordered[i] != null ? ordered[i].Advice : null;
                if (string.IsNullOrEmpty(a)) continue;
                if (seenAdvice.Add(a)) advice.Add(a);
            }
            if (advice.Count == 0) sb.AppendLine("(无)");
            else
            {
                for (int i = 0; i < advice.Count; i++)
                    sb.Append(i + 1).Append(". ").Append(advice[i]).Append('\n');
            }

            if (report.ScanTruncated)
                sb.AppendLine("注意：归因扫描达到时间/行数上限，仅分析了部分日志；完整日志仍在 detail.log。");
            sb.AppendLine();
            sb.AppendLine("--- 上下文（来自 info.txt） ---");
            bool anyCtx = false;
            if (extraInfo != null)
            {
                foreach (var kv in extraInfo)
                {
                    if (kv.Key == null || !IsContextKey(kv.Key)) continue;
                    anyCtx = true;
                    sb.Append(kv.Key).Append(": ").Append(kv.Value ?? "").Append('\n');
                }
            }
            if (!anyCtx) sb.AppendLine("(无)");
            return sb.ToString();
        }

        private static string BuildContextLine(IEnumerable<KeyValuePair<string, string>> extraInfo)
        {
            if (extraInfo == null) return "";
            var parts = new List<string>();
            foreach (var kv in extraInfo)
            {
                if (kv.Key == null) continue;
                if (kv.Key == "当前网盘" || kv.Key == "已登录" || kv.Key == "使用系统代理"
                    || kv.Key == "下载目录可写" || kv.Key == "下载目录剩余空间")
                {
                    parts.Add(kv.Key + "=" + (kv.Value ?? ""));
                }
            }
            return string.Join("；", parts.ToArray());
        }

        private static bool IsContextKey(string key)
        {
            return key == "当前网盘" || key == "当前模式" || key == "已登录" || key == "使用系统代理"
                || key.StartsWith("下载目录", StringComparison.Ordinal)
                || key.StartsWith("并发连接数", StringComparison.Ordinal)
                || key.StartsWith("同时下载任务数", StringComparison.Ordinal)
                || key.StartsWith("全场限速", StringComparison.Ordinal)
                || key.StartsWith("慢连接下限", StringComparison.Ordinal)
                || key.StartsWith("H2 慢连接下限", StringComparison.Ordinal)
                || key.StartsWith("资源快照", StringComparison.Ordinal)
                || key.StartsWith("最近慢操作", StringComparison.Ordinal)
                || key.StartsWith("任务现场", StringComparison.Ordinal);
        }
    }
}
