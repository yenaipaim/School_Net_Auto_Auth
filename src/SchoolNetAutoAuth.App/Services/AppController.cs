using SchoolNetAutoAuth.Core.Authentication;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Core.Contracts;
using SchoolNetAutoAuth.Infrastructure.Automation;
using SchoolNetAutoAuth.Infrastructure.Connectivity;
using SchoolNetAutoAuth.Infrastructure.Logging;
using SchoolNetAutoAuth.Infrastructure.Portal;
using SchoolNetAutoAuth.Infrastructure.Startup;
using System.Diagnostics;

namespace SchoolNetAutoAuth.App.Services;

public sealed class AppController : IAsyncDisposable
{
    /// <summary>联网后的静默心跳间隔：只做一次 TCP 握手，最低开销确认还通着。</summary>
    private static readonly TimeSpan OnlineMonitoringInterval = TimeSpan.FromMinutes(3);

    /// <summary>心跳专用探测：不开 HTTP 会话、不读正文。</summary>
    private static readonly IConnectivityProbe QuickProbe = new TcpConnectivityProbe();
    private readonly ISettingsStore _settingsStore;
    private readonly ICredentialStore _credentials;
    private readonly INetworkMonitor _network;
    private readonly IConnectivityProbe _probe;
    private readonly AuthenticationCoordinator _coordinator;
    private readonly EdgeSessionFactory _sessions;
    private readonly LocatorResolver _resolver;
    private readonly StartupTaskManager _startup;
    private readonly RollingFileLogger _logger;
    private readonly PortalFallbackState _fallback;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _recordingCancellation;
    private Task<RecordedClickSequence>? _recordingTask;
    private PlaywrightActionRecorder? _recorder;
    private Task _monitorTask = Task.CompletedTask;
    private bool _silentCycle;
    private RuntimeSnapshot _snapshot = new("未连接", false, AuthenticationState.WaitingForTargetWifi, "尚未认证");
    private bool _disposed;

    public AppController(
        ISettingsStore settingsStore,
        ICredentialStore credentials,
        INetworkMonitor network,
        IConnectivityProbe probe,
        AuthenticationCoordinator coordinator,
        EdgeSessionFactory sessions,
        LocatorResolver resolver,
        StartupTaskManager startup,
        RollingFileLogger logger,
        PortalFallbackState fallback)
    {
        _settingsStore = settingsStore;
        _credentials = credentials;
        _network = network;
        _probe = probe;
        _coordinator = coordinator;
        _sessions = sessions;
        _resolver = resolver;
        _startup = startup;
        _logger = logger;
        _fallback = fallback;
        Settings = AppSettings.CreateDefault();
        _coordinator.StateChanged += Coordinator_StateChanged;
        _coordinator.NoticeRaised += Coordinator_NoticeRaised;
    }

    public AppSettings Settings { get; private set; }
    public RuntimeSnapshot Snapshot => _snapshot;
    public bool IsRecording => _recordingTask is not null;

    /// <summary>直连连续失败后是否已在本次运行内临时降级到浏览器路径。</summary>
    public bool IsTemporarilyDegraded => _fallback.IsTemporarilyDegraded;

    /// <summary>当前实际会走的认证方式（Http 缺协议时已折算成浏览器）。</summary>
    public PortalMode ActiveAuthenticationMode => Settings.EffectiveAuthenticationMode;

    /// <summary>托盘与状态页用的中文标签。</summary>
    public string AuthenticationModeLabel => ActiveAuthenticationMode switch
    {
        PortalMode.Http => "直连",
        PortalMode.Browser => "浏览器",
        _ => "自动"
    };

    /// <summary>切换认证方式并立即写盘；Http 模式要求已经抓取到可执行的直连协议。</summary>
    public async Task SwitchPortalModeAsync(PortalMode mode, CancellationToken cancellationToken = default)
    {
        if (mode == PortalMode.Http && !Settings.HasPortalProfile)
            throw new InvalidDataException("还没有抓取直连协议，请先在录制页完成一次抓取。");
        if (Settings.AuthenticationMode == mode) return;

        await SaveSettingsAsync(Settings with { AuthenticationMode = mode }, cancellationToken);
        _logger.Write(new(AppLogEvent.PortalModeChanged, Message: mode.ToString(), Protocol: mode.ToString()));
    }

