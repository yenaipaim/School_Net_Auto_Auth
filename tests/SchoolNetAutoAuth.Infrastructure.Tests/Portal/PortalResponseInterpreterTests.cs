using System.Net;
using SchoolNetAutoAuth.Core.Authentication;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Core.Contracts;
using SchoolNetAutoAuth.Infrastructure.Portal;

namespace SchoolNetAutoAuth.Infrastructure.Tests.Portal;

public sealed class PortalResponseInterpreterTests
{
    private static readonly PortalCredential Credential = new("s2026001", "secret");

    [Theory]
    [InlineData("{\"Result\": true, \"Message\": \"身份验证成功！\"}")]
    [InlineData("{\"code\":0,\"msg\":\"ok\"}")]
    [InlineData("{\"success\":true}")]
    public void Judge_TreatsExplicitSuccessPayloadAsSuccess(string body)
    {
        var judgement = PortalResponseInterpreter.Judge(
            new PortalSuccessRule(PortalSuccessKind.ProbeAfterPost), HttpStatusCode.OK, null, body, Credential);

        Assert.Equal(PortalJudgement.SucceededUnconfirmed, judgement.Kind);
    }

    [Fact]
    public void Judge_StillReportsCredentialRejection()
    {
        var judgement = PortalResponseInterpreter.Judge(
            new PortalSuccessRule(PortalSuccessKind.ProbeAfterPost), HttpStatusCode.OK, null,
            "{\"Result\":false,\"Message\":\"密码错误\"}", Credential);

        Assert.Equal(PortalJudgement.CredentialsRejected, judgement.Kind);
        Assert.Equal(PortalReasonCodes.CredentialsRejected, judgement.ReasonCode);
    }

    [Fact]
    public void Judge_ExplicitRuleWins()
    {
        var judgement = PortalResponseInterpreter.Judge(
            new PortalSuccessRule(PortalSuccessKind.Status, ExpectedStatus: 302),
            HttpStatusCode.Found, new Uri("http://portal/success"), string.Empty, Credential);

        Assert.Equal(PortalJudgement.Succeeded, judgement.Kind);
    }

    [Fact]
    public void Judge_ReportsDeviceLimit()
    {
        var judgement = PortalResponseInterpreter.Judge(
            new PortalSuccessRule(PortalSuccessKind.ProbeAfterPost), HttpStatusCode.OK, null,
            "在线设备已达到上限，请先下线其它设备", Credential);

        Assert.Equal(PortalJudgement.ExternalActionRequired, judgement.Kind);
        Assert.Equal(ExternalActionKind.DeviceLimit, judgement.ExternalAction);
    }
}
