using SchoolNetAutoAuth.Core.Authentication;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Core.Contracts;
using SchoolNetAutoAuth.Infrastructure.Portal;

namespace SchoolNetAutoAuth.Infrastructure.Tests.Portal;

public sealed class PortalRunnerSelectorTests
{
    private sealed class StubRunner(params AuthenticationResult[] results) : IAuthenticationRunner
    {
        private int _index;
        public int Calls { get; private set; }

        public Task<AuthenticationResult> AuthenticateAsync(
            AppSettings settings, AuthenticationAttempt attempt, CancellationToken cancellationToken)
        {
            Calls++;
            var result = results[Math.Min(_index, results.Length - 1)];
            _index++;
            return Task.FromResult(result);
        }
    }

    private static AppSettings Settings(PortalMode mode) => AppSettings.CreateDefault() with
    {
        TargetSsid = "CAMPUS",
        PortalUri = new Uri("http://2.2.2.2"),
        RecordedSequence = new RecordedClickSequence(
            1,
            DateTimeOffset.UtcNow,
            new RecordedCredentialLocators(new(LocatorStrategy.Label, "账号"), new(LocatorStrategy.Label, "密码")),
            [new RecordedClickStep(1, "page-1", "http://2.2.2.2", new(LocatorStrategy.Text, "登录"), "登录")],
            new PortalProfile(
                PortalProfile.CurrentVersion,
                PortalProtocol.HttpForm,
                new Uri("http://2.2.2.2/login"),
                "POST",
                PortalBodyFormat.FormUrlEncoded,
                [
                    new PortalField("userAccount", PortalValueSource.Username),
                    new PortalField("userPassword", PortalValueSource.Password)
                ],
                new PortalSuccessRule(PortalSuccessKind.Status, ExpectedStatus: 302))),
        AuthenticationMode = mode
    };

    private static readonly AuthenticationResult Ok = AuthenticationResult.Success();
    private static readonly AuthenticationResult ProtocolFailed =
        new(AuthenticationOutcome.Failed, PortalReasonCodes.ProtocolFailed);

    [Fact]
    public async Task Auto_UsesHttpOnly_WhenHttpSucceeds()
    {
        var http = new StubRunner(Ok);
        var browser = new StubRunner(Ok);
        var selector = new PortalRunnerSelector(http, browser, new PortalFallbackState());

        var result = await selector.AuthenticateAsync(Settings(PortalMode.Auto), new(1, 1, false), CancellationToken.None);

        Assert.Equal(1, http.Calls);
        Assert.Equal(0, browser.Calls);
        Assert.Equal("success:http", result.ReasonCode);
    }

    [Fact]
    public async Task Auto_FallsBackToBrowser_WhenHttpProtocolFails()
    {
        var http = new StubRunner(ProtocolFailed);
        var browser = new StubRunner(Ok);
        var selector = new PortalRunnerSelector(http, browser, new PortalFallbackState());

        var result = await selector.AuthenticateAsync(Settings(PortalMode.Auto), new(1, 1, false), CancellationToken.None);

        Assert.Equal(1, http.Calls);
        Assert.Equal(1, browser.Calls);
        Assert.Equal("success:browser", result.ReasonCode);
    }

