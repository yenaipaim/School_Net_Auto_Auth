using System.Net;
using System.Net.Sockets;
using SchoolNetAutoAuth.Core.Contracts;

namespace SchoolNetAutoAuth.Infrastructure.Connectivity;

/// <summary>
/// 心跳用的最小开销探测：只做一次 TCP 握手，不发 HTTP 请求、不读正文。
/// DNS 结果缓存 10 分钟，避免每 3 分钟重复解析。
/// </summary>
public sealed class TcpConnectivityProbe : IConnectivityProbe
{
    private readonly string _host;
    private readonly int _port;
    private readonly SemaphoreSlim _resolveLock = new(1, 1);
    private IPAddress? _cachedAddress;
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;

    public TcpConnectivityProbe(string host = "www.msftconnecttest.com", int port = 80)
    {
        _host = host;
        _port = port;
    }

    public async Task<ConnectivityResult> CheckAsync(Uri probeUri, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(3) : timeout);
        try
        {
            var address = await ResolveAsync(cts.Token).ConfigureAwait(false);
            if (address is null) return new ConnectivityResult(false, "resolve_failed");

            using var client = new TcpClient(address.AddressFamily);
            await client.ConnectAsync(new IPEndPoint(address, _port), cts.Token).ConfigureAwait(false);
            return new ConnectivityResult(true, "tcp_ok");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ConnectivityResult(false, "timeout");
        }
        catch (Exception)
        {
            _cachedAddress = null;
            return new ConnectivityResult(false, "tcp_failed");
        }
    }

    private async Task<IPAddress?> ResolveAsync(CancellationToken cancellationToken)
    {
        if (_cachedAddress is { } cached && DateTimeOffset.UtcNow - _cachedAt < TimeSpan.FromMinutes(10))
            return cached;

        await _resolveLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cachedAddress is { } fresh && DateTimeOffset.UtcNow - _cachedAt < TimeSpan.FromMinutes(10))
                return fresh;

            var addresses = await Dns.GetHostAddressesAsync(_host, cancellationToken).ConfigureAwait(false);
            var picked = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                         ?? addresses.FirstOrDefault();
            _cachedAddress = picked;
            _cachedAt = DateTimeOffset.UtcNow;
            return picked;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            _resolveLock.Release();
        }
    }
}
