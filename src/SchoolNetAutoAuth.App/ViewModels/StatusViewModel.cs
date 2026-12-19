using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
using SchoolNetAutoAuth.App.Services;
using SchoolNetAutoAuth.Core.Authentication;

namespace SchoolNetAutoAuth.App.ViewModels;

public partial class StatusViewModel : ViewModelBase
{
    private readonly AppController _controller;
    private readonly DialogService _dialogs;
    private readonly WindowService _windows;
    private bool _initialized;
    private bool _suppressWriteBack;

    [ObservableProperty] public partial string WifiName { get; set; } = "正在检测";
    [ObservableProperty] public partial string ConnectivityText { get; set; } = "正在检测";
    [ObservableProperty] public partial string AuthenticationStateText { get; set; } = "正在初始化";
    [ObservableProperty] public partial string LastAuthenticationResult { get; set; } = "尚未认证";
    [ObservableProperty] public partial bool AutomaticAuthenticationEnabled { get; set; }

    /// <summary>认证前是否先检测网络；关闭后直接认证，认证后的确认探测仍然执行。</summary>
    [ObservableProperty] public partial bool SkipPreAuthConnectivityCheck { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }

    public StatusViewModel(AppController controller, DialogService dialogs, WindowService windows)
    {
        _controller = controller;
        _dialogs = dialogs;
        _windows = windows;
        AutomaticAuthenticationEnabled = controller.Settings.AutomaticAuthenticationEnabled;
        ApplySnapshot(controller.Snapshot);
        controller.SnapshotChanged += Controller_SnapshotChanged;
        controller.SettingsChanged += Controller_SettingsChanged;
        _initialized = true;
    }

    public static string FormatAuthenticationState(AuthenticationState state) => state switch
    {
        AuthenticationState.WaitingForTargetWifi => "等待目标 Wi-Fi",
        AuthenticationState.CheckingConnectivity => "检查联网",
        AuthenticationState.Online => "已联网",
        AuthenticationState.Authenticating => "正在认证",
        AuthenticationState.WaitingForCredentials => "缺少凭据",
        AuthenticationState.RetryDelay => "等待重试",
        AuthenticationState.ExternalActionCooldown => "等待人工处理",
        AuthenticationState.Paused => "自动认证已暂停",
        _ => "需要处理"
    };

    /// <summary>联网状态读数颜色：可用取 success，不可用取 destructive。</summary>
    public SolidColorBrush ConnectivityBrush =>
        AppearanceBrush(ConnectivityText == "互联网可用" ? "AppSuccessBrush" : "AppDestructiveBrush");

    /// <summary>认证状态读数颜色：与标题栏状态点同一套语义色。</summary>
    public SolidColorBrush StateBrush => AppearanceBrush(_controller.Snapshot.AuthenticationState switch
    {
        AuthenticationState.Online => "AppSuccessBrush",
        AuthenticationState.Authenticating or AuthenticationState.CheckingConnectivity => "AppInfoBrush",
        AuthenticationState.RetryDelay or AuthenticationState.WaitingForCredentials => "AppWarningBrush",
        AuthenticationState.ExternalActionCooldown => "AppDestructiveBrush",
        _ => "AppMutedFgBrush"
    });

    /// <summary>当前认证方式读数，状态页作为切换入口的按钮文案。</summary>
    public string AuthenticationModeText => $"认证方式：{_controller.AuthenticationModeLabel}";

    public string PortalUriText => _controller.Settings.PortalUri?.ToString() ?? "未设置";
    public string ProbeUriText => _controller.Settings.ProbeUri.ToString();

    /// <summary>缺配置的警告横幅：优先级高于「未录制」，两者不同时出现。</summary>
    public bool ShowUnconfiguredBanner => !_controller.Settings.IsConfigured;

    /// <summary>已配置但没有录制流程：自动认证缺少可重放步骤。</summary>
    public bool ShowRecordingBanner => _controller.Settings.IsConfigured && !_controller.Settings.HasRecordedFlow;

    [RelayCommand]
    private void OpenNetworkSettings() => _windows.Navigate("network");

