using SchoolNetAutoAuth.Core.Authentication;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Core.Contracts;
using SchoolNetAutoAuth.Infrastructure.Portal;

namespace SchoolNetAutoAuth.Infrastructure.Tests.Portal;

/// <summary>
/// 直连认证的「最后一步」：WebCC 系门户登录成功后还要 GetInfo → OpenNet 选套餐才放行。
/// 这些用例锁住三件事：会自动补这一步、能挑对套餐、挑不出来时明确交给用户。
/// </summary>
public sealed class PortalReleaseFlowTests
{
    private sealed class FixedProbe(bool online) : IConnectivityProbe
    {
        public int Calls { get; private set; }

        public Task<ConnectivityResult> CheckAsync(Uri probeUri, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new ConnectivityResult(online, online ? "ok" : "timeout"));
        }
    }

    private sealed class FixedCredentialStore(PortalCredential? credential) : ICredentialStore
    {
        public Task<PortalCredential?> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(credential);
        public Task WriteAsync(PortalCredential value, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DeleteAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FixedNetworkMonitor : INetworkMonitor
    {
        public Task<NetworkSnapshot> GetSnapshotAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new NetworkSnapshot("校园网-5G", true));
    }

    private static PortalProfile CreateWebCcProfile(FakePortalServer server, string? packageName = null) => new(
        PortalProfile.CurrentVersion,
        PortalProtocol.WebCc,
        server.AuthUri,
        "POST",
        PortalBodyFormat.Json,
        [
            new PortalField("Username", PortalValueSource.Username),
            new PortalField("Password", PortalValueSource.Password),
            new PortalField(PortalProfile.ActionFieldName, PortalValueSource.Constant, "Login")
        ],
        new PortalSuccessRule(PortalSuccessKind.ProbeAfterPost),
        PackageName: packageName);

    private static AppSettings CreateSettings(
        FakePortalServer server,
        PortalProfile profile,
        string? configuredPackage = null,
        bool autoSelectPackage = true) => AppSettings.CreateDefault() with
    {
        TargetSsid = "校园网-5G",
        PortalUri = server.Root,
        ProbeUri = new Uri("https://www.example.com/probe"),
        PortalPackageName = configuredPackage,
        AutoSelectPackage = autoSelectPackage,
        RecordedSequence = new RecordedClickSequence(
            1,
            DateTimeOffset.UtcNow,
            new RecordedCredentialLocators(new(LocatorStrategy.Label, "账号"), new(LocatorStrategy.Label, "密码")),
            [
                new RecordedClickStep(1, "page-1", "http://127.0.0.1/", new(LocatorStrategy.Text, "登录"), "登录 / Log In"),
                new RecordedClickStep(2, "page-1", "http://127.0.0.1/", new(LocatorStrategy.Text, "学生-联通-200M"), "学生-联通-200M")
            ],
            profile)
    };

    private static (HttpPortalAuthenticationRunner Runner, HttpClient Client) CreateRunner(
        IConnectivityProbe probe,
        TimeSpan? reconnectPollInterval = null)
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true });
        var runner = new HttpPortalAuthenticationRunner(
            client,
            new PortalRequestBuilder(),
            new PortalContextResolver(new FixedNetworkMonitor()),
            new FixedCredentialStore(new PortalCredential("s2026001", "secret")),
            probe,
            logger: null,
            probeConfirmationWindow: TimeSpan.FromMilliseconds(500),
            reconnectPollInterval: reconnectPollInterval ?? TimeSpan.FromMilliseconds(50));
        return (runner, client);
    }

    [Fact]
    public async Task Authenticate_OpensConfiguredPackage_AndReportsSuccess()
    {
        await using var server = new FakePortalServer { Mode = FakePortalMode.WebCcPackage };
        var (runner, client) = CreateRunner(new FixedProbe(false));
        using (client)
        {
            var settings = CreateSettings(server, CreateWebCcProfile(server), configuredPackage: "学生-联通-200M");

            var result = await runner.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

            // 探针一直说离线，但门户已经选套餐开网：以门户为准，不能判失败。
            Assert.Equal(AuthenticationOutcome.Succeeded, result.Outcome);
            Assert.Equal(1, server.OpenNetCount);
            Assert.Contains(server.Requests, request =>
                request.Body is not null
                && request.Body.Contains("学生-联通-200M", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Authenticate_UsesRecordedPackage_WhenNothingConfigured()
    {
        await using var server = new FakePortalServer { Mode = FakePortalMode.WebCcPackage };
        var (runner, client) = CreateRunner(new FixedProbe(true));
        using (client)
        {
            var profile = CreateWebCcProfile(server, packageName: "教师-电信-100M");
            var settings = CreateSettings(server, profile);

            var result = await runner.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

            Assert.Equal(AuthenticationOutcome.Succeeded, result.Outcome);
            Assert.Equal(1, server.OpenNetCount);
            Assert.Contains(server.Requests, request =>
                request.Body is not null
                && request.Body.Contains("教师-电信-100M", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Authenticate_ReportsDeviceLimit_WhenPortalSaysTooManySessions()
    {
        await using var server = new FakePortalServer
        {
            Mode = FakePortalMode.WebCcPackage,
            RejectOpenNetWithDeviceLimit = true
        };
        var (runner, client) = CreateRunner(new FixedProbe(false));
        using (client)
        {
            var profile = CreateWebCcProfile(server);
            var settings = CreateSettings(server, profile);

            var result = await runner.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

            Assert.Equal(AuthenticationOutcome.ExternalActionRequired, result.Outcome);
            Assert.Equal("device_limit", result.ReasonCode);
            Assert.Equal(ExternalActionKind.DeviceLimit, result.ExternalAction);
            Assert.Contains("同时登录数", result.UserMessage ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Authenticate_UsesPackageFromRecordedClicks_WhenProfileHasNone()
    {
        // 老录制（协议 v1）没有 packageName，但点击序列里那次套餐点击还在：照样要能用。
        await using var server = new FakePortalServer { Mode = FakePortalMode.WebCcPackage };
        var (runner, client) = CreateRunner(new FixedProbe(true));
        using (client)
        {
            var baseSettings = CreateSettings(server, CreateWebCcProfile(server));
            var settings = baseSettings with
            {
                RecordedSequence = baseSettings.RecordedSequence! with
                {
                    Clicks =
                    [
                        new RecordedClickStep(1, "page-1", "http://127.0.0.1/", new(LocatorStrategy.Text, "登录"), "登录 / Log In"),
                        new RecordedClickStep(2, "page-1", "http://127.0.0.1/", new(LocatorStrategy.Text, "教师-电信-100M"), "教师-电信-100M")
                    ]
                }
            };

            var result = await runner.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

            Assert.Equal(AuthenticationOutcome.Succeeded, result.Outcome);
            Assert.Contains(server.Requests, request =>
                request.Body is not null
                && request.Body.Contains("教师-电信-100M", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Authenticate_AsksUserToChoose_WhenMultipleCandidatesAndNothingRecorded()
    {
        // 别人的账号可选套餐和「学生-联通-200M」不一样：没有任何依据时绝不猜，把候选列给用户。
        await using var server = new FakePortalServer { Mode = FakePortalMode.WebCcPackage };
        var (runner, client) = CreateRunner(new FixedProbe(true));
        using (client)
        {
            var baseSettings = CreateSettings(server, CreateWebCcProfile(server));
            var settings = baseSettings with
            {
                RecordedSequence = baseSettings.RecordedSequence! with
                {
                    Clicks =
                    [
                        new RecordedClickStep(1, "page-1", "http://127.0.0.1/", new(LocatorStrategy.Text, "登录"), "登录 / Log In")
                    ]
                }
            };

            var result = await runner.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

            Assert.Equal(AuthenticationOutcome.ExternalActionRequired, result.Outcome);
            Assert.Equal(PortalReasonCodes.PackageRequired, result.ReasonCode);
            Assert.Equal(ExternalActionKind.OpenPortal, result.ExternalAction);
            Assert.Equal(0, server.OpenNetCount);
            Assert.Contains("学生-联通-200M", result.UserMessage ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("教师-电信-100M", result.UserMessage ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Authenticate_PollsReconnect_WhenNewDeviceReturns192()
    {
        // 换账号后本机对新账号是新设备：OpenNet 回 192 + Token，必须像门户页面一样轮询 ReConnect 才算走完最后一步。
        await using var server = new FakePortalServer
        {
            Mode = FakePortalMode.WebCcPackage,
            RequireReconnect = true,
            ReconnectWaits = 2,
            ReconnectSeconds = 10
        };
        var (runner, client) = CreateRunner(new FixedProbe(false));
        using (client)
        {
            var settings = CreateSettings(server, CreateWebCcProfile(server), configuredPackage: "教师-电信-100M");

            var result = await runner.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

            Assert.Equal(AuthenticationOutcome.Succeeded, result.Outcome);
            Assert.Equal(1, server.OpenNetCount);
            Assert.Equal(3, server.ReconnectCount);
            Assert.Contains(server.Requests, request =>
                request.Body is not null && request.Body.Contains("ReConnect", StringComparison.Ordinal));
            Assert.Contains(server.Requests, request =>
                request.Body is not null && request.Body.Contains("fixture-token", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Authenticate_ReportsReconnectTimeout_WhenPortalNeverReleases()
    {
        await using var server = new FakePortalServer
        {
            Mode = FakePortalMode.WebCcPackage,
            RequireReconnect = true,
            ReconnectWaits = 9999,
            ReconnectSeconds = 1
        };
        var (runner, client) = CreateRunner(new FixedProbe(false), TimeSpan.FromMilliseconds(50));
        using (client)
        {
            var settings = CreateSettings(server, CreateWebCcProfile(server), configuredPackage: "教师-电信-100M");

            var result = await runner.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

            Assert.Equal(AuthenticationOutcome.Failed, result.Outcome);
            Assert.Equal(PortalReasonCodes.ReconnectTimeout, result.ReasonCode);
            Assert.True(server.ReconnectCount >= 2);
            Assert.Contains("首次上线", result.UserMessage ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Authenticate_ReportsReconnectFailed_WhenPortalRejects()
    {
        await using var server = new FakePortalServer
        {
            Mode = FakePortalMode.WebCcPackage,
            RequireReconnect = true,
            ReconnectRejectMessage = "设备激活失败，请稍后再试"
        };
        var (runner, client) = CreateRunner(new FixedProbe(false));
        using (client)
        {
            var settings = CreateSettings(server, CreateWebCcProfile(server), configuredPackage: "教师-电信-100M");

            var result = await runner.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

            Assert.Equal(AuthenticationOutcome.Failed, result.Outcome);
            Assert.Equal(PortalReasonCodes.ReconnectFailed, result.ReasonCode);
            Assert.Contains("设备激活失败", result.UserMessage ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Authenticate_ReportsPhoneVerification_WhenPortalAsksToVerifyPhone()
    {
        // 「套餐上线失败(须要验证手机)!」不是套餐名写错，不能误导用户去改套餐名。
        await using var server = new FakePortalServer
        {
            Mode = FakePortalMode.WebCcPackage,
            OpenNetPhoneVerification = true
        };
        var (runner, client) = CreateRunner(new FixedProbe(false));
        using (client)
        {
            var settings = CreateSettings(server, CreateWebCcProfile(server), configuredPackage: "教师-电信-100M");

            var result = await runner.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

            Assert.Equal(AuthenticationOutcome.ExternalActionRequired, result.Outcome);
            Assert.Equal(PortalReasonCodes.PhoneVerification, result.ReasonCode);
            Assert.Equal(ExternalActionKind.PhoneVerification, result.ExternalAction);
            Assert.Contains("验证手机", result.UserMessage ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("换成", result.UserMessage ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Authenticate_AsksUserToChoose_WhenAutoSelectDisabled()
    {
        await using var server = new FakePortalServer { Mode = FakePortalMode.WebCcPackage };
        var (runner, client) = CreateRunner(new FixedProbe(false));
        using (client)
        {
            var settings = CreateSettings(server, CreateWebCcProfile(server), autoSelectPackage: false);

            var result = await runner.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

            Assert.Equal(AuthenticationOutcome.ExternalActionRequired, result.Outcome);
            Assert.Equal(PortalReasonCodes.PackageRequired, result.ReasonCode);
            Assert.Equal(ExternalActionKind.OpenPortal, result.ExternalAction);
            Assert.Equal(0, server.OpenNetCount);
        }
    }

    [Fact]
    public async Task Authenticate_DoesNotOpenNet_ForSingleStagePortal()
    {
        await using var server = new FakePortalServer { Mode = FakePortalMode.RedirectSuccess };
        var (runner, client) = CreateRunner(new FixedProbe(true));
        using (client)
        {
            var profile = new PortalProfile(
                PortalProfile.CurrentVersion,
                PortalProtocol.HttpForm,
                server.LoginUri,
                "POST",
                PortalBodyFormat.FormUrlEncoded,
                [
                    new PortalField("userAccount", PortalValueSource.Username),
                    new PortalField("userPassword", PortalValueSource.Password)
                ],
                new PortalSuccessRule(PortalSuccessKind.Status, ExpectedStatus: 302),
                WarmupUris: [server.WarmupUri]);
            var settings = AppSettings.CreateDefault() with
            {
                TargetSsid = "校园网-5G",
                PortalUri = server.Root,
                ProbeUri = new Uri("https://www.example.com/probe"),
                RecordedSequence = new RecordedClickSequence(
                    1,
                    DateTimeOffset.UtcNow,
                    new RecordedCredentialLocators(new(LocatorStrategy.Label, "账号"), new(LocatorStrategy.Label, "密码")),
                    [new RecordedClickStep(1, "page-1", "http://127.0.0.1/", new(LocatorStrategy.Text, "登录"), "登录")],
                    profile)
            };

            var result = await runner.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

            Assert.Equal(AuthenticationOutcome.Succeeded, result.Outcome);
            Assert.Equal(0, server.OpenNetCount);
        }
    }

    [Fact]
    public async Task Authenticate_OpensPackage_WhenOnlyAnotherDeviceSessionExists()
    {
        await using var server = new FakePortalServer { Mode = FakePortalMode.WebCcPackage };
        var (runner, client) = CreateRunner(new FixedProbe(false));
        using (client)
        {
            var settings = CreateSettings(server, CreateWebCcProfile(server), configuredPackage: "学生-联通-200M");

            var result = await runner.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

            Assert.Equal(AuthenticationOutcome.Succeeded, result.Outcome);
            Assert.Equal(1, server.OpenNetCount);
        }
    }

    [Fact]
    public async Task Authenticate_UsesOpenNetPackageFromRecordedFollowUps_OverWrongStoredPackageAndModalClicks()
    {
        await using var server = new FakePortalServer { Mode = FakePortalMode.WebCcPackage };
        var (runner, client) = CreateRunner(new FixedProbe(false));
        using (client)
        {
            var profile = CreateWebCcProfile(server, packageName: "否 / No") with
            {
                FollowUps =
                [
                    new PortalFollowUp("POST", server.AuthUri, "{\"DoWhat\":\"OpenNet\",\"Package\":\"教师-电信-100M\"}", PortalBodyFormat.Json)
                ]
            };
            var baseSettings = CreateSettings(server, profile);
            var settings = baseSettings with
            {
                RecordedSequence = baseSettings.RecordedSequence! with
                {
                    Clicks =
                    [
                        new RecordedClickStep(1, "page-1", "http://127.0.0.1/", new(LocatorStrategy.Text, "登录 / Log In"), "登录 / Log In"),
                        new RecordedClickStep(2, "page-1", "http://127.0.0.1/", new(LocatorStrategy.Text, "教师-自动选路"), "教师-自动选路"),
                        new RecordedClickStep(3, "page-1", "http://127.0.0.1/", new(LocatorStrategy.Text, "知道了"), "知道了")
                    ]
                }
            };

            var result = await runner.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

            Assert.Equal(AuthenticationOutcome.Succeeded, result.Outcome);
            Assert.Equal(1, server.OpenNetCount);
            Assert.Contains(server.Requests, request =>
                request.Body is not null && request.Body.Contains("\"Package\":\"教师-电信-100M\"", StringComparison.Ordinal));
        }
    }
}
