// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using GeZi.Core.Api;

namespace GeZi
{
    /// <summary>把技术异常翻译成用户能看懂的中文。</summary>
    internal static class ErrorText
    {
        /// <summary>通用异常归因：返回一句中文说明（不含异常原文）。</summary>
        public static string Describe(Exception ex)
        {
            if (ex == null) return "未知错误";

            // 2026-12-28：网盘取链业务异常先归因，别让用户只看到「操作失败」。
            var qae = ex as QuarkApiException ?? FindInner<QuarkApiException>(ex);
            if (qae != null)
                return DescribeQuarkApi(qae);

            // 🚨 .NET Framework 里 TaskCanceledException 不只代表"用户取消"，
            //    HttpClient 超时也抛它 —— 用户看到「已取消一个任务。」完全没法行动。
            if (ex is OperationCanceledException || ex is TimeoutException)
                return "等待响应超时，可能是网络慢或被拦截。请稍后重试";

            var we = ex as WebException ?? FindInner<WebException>(ex);
            if (we != null)
            {
                var resp = we.Response as HttpWebResponse;
                if (resp != null)
                {
                    int code = (int)resp.StatusCode;
                    string http = DescribeHttp(code);
                    if (http != null) return http;
                }
                switch (we.Status)
                {
                    case WebExceptionStatus.NameResolutionFailure:
                    case WebExceptionStatus.ProxyNameResolutionFailure:
                        return "域名解析失败，请检查网络或代理设置";
                    case WebExceptionStatus.ConnectFailure:
                        return "连不上服务器，请检查网络或代理设置";
                    case WebExceptionStatus.Timeout:
                        return "连接超时，请检查网络或代理设置";
                    case WebExceptionStatus.TrustFailure:
                        return "服务器证书校验失败，请检查系统时间或代理是否劫持了连接";
                    case WebExceptionStatus.SecureChannelFailure:
                        return "加密连接握手失败，请检查网络环境";
                }
                return "网络请求失败，请稍后重试";
            }

            var se = ex as SocketException ?? FindInner<SocketException>(ex);
            if (se != null)
            {
                switch (se.SocketErrorCode)
                {
                    case SocketError.HostNotFound:
                        return "域名解析失败，请检查网络或代理设置";
                    case SocketError.ConnectionRefused:
                        return "服务器拒绝连接，请稍后重试";
                    case SocketError.TimedOut:
                        return "连接超时，请检查网络或代理设置";
                    case SocketError.NetworkUnreachable:
                    case SocketError.HostUnreachable:
                        return "网络不通，请检查网络或代理设置";
                }
                return "网络连接失败，请稍后重试";
            }

            var ioe = ex as System.IO.IOException ?? FindInner<System.IO.IOException>(ex);
            if (ioe != null)
                return DescribeIo(ioe);

            var ua = ex as UnauthorizedAccessException ?? FindInner<UnauthorizedAccessException>(ex);
            if (ua != null)
                return "没有权限操作这个文件或目录，请换一个位置或检查文件属性";

            var dll = ex as DllNotFoundException ?? FindInner<DllNotFoundException>(ex);
            if (dll != null)
                return "缺少运行库文件，请重新解压完整安装包后再试";

            var io = ex as InvalidOperationException ?? FindInner<InvalidOperationException>(ex);
            if (io != null && ex.GetType().Name == "InvalidOperationException")
                return "当前状态不允许这个操作，请重试";

            var w32 = ex as Win32Exception ?? FindInner<Win32Exception>(ex);
            if (w32 != null)
                return "系统拒绝了操作（可能是权限不足、杀软/受控文件夹访问拦截，或程序放在受管目录里被限制）";

            var com = ex as COMException ?? FindInner<COMException>(ex);
            if (com != null)
                return "系统组件调用失败（可能是资源管理器/剪贴板被占用），请稍后重试";

            if (ex.GetType().Name == "XamlParseException")
                return "界面资源加载失败，请重新解压完整安装包后再试";

            return "程序内部错误（已记录日志），请重启后再试";
        }

