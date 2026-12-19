using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SchoolNetAutoAuth.App.Notifications;
using SchoolNetAutoAuth.App.Services;
using SchoolNetAutoAuth.App.Uninstallation;
using SchoolNetAutoAuth.App.ViewModels;
using SchoolNetAutoAuth.App.Views;
using SchoolNetAutoAuth.Core.Authentication;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Core.Contracts;
using SchoolNetAutoAuth.Infrastructure.Automation;
using SchoolNetAutoAuth.Infrastructure.Configuration;
using SchoolNetAutoAuth.Infrastructure.Connectivity;
using SchoolNetAutoAuth.Infrastructure.Credentials;
using SchoolNetAutoAuth.Infrastructure.Logging;
using SchoolNetAutoAuth.Infrastructure.Network;
using SchoolNetAutoAuth.Infrastructure.Portal;
using SchoolNetAutoAuth.Infrastructure.Startup;
using SchoolNetAutoAuth.Tray;

namespace SchoolNetAutoAuth.App;

public partial class App : Microsoft.UI.Xaml.Application
{
    private readonly DispatcherQueue _dispatcher;
    private Mutex? _mutex;
    private EventWaitHandle? _showWindowSignal;
    private EventWaitHandle? _authenticateSignal;
    private readonly CancellationTokenSource _activationLifetime = new();
    private MainWindow? _window;
    private ServiceProvider? _services;
    private bool _exiting;
    public MainWindow? MainWindow => _window;

    public App()
    {
        InitializeComponent();
        _dispatcher = DispatcherQueue.GetForCurrentThread();
    }

    public static T GetService<T>() where T : notnull
    {
        var services = ((App)Current)._services
            ?? throw new InvalidOperationException("应用服务尚未初始化。");
        return services.GetRequiredService<T>();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var commandLine = Environment.GetCommandLineArgs().Skip(1).ToArray();
        if (UninstallCommand.TryParse(commandLine, out var quiet))
        {
            await RunUninstallAsync(quiet);
            return;
        }

        _mutex = new Mutex(true, "Local\\SchoolNetAutoAuth.Singleton", out var firstInstance);
        if (!firstInstance)
        {
            // 采样脚本用它触发一轮手动认证：已有实例接信号后立即执行。
            var wantsAuthentication = commandLine.Contains("--authenticate-now", StringComparer.OrdinalIgnoreCase);
            using var signal = new EventWaitHandle(
                false,
                EventResetMode.AutoReset,
                wantsAuthentication ? "Local\\SchoolNetAutoAuth.AuthenticateNow" : "Local\\SchoolNetAutoAuth.ShowWindow");
            signal.Set();
            _mutex.Dispose();
            _mutex = null;
            Exit();
            return;
        }

        _services = BuildServices();
        await _services.GetRequiredService<CourseScheduleService>().InitializeAsync();
        var windows = _services.GetRequiredService<WindowService>();
        _window = new MainWindow(
            _services.GetRequiredService<MainViewModel>(),
            windows,
            _services.GetRequiredService<AppController>(),
            _services.GetRequiredService<DialogService>());
        _showWindowSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\SchoolNetAutoAuth.ShowWindow");
        _ = WaitForShowWindowAsync(windows, _activationLifetime.Token);

        var tray = _services.GetRequiredService<TrayIconService>();
        tray.Initialize(Path.Combine(AppContext.BaseDirectory, "App.ico"));
        tray.AuthenticateRequested += (_, _) => _dispatcher.TryEnqueue(async () =>
        {
            try { await _services.GetRequiredService<AppController>().AuthenticateNowAsync(); }
            catch (Exception ex) { await _services.GetRequiredService<DialogService>().ShowErrorAsync("认证失败", ex.Message); }
        });
        tray.ShowRequested += (_, _) => _dispatcher.TryEnqueue(windows.Show);
        tray.ExitRequested += (_, _) => _dispatcher.TryEnqueue(async () => await ExitApplicationAsync());

        var controller = _services.GetRequiredService<AppController>();
        var dialogs = _services.GetRequiredService<DialogService>();
        controller.SnapshotChanged += (_, snapshot) => _dispatcher.TryEnqueue(() =>
            tray.UpdateStatus(StatusViewModel.FormatAuthenticationState(snapshot.AuthenticationState)));
        controller.NoticeRaised += (_, notice) => _dispatcher.TryEnqueue(() =>
            _services.GetRequiredService<DesktopNotificationService>().Show(notice));

        // 未配置时托盘「立即认证」没有意义，置灰并引导去设置页；文案跟随认证方式。
        void ApplyTrayAuthenticationState()
        {
            tray.SetAuthenticateEnabled(controller.Settings.IsConfigured);
            tray.SetAuthenticateMode(controller.Settings.IsConfigured ? controller.AuthenticationModeLabel : null);
        }
        controller.SettingsChanged += (_, _) => _dispatcher.TryEnqueue(ApplyTrayAuthenticationState);
        controller.ConfigurationRequired += (_, _) =>
            _dispatcher.TryEnqueue(async () => await dialogs.ShowFirstRunAsync());

        var backgroundRequested = commandLine.Contains("--background", StringComparer.OrdinalIgnoreCase);
        if (backgroundRequested) windows.Hide();
        else _window.Activate();
        await controller.InitializeAsync();
        ApplyTrayAuthenticationState();
        _authenticateSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\SchoolNetAutoAuth.AuthenticateNow");
        _ = WaitForAuthenticateAsync(controller, _activationLifetime.Token);

        // 未配置的 --background 启动不进托盘静默：直接亮出主窗口，否则用户看不到任何提示。
        if (backgroundRequested && !controller.Settings.IsConfigured) windows.Show();

        if (!controller.Settings.IsConfigured && !controller.Settings.FirstRunPromptShown)
        {
            // 让 XamlRoot 完成挂载；窗口刚 Activate 时立刻弹 ContentDialog 会拿不到根。
            await Task.Delay(400);
            try { await dialogs.ShowFirstRunAsync(); }
            catch (Exception ex)
            {
                _services.GetRequiredService<RollingFileLogger>().Write(new(AppLogEvent.UnexpectedError,
                    Message: "first_run_prompt_failed",
                    TechnicalDetail: ex.Message));
            }
        }
    }

