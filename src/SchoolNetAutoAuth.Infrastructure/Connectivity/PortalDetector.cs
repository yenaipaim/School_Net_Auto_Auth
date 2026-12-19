using System.Text.RegularExpressions;

namespace SchoolNetAutoAuth.Infrastructure.Connectivity;

/// <summary>一次门户探测的原始结果。Source 仅用于排查，不参与判定。</summary>
public sealed record PortalProbeResponse(int StatusCode, string? Location, string? Body, string Source);

/// <summary>探测结论：命中的认证入口、是否本来就已联网、以及原因码。</summary>
public sealed record PortalDetectionResult(Uri? PortalUri, bool AlreadyOnline, string Reason);

/// <summary>
/// 从多个联通性探测响应里找出认证入口。
/// 校园网的常见形态：302 跳到门户、200 但正文被替换成门户页（含 meta refresh / location 跳转）、
/// 或 511 需要认证。纯函数，便于离线测试。
/// </summary>
public static partial class PortalDetector
{
    /// <summary>探测地址本身的主机，不能当成认证入口。</summary>
    private static readonly string[] ProbeHosts =
    [
        "msftconnecttest.com", "msftncsi.com", "gstatic.com", "google.com", "apple.com", "googleapis.com"
    ];

    public static PortalDetectionResult Detect(IReadOnlyList<PortalProbeResponse> responses)
    {
        if (responses is null || responses.Count == 0) return new(null, false, "no_response");

        var candidates = new List<Uri>();
        var onlineSignals = 0;

        foreach (var response in responses)
        {
            if (!string.IsNullOrWhiteSpace(response.Location)
                && Uri.TryCreate(response.Location, UriKind.Absolute, out var redirect)
                && IsHttp(redirect))
            {
                candidates.Add(redirect);
                continue;
            }

            if (response.StatusCode is >= 200 and < 300)
            {
                if (LooksLikeConnectivityCheck(response.Body))
                {
                    onlineSignals++;
                    continue;
                }

                candidates.AddRange(ExtractFromBody(response.Body));
            }
            else if (response.StatusCode == 511)
            {
                candidates.AddRange(ExtractFromBody(response.Body));
            }
        }

        var selected = candidates
            .Where(IsHttp)
            .Where(uri => !ProbeHosts.Any(host => uri.Host.Contains(host, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(Score)
            .FirstOrDefault();

        if (selected is not null) return new(selected, false, "portal_detected");
        if (onlineSignals > 0) return new(null, true, "already_online");
        return new(null, false, "not_detected");
    }

    private static bool IsHttp(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;

    /// <summary>优先选「像登录页」的地址：含 portal/login/auth、主机是裸 IP、路径短。</summary>
    private static int Score(Uri uri)
    {
        var score = 0;
        var text = uri.AbsoluteUri;
        if (text.Contains("portal", StringComparison.OrdinalIgnoreCase)) score += 3;
        if (text.Contains("login", StringComparison.OrdinalIgnoreCase)) score += 3;
        if (text.Contains("auth", StringComparison.OrdinalIgnoreCase)) score += 2;
        if (System.Net.IPAddress.TryParse(uri.Host, out _)) score += 2;
        if (uri.AbsolutePath.Length <= 1) score += 1;
        return score;
    }

    /// <summary>正文是否就是联通性检查的正常应答（说明当前已联网）。</summary>
    private static bool LooksLikeConnectivityCheck(string? body)
    {
        if (body is null) return true;
        var trimmed = body.Trim();
        if (trimmed.Length == 0) return true;
        if (trimmed.Contains("Microsoft Connect Test", StringComparison.OrdinalIgnoreCase)) return true;
        return trimmed.Length < 64 && trimmed.Contains("Success", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<Uri> ExtractFromBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) yield break;
        var sample = body.Length > 32768 ? body[..32768] : body;

        foreach (Match match in MetaRefreshRegex().Matches(sample))
            if (TryCreate(match.Groups["url"].Value)) yield return new Uri(match.Groups["url"].Value);

        foreach (Match match in ScriptLocationRegex().Matches(sample))
            if (TryCreate(match.Groups["url"].Value)) yield return new Uri(match.Groups["url"].Value);

        foreach (Match match in FormActionRegex().Matches(sample))
            if (TryCreate(match.Groups["url"].Value)) yield return new Uri(match.Groups["url"].Value);

        foreach (Match match in BareUrlRegex().Matches(sample))
            if (TryCreate(match.Value)) yield return new Uri(match.Value.TrimEnd('.', ',', ')', ';'));
    }

    private static bool TryCreate(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
        && IsHttp(uri);

    [GeneratedRegex(@"(?i)<meta[^>]+http-equiv\s*=\s*[""']?refresh[""']?[^>]+content\s*=\s*[""'][^""']*url=(?<url>[^""'>;]+)", RegexOptions.CultureInvariant)]
    private static partial Regex MetaRefreshRegex();

    [GeneratedRegex(@"(?i)(?:window\.)?location(?:\.href)?\s*=\s*[""'](?<url>https?://[^""']+)[""']", RegexOptions.CultureInvariant)]
    private static partial Regex ScriptLocationRegex();

    [GeneratedRegex(@"(?i)<form[^>]+action\s*=\s*[""'](?<url>https?://[^""']+)[""']", RegexOptions.CultureInvariant)]
    private static partial Regex FormActionRegex();

    [GeneratedRegex(@"https?://[^\s""'<>]+", RegexOptions.CultureInvariant)]
    private static partial Regex BareUrlRegex();
}
