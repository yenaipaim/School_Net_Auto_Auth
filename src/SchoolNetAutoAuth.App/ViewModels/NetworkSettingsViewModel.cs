using System.Collections.ObjectModel;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using SchoolNetAutoAuth.App.Services;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Core.Contracts;
using SchoolNetAutoAuth.Infrastructure.Connectivity;

namespace SchoolNetAutoAuth.App.ViewModels;

public partial class NetworkSettingsViewModel : ViewModelBase
{
    /// <summary>多个联通性探测地址：任意一个被劫持到门户页都能拿到认证入口。</summary>
    private static readonly string[] DetectionEndpoints =
    [
        "http://www.msftconnecttest.com/connecttest.txt",
        "http://connectivitycheck.gstatic.com/generate_204",
        "http://captive.apple.com/hotspot-detect.html"
    ];

    private const string DetectionFailedHint =
        "未检测到认证入口：如果当前已经能上网，请先退出登录（或断开后重连）再检测；也可以直接在浏览器打开认证页，复制地址栏里的地址。";


    private readonly AppController _controller;
    private readonly DialogService _dialogs;
    private readonly IWifiScanner _scanner;

    [ObservableProperty] public partial string TargetSsid { get; set; } = string.Empty;
    [ObservableProperty] public partial string PortalUri { get; set; } = string.Empty;
    [ObservableProperty] public partial string ProbeUri { get; set; } = string.Empty;
    [ObservableProperty] public partial double NetworkCheckIntervalSeconds { get; set; }
    [ObservableProperty] public partial bool AutomaticAuthenticationEnabled { get; set; }
    [ObservableProperty] public partial bool IsScanning { get; set; }
    [ObservableProperty] public partial string ScanSummary { get; set; } = "点「重新扫描」获取附近的 Wi-Fi";
    [ObservableProperty] public partial string PortalHint { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsDetectingPortal { get; set; }
    [ObservableProperty] public partial PortalMode SelectedPortalMode { get; set; }
    /// <summary>两段式门户要提交的套餐名；留空时按录制/关键词自动挑。</summary>
    [ObservableProperty] public partial string PortalPackageName { get; set; } = string.Empty;
    [ObservableProperty] public partial bool AutoSelectPackage { get; set; } = true;
    [ObservableProperty] public partial bool IsModeSwitchEnabled { get; set; } = true;
    [ObservableProperty] public partial string ModeHint { get; set; } = string.Empty;
    /// <summary>直连模式默认跳过认证前联网检测，只做一次门户交互。</summary>
    [ObservableProperty] public partial bool SkipPreAuthConnectivityCheck { get; set; } = true;
    [ObservableProperty] public partial double RetryIntervalSeconds { get; set; } = 10;
    [ObservableProperty] public partial double MaximumAttempts { get; set; } = 3;
    [ObservableProperty] public partial double AuthenticationTimeoutSeconds { get; set; } = 45;
    [ObservableProperty] public partial bool StartWithWindows { get; set; }

    public ObservableCollection<WifiNetwork> NearbyNetworks { get; } = [];

    /// <summary>只有录制里提炼出可执行的直连协议，才允许选「直连」。</summary>
    public bool IsHttpModeAvailable => _controller.Settings.HasPortalProfile;

    /// <summary>直连连续失败后本进程已临时降级，界面上给出「重试直连」。</summary>
    public bool ShowDegradedBanner => _controller.IsTemporarilyDegraded;

    public string ModeDescription => DescribeModeHint(SelectedPortalMode, IsHttpModeAvailable);

    /// <summary>模式说明文案：与按钮可用性共用同一份判断，避免界面自相矛盾。</summary>
    public static string DescribeModeHint(PortalMode mode, bool hasPortalProfile) => mode switch
    {
        PortalMode.Http when !hasPortalProfile => "尚未抓取直连协议，先在录制页完成一次抓取才能启用直连。",
        PortalMode.Http => "只走直连；失败不会打开浏览器。",
        PortalMode.Browser => "只做录制重放，与旧版本行为一致。",
        _ => hasPortalProfile
            ? "优先直连，失败自动改用浏览器。"
            : "尚未抓取直连协议，当前等同浏览器模式。"
    };

    public bool IsAutoButtonEnabled => IsModeSwitchEnabled;
    public bool IsHttpButtonEnabled => IsModeSwitchEnabled && IsHttpModeAvailable;
    public bool IsBrowserButtonEnabled => IsModeSwitchEnabled;

    public SolidColorBrush AutoModeBackground => ModeBackground(PortalMode.Auto);
    public SolidColorBrush AutoModeBorder => ModeBorder(PortalMode.Auto);
    public SolidColorBrush AutoModeForeground => ModeForeground(PortalMode.Auto);
    public SolidColorBrush HttpModeBackground => ModeBackground(PortalMode.Http);
    public SolidColorBrush HttpModeBorder => ModeBorder(PortalMode.Http);
    public SolidColorBrush HttpModeForeground => ModeForeground(PortalMode.Http);
    public SolidColorBrush BrowserModeBackground => ModeBackground(PortalMode.Browser);
    public SolidColorBrush BrowserModeBorder => ModeBorder(PortalMode.Browser);
    public SolidColorBrush BrowserModeForeground => ModeForeground(PortalMode.Browser);

    public NetworkSettingsViewModel(AppController controller, DialogService dialogs, IWifiScanner scanner)
    {
        _controller = controller;
        _dialogs = dialogs;
        _scanner = scanner;
        Load(controller.Settings);
        controller.SettingsChanged += (_, settings) => Dispatch(() => Load(settings));
        // 直连降级发生在认证过程中，不改设置，因此单独跟随快照刷新横幅。
        controller.SnapshotChanged += (_, _) => Dispatch(() =>
        {
            OnPropertyChanged(nameof(ShowDegradedBanner));
            OnPropertyChanged(nameof(IsHttpModeAvailable));
        });
    }

    /// <summary>三段式切换：点击即写盘，下一次认证生效，不依赖页面顶部的「保存设置」。</summary>
    [RelayCommand]
    private async Task SetPortalModeAsync(string? mode)
    {
        if (!Enum.TryParse<PortalMode>(mode, ignoreCase: true, out var target)) return;
        if (target == SelectedPortalMode) return;
        if (target == PortalMode.Http && !IsHttpModeAvailable)
        {
            ModeHint = "先在录制页完成一次抓取，才能启用直连。";
            return;
        }

        IsModeSwitchEnabled = false;
        try
        {
            await _controller.SwitchPortalModeAsync(target);
            ModeHint = $"已切换到「{DescribeMode(target)}」，下一次认证生效。";
        }
        catch (Exception ex)
        {
            ModeHint = ex.Message;
            await _dialogs.ShowErrorAsync("无法切换认证方式", ex.Message);
        }
        finally
        {
            IsModeSwitchEnabled = true;
        }
    }

    /// <summary>清零直连失败计数，让下一次认证重新尝试直连。</summary>
    [RelayCommand]
    private async Task RetryDirectAsync()
    {
        _controller.ResetDirectFallback();
        OnPropertyChanged(nameof(ShowDegradedBanner));
        ModeHint = "已重置直连失败计数，下一次认证会重新尝试直连。";
        await _dialogs.ShowInfoAsync("直连认证", ModeHint);
    }

    /// <summary>模式短名，用于提示语与托盘文案。</summary>
    public static string DescribeMode(PortalMode mode) => mode switch
    {
        PortalMode.Http => "直连",
        PortalMode.Browser => "浏览器",
        _ => "自动"
    };

    private SolidColorBrush ModeBackground(PortalMode mode) =>
        ResolveBrush(SelectedPortalMode == mode ? "AppBrandSoftBgBrush" : "AppSurfaceBrush");

    private SolidColorBrush ModeBorder(PortalMode mode) =>
        ResolveBrush(SelectedPortalMode == mode ? "AppBrandSoftBorderBrush" : "AppBorderBrush");

    private SolidColorBrush ModeForeground(PortalMode mode) =>
        ResolveBrush(SelectedPortalMode == mode ? "AppFgBrush" : "AppMutedFgBrush");

    private static SolidColorBrush ResolveBrush(string key) =>
        new(Application.Current.Resources.TryGetValue(key, out var value) && value is SolidColorBrush brush
            ? brush.Color
            : Colors.Gray);

    partial void OnIsModeSwitchEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(IsAutoButtonEnabled));
        OnPropertyChanged(nameof(IsHttpButtonEnabled));
        OnPropertyChanged(nameof(IsBrowserButtonEnabled));
    }

    partial void OnSelectedPortalModeChanged(PortalMode value)
    {
        OnPropertyChanged(nameof(AutoModeBackground));
        OnPropertyChanged(nameof(AutoModeBorder));
        OnPropertyChanged(nameof(AutoModeForeground));
        OnPropertyChanged(nameof(HttpModeBackground));
        OnPropertyChanged(nameof(HttpModeBorder));
        OnPropertyChanged(nameof(HttpModeForeground));
        OnPropertyChanged(nameof(BrowserModeBackground));
        OnPropertyChanged(nameof(BrowserModeBorder));
        OnPropertyChanged(nameof(BrowserModeForeground));
        OnPropertyChanged(nameof(ModeDescription));
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        try
        {
            Uri? portal = null;
            var portalText = PortalUri.Trim();
            if (portalText.Length > 0)
            {
                if (!Uri.TryCreate(portalText, UriKind.Absolute, out portal))
                    throw new InvalidDataException("认证地址必须是完整地址，例如 http://2.2.2.2。");
            }

            var probeText = ProbeUri.Trim();
            if (probeText.Length == 0) probeText = AppSettings.DefaultProbeUriText;
            if (!Uri.TryCreate(probeText, UriKind.Absolute, out var probe) || probe.Scheme != Uri.UriSchemeHttps)
                throw new InvalidDataException("联网检测地址必须是 HTTPS 完整地址。");

            var settings = _controller.Settings with
            {
                TargetSsid = TargetSsid.Trim(),
                PortalUri = portal,
                ProbeUri = probe,
                NetworkCheckInterval = TimeSpan.FromSeconds(NetworkCheckIntervalSeconds),
                AutomaticAuthenticationEnabled = AutomaticAuthenticationEnabled,
                PortalPackageName = string.IsNullOrWhiteSpace(PortalPackageName) ? null : PortalPackageName.Trim(),
                AutoSelectPackage = AutoSelectPackage,
                SkipPreAuthConnectivityCheck = SkipPreAuthConnectivityCheck,
                RetryInterval = TimeSpan.FromSeconds(RetryIntervalSeconds),
                MaximumAttempts = Math.Max(1, (int)Math.Round(MaximumAttempts)),
                AuthenticationTimeout = TimeSpan.FromSeconds(AuthenticationTimeoutSeconds),
                StartWithWindows = StartWithWindows
            };
            await _controller.SaveSettingsAsync(settings);
            // 目标 Wi-Fi / 检测开关改完立刻刷新一次，主页不用等下个轮询周期才变。
            await _controller.RefreshSnapshotAsync();
            await _dialogs.ShowInfoAsync("网络设置", settings.IsConfigured
                ? "设置已保存。"
                : "设置已保存，但目标 Wi-Fi 与认证地址尚未填全，自动认证不会运行。");
        }
        catch (Exception ex) { await _dialogs.ShowErrorAsync("设置无效", ex.Message); }
    }

    /// <summary>附近网络列表里点一下就把名称填进输入框，不需要手打 SSID。</summary>
    public void PickNetwork(string? ssid)
    {
        if (!string.IsNullOrWhiteSpace(ssid)) TargetSsid = ssid.Trim();
    }

    [RelayCommand]
    private async Task ScanAsync()
    {
        if (IsScanning) return;
        IsScanning = true;
        ScanSummary = "正在扫描…";
        try
        {
            var networks = await _scanner.ScanAsync(CancellationToken.None);
            NearbyNetworks.Clear();
            foreach (var network in networks) NearbyNetworks.Add(network);
            ScanSummary = networks.Count > 0
                ? $"已扫描到 {networks.Count} 个网络 · 刚刚"
                : "没有扫描到 Wi-Fi，可直接输入名称";
        }
        catch (Exception)
        {
            // 扫描失败不影响手输：保留上一次结果，只改提示文案。
            ScanSummary = "扫描失败，可直接手动输入 Wi-Fi 名称";
        }
        finally
        {
            IsScanning = false;
        }
    }

    [RelayCommand]
    private async Task DetectPortalAsync()
    {
        if (IsDetectingPortal) return;
        IsDetectingPortal = true;
        PortalHint = "正在检测认证入口…";
        try
        {
            var responses = new List<PortalProbeResponse>();
            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(4)
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

            foreach (var endpoint in DetectionEndpoints)
            {
                try
                {
                    using var response = await client.GetAsync(endpoint);
                    var body = await response.Content.ReadAsStringAsync();
                    responses.Add(new PortalProbeResponse(
                        (int)response.StatusCode,
                        response.Headers.Location?.ToString(),
                        body.Length > 32768 ? body[..32768] : body,
                        endpoint));
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    // 单个探测失败不影响其它探测。
                }
            }

            var detection = PortalDetector.Detect(responses);
            if (detection.PortalUri is { } uri)
            {
                PortalUri = uri.ToString();
                PortalHint = "已填入检测到的认证入口，保存前请确认地址正确。";
            }
            else if (detection.AlreadyOnline)
            {
                PortalHint = "当前已经能够正常联网，没有检测到认证页。退出登录或断网重连后再试一次即可。";
            }
            else
            {
                PortalHint = DetectionFailedHint;
            }
        }
        finally
        {
            IsDetectingPortal = false;
        }
    }

    private void Load(AppSettings settings)
    {
        TargetSsid = settings.TargetSsid;
        PortalUri = settings.PortalUri?.ToString() ?? string.Empty;
        ProbeUri = settings.ProbeUri.ToString();
        NetworkCheckIntervalSeconds = settings.NetworkCheckInterval.TotalSeconds;
        AutomaticAuthenticationEnabled = settings.AutomaticAuthenticationEnabled;
        SelectedPortalMode = settings.AuthenticationMode;
        PortalPackageName = settings.PortalPackageName ?? string.Empty;
        AutoSelectPackage = settings.AutoSelectPackage;
        SkipPreAuthConnectivityCheck = settings.SkipPreAuthConnectivityCheck;
        RetryIntervalSeconds = settings.RetryInterval.TotalSeconds;
        MaximumAttempts = settings.MaximumAttempts;
        AuthenticationTimeoutSeconds = settings.AuthenticationTimeout.TotalSeconds;
        StartWithWindows = settings.StartWithWindows;
        OnPropertyChanged(nameof(IsHttpModeAvailable));
        OnPropertyChanged(nameof(ShowDegradedBanner));
        OnPropertyChanged(nameof(ModeDescription));
    }
}
