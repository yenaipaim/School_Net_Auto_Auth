using System.Text.Json;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Infrastructure.Portal;

namespace SchoolNetAutoAuth.Infrastructure.Tests.Portal;

public sealed class PortalProfileCaptureTests
{
    private static ObservedExchange Get(string url) => new("GET", url);

    private static ObservedExchange Post(string url, string body, int status = 0, string? location = null)
    {
        var exchange = new ObservedExchange("POST", url, "application/x-www-form-urlencoded; charset=UTF-8", body)
        {
            Status = status,
            Location = location
        };
        return exchange;
    }

    [Fact]
    public void TryBuild_MapsCredentialFields_AndKeepsEnvironmentValuesOutOfProfile()
    {
        var exchanges = new List<ObservedExchange>
        {
            Get("http://2.2.2.2/eportal/index?wlanacname=AC-01"),
            Post("http://2.2.2.2/eportal/portal/login?t=1",
                "userAccount=2026001&userPassword=secret&wlanuserip=10.1.2.3&nasip=10.0.0.9&t=0",
                status: 302, location: "/success")
        };

        var profile = PortalProfileCapturer.TryBuild(exchanges);

        Assert.NotNull(profile);
        Assert.Equal(PortalProtocol.HttpForm, profile.Protocol);
        Assert.Equal("POST", profile.Method);
        Assert.Equal(new Uri("http://2.2.2.2/eportal/portal/login"), profile.LoginUri);
        Assert.Equal(PortalSuccessKind.Status, profile.SuccessRule.Kind);
        Assert.Equal(302, profile.SuccessRule.ExpectedStatus);
        Assert.False(profile.NeedsReview);

        var byName = profile.Fields.ToDictionary(field => field.Name, StringComparer.Ordinal);
        Assert.Equal(PortalValueSource.Username, byName["userAccount"].Source);
        Assert.Equal(PortalValueSource.Password, byName["userPassword"].Source);
        Assert.Null(byName["userPassword"].EncryptorId);
        Assert.Equal(PortalValueSource.Extracted, byName["wlanuserip"].Source);
        Assert.Equal(PortalValueSource.Extracted, byName["nasip"].Source);
        Assert.Equal(PortalValueSource.Constant, byName["t"].Source);
        Assert.Equal("0", byName["t"].ConstantValue);
        Assert.Single(profile.WarmupUris!);

        // 隐私红线：序列化后的协议里不得出现密码、内网 IP、校园 AC 名称等运行期值。
        var json = JsonSerializer.Serialize(profile, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("secret", json, StringComparison.Ordinal);
        Assert.DoesNotContain("10.1.2.3", json, StringComparison.Ordinal);
        Assert.DoesNotContain("AC-01", json, StringComparison.Ordinal);
        Assert.DoesNotContain("wlanacname", json, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_FlagsEncryptedPasswordForReview()
    {
        const string hashed = "5f4dcc3b5aa765d61d8327deb882cf99";
        var exchanges = new List<ObservedExchange>
        {
            Post("http://2.2.2.2/login", $"userAccount=2026001&userPassword={hashed}", status: 200)
        };

        var profile = PortalProfileCapturer.TryBuild(exchanges);

        Assert.NotNull(profile);
        Assert.Equal(PortalProtocol.HttpEncrypted, profile.Protocol);
        Assert.True(profile.NeedsReview);
        Assert.Equal("unknown", profile.Crypto?.Kind);
        Assert.Equal("unknown", profile.Fields.Single(field => field.Name == "userPassword").EncryptorId);
        Assert.Equal(PortalSuccessKind.ProbeAfterPost, profile.SuccessRule.Kind);
    }

    [Fact]
    public void TryBuild_SupportsGetQuerySubmission_UsedByEportalStylePortals()
    {
        var exchanges = new List<ObservedExchange>
        {
            Get("http://2.2.2.2/eportal/index?wlanacname=AC-01"),
            Get("http://2.2.2.2/eportal/portal/login?callback=dr1003&login_method=1&user_account=2026001" +
                "&user_password=secret&wlan_user_ip=10.1.2.3&wlan_user_mac=000000000000&jsVersion=4.2")
        };

        var profile = PortalProfileCapturer.TryBuild(exchanges);

        Assert.NotNull(profile);
        Assert.Equal("GET", profile.Method);
        Assert.Equal(new Uri("http://2.2.2.2/eportal/portal/login"), profile.LoginUri);
        Assert.Equal(PortalProtocol.HttpForm, profile.Protocol);
        Assert.Empty(profile.Validate());

        var byName = profile.Fields.ToDictionary(field => field.Name, StringComparer.Ordinal);
        Assert.Equal(PortalValueSource.Username, byName["user_account"].Source);
        Assert.Equal(PortalValueSource.Password, byName["user_password"].Source);
        Assert.Equal(PortalValueSource.Extracted, byName["wlan_user_ip"].Source);
        Assert.Equal(PortalValueSource.Extracted, byName["wlan_user_mac"].Source);
        Assert.Equal(PortalValueSource.Constant, byName["callback"].Source);
        Assert.Equal("dr1003", byName["callback"].ConstantValue);

        // 预热页必须是首页而不是登录接口本身
        Assert.Single(profile.WarmupUris!);
        Assert.Equal(new Uri("http://2.2.2.2/eportal/index"), profile.WarmupUris![0]);

        var json = JsonSerializer.Serialize(profile, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("secret", json, StringComparison.Ordinal);
        Assert.DoesNotContain("10.1.2.3", json, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_SupportsJsonSubmission()
    {
        var exchange = new ObservedExchange(
            "POST",
            "http://portal.local/api/login",
            "application/json; charset=UTF-8",
            """{"username":"2026001","password":"secret","nasIp":"10.0.0.9","terminalType":1}""");

        var profile = PortalProfileCapturer.TryBuild([exchange]);

        Assert.NotNull(profile);
        Assert.Equal(PortalBodyFormat.Json, profile.BodyFormat);
        Assert.Equal(0, profile.SuccessRule.ExpectedStatus is null ? 0 : 1);
        var byName = profile.Fields.ToDictionary(field => field.Name, StringComparer.Ordinal);
        Assert.Equal(PortalValueSource.Username, byName["username"].Source);
        Assert.Equal(PortalValueSource.Password, byName["password"].Source);
        Assert.Equal(PortalValueSource.Extracted, byName["nasIp"].Source);
        Assert.Equal(PortalValueSource.Constant, byName["terminalType"].Source);
    }

    [Fact]
    public void TryBuild_CollectsFollowUpSteps_AfterLogin()
    {
        var exchanges = new List<ObservedExchange>
        {
            Get("http://2.2.2.2/portal"),
            Post("http://2.2.2.2/Auth.ashx", "userAccount=2026001&userPassword=secret", status: 200),
            Get("http://2.2.2.2/Auth.ashx?type=student&package=200M"),
            Get("http://2.2.2.2/static/app.js"),
            Post("http://2.2.2.2/select", "package=200M")
        };

        var profile = PortalProfileCapturer.TryBuild(exchanges);

        Assert.NotNull(profile);
        Assert.NotNull(profile.FollowUps);
        Assert.Equal(2, profile.FollowUps!.Count);
        Assert.Equal("GET", profile.FollowUps[0].Method);
        Assert.Equal("/Auth.ashx", profile.FollowUps[0].Uri.AbsolutePath);
        Assert.Equal("POST", profile.FollowUps[1].Method);
        Assert.Equal("package=200M", profile.FollowUps[1].Body);
    }

    [Fact]
    public void TryBuild_CollectsSecondSubmitOnSameEndpoint_AsFollowUp()
    {
        // 同一接口的二次提交（DoWhat 不同）是套餐/运营商选择，必须保留。
        var exchanges = new List<ObservedExchange>
        {
            Post("http://2.2.2.2/Auth.ashx", "username=2026001&password=secret&DoWhat=Login", status: 200),
            Post("http://2.2.2.2/Auth.ashx", "DoWhat=ChoosePackage&package=200M", status: 200)
        };

        var profile = PortalProfileCapturer.TryBuild(exchanges);

        Assert.NotNull(profile);
        Assert.Single(profile.FollowUps!);
        Assert.Equal("POST", profile.FollowUps![0].Method);
        Assert.Equal("/Auth.ashx", profile.FollowUps[0].Uri.AbsolutePath);
        Assert.Contains("ChoosePackage", profile.FollowUps[0].Body!, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_SkipsFollowUpsWithCredentialsInBody()
    {
        var exchanges = new List<ObservedExchange>
        {
            Post("http://2.2.2.2/Auth.ashx", "userAccount=2026001&userPassword=secret", status: 200),
            Post("http://2.2.2.2/reauth", "userPassword=secret&stage=2")
        };

        var profile = PortalProfileCapturer.TryBuild(exchanges);

        Assert.NotNull(profile);
        Assert.Empty(profile.FollowUps!);
    }

    [Fact]
    public void TryBuild_ReportsSkipReason()
    {
        Assert.Null(PortalProfileCapturer.TryBuild([], out var emptyReason));
        Assert.Equal("no_exchanges", emptyReason);

        Assert.Null(PortalProfileCapturer.TryBuild([Get("http://2.2.2.2/")], out var noSubmitReason));
        Assert.Equal("no_credential_submission", noSubmitReason);
    }

    [Fact]
    public void TryBuild_ReturnsNull_WhenNoCredentialFormPostObserved()
    {
        Assert.Null(PortalProfileCapturer.TryBuild([]));
        Assert.Null(PortalProfileCapturer.TryBuild([Get("http://2.2.2.2/portal")]));
        Assert.Null(PortalProfileCapturer.TryBuild([
            Post("http://2.2.2.2/api/heartbeat", "ts=1")
        ]));
        Assert.Null(PortalProfileCapturer.TryBuild([
            new ObservedExchange("POST", "http://2.2.2.2/api", "application/json", "{\"a\":1}")
        ]));
    }

    [Fact]
    public void TryBuild_PrefersLoginEndpoint_AmongCandidates()
    {
        var exchanges = new List<ObservedExchange>
        {
            Post("http://2.2.2.2/api/collect", "userAccount=x&userPassword=y", status: 200),
            Post("http://2.2.2.2/eportal/portal/login", "userAccount=x&userPassword=y", status: 302, location: "/ok")
        };

        var profile = PortalProfileCapturer.TryBuild(exchanges);

        Assert.NotNull(profile);
        Assert.Equal(new Uri("http://2.2.2.2/eportal/portal/login"), profile.LoginUri);
    }

    [Fact]
    public void TryBuild_ProducesProfileThatBuilderAccepts()
    {
        var exchanges = new List<ObservedExchange>
        {
            Get("http://2.2.2.2/eportal/index"),
            Post("http://2.2.2.2/eportal/portal/login",
                "userAccount=2026001&userPassword=secret&wlanuserip=10.1.2.3", status: 302)
        };

        var profile = PortalProfileCapturer.TryBuild(exchanges);

        Assert.NotNull(profile);
        Assert.Empty(profile.Validate());
        Assert.True(profile.HasCredentialFields);
    }
}
