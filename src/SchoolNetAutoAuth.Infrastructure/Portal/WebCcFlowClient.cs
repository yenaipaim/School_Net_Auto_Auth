using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SchoolNetAutoAuth.Infrastructure.Logging;

namespace SchoolNetAutoAuth.Infrastructure.Portal;

/// <summary>门户「取信息」的结果：是否需要重新登录、是否已经放行、可选套餐。</summary>
public sealed record WebCcInfo(
    bool NeedLogin,
    bool Online,
    string? Message,
    IReadOnlyList<string> Packages)
{
    public static readonly WebCcInfo Unknown = new(false, false, null, []);
}

/// <summary>
/// 门户「开网」的结果：接受 / 需重登 / 需人工（二次认证）/ 192 新设备首次上线（需继续轮询 ReConnect）。
/// </summary>
public sealed record WebCcStepResult(
    bool Accepted,
    bool NeedLogin,
    bool NeedsExternalAction,
    string? Message,
    string RawSnippet)
{
    /// <summary>门户返回 Result=192（带 Token）：新设备第一次上线，需要继续轮询 ReConnect。</summary>
    public bool PendingReconnect { get; init; }

    public string? ReconnectToken { get; init; }

    /// <summary>门户给出的等待上限（秒）；0 表示门户没给，按默认窗口处理。</summary>
    public int ReconnectSeconds { get; init; }

    public static WebCcStepResult Rejected(string message, string raw) => new(false, false, false, message, raw);
}

/// <summary>门户「ReConnect」轮询的结果。</summary>
public sealed record WebCcReconnectResult(
    bool Accepted,
    bool NeedLogin,
    bool Rejected,
    bool TimedOut,
    string? Message,
    string RawSnippet);

/// <summary>
/// WebCC / Dr.COM 系门户的「登录之后」流程：GetInfo 取套餐 → OpenNet 开网；
/// 新设备第一次上线时 OpenNet 回 Result=192 + Token，门户页面还会每秒轮询 ReConnect(Token) 直到 Result=true。
/// 该系门户把全部业务都 POST 到同一个地址（Auth.ashx），靠请求体的 DoWhat 分派，
/// 因此登录成功后网络仍未放行，必须把后续步骤补齐。
/// 会话靠登录时下发的 Cookie 识别，所以必须与登录共用同一个 HttpClient。
/// </summary>
public sealed class WebCcFlowClient(HttpClient client, Uri endpoint, RollingFileLogger? logger = null)
{
    private const int RawSnippetLength = 512;

    private static readonly string[] OnlineMarkers =
    [
        "已上线",
        "已开通",
        "已连接",
        "在线",
        "上网成功",
        "already online"
    ];

    private static readonly string[] NeedLoginMarkers = ["needlogin", "未登录", "请登录", "登录超时", "登录已失效"];

    // 门户「同时登录数已达上限」这类：不是我们发错，是账号在线设备太多，只能人工处理。
    private static readonly string[] DeviceLimitMarkers =
    [
        "同时登录数",
        "登录数已达上限",
        "登陆数已达上限",
        "已达上限",
        "设备数已达",
        "device limit"
    ];

    // 「套餐上线失败(须要验证手机)! … 请先使用套餐【…】所绑定的手机号 … 拨打 …」：要人工给运营商打电话验证。
    private static readonly string[] PhoneVerificationMarkers =
    [
        "验证手机",
        "手机验证",
        "所绑定的手机号",
        "绑定手机号",
        "拨打"
    ];

    private static readonly string[] PackagePropertyNames =
    [
        "套餐名称", "套餐", "Package", "package", "PackageName", "name", "Name", "Title", "title"
    ];

    private static readonly TimeSpan DefaultReconnectWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MinReconnectWindow = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxReconnectWindow = TimeSpan.FromSeconds(300);

