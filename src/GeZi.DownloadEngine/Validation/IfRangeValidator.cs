// GeZi - 鸽子下载器

using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using GeZi.DownloadEngine.Transport;

namespace GeZi.DownloadEngine.Validation;

/// <summary>基于 HTTP 条件请求（If-Range）与内容哈希的校验器。</summary>
public sealed class IfRangeValidator : IContentValidator
{
    /// <summary>无状态单例。</summary>
    public static readonly IfRangeValidator Instance = new IfRangeValidator();

    private const int HashBufferSize = 1024 * 1024;

    public string Name => "if-range";

    public string Capture(ChunkResponse response)
    {
        if (response == null)
        {
            return "";
        }

        // ETag 优先：它比 Last-Modified 精确（后者只有秒级粒度，同一秒内两次修改无法区分）
        string etag = response.ETag;
        if (!string.IsNullOrEmpty(etag) && !IsWeakEtag(etag))
        {
            return etag;
        }

        string lastModified = response.LastModified;
        if (!string.IsNullOrEmpty(lastModified))
        {
            return lastModified;
        }

        return "";
    }

    public void Guard(ChunkRequest request, string validator)
    {
        if (request == null || string.IsNullOrEmpty(validator))
        {
            return;
        }

        // 调用方通过 RequestConfiguration.Headers["If-Range"] 显式指定时以它为准，
        // 我们只在没有显式值时补上探测阶段捕获的标识。
        if (!string.IsNullOrEmpty(request.IfRange))
        {
            return;
        }

        request.IfRange = validator;
    }

    public ChunkGuardResult GuardChunk(ChunkRequest request, ChunkResponse response)
    {
        if (request == null || response == null)
        {
            return ChunkGuardResult.Ok;
        }

        bool isRangeRequest = request.End >= request.Start && request.End >= 0;

        // 服务端忽略 Range 回了 200：只有在「本来要区间」的时候才是问题。
        // 单连接整文件下载（End < Start）回 200 是正常的。
        if (isRangeRequest && response.StatusCode == 200)
        {
            return ChunkGuardResult.ResourceChanged;
        }

        if (response.StatusCode == 206)
        {
            // 2026-12-28：206 必须带 Content-Range，且起点/总长要能对上；缺头或不符一律拒绝写入，交给上层重试/换链。
            if (response.ContentRangeStart < 0)
            {
                return ChunkGuardResult.StartMismatch;
            }
            if (response.ContentRangeStart != request.Start)
            {
                return ChunkGuardResult.StartMismatch;
            }
            if (request.End >= request.Start && response.ContentRangeTotal > 0
                && response.ContentRangeTotal <= request.End)
            {
                return ChunkGuardResult.StartMismatch;
            }
        }

        return ChunkGuardResult.Ok;
    }

    public Task<VerifyOutcome> VerifyAsync(string path, HashExpectation expect, CancellationToken cancel)
    {
        // ⚠️ 长度也算「有期望」：只给了期望长度、没给哈希时，仍然要跑一遍长度核对。
        if (expect == null || (expect.IsEmpty && expect.ExpectedLength <= 0))
        {
            return Task.FromResult(VerifyOutcome.Skip("未校验（接口未提供哈希）"));
        }

        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return Task.FromResult(VerifyOutcome.Fail("", "待校验文件不存在：" + path));
        }

        return Task.Run(() => VerifyCore(path, expect, cancel), cancel);
    }

    private static VerifyOutcome VerifyCore(string path, HashExpectation expect, CancellationToken cancel)
    {
        // 🚨🚨 2026-12：判定全部收敛到 <see cref="VerifyDecision.Decide"/>。
        var facts = new VerifyFacts
        {
            FileExists = true,
            ActualLength = TryGetLength(path),
            ExpectedLength = expect != null ? expect.ExpectedLength : 0,
        };

        // 长度不符是硬事实：先判掉，省掉白算一遍全量哈希（大文件要上百秒）。
        if (facts.ExpectedLength > 0 && facts.ActualLength >= 0
            && facts.ActualLength != facts.ExpectedLength)
        {
            return VerifyDecision.Decide(facts);
        }

        // 🚨🚨 2026-11-14 改：**多算法全试，不再「取第一个非空的就算」**。
        if (!string.IsNullOrEmpty(expect.Sha256)) facts.Probes.Add(new HashProbe { Algorithm = "SHA-256", Expected = expect.Sha256 });
        if (!string.IsNullOrEmpty(expect.Sha1)) facts.Probes.Add(new HashProbe { Algorithm = "SHA-1", Expected = expect.Sha1 });
        if (!string.IsNullOrEmpty(expect.Md5)) facts.Probes.Add(new HashProbe { Algorithm = "MD5", Expected = expect.Md5 });

        foreach (HashProbe probe in facts.Probes)
        {
            cancel.ThrowIfCancellationRequested();

            try
            {
                using (var hash = CreateHash(probe.Algorithm))
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, HashBufferSize, FileOptions.SequentialScan))
                {
                    // 2026-12-28：分块计算并响应取消，避免大文件全量哈希卡在 99% 无法超时/取消。
                    byte[] buf = new byte[HashBufferSize];
                    int n;
                    while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                    {
                        cancel.ThrowIfCancellationRequested();
                        hash.TransformBlock(buf, 0, n, null, 0);
                    }
                    hash.TransformFinalBlock(new byte[0], 0, 0);
                    probe.Actual = ToHex(hash.Hash);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 注意这里**只记原因，不写 Actual** —— VerifyDecision 据此把
                probe.Actual = null;
                probe.Error = ex.Message;
                continue;
            }

            cancel.ThrowIfCancellationRequested();

            if (probe.Matched)
            {
                // 首选算法就过、且前面没有失败记录 → 直接收敛（不必再算剩下的算法）。
                // 其余情况留给 Decide 决定文案（它知道是第几个算法救回来的）。
                if (ReferenceEquals(probe, facts.Probes[0]))
                {
                    return VerifyDecision.Decide(facts);
                }
                break;
            }
        }

        return VerifyDecision.Decide(facts);
    }

    /// <summary>读文件长度；读不到返回 -1（判定时按「长度未知」处理，不误判）。</summary>
    private static long TryGetLength(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : -1;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>创建哈希实例。 🚨 2026-11-14：**必须用 CryptoServiceProvider 系列，不能用 SHA256.Create()**。</summary>
    private static HashAlgorithm CreateHash(string algorithm)
    {
        switch (algorithm)
        {
            case "SHA-256":
                return new SHA256CryptoServiceProvider();
            case "SHA-1":
                return new SHA1CryptoServiceProvider();
            default:
                return new MD5CryptoServiceProvider();
        }
    }

    private static bool IsWeakEtag(string etag)
    {
        if (string.IsNullOrEmpty(etag))
        {
            return false;
        }

        string trimmed = etag.TrimStart();
        return trimmed.StartsWith("W/", StringComparison.OrdinalIgnoreCase);
    }

    private static string ToHex(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0)
        {
            return "";
        }

        var chars = new char[bytes.Length * 2];
        const string digits = "0123456789abcdef";
        for (int i = 0; i < bytes.Length; i++)
        {
            chars[i * 2] = digits[bytes[i] >> 4];
            chars[i * 2 + 1] = digits[bytes[i] & 0x0F];
        }

        return new string(chars);
    }
}
