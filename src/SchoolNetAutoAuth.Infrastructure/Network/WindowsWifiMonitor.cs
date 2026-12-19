using SchoolNetAutoAuth.Core.Contracts;
using Windows.Networking.Connectivity;

namespace SchoolNetAutoAuth.Infrastructure.Network;

/// <summary>
/// Windows 网络状态读取：优先用 WinRT 的 NetworkInformation（能区分 Wi-Fi / 有线、能拿到当前 SSID），
/// 失败时回落到原生 WLAN API，保证老机器上仍能读到 SSID。
/// </summary>
public sealed class WindowsWifiMonitor : INetworkMonitor, IWifiScanner
{
    public Task<NetworkSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = TryReadWinRt() ?? ReadNative();
        return Task.FromResult(snapshot);
    }

    public Task<IReadOnlyList<WifiNetwork>> ScanAsync(CancellationToken cancellationToken) =>
        Task.Run<IReadOnlyList<WifiNetwork>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return WlanNative.GetAvailableNetworks()
                .Select(network => new WifiNetwork(network.Ssid, network.SignalQuality, network.IsSecured, network.IsConnected))
                .ToArray();
        }, cancellationToken);

    /// <summary>WinRT 读取；任何异常（无网络、COM 未初始化）都返回 null 交给回落路径。</summary>
    private static NetworkSnapshot? TryReadWinRt()
    {
        try
        {
            var profile = NetworkInformation.GetInternetConnectionProfile();
            if (profile is null) return new NetworkSnapshot(null, false, NetworkConnectionKinds.None);

            if (profile.IsWlanConnectionProfile)
            {
                var ssid = profile.WlanConnectionProfileDetails?.GetConnectedSsid();
                return string.IsNullOrWhiteSpace(ssid)
                    ? new NetworkSnapshot(null, true, NetworkConnectionKinds.Wifi)
                    : new NetworkSnapshot(ssid, true, NetworkConnectionKinds.Wifi);
            }

            // 有线或其它适配器：不算 Wi-Fi 已连接，但要能显示「有线网络」。
            var level = profile.GetNetworkConnectivityLevel();
            var kind = profile.NetworkAdapter is null || level == NetworkConnectivityLevel.None
                ? NetworkConnectionKinds.None
                : NetworkConnectionKinds.Ethernet;
            return new NetworkSnapshot(null, false, kind);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static NetworkSnapshot ReadNative() =>
        WlanNative.TryGetConnectedSsid(out var ssid) && !string.IsNullOrWhiteSpace(ssid)
            ? new NetworkSnapshot(ssid, true, NetworkConnectionKinds.Wifi)
            : new NetworkSnapshot(null, false, NetworkConnectionKinds.None);
}
