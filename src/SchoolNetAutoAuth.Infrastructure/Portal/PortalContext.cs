namespace SchoolNetAutoAuth.Infrastructure.Portal;

/// <summary>
/// 一次直连认证需要的环境参数。全部在认证时现场解析，不写入配置文件。
/// </summary>
public sealed record PortalContext(
    string? ClientIp,
    string? Gateway,
    string? ClientMac,
    string? Ssid,
    IReadOnlyDictionary<string, string> Extracted,
    DateTimeOffset Now)
{
    public static PortalContext Empty(DateTimeOffset now) =>
        new(null, null, null, null, new Dictionary<string, string>(StringComparer.Ordinal), now);

    public PortalContext WithExtracted(IReadOnlyDictionary<string, string> extracted) =>
        this with { Extracted = extracted };

    public string? FindExtracted(string name) =>
        Extracted.TryGetValue(name, out var value) ? value : null;
}
