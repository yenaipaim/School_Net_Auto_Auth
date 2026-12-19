using System.Diagnostics;
using SchoolNetAutoAuth.Core.Authentication;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Core.Contracts;
using SchoolNetAutoAuth.Infrastructure.Portal;

namespace SchoolNetAutoAuth.Infrastructure.Tests.Portal;

public sealed class HttpPortalRunnerTests
{
    private sealed class FixedProbe(bool online) : IConnectivityProbe
    {
        public int Calls { get; private set; }

        public Task<ConnectivityResult> CheckAsync(Uri probeUri, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new ConnectivityResult(online, online ? "ok" : "offline"));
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

    private static PortalProfile CreateProfile(
        FakePortalServer server,
        PortalSuccessRule? rule = null,
        IReadOnlyList<PortalFollowUp>? followUps = null) => new(
        PortalProfile.CurrentVersion,
        PortalProtocol.HttpForm,
        server.LoginUri,
        "POST",
        PortalBodyFormat.FormUrlEncoded,
        [
            new PortalField("userAccount", PortalValueSource.Username),
            new PortalField("userPassword", PortalValueSource.Password),
            new PortalField("wlanuserip", PortalValueSource.Extracted),
            new PortalField("nasip", PortalValueSource.Extracted)
        ],
        rule ?? new PortalSuccessRule(PortalSuccessKind.Status, ExpectedStatus: 302),
        WarmupUris: [server.WarmupUri],
        FollowUps: followUps);

    private static AppSettings CreateSettings(FakePortalServer server, PortalProfile? profile) => AppSettings.CreateDefault() with
    {
        TargetSsid = "校园网-5G",
        PortalUri = server.Root,
        ProbeUri = new Uri("https://www.example.com/probe"),
        RecordedSequence = new RecordedClickSequence(
            1,
            DateTimeOffset.UtcNow,
            new RecordedCredentialLocators(new(LocatorStrategy.Label, "账号"), new(LocatorStrategy.Label, "密码")),
            [new RecordedClickStep(1, "page-1", "http://127.0.0.1/portal", new(LocatorStrategy.Text, "登录"), "登录")],
            profile)
    };

    private static (HttpPortalAuthenticationRunner Runner, HttpClient Client) CreateRunner(
        IConnectivityProbe probe,
        PortalCredential? credential = null)
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var runner = new HttpPortalAuthenticationRunner(
            client,
            new PortalRequestBuilder(),
            new PortalContextResolver(new FixedNetworkMonitor()),
            new FixedCredentialStore(credential ?? new PortalCredential("s2026001", "secret")),
            probe,
            logger: null,
            probeConfirmationWindow: TimeSpan.FromMilliseconds(300));
        return (runner, client);
    }

    [Fact]
    public async Task Authenticate_Succeeds_WhenPortalRedirectsToSuccess()
    {
        await using var server = new FakePortalServer { Mode = FakePortalMode.RedirectSuccess };
        var (runner, client) = CreateRunner(new FixedProbe(true));
        using (client)
        {
            var result = await runner.AuthenticateAsync(
                CreateSettings(server, CreateProfile(server)), new(1, 1, false), CancellationToken.None);

            Assert.Equal(AuthenticationOutcome.Succeeded, result.Outcome);
        }
    }

    [Fact]
    public async Task Authenticate_Succeeds_WhenJsonCodeZero()
    {
        await using var server = new FakePortalServer { Mode = FakePortalMode.JsonSuccess };
        var (runner, client) = CreateRunner(new FixedProbe(true));
        using (client)
        {
            var profile = CreateProfile(server, new PortalSuccessRule(PortalSuccessKind.JsonField, "code"));
            var result = await runner.AuthenticateAsync(
                CreateSettings(server, profile), new(1, 1, false), CancellationToken.None);

            Assert.Equal(AuthenticationOutcome.Succeeded, result.Outcome);
        }
    }

    [Fact]
    public async Task Authenticate_ReportsCredentialsRejected()
    {
        await using var server = new FakePortalServer { Mode = FakePortalMode.CredentialsRejected };
        var (runner, client) = CreateRunner(new FixedProbe(false));
        using (client)
        {
            var profile = CreateProfile(server, new PortalSuccessRule(PortalSuccessKind.JsonField, "code"));
            var result = await runner.AuthenticateAsync(
                CreateSettings(server, profile), new(1, 1, false), CancellationToken.None);

            Assert.Equal(AuthenticationOutcome.CredentialsRequired, result.Outcome);
            Assert.Equal(PortalReasonCodes.CredentialsRejected, result.ReasonCode);
        }
    }