    private static readonly JsonSerializerOptions BodyOptions = new()
    {
        // 请求体带中文套餐名：不转义成 \uXXXX，减少门户侧编码兼容问题。
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>取当前会话的门户信息与可选套餐。</summary>
    public async Task<WebCcInfo> GetInfoAsync(CancellationToken cancellationToken)
    {
        var (element, raw) = await PostAsync(Action("GetInfo"), cancellationToken).ConfigureAwait(false);
        if (element is not { } info) return WebCcInfo.Unknown with { Message = raw };

        var needLogin = ReadNeedLogin(info);
        var message = ReadString(info, "Message") ?? ReadString(info, "Msg");
        var packages = ReadPackages(info);
        var online = !needLogin && LooksOnline(info, message);

        logger?.Write(new(AppLogEvent.PortalDiagnostic,
            Message: $"getinfo needLogin={needLogin} online={online} packages={packages.Count}",
            TechnicalDetail: raw,
            Protocol: "http"));

        return new WebCcInfo(needLogin, online, message, packages);
    }

    /// <summary>提交 OpenNet：门户这才真正放行（新设备第一次上线时返回 192 + Token，需要接着轮询 ReConnect）。</summary>
    public async Task<WebCcStepResult> OpenNetAsync(string package, CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["DoWhat"] = "OpenNet",
            ["Package"] = package
        };
        var (element, raw) = await PostAsync(body, cancellationToken).ConfigureAwait(false);
        if (element is not { } step) return WebCcStepResult.Rejected("门户未返回可解析的响应。", raw);

        var message = ReadString(step, "Message") ?? ReadString(step, "Msg");
        var needLogin = ReadNeedLogin(step);
        var pendingReconnect = ReadReconnectChallenge(step, out var reconnectToken, out var reconnectSeconds);
        // 192 + Token 是「新设备第一次上线」，不是人工二次认证；只有连 Token 都没有的 192 才退回人工处理。
        var needsExternal = !pendingReconnect && ReadNeedsExternalAction(step);
        var accepted = !needLogin && !needsExternal && !pendingReconnect && ReadResultTrue(step);

        logger?.Write(new(AppLogEvent.PortalDiagnostic,
            Message: $"opennet package={package} accepted={accepted} needLogin={needLogin} external={needsExternal} pendingReconnect={pendingReconnect}",
            TechnicalDetail: raw,
            Protocol: "http"));

        return new WebCcStepResult(accepted, needLogin, needsExternal, message, raw)
        {
            PendingReconnect = pendingReconnect,
            ReconnectToken = reconnectToken,
            ReconnectSeconds = reconnectSeconds
        };
    }