    /// <summary>
    /// 在状态页原地依次切换认证方式：自动 → 直连 → 浏览器 → 自动。
    /// 没有直连协议时跳过「直连」，避免切到一个不可用的模式。
    /// </summary>
    [RelayCommand]
    private async Task CycleAuthenticationModeAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var next = NextMode(_controller.Settings.AuthenticationMode, _controller.Settings.HasPortalProfile);
            await _controller.SwitchPortalModeAsync(next);
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("无法切换认证方式", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>下一个可用模式；枚举顺序本身就是切换顺序（Auto → Http → Browser）。</summary>
    public static Core.Configuration.PortalMode NextMode(
        Core.Configuration.PortalMode current, bool hasPortalProfile)
    {
        for (var step = 1; step <= 3; step++)
        {
            var candidate = (Core.Configuration.PortalMode)(((int)current + step) % 3);
            if (candidate == Core.Configuration.PortalMode.Http && !hasPortalProfile) continue;
            return candidate;
        }
        return Core.Configuration.PortalMode.Auto;
    }

    /// <summary>按钮提示：告诉用户点一下会发生什么。</summary>
    public string AuthenticationModeActionText => _controller.Settings.HasPortalProfile
        ? "点击切换：自动 → 直连 → 浏览器"
        : "点击切换：自动 → 浏览器（尚未抓取直连协议）";

    [RelayCommand]
    private void OpenRecording() => _windows.Navigate("recording");

    private static SolidColorBrush AppearanceBrush(string key) =>
        new((Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue(key, out object? value)
             && value is SolidColorBrush brush) ? brush.Color : Colors.Gray);

    [RelayCommand]
    private async Task AuthenticateAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try { await _controller.AuthenticateNowAsync(); }
        catch (Exception ex) { await _dialogs.ShowErrorAsync("认证失败", ex.Message); }
        finally { IsBusy = false; }
    }

    partial void OnAutomaticAuthenticationEnabledChanged(bool value)
    {
        // 设置变更事件会把外部的值同步进来，这不是用户操作，不能再写回磁盘。
        if (!_initialized || _suppressWriteBack) return;
        _ = SaveAutomaticAuthenticationAsync(value);
    }

    partial void OnSkipPreAuthConnectivityCheckChanged(bool value)
    {
        if (!_initialized || _suppressWriteBack) return;
        _ = SaveSkipPreAuthConnectivityAsync(value);
    }

    private async Task SaveSkipPreAuthConnectivityAsync(bool value)
    {
        try
        {
            await _controller.SaveSettingsAsync(
                _controller.Settings with { SkipPreAuthConnectivityCheck = value });
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("保存失败", ex.Message);
        }
    }

    private async Task SaveAutomaticAuthenticationAsync(bool value)
    {
        try
        {
            await _controller.SaveSettingsAsync(_controller.Settings with { AutomaticAuthenticationEnabled = value });
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("保存失败", ex.Message);
        }
    }

    private void Controller_SnapshotChanged(object? sender, RuntimeSnapshot snapshot) =>
        Dispatch(() => ApplySnapshot(snapshot));

    private void Controller_SettingsChanged(object? sender, Core.Configuration.AppSettings settings) => Dispatch(() =>
    {
        _suppressWriteBack = true;
        AutomaticAuthenticationEnabled = settings.AutomaticAuthenticationEnabled;
        SkipPreAuthConnectivityCheck = settings.SkipPreAuthConnectivityCheck;
        _suppressWriteBack = false;
        OnPropertyChanged(nameof(PortalUriText));
        OnPropertyChanged(nameof(ProbeUriText));
        OnPropertyChanged(nameof(AuthenticationModeText));
        OnPropertyChanged(nameof(AuthenticationModeActionText));
        OnPropertyChanged(nameof(ShowUnconfiguredBanner));
        OnPropertyChanged(nameof(ShowRecordingBanner));
    });

    /// <summary>认证状态读数：认证/检查阶段附带本轮实际路径，便于用户与日志对齐。</summary>
    public static string FormatWithProtocol(RuntimeSnapshot snapshot)
    {
        var text = FormatAuthenticationState(snapshot.AuthenticationState);
        if (snapshot.AuthenticationState is not (AuthenticationState.Authenticating or AuthenticationState.CheckingConnectivity))
            return text;
        return snapshot.Protocol switch
        {
            "http" => string.Concat(text, "（直连）"),
            "browser" => string.Concat(text, "（浏览器）"),
            "auto" => string.Concat(text, "（自动）"),
            _ => text
        };
    }

    private void ApplySnapshot(RuntimeSnapshot snapshot)
    {
        WifiName = snapshot.WifiName;
        ConnectivityText = snapshot.IsConnected ? "互联网可用" : "互联网不可用";
        AuthenticationStateText = FormatWithProtocol(snapshot);
        LastAuthenticationResult = snapshot.LastAuthenticationResult;
        OnPropertyChanged(nameof(ConnectivityBrush));
        OnPropertyChanged(nameof(StateBrush));
    }
}