    /// <summary>点「重试直连」：清零失败计数，下一次认证重新尝试直连。</summary>
    public void ResetDirectFallback()
    {
        _fallback.Reset();
        _logger.Write(new(AppLogEvent.PortalModeChanged, Message: "direct_retry", Protocol: "http"));
    }

    public event EventHandler<RuntimeSnapshot>? SnapshotChanged;
    public event EventHandler<AppSettings>? SettingsChanged;
    public event EventHandler<AuthenticationNotice>? NoticeRaised;
    public event EventHandler<string>? RecordingProgressChanged;
    public event EventHandler<string>? RecordingFailed;

    /// <summary>用户在没有完成配置时点了「立即认证」：由外壳弹一次首启提示，不写盘。</summary>
    public event EventHandler? ConfigurationRequired;

    public async Task InitializeAsync()
    {
        _logger.Write(new(AppLogEvent.ApplicationStarted));
        Settings = await _settingsStore.LoadAsync(_lifetime.Token);
        SettingsChanged?.Invoke(this, Settings);
        await RefreshNetworkSnapshotAsync(_lifetime.Token);
        _monitorTask = MonitorAsync(_lifetime.Token);
    }

    public async Task AuthenticateNowAsync(CancellationToken cancellationToken = default)
    {
        if (!Settings.IsConfigured)
        {
            ConfigurationRequired?.Invoke(this, EventArgs.Empty);
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);

        // 认证开始前先亮出本轮会走的路径，状态页据此显示「正在认证（直连）」。
        PublishSnapshot(_snapshot with
        {
            Protocol = ActiveAuthenticationMode switch
            {
                PortalMode.Http => "http",
                PortalMode.Browser => "browser",
                _ => IsTemporarilyDegraded ? "browser" : "auto"
            }
        });

        var stopwatch = Stopwatch.StartNew();
        try
        {
            await _coordinator.EvaluateAsync(Settings, AuthenticationTrigger.Manual, linked.Token);
        }
        finally
        {
            _logger.Write(new(
                AppLogEvent.PortalAttempt,
                Message: "manual",
                Protocol: Settings.EffectiveAuthenticationMode.ToString().ToLowerInvariant(),
                ElapsedMs: stopwatch.ElapsedMilliseconds));
        }
    }

    /// <summary>首启提示勾选「下次启动不再提示」时落盘；不触发开机启动自愈。</summary>
    public async Task MarkFirstRunPromptShownAsync()
    {
        if (Settings.FirstRunPromptShown) return;
        var settings = Settings with { FirstRunPromptShown = true };
        await _settingsStore.SaveAsync(settings, CancellationToken.None);
        Settings = settings;
        SettingsChanged?.Invoke(this, settings);
    }

    public async Task SaveSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        var validation = settings.Validate();
        if (!validation.IsValid)
            throw new InvalidDataException(string.Join(Environment.NewLine, validation.Errors));

        // 未完成配置时不注册开机自启：避免装完就开机启动一个空壳。
        // 安装器不再注册自启，所以「配好配置」那一次保存必须把自启补上。
        var shouldStartWithWindows = settings.StartWithWindows && settings.IsConfigured;
        var previouslyStarting = Settings.StartWithWindows && Settings.IsConfigured;
        var startupChanged = shouldStartWithWindows != previouslyStarting
            || (shouldStartWithWindows && !_startup.IsRegistered());

        await _settingsStore.SaveAsync(settings, cancellationToken);
        Settings = settings;
        _logger.Write(new(AppLogEvent.SettingsSaved));
        SettingsChanged?.Invoke(this, settings);

