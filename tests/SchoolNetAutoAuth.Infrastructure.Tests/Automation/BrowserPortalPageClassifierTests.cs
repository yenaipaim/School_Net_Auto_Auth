using SchoolNetAutoAuth.Infrastructure.Automation;

namespace SchoolNetAutoAuth.Infrastructure.Tests.Automation;

public sealed class BrowserPortalPageClassifierTests
{
    [Fact]
    public void Classify_RecognizesAlreadyOnlinePage()
    {
        var value = BrowserPortalPageClassifier.Classify("本机已上线。/ Now is online.\n下线本机 / Take me Offline", hasVisibleLoginForm: false);

        Assert.Equal(BrowserPortalPageState.Online, value);
    }

    [Fact]
    public void Classify_RecognizesPackageSelectionWhenSessionIsAlreadyLoggedIn()
    {
        var value = BrowserPortalPageClassifier.Classify("请选择要使用的网络套餐:\nPlease select the Package you want to use:\n教师-自动选路", hasVisibleLoginForm: false);

        Assert.Equal(BrowserPortalPageState.PackageSelection, value);
    }

    [Fact]
    public void Classify_RecognizesDeviceLimit()
    {
        var value = BrowserPortalPageClassifier.Classify("你的账号当前同时上线数量达到限制，请先下线已上线IP!", hasVisibleLoginForm: false);

        Assert.Equal(BrowserPortalPageState.DeviceLimit, value);
    }

    [Fact]
    public void Classify_RecognizesLoginForm()
    {
        Assert.Equal(BrowserPortalPageState.LoginForm,
            BrowserPortalPageClassifier.Classify("校园网账号 / Username\n校园网密码 / Password", hasVisibleLoginForm: true));
    }

    [Fact]
    public void Classify_ReturnsUnknown_WhenPageHasNoRecognizableState()
    {
        Assert.Equal(BrowserPortalPageState.Unknown,
            BrowserPortalPageClassifier.Classify("正在加载…", hasVisibleLoginForm: false));
    }
}
