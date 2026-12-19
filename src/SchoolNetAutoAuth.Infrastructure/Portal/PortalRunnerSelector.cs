using SchoolNetAutoAuth.Core.Authentication;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Core.Contracts;

namespace SchoolNetAutoAuth.Infrastructure.Portal;

/// <summary>
/// 按 <see cref="PortalMode"/> 选择认证路径，并在 Auto 模式下做一次回落。
/// 契约不变，协调器与 UI 都只看到 IAuthenticationRunner。
/// </summary>
public sealed class PortalRunnerSelector(
    IAuthenticationRunner http,
    IAuthenticationRunner browser,
    PortalFallbackState fallback) : IAuthenticationRunner
{
    public async Task<AuthenticationResult> AuthenticateAsync(
        AppSettings settings,
        AuthenticationAttempt attempt,
        CancellationToken cancellationToken)
    {
        var mode = settings.EffectiveAuthenticationMode;

        if (mode == PortalMode.Browser || (mode == PortalMode.Auto && fallback.IsTemporarilyDegraded))
            return Tag(await browser.AuthenticateAsync(settings, attempt, cancellationToken).ConfigureAwait(false), "browser");

        var httpResult = await http.AuthenticateAsync(settings, attempt, cancellationToken).ConfigureAwait(false);
        if (mode == PortalMode.Http || !ShouldFallBack(httpResult, settings))
        {
            Track(httpResult);
            return Tag(httpResult, "http");
        }

        Track(httpResult);
        var browserResult = await browser.AuthenticateAsync(settings, attempt, cancellationToken).ConfigureAwait(false);
        return Tag(browserResult, "browser");
    }

    /// <summary>
    /// 只有「换成浏览器真的能补上」才回落：凭据被拒、用户取消不会因换路径而改变。
    /// 两段式门户的「还差最后一步」必须回落——录制里本来就录到了那一步的点击。
    /// </summary>
    private static bool ShouldFallBack(AuthenticationResult result, AppSettings settings) => result.Outcome switch
    {
        AuthenticationOutcome.Succeeded => false,
        AuthenticationOutcome.Cancelled => false,
        // 需要人工在门户里选套餐/二次确认：浏览器能点，用户就不能点。
        AuthenticationOutcome.ExternalActionRequired =>
            result.ExternalAction == ExternalActionKind.OpenPortal && HasReplayableClicks(settings),
        AuthenticationOutcome.Failed when IsReleaseGap(result.ReasonCode) => HasReplayableClicks(settings),
        AuthenticationOutcome.CredentialsRequired =>
            !string.Equals(result.ReasonCode, PortalReasonCodes.CredentialsRejected, StringComparison.Ordinal),
        _ => true
    };

    /// <summary>登录已通过、只差「选套餐/开网」这一段的失败原因码（含旧别名）。</summary>
    private static bool IsReleaseGap(string reasonCode) => reasonCode.StartsWith("portal_", StringComparison.Ordinal)
        && (reasonCode.StartsWith(PortalReasonCodes.StillOffline, StringComparison.Ordinal)
            || reasonCode.StartsWith(PortalReasonCodes.LoginOkButOfflineLegacy, StringComparison.Ordinal)
            || reasonCode.StartsWith(PortalReasonCodes.OpenNetFailed, StringComparison.Ordinal)
            || reasonCode.StartsWith(PortalReasonCodes.ReconnectTimeout, StringComparison.Ordinal)
            || reasonCode.StartsWith(PortalReasonCodes.ReconnectFailed, StringComparison.Ordinal)
            || reasonCode.StartsWith(PortalReasonCodes.SessionLost, StringComparison.Ordinal));

    /// <summary>录制里有登录之外的第 2 步以上点击，浏览器回落才有意义。</summary>
    private static bool HasReplayableClicks(AppSettings settings) =>
        settings.RecordedSequence?.Clicks is { Count: > 1 };

    private void Track(AuthenticationResult result)
    {
        if (result.Outcome == AuthenticationOutcome.Succeeded) fallback.RecordSuccess();
        else if (IsProtocolFailure(result)) fallback.RecordFailure();
    }

    private static bool IsProtocolFailure(AuthenticationResult result) => result.ReasonCode switch
    {
        PortalReasonCodes.ProtocolFailed => true,
        PortalReasonCodes.CryptoFailed => true,
        PortalReasonCodes.ProfileUnsupported => true,
        PortalReasonCodes.ContextMissing => true,
        PortalReasonCodes.OpenNetFailed => true,
        PortalReasonCodes.ReconnectTimeout => true,
        PortalReasonCodes.ReconnectFailed => true,
        PortalReasonCodes.SessionLost => true,
        PortalReasonCodes.StillOffline => true,
        "connectivity_not_restored" => true,
        _ => false
    };

    /// <summary>把实际走过的路径写进原因码，日志与状态页据此显示「直连 / 浏览器」。</summary>
    private static AuthenticationResult Tag(AuthenticationResult result, string protocol) =>
        result with { ReasonCode = string.Concat(result.ReasonCode, ":", protocol) };
}