    /// <summary>
    /// 新设备第一次上线：门户在 OpenNet 回 192 后，页面每秒 POST 一次 ReConnect(Token)。
    /// Result=true 才算放行；"wait" 继续等；false 为明确失败；网络错误按页面逻辑继续重试。
    /// </summary>
    public async Task<WebCcReconnectResult> ReConnectAsync(
        string token,
        int seconds,
        TimeSpan pollInterval,
        CancellationToken cancellationToken)
    {
        if (pollInterval <= TimeSpan.Zero) pollInterval = TimeSpan.FromSeconds(1);
        var window = seconds > 0
            ? TimeSpan.FromSeconds(Math.Clamp(seconds, (int)MinReconnectWindow.TotalSeconds, (int)MaxReconnectWindow.TotalSeconds))
            : DefaultReconnectWindow;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(window + TimeSpan.FromMilliseconds(500));
        var stopwatch = Stopwatch.StartNew();
        var attempt = 0;
        string? lastMessage = null;
        var lastRaw = string.Empty;

        while (true)
        {
            attempt++;
            var body = new JsonObject
            {
                ["DoWhat"] = "ReConnect",
                ["Token"] = token
            };

            JsonElement? response;
            try
            {
                (response, _) = await PostAsync(body, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger?.Write(new(AppLogEvent.PortalDiagnostic,
                    Message: $"reconnect attempt={attempt} timedOut elapsedMs={stopwatch.ElapsedMilliseconds}",
                    Protocol: "http"));
                return new WebCcReconnectResult(false, false, false, true, lastMessage, lastRaw);
            }

            if (response is { } step)
            {
                var raw = RawSnippet(step);
                lastRaw = raw;
                lastMessage = ReadString(step, "Message") ?? ReadString(step, "Msg") ?? lastMessage;

                if (TryGetProperty(step, "Result", out var result))
                {
                    if (IsTrueResult(result))
                    {
                        logger?.Write(new(AppLogEvent.PortalDiagnostic,
                            Message: $"reconnect attempt={attempt} accepted=True elapsedMs={stopwatch.ElapsedMilliseconds}",
                            TechnicalDetail: raw,
                            Protocol: "http"));
                        return new WebCcReconnectResult(true, false, false, false, lastMessage, raw);
                    }

                    var explicitFalse = result.ValueKind == JsonValueKind.False
                        || (result.ValueKind == JsonValueKind.Number && result.TryGetInt32(out var zero) && zero == 0)
                        || (result.ValueKind == JsonValueKind.String
                            && string.Equals(result.GetString(), "false", StringComparison.OrdinalIgnoreCase));
                    if (explicitFalse || (result.ValueKind == JsonValueKind.String && ReadNeedLogin(step)))
                    {
                        var needLogin = ReadNeedLogin(step);
                        logger?.Write(new(AppLogEvent.PortalDiagnostic,
                            Message: $"reconnect attempt={attempt} accepted=False needLogin={needLogin} elapsedMs={stopwatch.ElapsedMilliseconds}",
                            TechnicalDetail: raw,
                            Protocol: "http"));
                        return new WebCcReconnectResult(false, needLogin, true, false, lastMessage, raw);
                    }
                }
            }

            logger?.Write(new(AppLogEvent.PortalDiagnostic,
                Message: $"reconnect attempt={attempt} result=wait elapsedMs={stopwatch.ElapsedMilliseconds}",
                Protocol: "http"));

            if (stopwatch.Elapsed >= window)
            {
                logger?.Write(new(AppLogEvent.PortalDiagnostic,
                    Message: $"reconnect attempt={attempt} timedOut window_ms={(int)window.TotalMilliseconds}",
                    Protocol: "http"));
                return new WebCcReconnectResult(false, false, false, true, lastMessage, lastRaw);
            }

            try
            {
                await Task.Delay(pollInterval, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger?.Write(new(AppLogEvent.PortalDiagnostic,
                    Message: $"reconnect attempt={attempt} timedOut window_ms={(int)window.TotalMilliseconds}",
                    Protocol: "http"));
                return new WebCcReconnectResult(false, false, false, true, lastMessage, lastRaw);
            }
        }
    }

    /// <summary>字符串里是否出现了「已经放行」的说法。</summary>
    public static bool IsOnlineMessage(string? message) =>
        !string.IsNullOrWhiteSpace(message)
        && OnlineMarkers.Any(marker => message.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private static JsonObject Action(string what) => new() { ["DoWhat"] = what };

    private async Task<(JsonElement? Element, string Raw)> PostAsync(JsonObject body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(body.ToJsonString(BodyOptions), Encoding.UTF8, "application/json")
        };

        try
        {
            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var snippet = Truncate(text);
            if (!response.IsSuccessStatusCode)
            {
                logger?.Write(new(AppLogEvent.PortalDiagnostic,
                    Message: $"webcc http_{(int)response.StatusCode}",
                    TechnicalDetail: snippet,
                    Protocol: "http"));
                return (null, snippet);
            }

            return Parse(text, snippet);
        }
        catch (HttpRequestException ex)
        {
            logger?.Write(new(AppLogEvent.PortalDiagnostic,
                Message: "webcc request_failed",
                TechnicalDetail: ex.Message,
                Protocol: "http"));
            return (null, string.Empty);
        }
    }

    private static (JsonElement? Element, string Raw) Parse(string text, string snippet)
    {
        if (string.IsNullOrWhiteSpace(text)) return (null, snippet);
        try
        {
            using var document = JsonDocument.Parse(text);
            return (document.RootElement.Clone(), snippet);
        }
        catch (JsonException)
        {
            // 部分门户（basic.aspx）返回 HTML：交给上层按失败处理，但不是协议错误。
            return (null, snippet);
        }
    }

    /// <summary>Result 可能是 true / false / "needLogin" / 192 / "wait"，这里只认明确的成功。</summary>
    private static bool IsTrueResult(JsonElement result) => result.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.Number => result.TryGetInt32(out var value) && value == 1,
        JsonValueKind.String => string.Equals(result.GetString(), "true", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private static bool ReadResultTrue(JsonElement element) =>
        TryGetProperty(element, "Result", out var result) && IsTrueResult(result);

    private static bool ReadNeedLogin(JsonElement element)
    {
        if (!TryGetProperty(element, "Result", out var result)) return false;

        if (result.ValueKind == JsonValueKind.String)
        {
            var text = result.GetString();
            return !string.IsNullOrEmpty(text) && NeedLoginMarkers.Any(marker =>
                text.Contains(marker, StringComparison.OrdinalIgnoreCase));
        }

        if (result.ValueKind != JsonValueKind.False) return false;

        // Result=false 时用文案区分「未登录」与「真的失败」（例如套餐不可用）。
        var message = ReadString(element, "Message") ?? ReadString(element, "Msg");
        return IsNeedLoginMessage(message);
    }

    /// <summary>门户是否在抱怨「在线设备/登录数已达上限」。</summary>
    public static bool IsDeviceLimitMessage(string? message) =>
        !string.IsNullOrWhiteSpace(message)
        && DeviceLimitMarkers.Any(marker => message.Contains(marker, StringComparison.Ordinal));

    /// <summary>门户是否要求先验证套餐绑定的手机号（通常还要用户拨打运营商电话）。</summary>
    public static bool IsPhoneVerificationMessage(string? message) =>
        !string.IsNullOrWhiteSpace(message)
        && PhoneVerificationMarkers.Any(marker => message.Contains(marker, StringComparison.Ordinal));

    private static bool IsNeedLoginMessage(string? message) =>
        !string.IsNullOrWhiteSpace(message)
        && NeedLoginMarkers.Any(marker => message.Contains(marker, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// OpenNet 返回 Result=192（或带 Is192 + Token）表示新设备第一次上线，门户页面会接着轮询 ReConnect(Token)。
    /// 没有 Token 时无法轮询，返回 false，交给上层按需人工处理。
    /// </summary>
    private static bool ReadReconnectChallenge(JsonElement element, out string? token, out int seconds)
    {
        token = null;
        seconds = 0;

        var is192 = TryGetProperty(element, "Result", out var result) && IsNumber(result, 192);
        if (!is192)
        {
            is192 = TryGetProperty(element, "Is192", out var flag) && flag.ValueKind == JsonValueKind.True;
        }

        if (!is192) return false;

        token = ReadString(element, "Token") ?? ReadString(element, "token");
        if (string.IsNullOrWhiteSpace(token)) return false;

        seconds = ReadInt(element, "Sec") ?? ReadInt(element, "sec") ?? 0;
        return true;
    }

    private static bool IsNumber(JsonElement element, int expected) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var value) && value == expected;

    private static int? ReadInt(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed)) return parsed;
        return null;
    }

    /// <summary>真正的二次认证（验证码/管理员确认等，没有 Token 的 192 也归到这里由人工处理）。</summary>
    private static bool ReadNeedsExternalAction(JsonElement element)
    {
        if (TryGetProperty(element, "Result", out var result) && IsNumber(result, 192))
        {
            return true;
        }

        return TryGetProperty(element, "Token", out _)
            && TryGetProperty(element, "Result", out var again)
            && again.ValueKind != JsonValueKind.True
            && TryGetProperty(element, "Is192", out var is192)
            && is192.ValueKind == JsonValueKind.True;
    }

    private static IReadOnlyList<string> ReadPackages(JsonElement element)
    {
        if (!TryGetProperty(element, "Data", out var data) || data.ValueKind != JsonValueKind.Object)
            return [];

        if (!TryGetProperty(data, "KXTC", out var list) || list.ValueKind != JsonValueKind.Array)
            return [];

        var packages = new List<string>();
        foreach (var item in list.EnumerateArray())
        {
            var name = item.ValueKind switch
            {
                JsonValueKind.String => item.GetString(),
                JsonValueKind.Object => ReadPackageName(item),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(name) && !packages.Contains(name, StringComparer.Ordinal))
                packages.Add(name);
        }

        return packages;
    }

    private static string? ReadPackageName(JsonElement item)
    {
        foreach (var property in PackagePropertyNames)
        {
            if (TryGetProperty(item, property, out var value)
                && value.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(value.GetString()))
            {
                return value.GetString();
            }
        }

        // 兜底：取第一个非空的字符串属性。
        foreach (var property in item.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(property.Value.GetString()))
            {
                return property.Value.GetString();
            }
        }

        return null;
    }

    /// <summary>
    /// 门户自己说「已上线」时，即便没有套餐列表也算放行；反之有套餐列表就说明还没开网。
    /// </summary>
    private static bool LooksOnline(JsonElement element, string? message)
    {
        if (IsOnlineMessage(message)) return true;

        if (!TryGetProperty(element, "Data", out var data) || data.ValueKind != JsonValueKind.Object)
            return false;

        // OIA = 当前账号的在线会话列表，可能包含别的设备。门户页面只认「OIA 中存在 IP 等于本机 Data.IP 的会话」；
        // 只看 OIA 非空会把同事/自己另一台设备的在线状态误当成这台机器已放行，从而跳过 OpenNet 假报成功。
        if (IsLocalSessionOnline(data)) return true;

        var packages = ReadPackages(element);
        if (packages.Count > 0) return false;

        foreach (var property in data.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String
                && IsOnlineMessage(property.Value.GetString()))
            {
                return true;
            }
        }

        // 有用户信息（Data 非空）且没有待选套餐：视为已在这一档放行。
        return data.EnumerateObject().Any();
    }

    private static bool IsLocalSessionOnline(JsonElement data)
    {
        var localIp = ReadString(data, "IP")?.Trim();
        if (string.IsNullOrEmpty(localIp)) return false;
        if (!TryGetProperty(data, "OIA", out var sessions) || sessions.ValueKind != JsonValueKind.Array) return false;

        foreach (var session in sessions.EnumerateArray())
        {
            var ip = session.ValueKind == JsonValueKind.String
                ? session.GetString()
                : ReadString(session, "IP");
            if (string.Equals(ip?.Trim(), localIp, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? ReadString(JsonElement element, string name) =>
        TryGetProperty(element, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string RawSnippet(JsonElement element) => Truncate(element.GetRawText());

    private static string Truncate(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var oneLine = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return oneLine.Length <= RawSnippetLength ? oneLine : oneLine[..RawSnippetLength];
    }
}
