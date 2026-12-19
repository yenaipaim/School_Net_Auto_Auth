using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using SchoolNetAutoAuth.Core.Configuration;

namespace SchoolNetAutoAuth.Infrastructure.Portal;

/// <summary>
/// 从录制期观察到的网络交换里提炼直连协议。
/// 支持三种常见提交形态：POST 表单、POST JSON、GET 查询串（2.2.2.2 类 ePortal 常用）。
/// 安全约束：不保存密码原文、会话令牌、IP/MAC 等环境值——凭据字段只记来源，
/// 其余字段按“运行期从页面提取”处理，只有短常量才会被固化。
/// </summary>
public static partial class PortalProfileCapturer
{
    private const string UnknownEncryptor = "unknown";

    public static PortalProfile? TryBuild(IReadOnlyList<ObservedExchange> exchanges) =>
        TryBuild(exchanges, out _);

    /// <summary>
    /// 提炼协议；失败时通过 <paramref name="skipReason"/> 给出原因，便于录制结束后写日志排查。
    /// </summary>
    public static PortalProfile? TryBuild(IReadOnlyList<ObservedExchange> exchanges, out string? skipReason)
    {
        skipReason = null;
        if (exchanges is null || exchanges.Count == 0)
        {
            skipReason = "no_exchanges";
            return null;
        }

        var candidate = FindCandidate(exchanges);
        if (candidate is null)
        {
            skipReason = "no_credential_submission";
            return null;
        }

        if (!Uri.TryCreate(candidate.Exchange.Url, UriKind.Absolute, out var observedUri))
        {
            skipReason = "login_uri_invalid";
            return null;
        }

        var fields = new List<PortalField>(candidate.Pairs.Count);
        var encrypted = false;
        foreach (var (name, value) in candidate.Pairs)
        {
            if (IsPasswordName(name))
            {
                // 长哈希说明门户做了前端加密；算法未确认前标记待确认，运行期会明确失败并回落浏览器。
                if (LooksEncrypted(value))
                {
                    encrypted = true;
                    fields.Add(new PortalField(name, PortalValueSource.Password, EncryptorId: UnknownEncryptor));
                }
                else
                {
                    fields.Add(new PortalField(name, PortalValueSource.Password));
                }
                continue;
            }

            if (IsEnvironmentName(name))
            {
                fields.Add(new PortalField(name, PortalValueSource.Extracted));
                continue;
            }

            if (IsUsernameName(name))
            {
                fields.Add(new PortalField(name, PortalValueSource.Username));
                continue;
            }

            fields.Add(LooksSafelyConstant(value)
                ? new PortalField(name, PortalValueSource.Constant, value)
                : new PortalField(name, PortalValueSource.Extracted));
        }

        var loginUri = StripQuery(observedUri);
        return new PortalProfile(
            PortalProfile.CurrentVersion,
            encrypted ? PortalProtocol.HttpEncrypted : PortalProtocol.HttpForm,
            loginUri,
            candidate.Method,
            candidate.BodyFormat,
            fields,
            BuildSuccessRule(candidate.Exchange),
            encrypted ? new PortalCrypto(UnknownEncryptor) : null,
            BuildWarmupUris(exchanges, loginUri),
            NeedsReview: encrypted,
            CollectFollowUps(exchanges, candidate.Exchange, loginUri));
    }

    private sealed record Candidate(
        ObservedExchange Exchange,
        string Method,
        PortalBodyFormat BodyFormat,
        IReadOnlyList<KeyValuePair<string, string>> Pairs,
        int Score);