        /// <summary>2026-12-28：网盘取链业务异常 → 用户能行动的中文原因（不暴露服务端原文）。</summary>
        private static string DescribeQuarkApi(QuarkApiException q)
        {
            if (q is PasscodeRequiredException)
                return "该分享需要提取码，请输入提取码后重试";

            string m = q.Message ?? "";
            if (Contains(m, "file_invisible") || Contains(m, "文件不可见") || Contains(m, "INVISIBLE_FILE"))
                return "文件在网盘里不可见（可能转存未完成、分享文件被删除/移动、账号空间不足或风控限制）。请检查账号空间/重新登录/稍后重试/换分享";
            if (Contains(m, "空间不足") || Contains(m, "容量不足") || Contains(m, "空间已满")
                || Contains(m, "容量已满") || Contains(m, "quota") || Contains(m, "storage full"))
                return "网盘空间不足，请清理空间或改用免转存";
            if (Contains(m, "captcha") || Contains(m, "风控") || Contains(m, "验证码"))
                return "账号触发风控或验证码校验失败，请重新登录/稍后重试";
            if (q.HttpStatus == 401 || q.HttpStatus == 403
                || Contains(m, "HTTP 401") || Contains(m, "HTTP 403"))
                return "登录已失效或没有权限，请重新登录后重试";
            if (q.HttpStatus == 404 || Contains(m, "HTTP 404"))
                return "文件在服务器上找不到了（可能已被删除或移动）";
            if (q.HttpStatus == 429 || Contains(m, "HTTP 429"))
                return "请求太频繁被服务器限流，请稍等一会儿再试";
            if ((q.HttpStatus.HasValue && q.HttpStatus.Value >= 500) || Contains(m, "HTTP 5"))
                return "服务器暂时不可用（服务端故障或限流），请稍后重试";
            return "取直链失败（可能是登录态失效、账号空间不足、风控或分享文件不可见）。请检查账号后重试";
        }

        /// <summary>2026-12-28：权限类失败给可执行的下一步（受控文件夹访问/低完整性）。</summary>
        public static string PermissionHint(Exception ex)
        {
            if (ex == null) return "";
            var ua = ex as UnauthorizedAccessException ?? FindInner<UnauthorizedAccessException>(ex);
            if (ua != null)
                return "请检查该目录的写入权限，或到 Windows 安全中心→病毒和威胁防护→勒索软件防护→受控文件夹访问，允许本程序访问；也可以换一个普通目录（如 D:\\GeZi\\Downloads）。";
            var w32 = ex as Win32Exception ?? FindInner<Win32Exception>(ex);
            if (w32 != null)
                return "系统拒绝了操作：可能是权限不足、杀软/受控文件夹访问拦截，或程序放在受管目录里被当作低权限进程。把 GeZi-download.exe 复制到普通目录（如 D:\\GeZi）再运行。";
            return "";
        }

        /// <summary>HTTP 状态码 → 中文原因 + 该做什么。</summary>
        public static string DescribeHttp(int code)
        {
            switch (code)
            {
                case 400:
                    return "服务器拒绝了这次请求（请求参数不被接受）。"
                         + "常见于登录态失效或直链已过期，请重新登录后重试";
                case 401:
                    return "登录已失效，请重新登录";
                case 403:
                    return "服务器拒绝了访问（没有权限或直链已过期），请重新登录后重试";
                case 404:
                    return "文件在服务器上找不到了（可能已被删除或移动）";
                case 405:
                case 406:
                    return "服务器不接受这种请求方式，可能是直链已失效";
                case 408:
                    return "服务器响应超时，请稍后重试";
                case 412:
                    return "直链签名已过期，正在尝试自动换新链";
                case 413:
                    return "文件太大，服务器拒绝了这次请求";
                case 429:
                    return "请求太频繁被服务器限流，请稍等一会儿再试";
                case 500:
                case 502:
                case 503:
                case 504:
                    return "服务器暂时不可用（服务端故障或限流），请稍后重试";
                default:
                    return null;
            }
        }