    [Fact]
    public async Task Auto_DegradesAfterTwoProtocolFailures()
    {
        var http = new StubRunner(ProtocolFailed);
        var browser = new StubRunner(Ok);
        var fallback = new PortalFallbackState();
        var selector = new PortalRunnerSelector(http, browser, fallback);
        var settings = Settings(PortalMode.Auto);

        await selector.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);
        await selector.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);
        Assert.True(fallback.IsTemporarilyDegraded);

        http = new StubRunner(Ok);
        var degraded = new PortalRunnerSelector(http, browser, fallback);
        var result = await degraded.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

        Assert.Equal(0, http.Calls);
        Assert.Equal("success:browser", result.ReasonCode);
    }

    [Fact]
    public async Task Auto_RestoresHttp_AfterReset()
    {
        var http = new StubRunner(ProtocolFailed, Ok);
        var browser = new StubRunner(Ok);
        var fallback = new PortalFallbackState();
        var selector = new PortalRunnerSelector(http, browser, fallback);
        var settings = Settings(PortalMode.Auto);

        await selector.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);
        await selector.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);
        fallback.Reset();
        http = new StubRunner(Ok);
        var recovered = new PortalRunnerSelector(http, browser, fallback);
        var result = await recovered.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

        Assert.Equal(1, http.Calls);
        Assert.Equal("success:http", result.ReasonCode);
    }

    [Fact]
    public async Task HttpMode_DoesNotFallBack_WhenProtocolFails()
    {
        var http = new StubRunner(ProtocolFailed);
        var browser = new StubRunner(Ok);
        var selector = new PortalRunnerSelector(http, browser, new PortalFallbackState());

        var result = await selector.AuthenticateAsync(Settings(PortalMode.Http), new(1, 1, false), CancellationToken.None);

        Assert.Equal(1, http.Calls);
        Assert.Equal(0, browser.Calls);
        Assert.EndsWith(":http", result.ReasonCode, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpMode_FallsBackToBrowser_WhenProfileMissing()
    {
        // Http 模式但还没有直连协议：有效模式按 Browser 处理，不会启动直连执行器。
        var http = new StubRunner(Ok);
        var browser = new StubRunner(Ok);
        var selector = new PortalRunnerSelector(http, browser, new PortalFallbackState());
        var settings = Settings(PortalMode.Http) with
        {
            RecordedSequence = Settings(PortalMode.Http).RecordedSequence! with { Profile = null }
        };

        var result = await selector.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

        Assert.Equal(0, http.Calls);
        Assert.Equal(1, browser.Calls);
        Assert.Equal("success:browser", result.ReasonCode);
    }

    [Fact]
    public async Task BrowserMode_NeverTouchesHttp()
    {
        var http = new StubRunner(Ok);
        var browser = new StubRunner(Ok);
        var selector = new PortalRunnerSelector(http, browser, new PortalFallbackState());

        var result = await selector.AuthenticateAsync(Settings(PortalMode.Browser), new(1, 1, false), CancellationToken.None);

        Assert.Equal(0, http.Calls);
        Assert.Equal("success:browser", result.ReasonCode);
    }

    [Fact]
    public async Task Auto_DoesNotFallBack_WhenCredentialsRejected()
    {
        var http = new StubRunner(new AuthenticationResult(AuthenticationOutcome.CredentialsRequired, PortalReasonCodes.CredentialsRejected));
        var browser = new StubRunner(Ok);
        var selector = new PortalRunnerSelector(http, browser, new PortalFallbackState());

        var result = await selector.AuthenticateAsync(Settings(PortalMode.Auto), new(1, 1, false), CancellationToken.None);

        Assert.Equal(0, browser.Calls);
        Assert.Equal(AuthenticationOutcome.CredentialsRequired, result.Outcome);
    }

    [Fact]
    public async Task Auto_DoesNotFallBack_WhenPortalLoggedInButOffline_AndRecordingHasOnlyLogin()
    {
        // 录制里只有登录一步：换成浏览器也补不上「选套餐」那步，别白跑一趟。
        var http = new StubRunner(new AuthenticationResult(
            AuthenticationOutcome.Failed, PortalReasonCodes.StillOffline));
        var browser = new StubRunner(Ok);
        var selector = new PortalRunnerSelector(http, browser, new PortalFallbackState());

        var result = await selector.AuthenticateAsync(Settings(PortalMode.Auto), new(1, 1, false), CancellationToken.None);

        Assert.Equal(0, browser.Calls);
        Assert.Equal(AuthenticationOutcome.Failed, result.Outcome);
    }

    [Fact]
    public async Task Auto_FallsBack_WhenReleaseStepMissing_AndRecordingHasExtraClicks()
    {
        // 录制里录到了「学生-联通-200M」那一步：浏览器能替用户点完，才值得回落。
        var settings = Settings(PortalMode.Auto) with
        {
            RecordedSequence = Settings(PortalMode.Auto).RecordedSequence! with
            {
                Clicks =
                [
                    new RecordedClickStep(1, "page-1", "http://2.2.2.2", new(LocatorStrategy.Text, "登录"), "登录"),
                    new RecordedClickStep(2, "page-1", "http://2.2.2.2", new(LocatorStrategy.Text, "学生-联通-200M"), "学生-联通-200M")
                ]
            }
        };
        var http = new StubRunner(new AuthenticationResult(
            AuthenticationOutcome.Failed, PortalReasonCodes.StillOffline));
        var browser = new StubRunner(Ok);
        var selector = new PortalRunnerSelector(http, browser, new PortalFallbackState());

        var result = await selector.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

        Assert.Equal(1, browser.Calls);
        Assert.Equal(AuthenticationOutcome.Succeeded, result.Outcome);
    }

    [Fact]
    public async Task Auto_FallsBack_WhenPortalDemandsPackageChoice()
    {
        var settings = Settings(PortalMode.Auto) with
        {
            RecordedSequence = Settings(PortalMode.Auto).RecordedSequence! with
            {
                Clicks =
                [
                    new RecordedClickStep(1, "page-1", "http://2.2.2.2", new(LocatorStrategy.Text, "登录"), "登录"),
                    new RecordedClickStep(2, "page-1", "http://2.2.2.2", new(LocatorStrategy.Text, "学生-联通-200M"), "学生-联通-200M")
                ]
            }
        };
        var http = new StubRunner(new AuthenticationResult(
            AuthenticationOutcome.ExternalActionRequired,
            PortalReasonCodes.PackageRequired,
            ExternalAction: ExternalActionKind.OpenPortal));
        var browser = new StubRunner(Ok);
        var selector = new PortalRunnerSelector(http, browser, new PortalFallbackState());

        var result = await selector.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

        Assert.Equal(1, browser.Calls);
        Assert.Equal(AuthenticationOutcome.Succeeded, result.Outcome);
    }

    [Fact]
    public async Task Auto_FallsBack_WhenBrowserMayHaveStoredCredentials()
    {
        var http = new StubRunner(new AuthenticationResult(AuthenticationOutcome.CredentialsRequired, "credentials_missing"));
        var browser = new StubRunner(Ok);
        var selector = new PortalRunnerSelector(http, browser, new PortalFallbackState());

        var result = await selector.AuthenticateAsync(Settings(PortalMode.Auto), new(1, 1, false), CancellationToken.None);

        Assert.Equal(1, browser.Calls);
        Assert.Equal(AuthenticationOutcome.Succeeded, result.Outcome);
    }
}
