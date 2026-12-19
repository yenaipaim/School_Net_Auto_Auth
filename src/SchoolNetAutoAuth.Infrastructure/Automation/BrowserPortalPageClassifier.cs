namespace SchoolNetAutoAuth.Infrastructure.Automation;

public enum BrowserPortalPageState
{
    Unknown,
    LoginForm,
    PackageSelection,
    Online,
    DeviceLimit
}

/// <summary>
/// 识别门户当前展示的是哪一屏。门户在会话仍有效时不会再给登录框：本机已在线就直接显示已上线，
/// 本机离线但账号已登录就只显示套餐选择。浏览器回放必须按当前屏决定从哪一步开始，不能硬等登录框。
/// </summary>
public static class BrowserPortalPageClassifier
{
    private static readonly string[] DeviceLimitMarkers =
    [
        "同时上线数量达到限制", "同时上线数已达上限", "同时登录数已达上限", "同时上线数量已达上限",
        "登录数已达上限", "登陆数已达上限", "上线数量达到限制", "达到上限", "已达上限", "device limit"
    ];

    private static readonly string[] OnlineMarkers =
    [
        "本机已上线", "now is online", "现在已上线", "当前设备已上线", "下线本机"
    ];

    private static readonly string[] PackageSelectionMarkers =
    [
        "请选择要使用的网络套餐", "选择要使用的网络套餐", "please select the package you want to use", "select the package you want"
    ];

    public static BrowserPortalPageState Classify(string? bodyText, bool hasVisibleLoginForm)
    {
        var text = bodyText ?? string.Empty;

        // 上限提示里会出现「已上线IP」，必须先于 Online 判断。
        if (DeviceLimitMarkers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            return BrowserPortalPageState.DeviceLimit;
        if (OnlineMarkers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            return BrowserPortalPageState.Online;
        if (PackageSelectionMarkers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            return BrowserPortalPageState.PackageSelection;
        if (hasVisibleLoginForm) return BrowserPortalPageState.LoginForm;
        return BrowserPortalPageState.Unknown;
    }
}