        /// <summary>下载引擎报回来的错误串 → 中文说明。</summary>
        public static string DescribeDownloadError(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "下载失败，原因未知";

            // 引擎的格式是 "HTTP <code>" 或 "HTTP <code>: <reason>"
            int code = 0;
            if (raw.StartsWith("HTTP ", StringComparison.OrdinalIgnoreCase))
            {
                int i = 5;
                while (i < raw.Length && raw[i] >= '0' && raw[i] <= '9') i++;
                int.TryParse(raw.Substring(5, i - 5), out code);
            }

            if (code > 0)
            {
                string friendly = DescribeHttp(code);
                if (!string.IsNullOrEmpty(friendly))
                    return friendly + "（HTTP " + code + "）";
            }

            // 2026-12-04（T33）：网盘接口的业务错误码。23018 来自迅雷/网盘的直链接口，
            if (raw.IndexOf("23018", StringComparison.Ordinal) >= 0)
                return "网盘接口返回 23018（直链大小受限或网盘容量不足，具体含义待确认），详见日志";

            // 🚨 不是 HTTP 错误时也要兜一层：引擎可能把 .NET 的英文原始异常串带上来
            string friendlyNet = DescribeNetworkRaw(raw);
            if (!string.IsNullOrEmpty(friendlyNet))
                return friendlyNet;

            // 可能是"磁盘空间不足""哈希不符"这类引擎自己写好的中文，
            // 那种已经是人话了，原样用。
            return raw;
        }

        /// <summary>把 .NET 网络层的英文原始异常串翻译成中文。</summary>
        private static string DescribeNetworkRaw(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;

            // 代理本身解析失败要排在普通 DNS 前面（两者文案不同）。
            if (Contains(raw, "ProxyNameResolutionFailure"))
                return "代理服务器无法解析，请检查代理设置";

            // 域名解析
            if (Contains(raw, "未能解析此远程名称")
                || Contains(raw, "remote name could not be resolved")
                || Contains(raw, "NameResolutionFailure")
                || Contains(raw, "HostNotFound")
                || Contains(raw, "不知道这样的主机"))
            {
                return "域名解析失败，请检查网络或代理设置";
            }

            // 连不上 / 被拒
            if (Contains(raw, "无法连接到远程服务器")
                || Contains(raw, "Unable to connect to the remote server")
                || Contains(raw, "积极拒绝")
                || Contains(raw, "actively refused")
                || Contains(raw, "ConnectFailure"))
            {
                return "无法连接下载服务器，请检查网络或代理设置";
            }

            // 超时
            if (Contains(raw, "操作超时")
                || Contains(raw, "operation has timed out")
                || Contains(raw, "请求超时")
                || Contains(raw, "没有正确答复")
                || Contains(raw, "did not properly respond"))
            {
                return "连接下载服务器超时，请稍后重试";
            }

            // TLS / 证书
            if (Contains(raw, "基础连接已经关闭")
                || Contains(raw, "underlying connection was closed")
                || Contains(raw, "SecureChannelFailure")
                || Contains(raw, "TrustFailure"))
            {
                return "与下载服务器的加密连接被中断，请检查网络或代理设置";
            }

            // 被中止 / 取消
            if (Contains(raw, "请求被中止")
                || Contains(raw, "request was aborted"))
            {
                return "下载已中断";
            }

            // 2026-12-28：HttpClient 发送请求失败（用户 1 日志原文）
            if (Contains(raw, "An error occurred while sending the request")
                || Contains(raw, "发送请求时出错"))
            {
                return "网络请求失败（连接被中断或代理不稳定），请检查网络后重试";
            }

            return null;
        }

        private static bool Contains(string raw, string needle)
        {
            return raw.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string DescribeIo(System.IO.IOException ioe)
        {
            // 磁盘满 / 路径非法 / 文件被占用 是下载器最常见三种 I/O 失败
            string m = ioe.Message ?? "";
            if (m.IndexOf("磁盘空间不足", StringComparison.Ordinal) >= 0
                || m.IndexOf("disk space", StringComparison.OrdinalIgnoreCase) >= 0)
                return "磁盘空间不足，请清理后再试";
            if (m.IndexOf("正由另一进程使用", StringComparison.Ordinal) >= 0
                || m.IndexOf("being used by another process", StringComparison.OrdinalIgnoreCase) >= 0)
                return "文件正被其他程序占用，请关闭占用它的程序后重试";
            if (m.IndexOf("文件名", StringComparison.Ordinal) >= 0
                || m.IndexOf("路径", StringComparison.Ordinal) >= 0)
                return "文件路径不合法或太长，请换一个更短的下载目录";
            return "读写文件失败，请检查下载目录是否可写、磁盘是否已满";
        }

        /// <summary>沿 InnerException 链找指定类型（异常的真正原因常被包一层）。</summary>
        private static T FindInner<T>(Exception ex) where T : Exception
        {
            var cur = ex;
            int guard = 0;
            while (cur != null && guard++ < 8)
            {
                var t = cur as T;
                if (t != null) return t;
                cur = cur.InnerException;
            }
            return null;
        }
    }
}
