// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GeZi.Core.Support
{
    /// <summary>用 **OpenSSL** 发 HTTPS 请求的最小传输层（2026-10-11 新增，用来取代内置 CPython）。</summary>
    public static class OpenSslTls
    {
        // BoringSSL 的产物名（自建，见 lib/OpenSSL）。替代原来 9.5 MB 的 OpenSSL 3.5.7，
        // 只保留 TLS 客户端所需实现；ssl.dll 依赖同目录的 crypto.dll 与 msvcp140.dll。
        private const string SslDll = "ssl.dll";
        private const string CryptoDll = "crypto.dll";

        private static readonly object ProbeLock = new object();
        private static bool _probed;
        private static bool _available;
        private static string _version = "";
        private static string _probeError = "";

        private static readonly object CaLock = new object();
        private static string _caBundlePath;

        /// <summary>本机能否用（DLL 是否加载成功）。</summary>
        public static bool IsAvailable
        {
            get { EnsureProbed(); return _available; }
        }

        /// <summary>OpenSSL 运行时版本串（诊断用，例如 OpenSSL 3.5.7 9 Jun 2026）。</summary>
        public static string VersionString
        {
            get { EnsureProbed(); return _version; }
        }

        /// <summary>探测失败的原因（诊断用）。</summary>
        public static string ProbeError
        {
            get { EnsureProbed(); return _probeError; }
        }

        /// <summary>从 Windows 证书存储导出 Root/CA 到 PEM，供 OpenSSL 做链校验。</summary>
        private static string EnsureCaBundle()
        {
            lock (CaLock)
            {
                if (!string.IsNullOrEmpty(_caBundlePath) && File.Exists(_caBundlePath))
                    return _caBundlePath;

                // 测试/高级用户可显式指定（仍会做完整证书校验，不是“跳过校验”开关）。
                string overridePath = Environment.GetEnvironmentVariable("GEZI_CA_BUNDLE");
                if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
                {
                    string asciiOverride = ToAsciiPath(overridePath);
                    if (IsAscii(asciiOverride))
                    {
                        _caBundlePath = asciiOverride;
                        return asciiOverride;
                    }
                }

                var sb = new StringBuilder();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                AppendStore(sb, seen, StoreLocation.LocalMachine, StoreName.Root);
                AppendStore(sb, seen, StoreLocation.CurrentUser, StoreName.Root);
                AppendStore(sb, seen, StoreLocation.LocalMachine, StoreName.CertificateAuthority);
                AppendStore(sb, seen, StoreLocation.CurrentUser, StoreName.CertificateAuthority);

                if (sb.Length == 0)
                    throw new IOException("无法从 Windows 证书存储导出 CA 证书");

                // 优先 LocalAppData（可写、跟随用户）；便携版/受限环境回退到 exe 目录、temp，
                // 最后尝试 ProgramData（路径通常为纯 ASCII，避开中文用户名）。
                // 任何一个目录都写不进去时才失败 —— 绝不降级成“无校验”。
                var dirs = new List<string>();
                try
                {
                    dirs.Add(Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GeZi"));
                }
                catch { /* 单个候选目录构造失败不影响其余候选。 */ }
                try { dirs.Add(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "GeZi")); }
                catch { /* 同上：取不到程序目录就跳过。 */ }
                try { dirs.Add(Path.Combine(Path.GetTempPath(), "GeZi")); }
                catch { /* 同上：取不到 temp 就跳过。 */ }
                try
                {
                    string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                    if (!string.IsNullOrEmpty(common))
                        dirs.Add(Path.Combine(common, "GeZi"));
                }
                catch { /* 同上：取不到 ProgramData 就跳过。 */ }

                Exception last = null;
                foreach (string dir in dirs)
                {
                    try
                    {
                        Directory.CreateDirectory(dir);
                        string path = Path.Combine(dir, "cacert.pem");
                        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                        try
                        {
                            if (File.Exists(path))
                                File.Replace(tmp, path, null, true);
                            else
                                File.Move(tmp, path);
                        }
                        catch (IOException)
                        {
                            // 证书文件不是状态数据，复制失败也比“无校验”好。
                            File.Copy(tmp, path, true);
                            // 复制已成功，只剩删临时文件；失败只多一个 temp，不值得中断。
                            try { File.Delete(tmp); } catch { }
                        }

                        // SSL_CTX_load_verify_locations 是 ANSI P/Invoke；中文用户名/目录在
                        // 非中文 ANSI 代码页下会被转成 '?' 导致加载失败。先取 8.3 短路径，
                        // 拿不到短路径就换下一个候选目录（ProgramData 通常是纯 ASCII）。
                        string asciiPath = ToAsciiPath(path);
                        if (!IsAscii(asciiPath))
                        {
                            last = new IOException("CA bundle 路径含非 ASCII 字符且无法取得短路径: " + path);
                            continue;
                        }

                        _caBundlePath = asciiPath;
                        return asciiPath;
                    }
                    catch (Exception ex)
                    {
                        if (!(ex is IOException) && !(ex is UnauthorizedAccessException))
                            throw;
                        last = ex;
                    }
                }

                throw new IOException("无法写入可用的 CA bundle（已尝试 LocalAppData / exe 目录 / temp / ProgramData）", last);
            }
        }

        /// <summary>路径是否只含 ASCII 字符（ANSI P/Invoke 能原样传递）。</summary>
        private static bool IsAscii(string path)
        {
            if (string.IsNullOrEmpty(path))
                return true;
            for (int i = 0; i < path.Length; i++)
            {
                if (path[i] > 0x7F)
                    return false;
            }
            return true;
        }

        /// <summary>把含中文/非 ASCII 的路径转成 8.3 短路径；取不到就原样返回。</summary>
        private static string ToAsciiPath(string path)
        {
            if (string.IsNullOrEmpty(path) || IsAscii(path))
                return path;
            try
            {
                var sb = new StringBuilder(1024);
                uint n = Native.GetShortPathName(path, sb, (uint)sb.Capacity);
                if (n > 0 && n < sb.Capacity)
                {
                    string shortPath = sb.ToString();
                    if (IsAscii(shortPath) && File.Exists(shortPath))
                        return shortPath;
                }
            }
            catch
            {
                // 短路径只是兼容手段；失败时由调用方换 ASCII 候选目录。
            }
            return path;
        }

        private static void AppendStore(StringBuilder sb, HashSet<string> seen,
            StoreLocation location, StoreName name)
        {
            try
            {
                using (var store = new X509Store(name, location))
                {
                    store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                    foreach (X509Certificate2 cert in store.Certificates)
                    {
                        try
                        {
                            string thumb = cert.Thumbprint;
                            if (!string.IsNullOrEmpty(thumb) && !seen.Add(thumb)) continue;

                            string b64 = Convert.ToBase64String(cert.RawData);
                            sb.AppendLine("-----BEGIN CERTIFICATE-----");
                            for (int i = 0; i < b64.Length; i += 64)
                                sb.AppendLine(b64.Substring(i, Math.Min(64, b64.Length - i)));
                            sb.AppendLine("-----END CERTIFICATE-----");
                        }
                        catch
                        {
                            // 个别证书不可导出，跳过；不能因此放弃整份信任根。
                        }
                    }
                }
            }
            catch
            {
                // 某些机器没有 CA 存储，或策略禁止读取；由调用方判断是否还有可用根。
            }
        }

        private static void EnsureProbed()
        {
            lock (ProbeLock)
            {
                if (_probed) return;
                _probed = true;
                try
                {
                    // BoringSSL 没有 OPENSSL_init_ssl 入口：它不需要显式初始化。
                    IntPtr p = Native.OpenSSL_version(0);
                    _version = p == IntPtr.Zero ? "(未知)" : Marshal.PtrToStringAnsi(p);
                    _available = Native.TLS_client_method() != IntPtr.Zero;
                }
                catch (Exception ex)
                {
                    _available = false;
                    _probeError = ex.GetType().Name + ": " + ex.Message;
                }
            }
        }

        // ---------------- 响应 ----------------

        /// <summary>单次响应体最多读多少字节（16 MB）。</summary>
        private const int MaxResponseBytes = 16 * 1024 * 1024;

        /// <summary>一次请求的结果。</summary>
        public sealed class Response
        {
            /// <summary>HTTP 状态码（-1 = 没拿到响应）。</summary>
            public int StatusCode = -1;

            /// <summary>完整响应头原文（含多行 Set-Cookie）。</summary>
            public string RawHeaders = "";

            /// <summary>响应体（已按 Content-Length / chunked 处理）。</summary>
            public string Body = "";

            /// <summary>从响应头里解析出的所有 Set-Cookie（**只取名字=值，不含属性**）。</summary>
            public readonly List<KeyValuePair<string, string>> Cookies =
                new List<KeyValuePair<string, string>>();

            /// <summary>响应体是否**可能被截断**（读满了 仍未结束）。</summary>
            public bool Truncated;

            public bool Ok { get { return StatusCode >= 200 && StatusCode < 400; } }
        }

        // ---------------- 请求 ----------------

        /// <summary>发一个 HTTPS GET。</summary>
        /// <param name="host">主机名（同时用作 SNI 与 Host 头），如 pan.quark.cn。</param>
        /// <param name="pathAndQuery">以 / 开头的路径 + 查询串。</param>
        /// <param name="headers">额外请求头（可含 Cookie / User-Agent / Referer…）。</param>
        /// <param name="timeoutMs">连接与读写的超时（毫秒）。</param>
        /// <exception cref="IOException">握手失败、连接被重置等。</exception>
        public static Response Get(string host, string pathAndQuery,
            IDictionary<string, string> headers = null, int timeoutMs = 20000)
        {
            return Send(host, "GET", pathAndQuery, headers, null, timeoutMs);
        }

        /// <summary>发一个 HTTPS POST（application/json）。</summary>
        /// <remarks>
        /// UC 的 <c>pc-api.uc.cn</c> 与 <c>pan.quark.cn</c> 同源同策：前置 ALB 按 TLS
        /// ClientHello 指纹过滤，.NET 的 SChannel 握手一律被 RST。凡是写操作（删除、
        /// 重命名、移动）都走这里，否则「能读不能改」会变成一半功能可用。
        /// </remarks>
        public static Response Post(string host, string pathAndQuery,
            IDictionary<string, string> headers = null, string jsonBody = null,
            int timeoutMs = 20000)
        {
            return Send(host, "POST", pathAndQuery, headers, jsonBody ?? "", timeoutMs);
        }

        /// <summary>GET / POST 共用的一条 TLS 连接。</summary>
        public static Response Send(string host, string method, string pathAndQuery,
            IDictionary<string, string> headers, string body, int timeoutMs)
        {
            if (string.IsNullOrEmpty(host)) throw new ArgumentNullException("host");
            if (string.IsNullOrEmpty(method)) method = "GET";
            if (string.IsNullOrEmpty(pathAndQuery)) pathAndQuery = "/";
            if (!pathAndQuery.StartsWith("/")) pathAndQuery = "/" + pathAndQuery;

            EnsureProbed();
            if (!_available)
                throw new IOException("OpenSSL 不可用（" + _probeError + "）");

            IntPtr ctx = IntPtr.Zero, ssl = IntPtr.Zero;
            TcpClient tcp = null;
            try
            {
                OpenTls(host, timeoutMs, out ctx, out ssl, out tcp);

                byte[] bodyBytes = string.IsNullOrEmpty(body)
                    ? new byte[0]
                    : Encoding.UTF8.GetBytes(body);
                byte[] head = Encoding.UTF8.GetBytes(
                    BuildRequest(host, method, pathAndQuery, headers, bodyBytes.Length));
                byte[] req = new byte[head.Length + bodyBytes.Length];
                Buffer.BlockCopy(head, 0, req, 0, head.Length);
                Buffer.BlockCopy(bodyBytes, 0, req, head.Length, bodyBytes.Length);
                if (Native.SSL_write(ssl, req, req.Length) <= 0)
                    throw new IOException("SSL_write 失败: " + Native.ErrText());

                // 🚨🚨 2026-11-01 修复（用户报「UC 网盘无法正常获取文件目录」的真根因）：
                // 而 HTTP 状态是 200、code 是 0 —— 表现就是"服务端明明成功，界面却报加载失败"。
                byte[] raw = ReadAll(ssl, MaxResponseBytes);
                var parsed = ParseResponse(raw);
                // 若读满上限仍未结束，说明响应可能不完整 —— 让上层能看见，而不是静默解析失败。
                if (raw.Length >= MaxResponseBytes)
                    parsed.Truncated = true;
                return parsed;
            }
            finally
            {
                if (ssl != IntPtr.Zero) Native.SSL_free(ssl);
                if (ctx != IntPtr.Zero) Native.SSL_CTX_free(ctx);
                if (tcp != null) tcp.Close();
            }
        }

        /// <summary>建立一条完成握手与证书校验的 TLS 连接。</summary>
        private static void OpenTls(string host, int timeoutMs,
            out IntPtr ctx, out IntPtr ssl, out TcpClient tcp)
        {
            ctx = IntPtr.Zero;
            ssl = IntPtr.Zero;
            tcp = null;
            try
            {
                ctx = Native.SSL_CTX_new(Native.TLS_client_method());
                if (ctx == IntPtr.Zero)
                    throw new IOException("SSL_CTX_new 失败: " + Native.ErrText());

                // 必须校验证书链与主机名：这条通道承载 ticket / Cookie，
                // 不能再用“业务层 JSON 看起来像夸克”替代传输层信任。
                Native.SSL_CTX_set_verify(ctx, Native.SSL_VERIFY_PEER, IntPtr.Zero);
                string caBundle = EnsureCaBundle();
                if (Native.SSL_CTX_load_verify_locations(ctx, caBundle, null) != 1)
                {
                    // 显式 bundle 失败时再试一次 OpenSSL 的默认路径；
                    // 两者都失败就终止，绝不降级成 SSL_VERIFY_NONE。
                    if (Native.SSL_CTX_set_default_verify_paths(ctx) != 1)
                        throw new IOException("无法装载 CA 信任根: " + Native.ErrText());
                }

                tcp = new TcpClient();
                tcp.ReceiveTimeout = timeoutMs;
                tcp.SendTimeout = timeoutMs;
                tcp.Connect(host, 443);

                ssl = Native.SSL_new(ctx);
                if (ssl == IntPtr.Zero)
                    throw new IOException("SSL_new 失败: " + Native.ErrText());

                IntPtr bio = Native.BIO_new_socket(tcp.Client.Handle, Native.BIO_NOCLOSE);
                Native.SSL_set_bio(ssl, bio, bio);

                // SNI：BoringSSL 直接导出 SSL_set_tlsext_host_name（OpenSSL 里它只是宏）。
                Native.SSL_set_tlsext_host_name(ssl, host);

                // 主机名校验：只验链不验主机名，等于允许“任意受信任证书”冒充 pan.quark.cn。
                if (Native.SSL_set1_host(ssl, host) != 1)
                    throw new IOException("SSL_set1_host 失败: " + Native.ErrText());

                // ⚠️ 刻意**不设 ALPN** —— 与内置 CPython 的 ssl 默认行为一致（实测能过）。
                int rc = Native.SSL_connect(ssl);
                if (rc != 1)
                {
                    int err = Native.SSL_get_error(ssl, rc);
                    throw new IOException("TLS 握手失败 (SSL_get_error=" + err + "): " + Native.ErrText());
                }

                long verify = Native.SSL_get_verify_result(ssl);
                if (verify != Native.X509_V_OK)
                    throw new IOException("TLS 证书校验失败 (" + verify + "): " + Native.VerifyErrorText(verify));
            }
            catch
            {
                if (ssl != IntPtr.Zero) Native.SSL_free(ssl);
                if (ctx != IntPtr.Zero) Native.SSL_CTX_free(ctx);
                if (tcp != null) tcp.Close();
                ctx = IntPtr.Zero;
                ssl = IntPtr.Zero;
                tcp = null;
                throw;
            }
        }

        private static string BuildRequest(string host, string method, string pathAndQuery,
            IDictionary<string, string> headers, int contentLength)
        {
            var sb = new StringBuilder();
            sb.Append(method).Append(' ').Append(pathAndQuery).Append(" HTTP/1.1\r\n");
            sb.Append("Host: ").Append(host).Append("\r\n");
            sb.Append("Accept: */*\r\n");
            sb.Append("Connection: close\r\n");
            if (contentLength > 0)
            {
                sb.Append("Content-Length: ").Append(contentLength).Append("\r\n");
                // 调用方（QuarkClient）已在 headers 里带了 Content-Type 就沿用；
                // 没带时按 UC/夸克 API 的实际约定补 JSON。
                bool hasType = false;
                if (headers != null)
                {
                    foreach (var kv in headers)
                    {
                        if (string.Equals(kv.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                        {
                            hasType = true;
                            break;
                        }
                    }
                }
                if (!hasType)
                    sb.Append("Content-Type: application/json;charset=UTF-8\r\n");
            }
            if (headers != null)
            {
                foreach (var kv in headers)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    if (string.Equals(kv.Key, "Host", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(kv.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                    sb.Append(kv.Key).Append(": ").Append(kv.Value ?? "").Append("\r\n");
                }
            }
            sb.Append("\r\n");
            return sb.ToString();
        }

        private static byte[] ReadAll(IntPtr ssl, int maxBytes)
        {
            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[8192];
                while (ms.Length < maxBytes)
                {
                    int n = Native.SSL_read(ssl, buf, buf.Length);
                    if (n <= 0)
                    {
                        // n == 0 / 负值都表示结束或出错。已经读到东西就当成正常结束
                        // （对端 Connection: close 时本就是这个表现）。
                        if (ms.Length == 0)
                        {
                            int err = Native.SSL_get_error(ssl, n);
                            if (err != 6 /*SSL_ERROR_ZERO_RETURN*/)
                                throw new IOException("读响应失败 (SSL_get_error=" + err + "): " + Native.ErrText());
                        }
                        break;
                    }
                    ms.Write(buf, 0, n);
                }
                return ms.ToArray();
            }
        }

        /// <summary>把原始字节拆成「状态行 / 响应头 / 响应体」。</summary>
        private static Response ParseResponse(byte[] raw)
        {
            var r = new Response();
            if (raw == null || raw.Length == 0) return r;

            // 头部按字节找 \r\n\r\n，避免把响应体里的二进制当文本处理
            int sep = IndexOf(raw, new byte[] { 13, 10, 13, 10 });
            byte[] headBytes = sep > 0 ? Sub(raw, 0, sep) : raw;
            byte[] bodyBytes = sep > 0 ? Sub(raw, sep + 4, raw.Length - sep - 4) : new byte[0];

            r.RawHeaders = Encoding.UTF8.GetString(headBytes);

            string[] lines = r.RawHeaders.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length > 0)
            {
                // HTTP/1.1 200 OK
                string first = lines[0];
                int sp = first.IndexOf(' ');
                if (sp > 0)
                {
                    int sp2 = first.IndexOf(' ', sp + 1);
                    string code = sp2 > 0 ? first.Substring(sp + 1, sp2 - sp - 1) : first.Substring(sp + 1);
                    int c;
                    if (int.TryParse(code.Trim(), out c)) r.StatusCode = c;
                }
            }

            bool chunked = false;
            for (int i = 1; i < lines.Length; i++)
            {
                string ln = lines[i];
                if (ln.Length == 0) continue;
                int colon = ln.IndexOf(':');
                if (colon <= 0) continue;
                string name = ln.Substring(0, colon).Trim();
                string value = ln.Substring(colon + 1).Trim();

                if (string.Equals(name, "Set-Cookie", StringComparison.OrdinalIgnoreCase))
                {
                    // 只取 "名字=值"，属性（Path/Domain/…）不要
                    int semi = value.IndexOf(';');
                    string pair = semi >= 0 ? value.Substring(0, semi) : value;
                    int eq = pair.IndexOf('=');
                    if (eq > 0)
                    {
                        r.Cookies.Add(new KeyValuePair<string, string>(
                            pair.Substring(0, eq).Trim(), pair.Substring(eq + 1).Trim()));
                    }
                }
                else if (string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                         && value.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    chunked = true;
                }
            }

            r.Body = chunked
                ? DecodeChunked(bodyBytes)
                : Encoding.UTF8.GetString(bodyBytes);
            return r;
        }

        private static string DecodeChunked(byte[] b)
        {
            var sb = new StringBuilder();
            int i = 0;
            while (i < b.Length)
            {
                int eol = IndexOf(b, new byte[] { 13, 10 }, i);
                if (eol < 0) break;
                string sizeLine = Encoding.ASCII.GetString(b, i, eol - i).Trim();
                int semi = sizeLine.IndexOf(';');
                if (semi >= 0) sizeLine = sizeLine.Substring(0, semi);
                int size;
                if (!int.TryParse(sizeLine, System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture, out size) || size <= 0)
                    break;
                int start = eol + 2;
                if (start + size > b.Length) size = b.Length - start;
                sb.Append(Encoding.UTF8.GetString(b, start, size));
                i = start + size + 2;   // 跳过块尾的 CRLF
            }
            return sb.ToString();
        }

        private static int IndexOf(byte[] hay, byte[] needle, int from = 0)
        {
            for (int i = from; i <= hay.Length - needle.Length; i++)
            {
                bool hit = true;
                for (int j = 0; j < needle.Length; j++)
                    if (hay[i + j] != needle[j]) { hit = false; break; }
                if (hit) return i;
            }
            return -1;
        }

        private static byte[] Sub(byte[] src, int start, int len)
        {
            var d = new byte[len];
            Buffer.BlockCopy(src, start, d, 0, len);
            return d;
        }

        // ---------------- P/Invoke ----------------

        private static class Native
        {
            public const int SSL_VERIFY_PEER = 1;
            public const int X509_V_OK = 0;
            public const int SSL_CTRL_SET_TLSEXT_HOSTNAME = 55;
            public const int TLSEXT_NAMETYPE_host_name = 0;
            public const int BIO_NOCLOSE = 0;

            [DllImport(SslDll, CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr TLS_client_method();

            [DllImport(SslDll, CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr SSL_CTX_new(IntPtr method);

            [DllImport(SslDll, CallingConvention = CallingConvention.Cdecl)]
            public static extern void SSL_CTX_free(IntPtr ctx);

            [DllImport(SslDll, CallingConvention = CallingConvention.Cdecl)]
            public static extern void SSL_CTX_set_verify(IntPtr ctx, int mode, IntPtr callback);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern uint GetShortPathName(string lpszLongPath, StringBuilder lpszShortPath, uint cchBuffer);

            // caFile 必须是 ANSI 可表示的路径；EnsureCaBundle 会先转 8.3 短路径或换 ASCII 目录。
            [DllImport(SslDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            public static extern int SSL_CTX_load_verify_locations(IntPtr ctx, string caFile, string caPath);

            [DllImport(SslDll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int SSL_CTX_set_default_verify_paths(IntPtr ctx);

            [DllImport(SslDll, CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr SSL_new(IntPtr ctx);

            [DllImport(SslDll, CallingConvention = CallingConvention.Cdecl)]
            public static extern void SSL_free(IntPtr ssl);

            [DllImport(SslDll, CallingConvention = CallingConvention.Cdecl)]
            public static extern void SSL_set_bio(IntPtr ssl, IntPtr rbio, IntPtr wbio);

            [DllImport(SslDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            public static extern int SSL_set_tlsext_host_name(IntPtr ssl, string name);

            [DllImport(SslDll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int SSL_connect(IntPtr ssl);

            [DllImport(SslDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            public static extern int SSL_set1_host(IntPtr ssl, string host);

            [DllImport(SslDll, CallingConvention = CallingConvention.Cdecl)]
            public static extern long SSL_get_verify_result(IntPtr ssl);

            [DllImport(CryptoDll, CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr X509_verify_cert_error_string(long verifyResult);

            public static string VerifyErrorText(long verifyResult)
            {
                IntPtr p = X509_verify_cert_error_string(verifyResult);
                return p == IntPtr.Zero ? "(未知证书错误)" : Marshal.PtrToStringAnsi(p);
            }

            [DllImport(SslDll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int SSL_write(IntPtr ssl, byte[] buf, int len);

            [DllImport(SslDll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int SSL_read(IntPtr ssl, byte[] buf, int len);

            [DllImport(SslDll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int SSL_get_error(IntPtr ssl, int ret);

            [DllImport(CryptoDll, CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr BIO_new_socket(IntPtr sock, int closeFlag);

            [DllImport(CryptoDll, CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr OpenSSL_version(int type);

            [DllImport(CryptoDll, CallingConvention = CallingConvention.Cdecl)]
            public static extern ulong ERR_get_error();

            [DllImport(CryptoDll, CallingConvention = CallingConvention.Cdecl)]
            public static extern void ERR_error_string_n(ulong e, byte[] buf, int len);

            public static string ErrText()
            {
                ulong e = ERR_get_error();
                if (e == 0) return "(无 OpenSSL 错误)";
                byte[] buf = new byte[256];
                ERR_error_string_n(e, buf, buf.Length);
                int n = Array.IndexOf(buf, (byte)0);
                return Encoding.ASCII.GetString(buf, 0, n < 0 ? buf.Length : n);
            }
        }
    }
}