    private static Candidate? FindCandidate(IReadOnlyList<ObservedExchange> exchanges)
    {
        var candidates = new List<Candidate>();
        foreach (var exchange in exchanges)
        {
            if (string.Equals(exchange.Method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                var contentType = exchange.ContentType ?? string.Empty;
                if (contentType.Contains("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)
                    && exchange.PostData is { Length: > 0 })
                {
                    var pairs = ParseForm(exchange.PostData);
                    if (ContainsPassword(pairs))
                        candidates.Add(new(exchange, "POST", PortalBodyFormat.FormUrlEncoded, pairs, Score(exchange, pairs)));
                }
                else if (contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase)
                    && exchange.PostData is { Length: > 0 })
                {
                    var pairs = ParseJson(exchange.PostData);
                    if (ContainsPassword(pairs))
                        candidates.Add(new(exchange, "POST", PortalBodyFormat.Json, pairs, Score(exchange, pairs)));
                }
            }
            else if (string.Equals(exchange.Method, "GET", StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(exchange.Url, UriKind.Absolute, out var uri)
                && uri.Query.Length > 1)
            {
                var pairs = ParseQuery(uri);
                if (ContainsPassword(pairs))
                    candidates.Add(new(exchange, "GET", PortalBodyFormat.FormUrlEncoded, pairs, Score(exchange, pairs)));
            }
        }

        return candidates.OrderByDescending(candidate => candidate.Score).FirstOrDefault();
    }

    private static int Score(ObservedExchange exchange, IReadOnlyList<KeyValuePair<string, string>> pairs)
    {
        var score = 0;
        if (IsPageLoginUrl(exchange.Url)) score += 2;
        if (pairs.Any(pair => IsPasswordName(pair.Key))) score += 3;
        if (pairs.Any(pair => IsUsernameName(pair.Key))) score += 2;
        if (string.Equals(exchange.Method, "POST", StringComparison.OrdinalIgnoreCase)) score += 1;
        return score;
    }

    private static bool ContainsPassword(IReadOnlyList<KeyValuePair<string, string>> pairs) =>
        pairs.Any(pair => IsPasswordName(pair.Key));

    private static bool IsPageLoginUrl(string url) =>
        url.Contains("login", StringComparison.OrdinalIgnoreCase)
        || url.Contains("auth", StringComparison.OrdinalIgnoreCase)
        || url.Contains("portal", StringComparison.OrdinalIgnoreCase);

    /// <summary>按提交形态解析键值对，供上层做密码算法指纹比对。</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> ExtractPairs(ObservedExchange exchange)
    {
        if (exchange is null) return [];
        if (string.Equals(exchange.Method, "POST", StringComparison.OrdinalIgnoreCase))
        {
            var contentType = exchange.ContentType ?? string.Empty;
            if (contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
                return ParseJson(exchange.PostData ?? string.Empty);
            if (contentType.Contains("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
                return ParseForm(exchange.PostData ?? string.Empty);
            return [];
        }

        return Uri.TryCreate(exchange.Url, UriKind.Absolute, out var uri)
            ? ParseQuery(uri)
            : [];
    }

    private static List<KeyValuePair<string, string>> ParseForm(string body)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        foreach (var part in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0) continue;
            pairs.Add(new KeyValuePair<string, string>(
                WebUtility.UrlDecode(part[..separator]),
                WebUtility.UrlDecode(part[(separator + 1)..])));
        }
        return pairs;
    }

    private static List<KeyValuePair<string, string>> ParseQuery(Uri uri) => ParseForm(uri.Query.TrimStart('?'));

    private static List<KeyValuePair<string, string>> ParseJson(string body)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return pairs;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var value = property.Value.ValueKind switch
                {
                    JsonValueKind.String => property.Value.GetString(),
                    JsonValueKind.Number => property.Value.GetRawText(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => null
                };
                if (value is not null) pairs.Add(new KeyValuePair<string, string>(property.Name, value));
            }
        }
        catch (JsonException)
        {
            // JSON 解析失败按“没有候选”处理。
        }
        return pairs;
    }

    private static bool IsPasswordName(string name) =>
        name.Contains("pass", StringComparison.OrdinalIgnoreCase)
        || name.Contains("pwd", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 环境类字段（wlanuserip / user_ip / nasip / usermac / wlan_ac_name）虽然名字里也带 user 或 ac，
    /// 但取值属于运行期环境，必须按提取处理而不是当作账号或常量。
    /// </summary>
    private static bool IsEnvironmentName(string name)
    {
        var normalized = name.Replace("_", string.Empty, StringComparison.Ordinal);
        return normalized.Contains("userip", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("useripv6", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("ip", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("mac", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("nas", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("wlanac", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("acname", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("vlan", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("ssid", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUsernameName(string name) =>
        !IsEnvironmentName(name)
        && (name.Contains("user", StringComparison.OrdinalIgnoreCase)
            || name.Contains("account", StringComparison.OrdinalIgnoreCase)
            || name.Contains("loginname", StringComparison.OrdinalIgnoreCase));

    /// <summary>32 位以上连续十六进制/Base64 视为已加密，不在未确认算法时尝试明文提交。</summary>
    private static bool LooksEncrypted(string value) => EncryptedValueRegex().IsMatch(value);

    /// <summary>
    /// 只固化成可安全重现的短常量（0/1、dr1003、login_method 之类）；
    /// 含点（IP/域名）、过长或像令牌的值一律运行期提取。
    /// </summary>
    private static bool LooksSafelyConstant(string value)
    {
        if (value is "0" or "1") return true;
        if (value.Length is 0 or > 10) return false;
        if (value.Contains('.', StringComparison.Ordinal)) return false;
        if (!value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-')) return false;
        return !EncryptedValueRegex().IsMatch(value);
    }

    private static PortalSuccessRule BuildSuccessRule(ObservedExchange exchange) =>
        exchange.Status switch
        {
            301 or 302 or 303 or 307 or 308 => new PortalSuccessRule(PortalSuccessKind.Status, ExpectedStatus: exchange.Status),
            _ => new PortalSuccessRule(PortalSuccessKind.ProbeAfterPost)
        };

    private static IReadOnlyList<Uri> BuildWarmupUris(IReadOnlyList<ObservedExchange> exchanges, Uri loginUri)
    {
        foreach (var exchange in exchanges)
        {
            if (!string.Equals(exchange.Method, "GET", StringComparison.OrdinalIgnoreCase)) continue;
            if (!Uri.TryCreate(exchange.Url, UriKind.Absolute, out var uri)) continue;
            var stripped = StripQuery(uri);
            if (stripped == loginUri) continue;
            return [stripped];
        }
        return [];
    }

    private static readonly string[] StaticAssetSuffixes =
    [
        ".js", ".css", ".png", ".jpg", ".jpeg", ".gif", ".svg", ".ico", ".webp",
        ".woff", ".woff2", ".ttf", ".map", ".mp4"
    ];

    /// <summary>
    /// 收集登录请求之后发生的同源请求（套餐选择、运营商选择等），供直连按顺序重放。
    /// 静态资源与含凭据字段的正文不保存。
    /// </summary>
    private static IReadOnlyList<PortalFollowUp> CollectFollowUps(
        IReadOnlyList<ObservedExchange> exchanges, ObservedExchange login, Uri loginUri)
    {
        var loginIndex = -1;
        for (var index = 0; index < exchanges.Count; index++)
        {
            if (ReferenceEquals(exchanges[index], login)) { loginIndex = index; break; }
        }
        if (loginIndex < 0) return [];

        var followUps = new List<PortalFollowUp>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var index = loginIndex + 1; index < exchanges.Count && followUps.Count < 8; index++)
        {
            var exchange = exchanges[index];
            if (!Uri.TryCreate(exchange.Url, UriKind.Absolute, out var uri)) continue;
            if (!string.Equals(uri.Host, loginUri.Host, StringComparison.OrdinalIgnoreCase)
                && !System.Net.IPAddress.TryParse(uri.Host, out _)) continue;
            if (IsStaticAsset(uri)) continue;

            var method = (exchange.Method ?? string.Empty).ToUpperInvariant();
            if (method is not ("GET" or "POST")) continue;

            // 只跳过「和登录请求一模一样」的那次交换。
            // 同一接口的二次提交（例如 DoWhat=Login 之后 DoWhat=ChoosePackage）必须保留，
            // 否则套餐/运营商选择这一步会被误判成登录本身。
            var sameAsLogin = string.Equals(method, login.Method, StringComparison.OrdinalIgnoreCase)
                && string.Equals(uri.AbsolutePath, loginUri.AbsolutePath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(uri.Query, loginUri.Query, StringComparison.Ordinal)
                && string.Equals(exchange.PostData ?? string.Empty, login.PostData ?? string.Empty, StringComparison.Ordinal);
            if (sameAsLogin) continue;

            var body = exchange.PostData;
            if (body is not null
                && (body.Contains("pass", StringComparison.OrdinalIgnoreCase)
                    || body.Contains("pwd", StringComparison.OrdinalIgnoreCase)))
            {
                // 含凭据的正文一律不落盘；该步骤交给浏览器兜底。
                continue;
            }

            var key = string.Concat(method, " ", uri.AbsoluteUri, " ", body ?? string.Empty);
            if (!seen.Add(key)) continue;

            followUps.Add(new PortalFollowUp(
                method,
                uri,
                body,
                exchange.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true
                    ? PortalBodyFormat.Json
                    : PortalBodyFormat.FormUrlEncoded));
        }

        return followUps;
    }

    private static bool IsStaticAsset(Uri uri)
    {
        var path = uri.AbsolutePath.ToLowerInvariant();
        return StaticAssetSuffixes.Any(suffix => path.EndsWith(suffix, StringComparison.Ordinal));
    }

    private static Uri StripQuery(Uri uri) => new UriBuilder(uri) { Query = string.Empty, Fragment = string.Empty }.Uri;

    [GeneratedRegex(@"[A-Fa-f0-9]{32,}|[A-Za-z0-9+/]{32,}={0,2}", RegexOptions.CultureInvariant)]
    private static partial Regex EncryptedValueRegex();
}
