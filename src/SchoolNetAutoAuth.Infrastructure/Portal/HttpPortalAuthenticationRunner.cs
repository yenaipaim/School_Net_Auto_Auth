using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using SchoolNetAutoAuth.Core.Authentication;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Core.Contracts;
using SchoolNetAutoAuth.Infrastructure.Logging;

namespace SchoolNetAutoAuth.Infrastructure.Portal;

/// <summary>
/// 直连认证执行器：预热页面拿会话与隐藏字段 → 按协议组装请求 → 提交 → 解释响应 →
/// （两段式门户）取套餐并开网 → 复探联网。
/// 契约与 PlaywrightAuthenticationRunner 完全一致，因此两条路径可互换与回落。
/// </summary>
public sealed class HttpPortalAuthenticationRunner(
    HttpClient client,
    PortalRequestBuilder requestBuilder,
    PortalContextResolver contextResolver,
    ICredentialStore credentials,
    IConnectivityProbe probe,
    RollingFileLogger? logger = null,
    TimeSpan? probeConfirmationWindow = null,
    TimeSpan? reconnectPollInterval = null) : IAuthenticationRunner
{
    /// <summary>调用方显式指定的确认窗口（测试与实验用）；null 表示按设置走。</summary>
    private readonly TimeSpan? _confirmWindowOverride = probeConfirmationWindow;

    /// <summary>ReConnect 轮询间隔；null 表示与门户页面一致，每秒一次。</summary>
    private readonly TimeSpan _reconnectPollInterval = reconnectPollInterval ?? TimeSpan.FromSeconds(1);

    private static readonly Regex SecretAssignment = new(
        "\"(?<name>[A-Za-z_]*pass(?:word)?[A-Za-z_]*)\"\\s*:\\s*\"[^\"]*\"",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HexSecret = new(
        "\\b[0-9a-fA-F]{16,}\\b",
        RegexOptions.Compiled);

    public async Task<AuthenticationResult> AuthenticateAsync(
        AppSettings settings,
        AuthenticationAttempt attempt,
        CancellationToken cancellationToken)
    {
        var profile = settings.RecordedSequence?.Profile;
        if (profile is null)
        {
            return new(
                AuthenticationOutcome.RecordingRequired,
                PortalReasonCodes.ProfileMissing,
                UserMessage: "尚未抓取直连协议，请先完成一次录制。");
        }

        var errors = profile.Validate();
        if (errors.Count > 0)
        {
            return new(
                AuthenticationOutcome.RecordingRequired,
                PortalReasonCodes.ProfileUnsupported,
                UserMessage: string.Join(" ", errors));
        }

        var credential = await credentials.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (credential is null)
            return new(AuthenticationOutcome.CredentialsRequired, "credentials_missing");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(settings.AuthenticationTimeout);
        var token = deadline.Token;

        var clock = Stopwatch.StartNew();
        try
        {
            var context = await contextResolver.ResolveLocalAsync(token).ConfigureAwait(false);
            context = await WarmupAsync(profile, context, token).ConfigureAwait(false);

            using var request = requestBuilder.Build(profile, context, credential);
            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, token)
                .ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);

            var judgement = PortalResponseInterpreter.Judge(
                profile.SuccessRule, response.StatusCode, response.Headers.Location, body, credential);

            // 诊断：记录门户返回了什么（脱敏、截断），用于判断参数/会话/密码问题。
            logger?.Write(new(AppLogEvent.PortalDiagnostic,
                Message: $"stage=login status={(int)response.StatusCode} judge={judgement.Kind} reason={judgement.ReasonCode} elapsedMs={clock.ElapsedMilliseconds}",
                TechnicalDetail: SafeSummary(body, credential),
                Protocol: "http"));

            switch (judgement.Kind)
            {
                case PortalJudgement.Succeeded:
                case PortalJudgement.SucceededUnconfirmed:
                    // 老门户（没有 DoWhat 这类动作字段）仍然按录制到的后续请求重放。
                    if (!profile.SupportsPackageOpen)
                        await RunFollowUpsAsync(profile, token).ConfigureAwait(false);

                    // 两段式门户：登录不等于放行，还要选套餐开网（新设备首次上线还要轮询 ReConnect）。
                    // 登录阶段受 AuthenticationTimeout 约束；ReConnect 与联网确认各有自己的窗口，不被登录超时提前掐断。
                    var release = await ReleaseAsync(profile, settings, clock, token, cancellationToken).ConfigureAwait(false);
                    if (release is not null) return release;

                    return await ConfirmOnlineAsync(settings, profile, clock, cancellationToken).ConfigureAwait(false);
                case PortalJudgement.CredentialsRejected:
                    return new(
                        AuthenticationOutcome.CredentialsRequired,
                        judgement.ReasonCode,
                        UserMessage: "认证被拒，请检查账号或密码是否正确。");
                case PortalJudgement.ExternalActionRequired:
                    return new(
                        AuthenticationOutcome.ExternalActionRequired,
                        judgement.ReasonCode,
                        judgement.ExternalAction,
                        UserMessage: judgement.Detail);
                default:
                    return new(
                        AuthenticationOutcome.Failed,
                        judgement.ReasonCode,
                        UserMessage: "直连认证未被门户接受。");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(AuthenticationOutcome.Cancelled, "cancelled");
        }
        catch (OperationCanceledException)
        {
            return new(AuthenticationOutcome.Failed, PortalReasonCodes.ProtocolFailed, UserMessage: "直连认证超时。");
        }
        catch (PortalProtocolException ex)
        {
            return new(AuthenticationOutcome.RecordingRequired, ex.ReasonCode, UserMessage: ex.Message);
        }
        catch (HttpRequestException)
        {
            return new(AuthenticationOutcome.Failed, PortalReasonCodes.ProtocolFailed, UserMessage: "直连认证请求失败。");
        }
    }

    /// <summary>
    /// 登录之后的第二段：GetInfo 取套餐 → OpenNet 开网。
    /// 这一段缺失正是「门户已登录、网络永远不放行」的根因。
    /// 返回 null 表示无需（或无法）在此收尾，交给联网确认判定。
    /// </summary>
    private async Task<AuthenticationResult?> ReleaseAsync(
        PortalProfile profile,
        AppSettings settings,
        Stopwatch clock,
        CancellationToken releaseToken,
        CancellationToken cancellationToken)
    {
        if (!profile.SupportsPackageOpen) return null;

        var flow = new WebCcFlowClient(client, profile.LoginUri, logger);
        var info = await flow.GetInfoAsync(releaseToken).ConfigureAwait(false);

        if (info.NeedLogin)
        {
            logger?.Write(new(AppLogEvent.PortalDiagnostic,
                Message: "stage=getInfo needLogin=True",
                Protocol: "http"));
            return new(
                AuthenticationOutcome.Failed,
                PortalReasonCodes.SessionLost,
                UserMessage: "门户说登录会话已失效，请重试；若反复出现，请先在门户页面完成一次认证。",
                RecoveryUri: settings.PortalUri);
        }

        if (info.Online)
        {
            logger?.Write(new(AppLogEvent.PortalDiagnostic,
                Message: $"stage=openNet skipped=already_online packages={info.Packages.Count} elapsedMs={clock.ElapsedMilliseconds}",
                Protocol: "http"));
            return null;
        }

        var package = ResolvePackage(info.Packages, profile, settings);

        if (package is null)
        {
            if (info.Packages.Count == 0)
            {
                // 门户没给候选，也没说已上线：可能在放行过程中，交给联网确认判定。
                logger?.Write(new(AppLogEvent.PortalDiagnostic,
                    Message: "stage=openNet skipped=no_package",
                    Protocol: "http"));
                return null;
            }

            // 有候选但定不下来（自动选择关闭，或多个候选都对不上录制和设置）：不瞎猜，把候选给用户选。
            var choices = string.Join("、", info.Packages);
            var hint = settings.AutoSelectPackage
                ? $"门户提供了多个套餐（{choices}），无法判断该用哪一个。请在「网络设置 → 套餐名」中填写其中一个后重试。"
                : $"门户要求在登录后选择套餐（{choices}），但自动选择已关闭且没有填写套餐名。请在「网络设置 → 套餐名」中填写。";
            logger?.Write(new(AppLogEvent.PortalDiagnostic,
                Message: $"stage=openNet skipped=ambiguous_packages count={info.Packages.Count}",
                Protocol: "http"));
            return new(
                AuthenticationOutcome.ExternalActionRequired,
                PortalReasonCodes.PackageRequired,
                ExternalActionKind.OpenPortal,
                UserMessage: hint,
                RecoveryUri: settings.PortalUri);
        }

        var step = await flow.OpenNetAsync(package, releaseToken).ConfigureAwait(false);

        logger?.Write(new(AppLogEvent.PortalDiagnostic,
            Message: $"stage=openNet package={package} accepted={step.Accepted} needLogin={step.NeedLogin} external={step.NeedsExternalAction} pendingReconnect={step.PendingReconnect} elapsedMs={clock.ElapsedMilliseconds}",
            TechnicalDetail: step.RawSnippet,
            Protocol: "http"));

        if (step.PendingReconnect && !string.IsNullOrWhiteSpace(step.ReconnectToken))
        {
            // 新设备第一次上线：门户页面在 OpenNet 回 192 后会每秒 POST ReConnect(Token) 直到 Result=true。
            // 这段可能超过登录阶段的 AuthenticationTimeout，用独立窗口（门户给的 Sec，缺省 60 秒），只受调用方取消约束。
            var reconnect = await flow
                .ReConnectAsync(step.ReconnectToken, step.ReconnectSeconds, _reconnectPollInterval, cancellationToken)
                .ConfigureAwait(false);
            logger?.Write(new(AppLogEvent.PortalDiagnostic,
                Message: $"stage=reconnect accepted={reconnect.Accepted} rejected={reconnect.Rejected} needLogin={reconnect.NeedLogin} timedOut={reconnect.TimedOut} elapsedMs={clock.ElapsedMilliseconds}",
                TechnicalDetail: reconnect.RawSnippet,
                Protocol: "http"));

            if (reconnect.Accepted) return null;

            if (reconnect.NeedLogin)
            {
                return new(
                    AuthenticationOutcome.Failed,
                    PortalReasonCodes.SessionLost,
                    UserMessage: "门户在等待新设备上线时要求重新登录，请重试。",
                    RecoveryUri: settings.PortalUri);
            }

            if (reconnect.TimedOut)
            {
                return new(
                    AuthenticationOutcome.Failed,
                    PortalReasonCodes.ReconnectTimeout,
                    UserMessage: "新设备首次上线仍在等待门户激活：请稍后重试，或在门户页面手动选择套餐上线。",
                    RecoveryUri: settings.PortalUri);
            }

            return new(
                AuthenticationOutcome.Failed,
                PortalReasonCodes.ReconnectFailed,
                UserMessage: $"门户没有完成新设备首次上线：{reconnect.Message ?? "没有返回原因"}",
                RecoveryUri: settings.PortalUri);
        }

        if (step.Accepted) return null;

        if (step.NeedLogin)
        {
            return new(
                AuthenticationOutcome.Failed,
                PortalReasonCodes.SessionLost,
                UserMessage: "门户在处理套餐时要求重新登录，请重试。",
                RecoveryUri: settings.PortalUri);
        }

        if (step.NeedsExternalAction)
        {
            return new(
                AuthenticationOutcome.ExternalActionRequired,
                PortalReasonCodes.ExternalActionNeeded,
                ExternalActionKind.OpenPortal,
                UserMessage: "门户要求二次认证（验证码/短信确认），请在门户页面完成后重试。",
                RecoveryUri: settings.PortalUri);
        }

        if (WebCcFlowClient.IsDeviceLimitMessage(step.Message))
        {
            return new(
                AuthenticationOutcome.ExternalActionRequired,
                "device_limit",
                ExternalActionKind.DeviceLimit,
                UserMessage: $"门户提示「{step.Message}」：先在门户里下线其它设备，再重试。",
                RecoveryUri: settings.PortalUri);
        }

        if (WebCcFlowClient.IsPhoneVerificationMessage(step.Message))
        {
            // 「套餐上线失败(须要验证手机)!」不是套餐名写错，而是运营商要求用绑定手机号验证；别让用户去改套餐名。
            logger?.Write(new(AppLogEvent.PortalDiagnostic,
                Message: "stage=openNet reason=phone_verification",
                Protocol: "http"));
            return new(
                AuthenticationOutcome.ExternalActionRequired,
                PortalReasonCodes.PhoneVerification,
                ExternalActionKind.PhoneVerification,
                UserMessage: $"门户要求先验证套餐绑定的手机号：{step.Message} 验证完成后请在门户页面重新选择套餐上线。",
                RecoveryUri: settings.PortalUri);
        }

        var mentionsPackage = step.Message?.Contains("套餐", StringComparison.Ordinal) == true;
        return new(
            AuthenticationOutcome.Failed,
            mentionsPackage ? PortalReasonCodes.PackageRejected : PortalReasonCodes.OpenNetFailed,
            UserMessage: mentionsPackage
                ? $"门户拒绝了套餐「{package}」：{step.Message} 请在「网络设置 → 套餐名」里换成门户提供的套餐名。"
                : $"门户没有接受开网请求：{step.Message ?? "没有返回原因"}",
            RecoveryUri: settings.PortalUri);
    }

    private static string? ResolvePackage(
        IReadOnlyList<string> packages,
        PortalProfile profile,
        AppSettings settings)
    {
        // 套餐选择不是写死的关键词：设置里填的套餐名优先；否则用录制到的 OpenNet 请求里的套餐；
        // 都不可用时才退回点击文本，并且不把「知道了 / 是 / 否」这类弹窗按钮当成套餐。
        var recorded = PortalPackageSelector.DeriveRecorded(
            profile.FollowUps,
            profile.PackageName,
            settings.RecordedSequence?.Clicks.Select(step => step.Description) ?? []);

        if (!string.IsNullOrWhiteSpace(settings.PortalPackageName))
        {
            return PortalPackageSelector.Select(packages, settings.PortalPackageName, recorded)
                ?? settings.PortalPackageName.Trim();
        }

        if (!settings.AutoSelectPackage) return null;

        return PortalPackageSelector.Select(packages, null, recorded);
    }

    /// <summary>
    /// 门户已接受请求后的联网确认：网络放行通常比响应晚几秒到十几秒。
    /// 两个判定源：门户自己的 GetInfo（局域网内、不依赖外网）+ 外网断言探测。
    /// </summary>
    private async Task<AuthenticationResult> ConfirmOnlineAsync(
        AppSettings settings,
        PortalProfile profile,
        Stopwatch clock,
        CancellationToken cancellationToken)
    {
        var window = _confirmWindowOverride ?? settings.EffectivePostAuthProbeWindow;
        if (window > settings.AuthenticationTimeout)
        {
            logger?.Write(new(AppLogEvent.PortalDiagnostic,
                Message: $"confirm_window_clipped window_ms={(int)window.TotalMilliseconds} limit_ms={(int)settings.AuthenticationTimeout.TotalMilliseconds}",
                Protocol: "http"));
            window = settings.AuthenticationTimeout;
        }

        var deadline = DateTime.UtcNow + window;
        var timeout = settings.ProbeTimeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(8) : settings.ProbeTimeout;
        var attempt = 0;
        var portalOracle = profile.SupportsPackageOpen
            ? new WebCcFlowClient(client, profile.LoginUri, logger)
            : null;

        while (DateTime.UtcNow < deadline)
        {
            attempt++;

            if (portalOracle is not null)
            {
                var info = await portalOracle.GetInfoAsync(cancellationToken).ConfigureAwait(false);
                if (!info.NeedLogin && info.Online)
                {
                    logger?.Write(new(AppLogEvent.PortalDiagnostic,
                        Message: $"stage=confirm online=True source=portal attempt={attempt} elapsedMs={clock.ElapsedMilliseconds}",
                        Protocol: "http"));
                    return AuthenticationResult.Success();
                }
            }

            var connectivity = await probe.CheckAsync(settings.ProbeUri, timeout, cancellationToken)
                .ConfigureAwait(false);
            logger?.Write(new(AppLogEvent.PortalDiagnostic,
                Message: $"probe attempt={attempt} online={connectivity.IsOnline} reason={connectivity.Reason} elapsedMs={clock.ElapsedMilliseconds}",
                Protocol: "http"));

            if (connectivity.IsOnline)
            {
                logger?.Write(new(AppLogEvent.PortalDiagnostic,
                    Message: $"stage=confirm online=True source=probe attempt={attempt} elapsedMs={clock.ElapsedMilliseconds}",
                    Protocol: "http"));
                return AuthenticationResult.Success();
            }

            await Task.Delay(600, cancellationToken).ConfigureAwait(false);
        }

        logger?.Write(new(AppLogEvent.PortalDiagnostic,
            Message: $"stage=confirm online=False reason={PortalReasonCodes.StillOffline} window_ms={(int)window.TotalMilliseconds} elapsedMs={clock.ElapsedMilliseconds}",
            Protocol: "http"));
        // 不谎报：门户已接受但网络没放行，通常意味着还有一步（选套餐/二次认证）没完成。
        return new(
            AuthenticationOutcome.Failed,
            PortalReasonCodes.StillOffline,
            UserMessage: "门户已经接受登录，但网络还没放行：如果页面还要求选套餐或做二次确认，请打开门户完成一次。",
            RecoveryUri: settings.PortalUri);
    }

    /// <summary>
    /// 重放登录之后的后续请求（套餐/运营商选择）。单个失败不中断，最终由联网探测判定。
    /// </summary>
    private async Task RunFollowUpsAsync(PortalProfile profile, CancellationToken cancellationToken)
    {
        if (profile.FollowUps is not { Count: > 0 } followUps) return;

        foreach (var followUp in followUps)
        {
            try
            {
                using var request = new HttpRequestMessage(new HttpMethod(followUp.Method), followUp.Uri);
                if (!string.IsNullOrEmpty(followUp.Body))
                {
                    request.Content = followUp.BodyFormat == PortalBodyFormat.Json
                        ? new StringContent(followUp.Body, Encoding.UTF8, "application/json")
                        : new StringContent(followUp.Body, Encoding.UTF8, "application/x-www-form-urlencoded");
                }

                using var response = await client
                    .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                    .ConfigureAwait(false);
                logger?.Write(new(AppLogEvent.PortalDiagnostic,
                    Message: $"followup {followUp.Method} {followUp.Uri.AbsolutePath} status={(int)response.StatusCode}",
                    Protocol: "http"));
            }
            catch (HttpRequestException)
            {
                logger?.Write(new(AppLogEvent.PortalDiagnostic,
                    Message: $"followup {followUp.Method} {followUp.Uri.AbsolutePath} failed",
                    Protocol: "http"));
            }
        }
    }

    /// <summary>把响应正文压成单行并抹掉凭据（含加密后的密码与长十六进制串），供日志排查。</summary>
    private static string SafeSummary(string body, PortalCredential credential)
    {
        var text = string.Join(' ', (body ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (!string.IsNullOrEmpty(credential.Username))
            text = text.Replace(credential.Username, "***", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(credential.Password))
            text = text.Replace(credential.Password, "***", StringComparison.Ordinal);

        text = SecretAssignment.Replace(text, MaskSecretValue);
        text = HexSecret.Replace(text, "***");
        return text.Length <= 240 ? text : text[..240];
    }

    /// <summary>把 "password":"xxx" 的值换成星号，但保留字段名，便于看出是哪个参数。</summary>
    private static string MaskSecretValue(Match match) =>
        string.Concat("\"", match.Groups["name"].Value, "\":\"***\"");

    /// <summary>
    /// 协议里没记预热地址时的兜底：先访问站点根（会话 Cookie 通常在这里下发），再访问登录地址本身。
    /// </summary>
    private static IReadOnlyList<Uri> WarmupFallback(Uri loginUri) =>
        loginUri.AbsolutePath is "/" or ""
            ? [loginUri]
            : [new Uri(loginUri, "/"), loginUri];

    private async Task<PortalContext> WarmupAsync(
        PortalProfile profile,
        PortalContext context,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<Uri> targets = profile.WarmupUris is { Count: > 0 }
            ? profile.WarmupUris
            : WarmupFallback(profile.LoginUri);
        var extracted = new Dictionary<string, string>(context.Extracted, StringComparer.Ordinal);
        foreach (var uri in targets)
        {
            try
            {
                using var response = await client
                    .GetAsync(uri, HttpCompletionOption.ResponseContentRead, cancellationToken)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) continue;
                var html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                foreach (var pair in PortalContextResolver.ExtractFromPage(uri, html))
                    extracted[pair.Key] = pair.Value;
            }
            catch (HttpRequestException)
            {
                // 预热失败不致命：隐藏字段可能已在地址栏查询串里，或门户不要求。
            }
        }

        return context.WithExtracted(extracted);
    }
}
