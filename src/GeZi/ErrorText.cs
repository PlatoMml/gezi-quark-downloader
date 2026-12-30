// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.ComponentModel;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using GeZi.Core.Api;

namespace GeZi
{
    /// <summary>把技术异常翻译成用户能看懂的中文。</summary>
    internal static class ErrorText
    {
        private const string UnknownReason = "程序内部错误（已记录日志），请重启后再试";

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
            if (ex is OperationCanceledException || ex is TimeoutException
                || FindInner<OperationCanceledException>(ex) != null
                || FindInner<TimeoutException>(ex) != null)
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

            var auth = ex as AuthenticationException ?? FindInner<AuthenticationException>(ex);
            if (auth != null)
                return "加密连接握手失败，请检查网络环境";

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

            // HttpClient 的异常常把真正原因包在 InnerException 里；先于 IOException 处理，
            // 避免把「连接被重置」误判成「读写文件失败」。
            var hre = ex as HttpRequestException ?? FindInner<HttpRequestException>(ex);
            if (hre != null)
            {
                var inner = hre.InnerException;
                if (inner != null && !ReferenceEquals(inner, ex)
                    && (inner is WebException || inner is SocketException
                        || inner is AuthenticationException
                        || inner is OperationCanceledException || inner is TimeoutException))
                {
                    string innerReason = Describe(inner);
                    if (innerReason != UnknownReason) return innerReason;
                }
                return "网络请求失败（连接被中断或代理不稳定），请检查网络后重试";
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
            if (io != null)
                return "当前状态不允许这个操作，请重试";

            var w32 = ex as Win32Exception ?? FindInner<Win32Exception>(ex);
            if (w32 != null)
                return "系统拒绝了操作（可能是权限不足、杀软/受控文件夹访问拦截，或程序放在受管目录里被限制）";

            var com = ex as COMException ?? FindInner<COMException>(ex);
            if (com != null)
                return "系统组件调用失败（可能是资源管理器/剪贴板被占用），请稍后重试";

            if (ex.GetType().Name == "XamlParseException")
                return "界面资源加载失败，请重新解压完整安装包后再试";

            return UnknownReason;
        }

        /// <summary>是否为真正无法归因的内部异常（只有这种情况才显示「内部错误」）。</summary>
        public static bool IsUnknown(Exception ex)
        {
            return ex == null || Describe(ex) == UnknownReason;
        }

