using Microsoft.Playwright;
using SchoolNetAutoAuth.Core.Authentication;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Core.Contracts;
using SchoolNetAutoAuth.Infrastructure.Portal;

namespace SchoolNetAutoAuth.Infrastructure.Automation;

public sealed class PlaywrightAuthenticationRunner(
    EdgeSessionFactory sessions,
    LocatorResolver resolver,
    ICredentialStore credentials,
    IConnectivityProbe probe) : IAuthenticationRunner
{
    public async Task<AuthenticationResult> AuthenticateAsync(AppSettings settings, AuthenticationAttempt attempt, CancellationToken cancellationToken)
    {
        if (settings.RecordedSequence is null)
            return new(AuthenticationOutcome.RecordingRequired, "recording_missing");
        if (settings.PortalUri is not { IsAbsoluteUri: true } portalUri)
            return new(AuthenticationOutcome.RecordingRequired, "portal_not_configured",
                UserMessage: "尚未填写认证地址，无法执行自动认证。");

        EdgeSession? session = null;
        try
        {
            var sequence = settings.RecordedSequence;
            var credential = await credentials.ReadAsync(cancellationToken);
            session = await sessions.LaunchAsync(EdgeSessionMode.BackgroundAuthentication, cancellationToken);
            var page = session.Context.Pages.FirstOrDefault() ?? await session.Context.NewPageAsync();
            var externalActions = new ExternalActionPageObserver(session.Context, credential);
            var externalActionGuard = new ExternalActionGuard(probe);
            await externalActions.AttachAsync(page);
            var pagesByKey = new Dictionary<string, IPage>(StringComparer.Ordinal)
            {
                [sequence.Credentials.PageKey] = page
            };
            var timeout = (float)settings.AuthenticationTimeout.TotalMilliseconds;
            await page.GotoAsync(portalUri.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = timeout }).WaitAsync(cancellationToken);

            // 门户在会话仍有效时不再显示登录框：本机已在线显示「本机已上线」，本机离线但账号已登录只显示套餐选择。
            // 所以先识别当前这一屏，再决定填凭据、跳过登录步骤，还是直接判定成功/需要人工。
            var initialState = await WaitForKnownPageStateAsync(page, sequence.Credentials, settings.AuthenticationTimeout, cancellationToken);
            if (initialState == BrowserPortalPageState.Online)
                return await CloseAndReturnAsync(AuthenticationResult.Success());
            if (initialState == BrowserPortalPageState.DeviceLimit)
                return await CloseAndReturnAsync(DeviceLimitResult(portalUri));

            var skipLoginClicks = false;
            if (initialState == BrowserPortalPageState.LoginForm)
            {
                var username = resolver.Resolve(page, sequence.Credentials.Username);
                var password = resolver.Resolve(page, sequence.Credentials.Password);
                await Task.Delay(1500, cancellationToken);
                if (string.IsNullOrWhiteSpace(await username.InputValueAsync()) || string.IsNullOrWhiteSpace(await password.InputValueAsync()))
                {
                    if (credential is null) return new(AuthenticationOutcome.CredentialsRequired, "credentials_missing");
                    await username.FillAsync(credential.Username).WaitAsync(cancellationToken);
                    await password.FillAsync(credential.Password).WaitAsync(cancellationToken);
                }
            }
            else if (initialState == BrowserPortalPageState.PackageSelection)
            {
                // 会话已有效，没有登录框也没有登录按钮：直接从选套餐那一步开始重放。
                skipLoginClicks = true;
            }
            else
            {
                return await CloseAndReturnAsync(new(
                    AuthenticationOutcome.Failed, "browser_failed",
                    UserMessage: "无法识别门户页面当前状态，请检查认证地址或稍后重试。",
                    RecoveryUri: portalUri));
            }

            var stepWait = settings.AuthenticationTimeout < TimeSpan.FromSeconds(5) ? settings.AuthenticationTimeout : TimeSpan.FromSeconds(5);
            var stepTimeoutMs = (float)stepWait.TotalMilliseconds;
            foreach (var step in RecordedSequenceOrderer.Order(sequence.Clicks))
            {
                // 「知道了 / 是 / 否 / 取消」是弹窗按钮，不驱动登录或开网；重放时点了取消还可能把已发起的开网取消掉。
                if (PortalPackageSelector.IsTransientClickLabel(step.Description)) continue;

                var isLoginClick = PortalPackageSelector.IsLoginClickLabel(step.Description);
                if ((skipLoginClicks || initialState == BrowserPortalPageState.PackageSelection) && isLoginClick) continue;

                var targetPage = await ResolvePageAsync(session.Context, pagesByKey, step, stepWait, cancellationToken);
                if (targetPage is null)
                {
                    // 已登录/已在线时登录按钮和它的页面都可能不在；跳过，不阻塞后面的套餐点击。
                    if (isLoginClick) continue;
                    var terminal = await CheckPageStateAsync(page, sequence.Credentials, portalUri, cancellationToken);
                    if (terminal is not null) return await CloseAndReturnAsync(terminal);
                    var blocked = await externalActionGuard.CheckAsync(externalActions, settings.ProbeUri, settings.ProbeTimeout, cancellationToken);
                    if (blocked is not null) return await CloseAndReturnAsync(blocked);
                    return new(AuthenticationOutcome.RecordingRequired, "recorded_page_unavailable");
                }

                var locator = resolver.Resolve(targetPage, step.Locator);
                try
                {
                    await locator.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = stepTimeoutMs }).WaitAsync(cancellationToken);
                }
                catch (PlaywrightException)
                {
                    // 登录按钮不存在，说明页面已经越过登录步骤；短暂等待后跳过，继续点套餐。
                    if (isLoginClick) continue;
                    var terminal = await CheckPageStateAsync(page, sequence.Credentials, portalUri, cancellationToken);
                    if (terminal is not null) return await CloseAndReturnAsync(terminal);
                    var blocked = await externalActionGuard.CheckAsync(externalActions, settings.ProbeUri, settings.ProbeTimeout, cancellationToken);
                    if (blocked is not null) return await CloseAndReturnAsync(blocked);
                    return new(AuthenticationOutcome.RecordingRequired, "recorded_element_unavailable");
                }

                await locator.ClickAsync().WaitAsync(cancellationToken);
                await Task.Delay(250, cancellationToken);

                var afterClick = await CheckPageStateAsync(page, sequence.Credentials, portalUri, cancellationToken);
                if (afterClick is not null) return await CloseAndReturnAsync(afterClick);

                var result = await externalActionGuard.CheckAsync(
                    externalActions,
                    settings.ProbeUri,
                    settings.ProbeTimeout,
                    cancellationToken,
                    probeWithoutDetection: false);
                if (result is not null) return await CloseAndReturnAsync(result);
            }

            var deadline = DateTime.UtcNow + settings.AuthenticationTimeout;
            while (DateTime.UtcNow < deadline)
            {
                // 门户页面自己说「本机已上线」就是放行信号；外网探测和弹窗检测作为补充。
                var pageState = await CheckPageStateAsync(page, sequence.Credentials, portalUri, cancellationToken);
                if (pageState is not null) return await CloseAndReturnAsync(pageState);

                var result = await externalActionGuard.CheckAsync(externalActions, settings.ProbeUri, settings.ProbeTimeout, cancellationToken);
                if (result is not null) return await CloseAndReturnAsync(result);
                await Task.Delay(1000, cancellationToken);
            }
            var recoveryUrl = session.Context.Pages.FirstOrDefault()?.Url;
            await session.DisposeAsync();
            session = null;
            return new(AuthenticationOutcome.Failed, "connectivity_not_restored",
                UserMessage: "认证后仍无法联网。",
                RecoveryUri: ResolveRecoveryUri(recoveryUrl) ?? portalUri);

            async Task<AuthenticationResult?> CheckPageStateAsync(IPage currentPage, RecordedCredentialLocators credentialLocators, Uri recoveryUri, CancellationToken token)
            {
                var state = await ReadPageStateAsync(currentPage, credentialLocators, token);
                if (state == BrowserPortalPageState.Online) return AuthenticationResult.Success();
                if (state == BrowserPortalPageState.DeviceLimit) return DeviceLimitResult(recoveryUri);
                return null;
            }

            async Task<AuthenticationResult> CloseAndReturnAsync(AuthenticationResult result)
            {
                if (result.Outcome == AuthenticationOutcome.ExternalActionRequired && result.RecoveryUri is null && session is not null)
                    result = result with { RecoveryUri = ResolveRecoveryUri(session.Context.Pages.FirstOrDefault()?.Url) ?? portalUri };
                if (session is null) return result;
                var current = session;
                session = null;
                await current.DisposeAsync();
                return result;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return new(AuthenticationOutcome.Cancelled, "cancelled"); }
        catch (PlaywrightException ex)
        {
            if ((await probe.CheckAsync(settings.ProbeUri, settings.ProbeTimeout, cancellationToken)).IsOnline)
                return AuthenticationResult.Success();
            var url = session?.Context.Pages.FirstOrDefault()?.Url;
            if (session is not null) { await session.DisposeAsync(); session = null; }
            return new(AuthenticationOutcome.RecordingRequired, "portal_element_failed", UserMessage: $"认证页面操作失败：{ex.Message}", RecoveryUri: ResolveRecoveryUri(url) ?? portalUri);
        }
        catch (Exception ex)
        {
            if ((await probe.CheckAsync(settings.ProbeUri, settings.ProbeTimeout, cancellationToken)).IsOnline)
                return AuthenticationResult.Success();
            var url = session?.Context.Pages.FirstOrDefault()?.Url;
            if (session is not null) { await session.DisposeAsync(); session = null; }
            return new(AuthenticationOutcome.Failed, "browser_failed", UserMessage: $"浏览器认证失败：{ex.Message}", RecoveryUri: ResolveRecoveryUri(url) ?? portalUri);
        }
        finally { if (session is not null) await session.DisposeAsync(); }
    }

    private static AuthenticationResult DeviceLimitResult(Uri recoveryUri) => new(
        AuthenticationOutcome.ExternalActionRequired,
        "device_limit",
        ExternalActionKind.DeviceLimit,
        UserMessage: "门户提示当前账号同时上线数量已达上限，请先下线其他设备后再试。",
        RecoveryUri: recoveryUri);

    private async Task<BrowserPortalPageState> WaitForKnownPageStateAsync(
        IPage page, RecordedCredentialLocators credentialLocators, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        var state = BrowserPortalPageState.Unknown;
        while (DateTime.UtcNow < deadline)
        {
            state = await ReadPageStateAsync(page, credentialLocators, cancellationToken);
            if (state != BrowserPortalPageState.Unknown) return state;
            await Task.Delay(200, cancellationToken);
        }
        return state;
    }

    private async Task<BrowserPortalPageState> ReadPageStateAsync(
        IPage page, RecordedCredentialLocators credentialLocators, CancellationToken cancellationToken)
    {
        var body = string.Empty;
        try
        {
            body = await page.Locator("body").InnerTextAsync(new() { Timeout = 1000 }).WaitAsync(cancellationToken);
        }
        catch (PlaywrightException) { }
        catch (TimeoutException) { }

        var hasVisibleLoginForm = false;
        try
        {
            var username = resolver.Resolve(page, credentialLocators.Username);
            var password = resolver.Resolve(page, credentialLocators.Password);
            hasVisibleLoginForm = await username.IsVisibleAsync() && await password.IsVisibleAsync();
        }
        catch (PlaywrightException) { }
        catch (ArgumentException) { }

        return BrowserPortalPageClassifier.Classify(body, hasVisibleLoginForm);
    }

    private static async Task<IPage?> ResolvePageAsync(
        IBrowserContext context,
        IDictionary<string, IPage> pagesByKey,
        RecordedClickStep step,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (pagesByKey.TryGetValue(step.PageKey, out var mapped) && !mapped.IsClosed && RecordedPageMatcher.Matches(mapped.Url, step.UrlPattern))
                return mapped;

            var candidate = context.Pages.FirstOrDefault(p => !p.IsClosed && RecordedPageMatcher.Matches(p.Url, step.UrlPattern));
            if (candidate is not null)
            {
                pagesByKey[step.PageKey] = candidate;
                return candidate;
            }
            await Task.Delay(100, cancellationToken);
        }
        return null;
    }

    private static Uri? ResolveRecoveryUri(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            ? uri
            : null;
}
