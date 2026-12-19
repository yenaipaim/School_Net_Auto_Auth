using SchoolNetAutoAuth.App.Services;
using SchoolNetAutoAuth.Core.Authentication;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Core.Contracts;
using SchoolNetAutoAuth.Infrastructure.Automation;
using SchoolNetAutoAuth.Infrastructure.Logging;
using SchoolNetAutoAuth.Infrastructure.Portal;
using SchoolNetAutoAuth.Infrastructure.Startup;

namespace SchoolNetAutoAuth.App.Tests;

/// <summary>模式切换按钮背后的控制器行为：写盘、拒绝无协议的直连、重置降级。</summary>
public sealed class PortalModeControllerTests
{
    private sealed class RecordingSettingsStore(AppSettings initial) : ISettingsStore
    {
        public AppSettings? Saved { get; private set; }

        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(Saved ?? initial);

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken)
        {
            Saved = settings;
            return Task.CompletedTask;
        }
    }

    private sealed class FixedCredentialStore : ICredentialStore
    {
        public Task<PortalCredential?> ReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<PortalCredential?>(new PortalCredential("s2026001", "secret"));
        public Task WriteAsync(PortalCredential value, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DeleteAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FixedNetworkMonitor : INetworkMonitor
    {
        public Task<NetworkSnapshot> GetSnapshotAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new NetworkSnapshot("校园网-5G", true));
    }

    private sealed class AlwaysOnlineProbe : IConnectivityProbe
    {
        public Task<ConnectivityResult> CheckAsync(Uri probeUri, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(new ConnectivityResult(true, "ok"));
    }

    private sealed class NoopRunner : IAuthenticationRunner
    {
        public Task<AuthenticationResult> AuthenticateAsync(
            AppSettings settings, AuthenticationAttempt attempt, CancellationToken cancellationToken) =>
            Task.FromResult(AuthenticationResult.Success());
    }

    private static PortalProfile CreateProfile() => new(
        PortalProfile.CurrentVersion,
        PortalProtocol.HttpForm,
        new Uri("http://2.2.2.2/eportal/portal/login"),
        "POST",
        PortalBodyFormat.FormUrlEncoded,
        [
            new PortalField("userAccount", PortalValueSource.Username),
            new PortalField("userPassword", PortalValueSource.Password)
        ],
        new PortalSuccessRule(PortalSuccessKind.Status, ExpectedStatus: 302));

    private static AppSettings BaseSettings(bool withProfile = false) => AppSettings.CreateDefault() with
    {
        TargetSsid = "校园网-5G",
        PortalUri = new Uri("http://2.2.2.2"),
        RecordedSequence = new RecordedClickSequence(
            1,
            DateTimeOffset.UtcNow,
            new RecordedCredentialLocators(new(LocatorStrategy.Label, "账号"), new(LocatorStrategy.Label, "密码")),
            [new RecordedClickStep(1, "page-1", "http://2.2.2.2", new(LocatorStrategy.Text, "登录"), "登录")],
            withProfile ? CreateProfile() : null)
    };

    private static (AppController Controller, RecordingSettingsStore Store, PortalFallbackState Fallback) Build(
        AppSettings settings)
    {
        var store = new RecordingSettingsStore(settings);
        var network = new FixedNetworkMonitor();
        var probe = new AlwaysOnlineProbe();
        var coordinator = new AuthenticationCoordinator(network, probe, new NoopRunner());
        var root = Path.Combine(AppContext.BaseDirectory, "controller-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var fallback = new PortalFallbackState();
        var controller = new AppController(
            store,
            new FixedCredentialStore(),
            network,
            probe,
            coordinator,
            new EdgeSessionFactory(Path.Combine(root, "EdgeProfile")),
            new LocatorResolver(),
            // 注入恒为 0 的进程委托：既不真的注册计划任务，也避免触碰用户注册表。
            new StartupTaskManager(new RegistryStartupManager(), (_, _) => 0),
            new RollingFileLogger(Path.Combine(root, "SchoolNetAutoAuth.log")),
            fallback);
        return (controller, store, fallback);
    }

    [Fact]
    public async Task SwitchToBrowser_PersistsModeToDisk()
    {
        var (controller, store, _) = Build(BaseSettings());
        await using (controller)
        {
            await controller.InitializeAsync();
            await controller.SwitchPortalModeAsync(PortalMode.Browser);

            Assert.NotNull(store.Saved);
            Assert.Equal(PortalMode.Browser, store.Saved!.AuthenticationMode);
            Assert.Equal(PortalMode.Browser, controller.ActiveAuthenticationMode);
            Assert.Equal("浏览器", controller.AuthenticationModeLabel);
        }
    }

    [Fact]
    public async Task SwitchToHttp_WithoutProfile_IsRejected()
    {
        var (controller, store, _) = Build(BaseSettings());
        await using (controller)
        {
            await controller.InitializeAsync();

            await Assert.ThrowsAsync<InvalidDataException>(() => controller.SwitchPortalModeAsync(PortalMode.Http));
            Assert.Null(store.Saved);
        }
    }

    [Fact]
    public async Task SwitchToHttp_WithProfile_IsAccepted()
    {
        var (controller, store, _) = Build(BaseSettings(withProfile: true));
        await using (controller)
        {
            await controller.InitializeAsync();
            await controller.SwitchPortalModeAsync(PortalMode.Http);

            Assert.Equal(PortalMode.Http, store.Saved!.AuthenticationMode);
            Assert.Equal("直连", controller.AuthenticationModeLabel);
        }
    }

    [Fact]
    public async Task ResetDirectFallback_ClearsDegradedState()
    {
        var (controller, _, fallback) = Build(BaseSettings(withProfile: true));
        await using (controller)
        {
            await controller.InitializeAsync();
            fallback.RecordFailure();
            fallback.RecordFailure();
            Assert.True(controller.IsTemporarilyDegraded);

            controller.ResetDirectFallback();

            Assert.False(controller.IsTemporarilyDegraded);
        }
    }

    [Fact]
    public async Task SwitchingToSameMode_DoesNotRewriteSettings()
    {
        var (controller, store, _) = Build(BaseSettings());
        await using (controller)
        {
            await controller.InitializeAsync();
            await controller.SwitchPortalModeAsync(PortalMode.Auto);

            Assert.Null(store.Saved);
        }
    }
}
