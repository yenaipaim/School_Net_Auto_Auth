using System.Diagnostics;
using System.Text.Json;
using SchoolNetAutoAuth.Core.Authentication;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Core.Contracts;
using SchoolNetAutoAuth.Infrastructure.Portal;

namespace SchoolNetAutoAuth.Infrastructure.Tests.Portal;

/// <summary>
/// 全链路验收：录制期抓到的请求 → 提炼直连协议 → 写入设置 → 选择器按模式派发 →
/// 直连执行器打通假门户 → 复探联网。这条测试就是"用户视角的一次认证"。
/// </summary>
public sealed class PortalDirectAuthEndToEndTests
{
    private sealed class AlwaysOnlineProbe : IConnectivityProbe
    {
        public Task<ConnectivityResult> CheckAsync(Uri probeUri, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(new ConnectivityResult(true, "ok"));
    }

    private sealed class FixedCredentialStore(PortalCredential credential) : ICredentialStore
    {
        public Task<PortalCredential?> ReadAsync(CancellationToken cancellationToken) => Task.FromResult<PortalCredential?>(credential);
        public Task WriteAsync(PortalCredential value, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DeleteAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FixedNetworkMonitor : INetworkMonitor
    {
        public Task<NetworkSnapshot> GetSnapshotAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new NetworkSnapshot("校园网-5G", true));
    }

    private sealed class CountingRunner(AuthenticationResult result) : IAuthenticationRunner
    {
        public int Calls { get; private set; }

        public Task<AuthenticationResult> AuthenticateAsync(
            AppSettings settings, AuthenticationAttempt attempt, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(result);
        }
    }

    [Fact]
    public async Task RecordedForm_BecomesWorkingDirectPath()
    {
        await using var server = new FakePortalServer();

        // 1) 录制期间观察到的两次交换（与 PlaywrightActionRecorder 收集的形状一致）
        var exchanges = new List<ObservedExchange>
        {
            new("GET", server.WarmupUri.ToString(), "text/html"),
            new("POST", server.LoginUri.ToString(), "application/x-www-form-urlencoded; charset=UTF-8",
                "userAccount=2026001&userPassword=secret&wlanuserip=10.20.30.40&nasip=10.0.0.9")
            {
                Status = 302,
                Location = "/success"
            }
        };

        // 2) 提炼协议并写入设置
        var profile = PortalProfileCapturer.TryBuild(exchanges);
        Assert.NotNull(profile);
        Assert.Equal(PortalProtocol.HttpForm, profile.Protocol);
        Assert.False(profile.NeedsReview);
        Assert.Empty(profile.Validate());

        var settings = AppSettings.CreateDefault() with
        {
            TargetSsid = "校园网-5G",
            PortalUri = server.Root,
            ProbeUri = new Uri("https://www.example.com/probe"),
            AuthenticationMode = PortalMode.Auto,
            RecordedSequence = new RecordedClickSequence(
                1,
                DateTimeOffset.UtcNow,
                new RecordedCredentialLocators(new(LocatorStrategy.Label, "账号"), new(LocatorStrategy.Label, "密码")),
                [new RecordedClickStep(1, "page-1", "http://127.0.0.1/portal", new(LocatorStrategy.Text, "登录"), "登录")],
                profile)
        };

        Assert.True(settings.HasPortalProfile);
        Assert.Equal(PortalMode.Auto, settings.EffectiveAuthenticationMode);

        // 3) 按「自动」模式跑一次认证
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var http = new HttpPortalAuthenticationRunner(
            client,
            new PortalRequestBuilder(),
            new PortalContextResolver(new FixedNetworkMonitor()),
            new FixedCredentialStore(new PortalCredential("2026001", "secret")),
            new AlwaysOnlineProbe());
        var browser = new CountingRunner(AuthenticationResult.Success());
        var selector = new PortalRunnerSelector(http, browser, new PortalFallbackState());

        var stopwatch = Stopwatch.StartNew();
        var result = await selector.AuthenticateAsync(settings, new(1, 1, false), CancellationToken.None);
        stopwatch.Stop();

        // 4) 断言：直连成功、没有触发浏览器回落、耗时在预算内
        Assert.Equal(AuthenticationOutcome.Succeeded, result.Outcome);
        Assert.EndsWith(":http", result.ReasonCode, StringComparison.Ordinal);
        Assert.Equal(0, browser.Calls);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromMilliseconds(1500),
            $"端到端耗时 {stopwatch.ElapsedMilliseconds} ms 超出 1500 ms 预算");

        // 5) 门户侧确实收到了账号与运行期环境参数
        var post = server.Requests.Last(request => request.Method == "POST");
        Assert.Contains("userAccount=2026001", post.Body!, StringComparison.Ordinal);
        Assert.Contains("wlanuserip=10.20.30.40", post.Body!, StringComparison.Ordinal);
        Assert.Contains("JSESSIONID", post.Cookie!, StringComparison.OrdinalIgnoreCase);

        // 6) 隐私：协议序列化后不得出现密码
        var json = JsonSerializer.Serialize(profile, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("secret", json, StringComparison.Ordinal);
    }
}
