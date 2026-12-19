using SchoolNetAutoAuth.Core.Contracts;

namespace SchoolNetAutoAuth.Infrastructure.Connectivity;

/// <summary>
/// 主探针不通时再试一个备用目标：校园网常把单个外网站点限速/改写，
/// 只认一个目标会把「其实已经放行」判成离线。
/// </summary>
public sealed class FallbackConnectivityProbe(IConnectivityProbe inner, Uri fallbackUri) : IConnectivityProbe
{
    public async Task<ConnectivityResult> CheckAsync(Uri probeUri, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var primary = await inner.CheckAsync(probeUri, timeout, cancellationToken).ConfigureAwait(false);
        if (primary.IsOnline) return primary;

        // 只有「没到达/被超时」才值得换目标：被劫持、需要认证、状态码异常都是明确结论。
        if (primary.Reason is not ("timeout" or "request_failed")) return primary;

        var secondary = await inner.CheckAsync(fallbackUri, timeout, cancellationToken).ConfigureAwait(false);
        return secondary.IsOnline ? secondary : primary;
    }
}