    private static ServiceProvider BuildServices()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SchoolNetAutoAuth");
        var services = new ServiceCollection();
        services.AddSingleton(_ => new RollingFileLogger(Path.Combine(root, "SchoolNetAutoAuth.log")));
        services.AddSingleton<ISettingsStore>(provider =>
            new JsonSettingsStore(root, provider.GetRequiredService<RollingFileLogger>()));
        services.AddSingleton<ICourseScheduleStore>(_ => new JsonCourseScheduleStore(root));
        services.AddSingleton<WindowsCredentialStore>();
        services.AddSingleton<ICredentialStore>(provider => provider.GetRequiredService<WindowsCredentialStore>());
        services.AddSingleton<WindowsWifiMonitor>();
        services.AddSingleton<INetworkMonitor>(provider => provider.GetRequiredService<WindowsWifiMonitor>());
        services.AddSingleton<IWifiScanner>(provider => provider.GetRequiredService<WindowsWifiMonitor>());
        services.AddSingleton<HttpConnectivityProbe>();
        // 联网判定以系统网络状态为主、HTTP 认证页检测为辅，而不是"能打开某个网站"。
        // 再包一层备用目标：主探针超时/失败时换一个地址复核，避免把「已放行」误判成离线。
        services.AddSingleton<IConnectivityProbe>(provider => new SystemAwareConnectivityProbe(
            new FallbackConnectivityProbe(
                provider.GetRequiredService<HttpConnectivityProbe>(),
                new Uri(AppSettings.DefaultFallbackProbeUriText))));
        services.AddSingleton(_ => new EdgeSessionFactory(Path.Combine(root, "EdgeProfile")));
        services.AddSingleton<LocatorResolver>();

