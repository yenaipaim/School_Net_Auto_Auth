using SchoolNetAutoAuth.App.Services;
using SchoolNetAutoAuth.App.ViewModels;
using SchoolNetAutoAuth.Core.Authentication;
using SchoolNetAutoAuth.Core.Configuration;

namespace SchoolNetAutoAuth.App.Tests;

/// <summary>模式切换按钮与状态读数的呈现契约：文案必须与可用性判断一致。</summary>
public sealed class PortalModePresentationTests
{
    [Theory]
    [InlineData(PortalMode.Auto, true, "优先直连，失败自动改用浏览器。")]
    [InlineData(PortalMode.Auto, false, "尚未抓取直连协议，当前等同浏览器模式。")]
    [InlineData(PortalMode.Browser, true, "只做录制重放，与旧版本行为一致。")]
    [InlineData(PortalMode.Browser, false, "只做录制重放，与旧版本行为一致。")]
    [InlineData(PortalMode.Http, true, "只走直连；失败不会打开浏览器。")]
    public void DescribeModeHint_MatchesModeAndProfileAvailability(
        PortalMode mode, bool hasProfile, string expected)
    {
        Assert.Equal(expected, NetworkSettingsViewModel.DescribeModeHint(mode, hasProfile));
    }

    [Fact]
    public void DescribeModeHint_ExplainsWhyDirectModeIsUnavailable()
    {
        var hint = NetworkSettingsViewModel.DescribeModeHint(PortalMode.Http, hasPortalProfile: false);
        Assert.Contains("录制", hint, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(PortalMode.Auto, "自动")]
    [InlineData(PortalMode.Http, "直连")]
    [InlineData(PortalMode.Browser, "浏览器")]
    public void DescribeMode_ReturnsShortLabel(PortalMode mode, string expected)
    {
        Assert.Equal(expected, NetworkSettingsViewModel.DescribeMode(mode));
    }

    [Theory]
    [InlineData(PortalMode.Auto, true, PortalMode.Http)]
    [InlineData(PortalMode.Http, true, PortalMode.Browser)]
    [InlineData(PortalMode.Browser, true, PortalMode.Auto)]
    // 没有直连协议时跳过「直连」，只在自动与浏览器之间切换。
    [InlineData(PortalMode.Auto, false, PortalMode.Browser)]
    [InlineData(PortalMode.Browser, false, PortalMode.Auto)]
    // 配置里残留「直连」但协议已失效时，按顺序切到浏览器。
    [InlineData(PortalMode.Http, false, PortalMode.Browser)]
    public void NextMode_CyclesInOrderAndSkipsUnavailableDirect(
        PortalMode current, bool hasPortalProfile, PortalMode expected)
    {
        Assert.Equal(expected, StatusViewModel.NextMode(current, hasPortalProfile));
    }

    [Theory]
    [InlineData(AuthenticationState.Authenticating, "http", "正在认证（直连）")]
    [InlineData(AuthenticationState.Authenticating, "browser", "正在认证（浏览器）")]
    [InlineData(AuthenticationState.Authenticating, "auto", "正在认证（自动）")]
    [InlineData(AuthenticationState.Authenticating, null, "正在认证")]
    [InlineData(AuthenticationState.Online, "http", "已联网")]
    [InlineData(AuthenticationState.WaitingForTargetWifi, "browser", "等待目标 Wi-Fi")]
    public void FormatWithProtocol_OnlyTagsActivePhases(
        AuthenticationState state, string? protocol, string expected)
    {
        var snapshot = new RuntimeSnapshot("CAMPUS", false, state, "尚未认证", protocol);
        Assert.Equal(expected, StatusViewModel.FormatWithProtocol(snapshot));
    }
}