        /// <summary>2026-12-28：网盘取链业务异常 → 用户能行动的中文原因（不暴露服务端原文）。</summary>
        private static string DescribeQuarkApi(QuarkApiException q)
        {
            if (q is PasscodeRequiredException)
                return "该分享需要提取码，请输入提取码后重试";

            string m = q.Message ?? "";

            // 迅雷：分享文件超过免费账号转存大小限制（HTTP 400 + share_upgrade_to_vip_super_size）。
            if (Contains(m, "share_upgrade_to_vip_super_size")
                || Contains(m, "upgrade_to_vip_super_size")
                || Contains(m, "vip_super_size"))
                return "该文件超过迅雷免费账号的转存大小限制，需要开通超级会员才能转存下载";

            // 迅雷：拒绝转存自己的分享（HTTP 400 + file_restore_own / error_code 9）。
            if (Contains(m, "file_restore_own"))
                return "这是你自己的迅雷分享文件，无需转存，可直接取直链";

            if (Contains(m, "device not match") || Contains(m, "device_not_match"))
                return "设备校验失败，请重新登录迅雷账号后重试";

            if (Contains(m, "转存后未返回文件 ID"))
                return "迅雷转存后没有返回文件 ID，可能是转存未成功或账号空间不足；请检查空间/登录态后重试";

            if (Contains(m, "取直链失败：文件 ID 为空"))
                return "迅雷没有返回文件 ID，无法取直链；请重新登录或稍后重试";

            if (m.IndexOf('「') >= 0 && Contains(m, "未返回直链"))
                return "迅雷没有返回下载直链，可能是文件受限或账号权限不足；请稍后重试或换其他网盘下载";

            if (Contains(m, "file_invisible") || Contains(m, "文件不可见") || Contains(m, "INVISIBLE_FILE"))
                return "文件在网盘里不可见（可能转存未完成、分享文件被删除/移动、账号空间不足或风控限制）。请检查账号空间/重新登录/稍后重试/换分享";
            if (Contains(m, "空间不足") || Contains(m, "容量不足") || Contains(m, "空间已满")
                || Contains(m, "容量已满") || Contains(m, "容量") || Contains(m, "超出容量")
                || Contains(m, "超出空间") || Contains(m, "quota") || Contains(m, "storage full")
                || Contains(m, "storage is full") || Contains(m, "capacity")
                || Contains(m, "not enough space") || Contains(m, "space limit")
                || Contains(m, "no space") || Contains(m, "disk full")
                || Contains(m, "insufficient storage") || Contains(m, "insufficient space")
                || Contains(m, "insufficient quota") || Contains(m, "insufficient capacity"))
                return "网盘空间不足，请清理空间或改用免转存";
            if (Contains(m, "captcha") || Contains(m, "风控") || Contains(m, "验证码") || Contains(m, "人机验证"))
                return "账号触发风控或验证码校验失败，请重新登录/稍后重试";
            if (q.HttpStatus == 401 || q.HttpStatus == 403
                || Contains(m, "HTTP 401") || Contains(m, "HTTP 403")
                || Contains(m, "未登录") || Contains(m, "登录已失效") || Contains(m, "登录态失效")
                || Contains(m, "会话已过期") || Contains(m, "unauthorized")
                || Contains(m, "没有权限") || Contains(m, "无权限") || Contains(m, "forbidden"))
                return "登录已失效或没有权限，请重新登录后重试";
            if (q.HttpStatus == 404 || Contains(m, "HTTP 404")
                || Contains(m, "文件不存在") || Contains(m, "文件已删除") || Contains(m, "file_not_found"))
                return "文件在服务器上找不到了（可能已被删除或移动）";
            if (q.HttpStatus == 429 || Contains(m, "HTTP 429")
                || Contains(m, "限流") || Contains(m, "too many requests"))
                return "请求太频繁被服务器限流，请稍等一会儿再试";
            if ((q.HttpStatus.HasValue && q.HttpStatus.Value >= 500) || Contains(m, "HTTP 5")
                || Contains(m, "service unavailable") || Contains(m, "bad gateway") || Contains(m, "gateway timeout"))
                return "服务器暂时不可用（服务端故障或限流），请稍后重试";

            string known = KnownProviderMessage(m);
            if (!string.IsNullOrEmpty(known)) return known;

            if (Contains(m, "share_not_found") || Contains(m, "share_expired") || Contains(m, "share_canceled")
                || Contains(m, "ShareNotFound") || Contains(m, "ShareExpired") || Contains(m, "ShareCanceled")
                || Contains(m, "分享不存在") || Contains(m, "分享已失效") || Contains(m, "分享已取消"))
                return "分享不存在或已失效，请检查分享链接";
            if (Contains(m, "提取码错误") || Contains(m, "提取码不正确") || Contains(m, "访问码错误")
                || Contains(m, "access code"))
                return "提取码错误，请检查后重试";
            if (Contains(m, "HTTP 4") || Contains(m, "bad request") || Contains(m, "请求参数"))
                return "服务器拒绝了这次请求（可能是登录态失效、分享已失效或文件受限），请重新登录或稍后重试";

            if (IsSafeUserMessage(m)) return TrimEndPunctuation(m);

            return "未能识别具体原因（已记录日志），请检查账号登录态/空间后重试";
        }

