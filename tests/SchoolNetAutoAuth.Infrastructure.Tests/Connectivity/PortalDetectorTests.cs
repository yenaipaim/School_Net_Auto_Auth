using SchoolNetAutoAuth.Infrastructure.Connectivity;

namespace SchoolNetAutoAuth.Infrastructure.Tests.Connectivity;

public sealed class PortalDetectorTests
{
    private static PortalProbeResponse Redirect(string location) => new(302, location, null, "probe");

    [Fact]
    public void Detect_UsesRedirectLocation()
    {
        var result = PortalDetector.Detect([Redirect("http://2.2.2.2/")]);

        Assert.Equal("http://2.2.2.2/", result.PortalUri?.ToString());
        Assert.False(result.AlreadyOnline);
    }

    [Fact]
    public void Detect_ExtractsFromHijackedHtml_MetaRefresh()
    {
        const string body = """
            <html><head>
            <meta http-equiv="refresh" content="0;url=http://10.20.0.1/eportal/index">
            </head><body>portal</body></html>
            """;

        var result = PortalDetector.Detect([new(200, null, body, "probe")]);

        Assert.Equal("http://10.20.0.1/eportal/index", result.PortalUri?.ToString());
    }

    [Fact]
    public void Detect_ExtractsFromScriptLocation()
    {
        const string body = "<html><script>window.location.href = 'http://2.2.2.2/login?x=1';</script></html>";

        var result = PortalDetector.Detect([new(200, null, body, "probe")]);

        Assert.Equal("http://2.2.2.2/login?x=1", result.PortalUri?.ToString());
    }

    [Fact]
    public void Detect_PrefersPortalLikeAddressOverStaticAssets()
    {
        const string body = """
            <html><head><link rel="stylesheet" href="http://10.0.0.1/static/main.css"></head>
            <body><a href="http://10.0.0.1/eportal/portal/login">登录</a>
            <img src="http://10.0.0.1/img/logo.png"></body></html>
            """;

        var result = PortalDetector.Detect([new(200, null, body, "probe")]);

        Assert.Equal("http://10.0.0.1/eportal/portal/login", result.PortalUri?.ToString());
    }

    [Fact]
    public void Detect_ReportsAlreadyOnline_WhenProbeReturnsExpectedContent()
    {
        var result = PortalDetector.Detect([
            new(200, null, "Microsoft Connect Test", "msft"),
            new(204, null, string.Empty, "gstatic")
        ]);

        Assert.Null(result.PortalUri);
        Assert.True(result.AlreadyOnline);
    }

    [Fact]
    public void Detect_IgnoresProbeHostsAsPortalCandidates()
    {
        var result = PortalDetector.Detect([Redirect("http://www.msftconnecttest.com/connecttest.txt")]);

        Assert.Null(result.PortalUri);
        Assert.False(result.AlreadyOnline);
    }

    [Fact]
    public void Detect_ReturnsNotDetected_ForEmptyResponses()
    {
        Assert.False(PortalDetector.Detect([]).PortalUri is not null);
        Assert.Equal("no_response", PortalDetector.Detect([]).Reason);
    }

    [Fact]
    public void Detect_HandlesHttp511PortalBody()
    {
        const string body = "<html><body><form action=\"http://2.2.2.2/Auth.ashx\"></form></body></html>";

        var result = PortalDetector.Detect([new(511, null, body, "probe")]);

        Assert.Equal("http://2.2.2.2/Auth.ashx", result.PortalUri?.ToString());
    }
}