        if (!startupChanged) return;
        try
        {
            var processPath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(processPath))
                _startup.SetEnabled(shouldStartWithWindows, processPath);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            // 组策略或安全软件可能禁止写入 Run 项；设置本身已经保存成功，这里只记录不阻断。
            _logger.Write(new(AppLogEvent.UnexpectedError,
                Message: "startup_registration_failed",
                TechnicalDetail: ex.Message));
        }
    }

    public Task SaveCredentialAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        // 部分学校只校验密码（或干脆免密），账号留空是合法配置。
        if (password is null) throw new InvalidDataException("请输入密码。");
        return _credentials.WriteAsync(new((username ?? string.Empty).Trim(), password), cancellationToken);
    }

    /// <summary>用户勾掉/勾上「跳过认证前检测」后立即重算一次快照，不必等下一轮轮询。</summary>
    public Task RefreshSnapshotAsync(CancellationToken cancellationToken = default) =>
        RefreshNetworkSnapshotAsync(cancellationToken);

    /// <summary>「我的」页回填账号用：只取账号，密码不回显。</summary>
    public async Task<string?> GetStoredUsernameAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return (await _credentials.ReadAsync(cancellationToken))?.Username;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public Task DeleteCredentialAsync(CancellationToken cancellationToken = default) =>
        _credentials.DeleteAsync(cancellationToken);

    public async Task StartRecordingAsync(CancellationToken cancellationToken = default)
    {
        if (_recordingTask is not null) return;
        if (Settings.PortalUri is not { IsAbsoluteUri: true } portalUri)
            throw new InvalidDataException("请先在网络设置里填写认证地址，再录制认证流程。");
        var recordingCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        _recordingCancellation = recordingCancellation;
        var progress = new Progress<RecorderStep>(step => RecordingProgressChanged?.Invoke(this, step.Message));
        var recorder = new PlaywrightActionRecorder(_sessions, _resolver);
        var recordingTask = recorder.RecordAsync(new(portalUri), progress, recordingCancellation.Token);
        _recorder = recorder;
        _recordingTask = recordingTask;
        _ = ObserveRecordingFailureAsync(recordingTask, recordingCancellation);
        _logger.Write(new(AppLogEvent.RecordingStarted));
        await Task.Yield();
    }

    private async Task ObserveRecordingFailureAsync(Task<RecordedClickSequence> recordingTask, CancellationTokenSource recordingCancellation)
    {
        try { await recordingTask; }
        catch (OperationCanceledException) when (recordingCancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.Write(new(AppLogEvent.UnexpectedError));
            RecordingFailed?.Invoke(this, ex.Message);
            if (ReferenceEquals(_recordingTask, recordingTask))
                ResetRecording();
        }
    }

    public async Task<RecordedClickSequence> StopRecordingAsync()
    {
        if (_recordingTask is null || _recordingCancellation is null)
            throw new InvalidOperationException("当前没有正在进行的录制。");

        _recordingCancellation.Cancel();
        try
        {
            var sequence = await _recordingTask;
            if (sequence.Clicks.Count == 0)
                throw new InvalidDataException("没有录制到可重放的点击操作。");

            // 密码被前端加密时，用已保存的凭据试算算法，命中就把协议升级成可执行。
            sequence = await TryResolvePortalEncryptionAsync(sequence);

            Settings = Settings with { RecordedSequence = sequence };
            await _settingsStore.SaveAsync(Settings, CancellationToken.None);
            _logger.Write(new(AppLogEvent.RecordingCompleted,
                Message: $"profile={(sequence.Profile is null ? "none" : sequence.Profile.Protocol.ToString())} followUps={sequence.Profile?.FollowUps?.Count ?? 0}"));
            if (sequence.Profile is null)
            {
                // 没提炼出协议时留下原因，用户反馈“直连按钮是灰的”时可以直接定位。
                _logger.Write(new(AppLogEvent.RecordingProfileSkipped,
                    Message: _recorder?.LastProfileSkipReason ?? "unknown"));
            }
            SettingsChanged?.Invoke(this, Settings);
            return sequence;
        }
        finally
        {
            ResetRecording();
        }
    }

    private async Task<RecordedClickSequence> TryResolvePortalEncryptionAsync(RecordedClickSequence sequence)
    {
        if (sequence.Profile is not { HasUnknownEncryptor: true } profile) return sequence;
        if (_recorder?.LastExchanges is not { Count: > 0 } exchanges) return sequence;

        PortalCredential? credential;
        try
        {
            credential = await _credentials.ReadAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Write(new(AppLogEvent.UnexpectedError, Message: "credential_read_failed", TechnicalDetail: ex.Message));
            return sequence;
        }

        if (credential is null) return sequence;

        var upgraded = PortalProfileUpgrader.TryResolvePasswordEncryption(profile, exchanges, credential);
        if (upgraded is null)
        {
            _logger.Write(new(AppLogEvent.RecordingProfileSkipped, Message: "password_encryption_unresolved"));
            return sequence;
        }

        _logger.Write(new(AppLogEvent.RecordingProfileResolved, Message: PortalProfileUpgrader.DescribeEncryptor(upgraded)));
        return sequence with { Profile = upgraded };
    }

    public async Task DeleteRecordedStepAsync(RecordedClickStep selected)
    {
        if (Settings.RecordedSequence is null) return;
        var clicks = Settings.RecordedSequence.Clicks
            .Where(step => step != selected)
            .OrderBy(step => step.Order)
            .Select((step, index) => step with { Order = index + 1 })
            .ToArray();
        Settings = Settings with { RecordedSequence = Settings.RecordedSequence with { Clicks = clicks } };
        await _settingsStore.SaveAsync(Settings, CancellationToken.None);
        SettingsChanged?.Invoke(this, Settings);
    }

    /// <summary>只删除直连协议，保留点击步骤；协议失效或门户改版后用它退回纯浏览器路径。</summary>
    public async Task ClearPortalProfileAsync(CancellationToken cancellationToken = default)
    {
        if (Settings.RecordedSequence is null) return;
        if (Settings.RecordedSequence.Profile is null) return;
        await SaveSettingsAsync(
            Settings with { RecordedSequence = Settings.RecordedSequence with { Profile = null } },
            cancellationToken);
        _logger.Write(new(AppLogEvent.PortalModeChanged, Message: "direct_profile_removed"));
    }

    public async Task ClearRecordingAsync()
    {
        Settings = Settings with { RecordedSequence = null };
        await _settingsStore.SaveAsync(Settings, CancellationToken.None);
        SettingsChanged?.Invoke(this, Settings);
    }

    public async Task ImportRecordingAsync(RecordedClickSequence sequence)
    {
        Settings = Settings with { RecordedSequence = sequence };
        await _settingsStore.SaveAsync(Settings, CancellationToken.None);
        SettingsChanged?.Invoke(this, Settings);
    }

    private async Task MonitorAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!Settings.IsConfigured)
                {
                    // 未配置：不探测联网、不跑认证，只维持低频轮询等待用户填完设置。
                    PublishSnapshot(_snapshot with { AuthenticationState = AuthenticationState.WaitingForTargetWifi });
                    await Task.Delay(Settings.NetworkCheckInterval, cancellationToken);
                    continue;
                }

                // 已联网：只做最小开销心跳。通了就继续睡 3 分钟，完全静默；
                // 不通才退回完整探测 + 认证流程。
                if (_snapshot.IsConnected)
                {
                    var alive = await QuickProbe.CheckAsync(
                        Settings.ProbeUri, TimeSpan.FromSeconds(3), cancellationToken);
                    if (alive.IsOnline)
                    {
                        await Task.Delay(OnlineMonitoringInterval, cancellationToken);
                        continue;
                    }
                    _logger.Write(new(AppLogEvent.UnexpectedError,
                        Message: "heartbeat_lost", TechnicalDetail: alive.Reason));
                }

                await RefreshNetworkSnapshotAsync(cancellationToken);
                if (Settings.AutomaticAuthenticationEnabled)
                {
                    _silentCycle = true;
                    try { await _coordinator.EvaluateAsync(Settings, AuthenticationTrigger.Background, cancellationToken); }
                    finally { _silentCycle = false; }
                }
                var nextCheck = _snapshot.IsConnected
                    ? OnlineMonitoringInterval
                    : Settings.NetworkCheckInterval;
                await Task.Delay(nextCheck, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                _logger.Write(new(AppLogEvent.UnexpectedError));
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            }
        }
    }

    private async Task RefreshNetworkSnapshotAsync(CancellationToken cancellationToken)
    {
        var network = await _network.GetSnapshotAsync(cancellationToken);
        var online = network.IsConnected && Settings.IsConfigured &&
            (Settings.SkipPreAuthConnectivityCheck
                ? _snapshot.IsConnected
                : (await _probe.CheckAsync(Settings.ProbeUri, Settings.ProbeTimeout, cancellationToken)).IsOnline);
        // SSID 偶发读不到时保留上一次的显示值，避免主页在「已连接」和「未连接」之间闪。
        var previousName = _snapshot.WifiName;
        var wifiName = network.Ssid is { Length: > 0 } ssid
            ? ssid
            : network.ConnectionKind == NetworkConnectionKinds.Ethernet
                ? "有线网络"
                : previousName is { Length: > 0 } and not "未连接" and not "有线网络"
                    ? previousName
                    : "未连接";
        PublishSnapshot(_snapshot with
        {
            WifiName = wifiName,
            IsConnected = online,
            AuthenticationState = Settings.AutomaticAuthenticationEnabled
                ? _coordinator.State
                : AuthenticationState.Paused
        });
    }

    private void Coordinator_StateChanged(object? sender, AuthenticationState state)
    {
        _logger.Write(new(AppLogEvent.StateChanged, state));
        PublishSnapshot(_snapshot with { AuthenticationState = state, IsConnected = state == AuthenticationState.Online });
    }

    private void Coordinator_NoticeRaised(object? sender, AuthenticationNotice notice)
    {
        _logger.Write(new(
            AppLogEvent.AuthenticationResult,
            _coordinator.State,
            notice.Kind == AuthenticationNoticeKind.Connected
                ? AuthenticationOutcome.Succeeded
                : AuthenticationOutcome.ExternalActionRequired,
            notice.ExternalAction,
            Message: notice.Message,
            Url: notice.RecoveryUri,
            TechnicalDetail: notice.TechnicalDetail));
        var protocol = ResolveProtocol(notice.ReasonCode);
        var succeeded = notice.Kind == AuthenticationNoticeKind.Connected;
        _logger.Write(new(
            succeeded ? AppLogEvent.PortalSuccess : AppLogEvent.PortalFail,
            Message: notice.Message,
            ReasonCode: notice.ReasonCode,
            Protocol: protocol));

        // Auto 模式下回落到浏览器：单列一条，便于采样时统计直连失效频率。
        if (protocol == "browser" && Settings.AuthenticationMode == PortalMode.Auto && Settings.HasPortalProfile)
            _logger.Write(new(AppLogEvent.PortalFallback, ReasonCode: notice.ReasonCode, Protocol: protocol));

        PublishSnapshot(_snapshot with { LastAuthenticationResult = notice.Message, Protocol = protocol });

        // 后台轮询（含 3 分钟静默心跳）不弹通知、不抢焦点拉起浏览器；只更新状态页文字。
        if (_silentCycle) return;

        if (notice.Kind == AuthenticationNoticeKind.ExternalActionRequired && notice.RecoveryUri is not null)
        {
            try { Process.Start(new ProcessStartInfo(notice.RecoveryUri.ToString()) { UseShellExecute = true }); }
            catch (Exception ex) { _logger.Write(new(AppLogEvent.UnexpectedError, Message: "打开认证地址失败", TechnicalDetail: ex.Message)); }
        }
        NoticeRaised?.Invoke(this, notice);
    }

    private static string? ResolveProtocol(string? reasonCode) =>
        reasonCode switch
        {
            null => null,
            _ when reasonCode.EndsWith(":http", StringComparison.Ordinal) => "http",
            _ when reasonCode.EndsWith(":browser", StringComparison.Ordinal) => "browser",
            _ => null
        };

    private void PublishSnapshot(RuntimeSnapshot snapshot)
    {
        _snapshot = snapshot;
        SnapshotChanged?.Invoke(this, snapshot);
    }

    private void ResetRecording()
    {
        _recordingCancellation?.Dispose();
        _recordingCancellation = null;
        _recordingTask = null;
        _recorder = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _logger.Write(new(AppLogEvent.ApplicationStopped));
        _coordinator.StateChanged -= Coordinator_StateChanged;
        _coordinator.NoticeRaised -= Coordinator_NoticeRaised;
        _recordingCancellation?.Cancel();
        _lifetime.Cancel();
        try { await _monitorTask; } catch (OperationCanceledException) { }
        try { await _coordinator.WaitForIdleAsync(CancellationToken.None); } catch (OperationCanceledException) { }
        if (_recordingTask is not null)
        {
            try { await _recordingTask; } catch { }
        }
        ResetRecording();
        _lifetime.Dispose();
    }
}