        /// <summary>带技术尾巴的常见业务错误 → 去掉原始响应，只留可行动的原因。</summary>
        private static string KnownProviderMessage(string m)
        {
            if (Contains(m, "刷新登录态失败")) return "阿里云盘登录态失效，请重新登录";
            if (Contains(m, "设备签名失败")) return "阿里云盘设备校验失败，请重新登录";
            if (Contains(m, "设备会话创建失败")) return "阿里云盘登录会话创建失败，请重新登录";
            if (Contains(m, "获取分享凭证失败")) return "阿里云盘分享凭证获取失败，请检查分享链接/提取码或重新登录";
            if (Contains(m, "批量接口没有返回")) return "阿里云盘批量接口返回异常，请稍后重试";
            if (Contains(m, "阿里异步任务失败")) return "阿里云盘转存任务失败，请稍后重试";
            if (Contains(m, "阿里没有取到 drive_id")) return "阿里云盘没有取到 drive_id，请重新登录后重试";
            if (Contains(m, "阿里创建中转文件夹失败") || Contains(m, "阿里无法创建 GeZi 中转文件夹"))
                return "阿里云盘创建中转文件夹失败，请检查登录态/空间后重试";
            if (Contains(m, "阿里建临时目录失败")) return "阿里云盘创建中转目录失败，请检查登录态/空间后重试";
            if (Contains(m, "阿里转存没成功")) return "阿里云盘转存未成功，请检查分享文件/账号空间后重试";
            if (Contains(m, "阿里转存异常")) return "阿里云盘转存异常，请稍后重试";
            if (Contains(m, "阿里云盘接口返回")) return "阿里云盘接口返回异常，请稍后重试";
            if (Contains(m, "阿里转存任务长时间未完成")) return "阿里云盘转存任务超时，请稍后重试";
            if (Contains(m, "阿里云盘分享 ID 为空")) return "阿里云盘分享链接无效，请重新解析分享";
            if (Contains(m, "读取分享失败")) return "迅雷分享读取失败，请检查分享链接/提取码或稍后重试";
            if (Contains(m, "列目录失败")) return "迅雷云盘目录读取失败，请稍后重试或重新登录";
            if (Contains(m, "创建临时转存目录失败")) return "迅雷云盘创建中转目录失败，请检查登录态/空间后重试";
            if (Contains(m, "迅雷云盘接口返回无法解析")) return "迅雷云盘接口返回异常，请稍后重试";
            if (Contains(m, "登录服务暂不可用")) return "迅雷登录服务暂不可用，请稍后重试";
            if (Contains(m, "登录请求失败")) return "迅雷登录请求失败，请稍后重试";
            if (Contains(m, "登录响应无法解析")) return "迅雷登录响应异常，请稍后重试";
            if (Contains(m, "115 请求未成功")) return "115 网盘请求失败，请稍后重试或重新登录";
            if (Contains(m, "115 提取码错误")) return "115 提取码错误或缺失，请检查后重试";
            if (Contains(m, "115 返回了验证页面")) return "115 需要完成网页验证，请在网页登录中完成验证后重试";
            if (Contains(m, "115 请求被重定向")) return "115 请求被重定向，请稍后重试";
            if (Contains(m, "115 文件或分享已失效")) return "115 文件或分享已失效，请刷新或重新获取分享链接";
            if (Contains(m, "115 请求受限")) return "115 请求受限，请稍后重试或在官方网页完成验证";
            if (Contains(m, "115 未返回可用下载地址")) return "115 没有返回可用下载地址，请检查官方网页中的下载权限";
            if (Contains(m, "115 未返回下载信息")) return "115 没有返回下载信息，请稍后重试";
            if (Contains(m, "115 下载标识缺失")) return "115 下载标识缺失，请刷新文件列表后重试";
            if (Contains(m, "115 创建临时文件夹失败") || Contains(m, "115 无法创建 GeZi 中转文件夹"))
                return "115 创建中转文件夹失败，请稍后重试";
            if (Contains(m, "115 转存未确认文件")) return "115 转存未确认文件，请稍后重试";
            if (Contains(m, "UC 接口返回了无法解析")) return "UC 网盘接口返回异常，请稍后重试";
            if (Contains(m, "UC 失败")) return "UC 网盘请求失败，请稍后重试或重新登录";
            if (Contains(m, "网络请求失败")) return "网络请求失败，请检查网络或代理设置";
            if (Contains(m, "请求超时")) return "请求超时，请稍后重试";
            if (Contains(m, "请求已取消")) return "请求已取消，请重试";
            if (Contains(m, "分享引用为空")) return "分享链接无效，请重新解析分享";
            if (Contains(m, "分享链接无效或提取码错误")) return "分享链接无效或提取码错误，请检查后重试";
            if (Contains(m, "账号未实名无法分享")) return "账号未实名，无法分享；请前往网盘官方完成实名";
            if (Contains(m, "转存接口未返回任务ID")) return "夸克转存接口未返回任务 ID，请稍后重试";
            if (Contains(m, "创建文件夹失败") || Contains(m, "无法创建中转文件夹"))
                return "创建中转文件夹失败，请检查登录态/空间后重试";
            if (Contains(m, "获取直链失败") || Contains(m, "获取分享直链失败") || Contains(m, "获取 UC 分享直链失败"))
                return "没有取到下载直链，请稍后重试或重新登录";
            if (Contains(m, "夸克客户端未就绪")) return "夸克客户端未就绪，请重新登录";
            if (Contains(m, "分享响应无法解析")) return "139 分享响应异常，请稍后重试或重新解析分享";
            if (Contains(m, "139 转存后未返回下载地址")) return "139 云盘转存后没有返回下载地址，请稍后重试";
            if (Contains(m, "139 转存任务超时或未返回文件 ID")) return "139 云盘转存超时或未返回文件 ID，请稍后重试";
            if (Contains(m, "139 转存未确认文件")) return "139 云盘转存未确认文件，请稍后重试";
            if (Contains(m, "139 临时目录创建失败")) return "139 云盘创建中转目录失败，请稍后重试";
            if (Contains(m, "139 转存未返回任务 ID")) return "139 云盘转存未返回任务 ID，请稍后重试";
            if (Contains(m, "139 转存任务失败")) return "139 云盘转存任务失败，请稍后重试";
            if (Contains(m, "139 部分文件转存失败")) return "139 云盘部分文件转存失败，请稍后重试";
            if (Contains(m, "分享未返回直链")) return "139 云盘分享未返回直链，请稍后重试";
            if (Contains(m, "未返回下载地址")) return "139 云盘没有返回下载地址，请稍后重试";
            if (Contains(m, "异步任务失败")) return "139 云盘转存任务失败，请稍后重试";
            if (Contains(m, "异步任务超时未完成")) return "139 云盘转存任务超时，请稍后重试";
            if (Contains(m, "天翼批量任务部分失败")) return "天翼云盘部分文件转存失败，请稍后重试";
            if (Contains(m, "天翼批量任务失败")) return "天翼云盘转存任务失败，请稍后重试";
            if (Contains(m, "天翼响应不是 JSON")) return "天翼云盘接口返回异常，请稍后重试";
            if (Contains(m, "天翼分享未返回 shareId")) return "天翼云盘分享未返回 shareId，可能缺少访问码；请检查提取码";
            if (Contains(m, "天翼转存副本未就绪")) return "天翼云盘转存副本未就绪，请稍后重试";
            if (Contains(m, "天翼未返回 taskId")) return "天翼云盘转存未返回任务 ID，请稍后重试";
            if (Contains(m, "天翼未返回直链")) return "天翼云盘没有返回下载直链，请稍后重试或换其他网盘下载";
            if (Contains(m, "天翼临时目录创建失败")) return "天翼云盘创建中转目录失败，请稍后重试";
            if (Contains(m, "天翼目标目录有同名文件")) return "天翼云盘目标目录有同名文件，请清理后重试";
            if (Contains(m, "PikPak 分享打不开")) return "PikPak 分享打不开，请检查分享链接/提取码";
            if (Contains(m, "PikPak 转存失败")) return "PikPak 转存失败，请稍后重试或检查空间";
            if (Contains(m, "PikPak 转存任务超时")) return "PikPak 转存超时，请稍后重试";
            if (Contains(m, "PikPak 转存副本未就绪")) return "PikPak 转存副本未就绪，请稍后重试";
            if (Contains(m, "PikPak 未返回直链")) return "PikPak 没有返回下载直链，请稍后重试或换其他网盘下载";
            if (Contains(m, "PikPak 临时目录创建失败")) return "PikPak 创建中转目录失败，请稍后重试";
            if (Contains(m, "PikPak 未选中可转存的文件")) return "PikPak 没有可转存的文件，请重新选择";
            if (Contains(m, "PikPak 未返回 refresh_token")) return "PikPak 登录态失效，请重新登录";
            if (Contains(m, "PikPak 校验失败")) return "PikPak 登录校验失败，请重新登录";
            if (Contains(m, "转存任务超时")) return "转存任务超时，请稍后重试";
            if (Contains(m, "转存任务失败")) return "转存任务失败，请检查分享文件/账号空间后重试";
            if (Contains(m, "阿里批量操作失败")) return "阿里云盘批量操作失败，请稍后重试";
            return null;
        }