        // 直连认证：单例 HttpClient 保持连接池与 Cookie 容器，避免每次认证重建会话。
        // WebCC 系门户靠登录时下发的 Cookie 认人，GetInfo/OpenNet 必须复用同一个容器。
        services.AddSingleton(_ =>
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                UseCookies = true,
                CookieContainer = new CookieContainer(),
                AutomaticDecompression = DecompressionMethods.All
            };
            return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        });
        services.AddSingleton(_ => new PortalRequestBuilder());
        services.AddSingleton<PortalContextResolver>();
        services.AddSingleton(_ => new PortalFallbackState());
        services.AddSingleton(provider => new PlaywrightAuthenticationRunner(
            provider.GetRequiredService<EdgeSessionFactory>(),
            provider.GetRequiredService<LocatorResolver>(),
            provider.GetRequiredService<ICredentialStore>(),
            provider.GetRequiredService<IConnectivityProbe>()));
        services.AddSingleton(provider => new HttpPortalAuthenticationRunner(
            provider.GetRequiredService<HttpClient>(),
            provider.GetRequiredService<PortalRequestBuilder>(),
            provider.GetRequiredService<PortalContextResolver>(),
            provider.GetRequiredService<ICredentialStore>(),
            provider.GetRequiredService<IConnectivityProbe>(),
            provider.GetRequiredService<RollingFileLogger>()));
        // 对外只暴露一个 runner：按认证方式选择直连或浏览器，并在 Auto 下落一次。
        services.AddSingleton<IAuthenticationRunner>(provider => new PortalRunnerSelector(
            provider.GetRequiredService<HttpPortalAuthenticationRunner>(),
            provider.GetRequiredService<PlaywrightAuthenticationRunner>(),
            provider.GetRequiredService<PortalFallbackState>()));
        services.AddSingleton<AuthenticationCoordinator>();
        services.AddSingleton<RegistryStartupManager>();
        services.AddSingleton<StartupTaskManager>();
        services.AddSingleton(_ => new SystemActionService(root));
        services.AddSingleton<CourseScheduleSerializer>();
        services.AddSingleton<WordCourseScheduleImporter>();
        services.AddSingleton<CourseScheduleService>();
        services.AddSingleton<UpdateService>();
        services.AddSingleton<AppController>();
        services.AddSingleton<WindowService>();
        services.AddSingleton<DialogService>();
        services.AddSingleton<FilePickerService>();
        services.AddSingleton<SchoolNetAutoAuth.Infrastructure.Configuration.RecordingConfigurationSerializer>();
        services.AddSingleton<TrayIconService>();
        services.AddSingleton<DesktopNotificationService>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<StatusViewModel>();
        services.AddSingleton<RecordingViewModel>();
        services.AddSingleton<NetworkSettingsViewModel>();
        services.AddSingleton<ProfileViewModel>();
        services.AddSingleton<ScheduleViewModel>();
        services.AddSingleton<GeneralSettingsViewModel>();
        return services.BuildServiceProvider();
    }

    /// <summary>等待外部进程（采样脚本）发来的「立即认证」信号，按 500 ms 轮询以便随退出取消。</summary>
    private async Task WaitForAuthenticateAsync(AppController controller, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var signaled = await Task.Run(() => _authenticateSignal?.WaitOne(500) == true, cancellationToken);
            if (!signaled) continue;
            _dispatcher.TryEnqueue(async () =>
            {
                try { await controller.AuthenticateNowAsync(); }
                catch (Exception ex)
                {
                    _services?.GetRequiredService<RollingFileLogger>().Write(new(AppLogEvent.UnexpectedError,
                        Message: "authenticate_signal_failed",
                        TechnicalDetail: ex.Message));
                }
            });
        }
    }

    private async Task WaitForShowWindowAsync(WindowService windows, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var signaled = await Task.Run(
                () => _showWindowSignal?.WaitOne(500) == true,
                cancellationToken);
            if (!signaled) continue;
            _dispatcher.TryEnqueue(windows.Show);
        }
    }

    private async Task RunUninstallAsync(bool quiet)
    {
        var plan = UninstallPlan.CreateDefault(
            AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SchoolNetAutoAuth"));
        if (!quiet)
        {
            var window = new UninstallWindow();
            window.Activate();
            var choice = await window.Completion;
            if (choice is null)
            {
                Exit();
                return;
            }
            plan = plan with { DeleteUserData = choice.Value };
        }

        try
        {
            UninstallService.Execute(plan);
            if (!quiet)
                NativeMessageBox.ShowInfo("卸载完成。");
            UninstallService.ScheduleInstallDirectoryRemoval(plan.InstallDirectory);
        }
        catch (Exception ex)
        {
            if (!quiet)
                NativeMessageBox.ShowError($"卸载失败：{ex.Message}");
        }
        Exit();
    }

    public async Task ExitApplicationAsync()
    {
        if (_exiting) return;
        _exiting = true;
        _activationLifetime.Cancel();
        if (_services is not null)
        {
            _services.GetRequiredService<WindowService>().IsExiting = true;
            await _services.DisposeAsync();
            _services = null;
        }
        _authenticateSignal?.Dispose();
        _authenticateSignal = null;
        _showWindowSignal?.Dispose();
        _showWindowSignal = null;
        _mutex?.Dispose();
        _window?.Close();
        Exit();
    }
}
