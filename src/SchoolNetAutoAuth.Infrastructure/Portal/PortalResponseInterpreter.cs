using System.Net;
using System.Text.Json;
using SchoolNetAutoAuth.Core.Authentication;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Core.Contracts;
using SchoolNetAutoAuth.Infrastructure.Automation;

namespace SchoolNetAutoAuth.Infrastructure.Portal;

public enum PortalJudgement
{
    Succeeded,
    /// <summary>门户响应明确表示登录成功，但本地联网状态还需短暂确认。</summary>
    SucceededUnconfirmed,
    CredentialsRejected,
    ExternalActionRequired,
    Failed
}

public sealed record PortalJudgementResult(
    PortalJudgement Kind,
    string ReasonCode,
    ExternalActionKind? ExternalAction = null,
    string? Detail = null);

/// <summary>
/// 把门户响应翻译成认证结论：成功、凭据被拒、需要人工处理、或普通失败。
/// 纯函数，便于用离线响应样本测试。
/// </summary>
public static class PortalResponseInterpreter
{
    public static PortalJudgementResult Judge(
        PortalSuccessRule rule,
        HttpStatusCode status,
        Uri? location,
        string body,
        PortalCredential? credential)
    {
        if (MatchesRule(rule, status, location, body))
            return new(PortalJudgement.Succeeded, "portal_success");

        var detection = ExternalActionClassifier.Classify([body], credential);
        if (detection is not null)
        {
            return new(
                PortalJudgement.ExternalActionRequired,
                detection.Kind == ExternalActionKind.PhoneVerification ? "phone_verification" : "device_limit",
                detection.Kind,
                detection.SafeExcerpt);
        }

        // 门户用 JSON 明确回复成功时以它为准：网络放行通常比响应晚几秒。
        if (LooksLikeSuccessPayload(body))
            return new(PortalJudgement.SucceededUnconfirmed, "portal_success_unconfirmed", Detail: SafePrefix(body));

        if (LooksLikeCredentialRejection(body))
            return new(PortalJudgement.CredentialsRejected, PortalReasonCodes.CredentialsRejected, Detail: SafePrefix(body));

        if (rule.Kind == PortalSuccessKind.ProbeAfterPost && LooksLikeFailurePayload(body))
            return new(PortalJudgement.Failed, PortalReasonCodes.ProtocolFailed, Detail: SafePrefix(body));

        // 兜底：ProbeAfterPost 下 2xx/3xx 视为「门户已受理」，最终由联网探测确认。
        if (rule.Kind == PortalSuccessKind.ProbeAfterPost && (int)status is >= 200 and < 400)
            return new(PortalJudgement.Succeeded, "portal_accepted");

        return new(PortalJudgement.Failed, PortalReasonCodes.ProtocolFailed, Detail: SafePrefix(body));
    }

    private static bool MatchesRule(PortalSuccessRule rule, HttpStatusCode status, Uri? location, string body) =>
        rule.Kind switch
        {
            PortalSuccessKind.Status => rule.ExpectedStatus is { } expected && (int)status == expected,
            PortalSuccessKind.RedirectHost => location is not null
                && string.Equals(location.Host, rule.Expression, StringComparison.OrdinalIgnoreCase),
            PortalSuccessKind.JsonField => JsonFieldMatches(body, rule.Expression),
            // ProbeAfterPost 交给成功标记/兜底受理分别处理，避免把错误响应当成成功。
            PortalSuccessKind.ProbeAfterPost => false,
            _ => false
        };

    private static bool JsonFieldMatches(string body, string? expression)
    {
        if (string.IsNullOrWhiteSpace(body) || string.IsNullOrWhiteSpace(expression)) return false;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!document.RootElement.TryGetProperty(expression, out var value)) return false;
            return value.ValueKind switch
            {
                JsonValueKind.Number => value.TryGetInt32(out var number) && number == 0,
                JsonValueKind.True => true,
                JsonValueKind.String => value.GetString() is "0" or "true" or "success" or "ok",
                _ => false
            };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// ProbeAfterPost 只要求请求被受理，但很多门户会返回 200 + 错误正文。
    /// 这里识别常见的失败标记，把「受理」纠正成「失败」，避免误报「仍无法联网」。
    /// </summary>
    private static bool LooksLikeFailurePayload(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        var normalized = body.ToLowerInvariant();
        string[] markers =
        [
            "失败", "错误", "不存在", "已过期", "无效",
            "\"success\":false", "\"code\":-", "\"code\":  -", "\"result\":false", "\"error\"", "invalid", "failed", "denied"
        ];
        return markers.Any(marker => normalized.Contains(marker, StringComparison.Ordinal));
    }

    /// <summary>
    /// 识别门户自己给出的成功标记：Result/code/success 字段或「成功」字样。
    /// 这类响应的权威性高于本地复探，避免「已登录却判失败」。
    /// </summary>
    private static bool LooksLikeSuccessPayload(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        var normalized = body.ToLowerInvariant();
        string[] markers =
        [
            "\"result\":true", "\"result\": true", "\"result\":1", "\"result\": 1",
            "\"success\":true", "\"success\": true",
            "\"code\":0", "\"code\": 0", "\"ret\":0", "\"ret\": 0",
            "身份验证成功", "认证成功", "登录成功"
        ];
        return markers.Any(marker => normalized.Contains(marker, StringComparison.Ordinal));
    }

    private static bool LooksLikeCredentialRejection(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        var normalized = body.ToLowerInvariant();
        var hasPasswordWord = normalized.Contains("密码", StringComparison.Ordinal)
            || normalized.Contains("password", StringComparison.Ordinal);
        var hasFailureWord = normalized.Contains("错误", StringComparison.Ordinal)
            || normalized.Contains("失败", StringComparison.Ordinal)
            || normalized.Contains("error", StringComparison.Ordinal)
            || normalized.Contains("invalid", StringComparison.Ordinal);
        return hasPasswordWord && hasFailureWord;
    }

    private static string SafePrefix(string body)
    {
        var collapsed = string.Join(' ', body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed[..Math.Min(200, collapsed.Length)];
    }
}
