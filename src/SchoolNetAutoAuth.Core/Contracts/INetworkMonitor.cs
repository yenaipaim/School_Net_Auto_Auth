namespace SchoolNetAutoAuth.Core.Contracts;

/// <summary>连接类型常量，避免各处硬编码字符串。</summary>
public static class NetworkConnectionKinds
{
    public const string Wifi = "wifi";
    public const string Ethernet = "ethernet";
    public const string None = "none";
}

/// <summary>
/// 当前网络快照。<see cref="IsConnected"/> 表示「已连上 Wi-Fi 且拿到了 SSID」，
/// 有线网络会保持 false 但把 <see cref="ConnectionKind"/> 标成 ethernet，界面据此显示「有线网络」。
/// </summary>
public sealed record NetworkSnapshot(string? Ssid, bool IsConnected, string ConnectionKind = NetworkConnectionKinds.None);

public interface INetworkMonitor
{
    Task<NetworkSnapshot> GetSnapshotAsync(CancellationToken cancellationToken);
}