        /// <summary>判断业务异常文案是否已经是干净的中文说明（不含 JSON/HTTP/错误码等原始响应）。</summary>
        private static bool IsSafeUserMessage(string m)
        {
            if (string.IsNullOrEmpty(m)) return false;
            string s = m.Trim();
            if (s.Length < 4 || s.Length > 160) return false;
            if (s.IndexOf('{') >= 0 || s.IndexOf('}') >= 0 || s.IndexOf('"') >= 0 || s.IndexOf('\\') >= 0)
                return false;
            if (s.IndexOf('=') >= 0) return false;
            if (Contains(s, "HTTP ") || Contains(s, "error_code") || Contains(s, "error")
                || Contains(s, "code=") || Contains(s, "errno") || Contains(s, "status")
                || Contains(s, "reason") || Contains(s, "detail") || Contains(s, "trace")
                || Contains(s, "request") || Contains(s, "Exception") || Contains(s, " at ")
                || Contains(s, "接口返回") || Contains(s, "无法解析")
                || Contains(s, "未返回任务ID") || Contains(s, "未返回 id") || Contains(s, "未返回目录ID"))
                return false;
            foreach (char c in s)
            {
                if (c >= 0x4E00 && c <= 0x9FFF) return true;
            }
            return false;
        }

        private static string TrimEndPunctuation(string s)
        {
            return (s ?? "").Trim().TrimEnd('。', '.', ' ');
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
            if (m.IndexOf("transport connection", StringComparison.OrdinalIgnoreCase) >= 0
                || m.IndexOf("远程主机", StringComparison.Ordinal) >= 0
                || m.IndexOf("强迫关闭", StringComparison.Ordinal) >= 0
                || m.IndexOf("connection was closed", StringComparison.OrdinalIgnoreCase) >= 0
                || m.IndexOf("connection reset", StringComparison.OrdinalIgnoreCase) >= 0)
                return "网络连接被中断，请检查网络或代理设置后重试";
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
