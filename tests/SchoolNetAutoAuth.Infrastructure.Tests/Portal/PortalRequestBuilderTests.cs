using System.Net;
using System.Text.Json;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Core.Contracts;
using SchoolNetAutoAuth.Infrastructure.Portal;

namespace SchoolNetAutoAuth.Infrastructure.Tests.Portal;

public sealed class PortalRequestBuilderTests
{
    private static readonly PortalCredential Credential = new("s2026001", "p@ss word&中文");

    private static PortalContext Context() => new(
        ClientIp: "10.20.30.40",
        Gateway: "10.20.0.1",
        ClientMac: "AA:BB:CC:DD:EE:FF",
        Ssid: "校园网-5G",
        Extracted: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["wlanacname"] = "AC-01",
            ["csrf"] = "tok-123"
        },
        Now: new DateTimeOffset(2026, 11, 15, 4, 0, 0, TimeSpan.Zero));

    private static PortalProfile FormProfile() => new(
        PortalProfile.CurrentVersion,
        PortalProtocol.HttpForm,
        new Uri("http://2.2.2.2/eportal/portal/login"),
        "POST",
        PortalBodyFormat.FormUrlEncoded,
        [
            new PortalField("userAccount", PortalValueSource.Username),
            new PortalField("userPassword", PortalValueSource.Password),
            new PortalField("wlanuserip", PortalValueSource.ClientIp),
            new PortalField("wlanacname", PortalValueSource.Extracted),
            new PortalField("nasip", PortalValueSource.Constant, "10.0.0.9"),
            new PortalField("t", PortalValueSource.Timestamp)
        ],
        new PortalSuccessRule(PortalSuccessKind.Status, ExpectedStatus: 302));

    [Fact]
    public async Task Build_PostsUrlEncodedForm_WithEncodedCredentials()
    {
        using var request = new PortalRequestBuilder().Build(FormProfile(), Context(), Credential);

        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("application/x-www-form-urlencoded", request.Content!.Headers.ContentType!.MediaType);
        var body = await request.Content.ReadAsStringAsync();
        var pairs = body.Split('&').Select(part => part.Split('=')).ToDictionary(
            part => WebUtility.UrlDecode(part[0]),
            part => WebUtility.UrlDecode(part[1]),
            StringComparer.Ordinal);

        Assert.Equal("s2026001", pairs["userAccount"]);
        Assert.Equal("p@ss word&中文", pairs["userPassword"]);
        Assert.Equal("10.20.30.40", pairs["wlanuserip"]);
        Assert.Equal("AC-01", pairs["wlanacname"]);
        Assert.Equal("10.0.0.9", pairs["nasip"]);
        Assert.Equal("1794715200", pairs["t"]); // 2026-11-15T04:00:00Z
        Assert.DoesNotContain("校园网", body, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_UsesGetWithQueryString()
    {
        var profile = FormProfile() with { Method = "GET" };
        using var request = new PortalRequestBuilder().Build(profile, Context(), Credential);

        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Null(request.Content);
        var query = request.RequestUri!.Query;
        Assert.Contains("userAccount=s2026001", query, StringComparison.Ordinal);
        Assert.Contains("wlanuserip=10.20.30.40", query, StringComparison.Ordinal);
        Assert.DoesNotContain("p@ss", query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Build_PostsJsonBody_WhenConfigured()
    {
        var profile = FormProfile() with { BodyFormat = PortalBodyFormat.Json };
        using var request = new PortalRequestBuilder().Build(profile, Context(), Credential);

        Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
        using var document = JsonDocument.Parse(await request.Content.ReadAsStringAsync());
        Assert.Equal("s2026001", document.RootElement.GetProperty("userAccount").GetString());
        Assert.Equal("10.0.0.9", document.RootElement.GetProperty("nasip").GetString());
    }

    [Fact]
    public void Build_ThrowsContextMissing_WhenEnvironmentValueAbsent()
    {
        var context = Context() with { Ssid = null };
        var profile = FormProfile() with
        {
            Fields = [.. FormProfile().Fields, new PortalField("ssid", PortalValueSource.Ssid)]
        };

        var error = Assert.Throws<PortalProtocolException>(() =>
            new PortalRequestBuilder().Build(profile, context, Credential));
        Assert.Equal(PortalReasonCodes.ContextMissing, error.ReasonCode);
        Assert.Contains("ssid", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_ThrowsCryptoFailed_ForUnknownEncryptor()
    {
        var profile = FormProfile() with
        {
            Fields =
            [
                new PortalField("userAccount", PortalValueSource.Username),
                new PortalField("userPassword", PortalValueSource.Password, EncryptorId: "rot13-unknown")
            ]
        };

        var error = Assert.Throws<PortalProtocolException>(() =>
            new PortalRequestBuilder().Build(profile, Context(), Credential));
        Assert.Equal(PortalReasonCodes.CryptoFailed, error.ReasonCode);
    }

    [Fact]
    public void Build_ThrowsProfileUnsupported_ForDuplicateField()
    {
        var profile = FormProfile() with
        {
            Fields =
            [
                new PortalField("userAccount", PortalValueSource.Username),
                new PortalField("userAccount", PortalValueSource.Constant, "x"),
                new PortalField("userPassword", PortalValueSource.Password)
            ]
        };

        var error = Assert.Throws<PortalProtocolException>(() =>
            new PortalRequestBuilder().Build(profile, Context(), Credential));
        Assert.Equal(PortalReasonCodes.ProfileUnsupported, error.ReasonCode);
    }

    [Fact]
    public void ExtractFromPage_CollectsHiddenInputsAndQuery()
    {
        const string html = """
            <html><body>
              <form method="post" action="/eportal/portal/login">
                <input type="hidden" name="wlanuserip" value="10.20.30.40">
                <input type='hidden' name='nasip' value='10.0.0.9'>
                <input type="text" name="userAccount">
                <input type="password" name="userPassword">
              </form>
            </body></html>
            """;

        var extracted = PortalContextResolver.ExtractFromPage(
            new Uri("http://2.2.2.2/eportal/index?wlanacname=AC-01&token=abc"), html);

        Assert.Equal("10.20.30.40", extracted["wlanuserip"]);
        Assert.Equal("10.0.0.9", extracted["nasip"]);
        Assert.Equal(string.Empty, extracted["userAccount"]);
        Assert.Equal("AC-01", extracted["wlanacname"]);
        Assert.Equal("abc", extracted["token"]);
    }
}