    [Fact]
    public async Task Authenticate_ReportsDeviceLimitAsExternalAction()
    {
        await using var server = new FakePortalServer { Mode = FakePortalMode.DeviceLimit };
        var (runner, client) = CreateRunner(new FixedProbe(false));
        using (client)
        {
            var profile = CreateProfile(server, new PortalSuccessRule(PortalSuccessKind.JsonField, "code"));
            var result = await runner.AuthenticateAsync(
                CreateSettings(server, profile), new(1, 1, false), CancellationToken.None);

            Assert.Equal(AuthenticationOutcome.ExternalActionRequired, result.Outcome);
            Assert.Equal(ExternalActionKind.DeviceLimit, result.ExternalAction);
        }
    }

    [Fact]
    public async Task Authenticate_ReportsPortalLoginButOffline_InsteadOfFakingSuccess()
    {
        await using var server = new FakePortalServer { Mode = FakePortalMode.RedirectSuccess };
        var (runner, client) = CreateRunner(new FixedProbe(false));
        using (client)
        {
            var result = await runner.AuthenticateAsync(
                CreateSettings(server, CreateProfile(server)), new(1, 1, false), CancellationToken.None);

            // 门户登录成功但网络没放行：不谎报已连接，也把认证页交给用户收尾。
            Assert.Equal(AuthenticationOutcome.Failed, result.Outcome);
            Assert.Equal(PortalReasonCodes.StillOffline, result.ReasonCode);
            Assert.NotNull(result.RecoveryUri);
        }
    }

    [Fact]
    public async Task Authenticate_RunsFollowUpSteps_AfterLogin()
    {
        await using var server = new FakePortalServer { Mode = FakePortalMode.RedirectSuccess };
        var (runner, client) = CreateRunner(new FixedProbe(true));
        using (client)
        {
            var followUp = new PortalFollowUp("GET", new Uri(server.Root, "success"));
            var settings = CreateSettings(server, CreateProfile(server, followUps: [followUp]));

            var result = await runner.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

            Assert.Equal(AuthenticationOutcome.Succeeded, result.Outcome);
            Assert.Contains(server.Requests, request => request.Method == "GET" && request.Path == "/success");
        }
    }

    [Fact]
    public async Task Authenticate_RequiresProfile()
    {
        await using var server = new FakePortalServer();
        var (runner, client) = CreateRunner(new FixedProbe(true));
        using (client)
        {
            var result = await runner.AuthenticateAsync(
                CreateSettings(server, profile: null), new(1, 1, false), CancellationToken.None);

            Assert.Equal(AuthenticationOutcome.RecordingRequired, result.Outcome);
            Assert.Equal(PortalReasonCodes.ProfileMissing, result.ReasonCode);
        }
    }

    [Fact]
    public async Task Authenticate_ReusesSessionCookie_AcrossRuns()
    {
        await using var server = new FakePortalServer { Mode = FakePortalMode.RedirectSuccess };
        var (runner, client) = CreateRunner(new FixedProbe(true));
        using (client)
        {
            var settings = CreateSettings(server, CreateProfile(server));
            await runner.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);
            await runner.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

            var posts = server.Requests.Where(request => request.Method == "POST").ToArray();
            Assert.Equal(2, posts.Length);
            Assert.All(posts, post => Assert.Contains("JSESSIONID", post.Cookie, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task Authenticate_CompletesWithinOneAndHalfSeconds_AgainstLocalPortal()
    {
        await using var server = new FakePortalServer { Mode = FakePortalMode.RedirectSuccess };
        var (runner, client) = CreateRunner(new FixedProbe(true));
        using (client)
        {
            var settings = CreateSettings(server, CreateProfile(server));
            await runner.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);

            var stopwatch = Stopwatch.StartNew();
            var result = await runner.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);
            stopwatch.Stop();

            Assert.Equal(AuthenticationOutcome.Succeeded, result.Outcome);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromMilliseconds(1500),
                $"直连认证耗时 {stopwatch.ElapsedMilliseconds} ms，超过 1500 ms 预算。");
        }
    }
}
