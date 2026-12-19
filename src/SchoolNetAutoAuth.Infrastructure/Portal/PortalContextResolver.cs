using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using SchoolNetAutoAuth.Core.Contracts;

namespace SchoolNetAutoAuth.Infrastructure.Portal;

/// <summary>
/// 收集一次直连认证需要的环境参数：本机 IP、网关、MAC、SSID，以及从认证页抓到的隐藏字段。
/// 所有值都在运行期解析，不写入配置，也不出现在日志里。
/// </summary>
public sealed partial class PortalContextResolver(INetworkMonitor network)
{
    public async Task<PortalContext> ResolveLocalAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (ip, gateway, mac) = ReadLocalNetwork();
        var snapshot = await network.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        return new PortalContext(
            ip,
            gateway,
            mac,
            snapshot.Ssid,
            new Dictionary<string, string>(StringComparer.Ordinal),
            DateTimeOffset.UtcNow);
    }

    private static (string? Ip, string? Gateway, string? Mac) ReadLocalNetwork()
    {
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up) continue;
            if (adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

            var properties = adapter.GetIPProperties();
            var ipv4 = properties.UnicastAddresses
                .Select(address => address.Address)
                .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork
                    && !address.IsIPv6LinkLocal
                    && !address.ToString().StartsWith("169.254.", StringComparison.Ordinal));
            if (ipv4 is null) continue;

            var gateway = properties.GatewayAddresses
                .Select(entry => entry.Address)
                .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork)
                ?.ToString();

            var mac = adapter.GetPhysicalAddress() is { } physical && physical.GetAddressBytes().Length == 6
                ? string.Join(':', physical.GetAddressBytes().Select(b => b.ToString("X2", CultureInfo.InvariantCulture)))
                : null;

            return (ipv4.ToString(), gateway, mac);
        }

        return (null, null, null);
    }

    /// <summary>
    /// 从认证页 HTML 与地址栏查询串提取隐藏字段（wlanuserip / nasip / token 等）。
    /// 纯函数，便于用离线样本测试。
    /// </summary>
    public static IReadOnlyDictionary<string, string> ExtractFromPage(Uri pageUri, string html)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (pageUri is not null && pageUri.IsAbsoluteUri)
        {
            foreach (var pair in pageUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = pair.IndexOf('=', StringComparison.Ordinal);
                if (separator <= 0) continue;
                var name = WebUtility.UrlDecode(pair[..separator]);
                var value = WebUtility.UrlDecode(pair[(separator + 1)..]);
                if (!string.IsNullOrWhiteSpace(name)) result[name] = value;
            }
        }

        if (string.IsNullOrWhiteSpace(html)) return result;

        foreach (Match input in InputTagRegex().Matches(html))
        {
            var tag = input.Value;
            var name = AttributeRegex("name", tag);
            if (string.IsNullOrWhiteSpace(name)) continue;
            result[name] = AttributeRegex("value", tag) ?? string.Empty;
        }

        return result;
    }

    private static string? AttributeRegex(string attribute, string tag)
    {
        var match = Regex.Match(
            tag,
            $"(?i)\\b{attribute}\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)')",
            RegexOptions.CultureInvariant);
        if (!match.Success) return null;
        return match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
    }

    [GeneratedRegex(@"<input\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InputTagRegex();
}
