using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Infrastructure.Portal;

namespace SchoolNetAutoAuth.Infrastructure.Tests.Portal;

public sealed class PortalPackageSelectorTests
{
    [Fact]
    public void Select_ReturnsSingleCandidate()
    {
        Assert.Equal("唯一套餐", PortalPackageSelector.Select(["唯一套餐"]));
    }

    [Fact]
    public void Select_PrefersExplicitChoice()
    {
        var picked = PortalPackageSelector.Select(["学生-联通-200M", "教师-电信-100M"], preferred: "教师-电信-100M");
        Assert.Equal("教师-电信-100M", picked);
    }

    [Fact]
    public void Select_MatchesIgnoringCaseAndSpaces()
    {
        Assert.Equal("Student-200M", PortalPackageSelector.Select(["Student-200M", "Teacher-100M"], preferred: " student-200m "));
    }

    [Fact]
    public void Select_UsesRecordedName_WhenNothingPreferred()
    {
        var picked = PortalPackageSelector.Select(["学生-联通-200M", "教师-电信-100M"], recorded: "教师-电信-100M");
        Assert.Equal("教师-电信-100M", picked);
    }

    [Fact]
    public void Select_ReturnsNull_WhenMultipleCandidatesAndNoInfo()
    {
        // 不再按「联通/学生/200M」之类关键词猜套餐：那是录制者自己的套餐，换账号就不成立。
        Assert.Null(PortalPackageSelector.Select(["教师-电信-100M", "学生-联通-200M", "访客-免费"]));
    }

    [Fact]
    public void Select_ReturnsNull_WhenRecordedTextMatchesMultipleCandidates()
    {
        Assert.Null(PortalPackageSelector.Select(["学生-联通-200M", "学生-电信-100M"], recorded: "学生"));
    }

    [Fact]
    public void Select_PrefersExplicitChoice_TrimmingSurroundingSpaces()
    {
        Assert.Equal("教师-电信-100M", PortalPackageSelector.Select(["学生-联通-200M", "教师-电信-100M"], preferred: " 教师-电信-100M "));
    }

    [Fact]
    public void DeriveFromClicks_TakesLastNonLoginClick()
    {
        var derived = PortalPackageSelector.DeriveFromClicks(["登录 / Log In", "学生-联通-200M"]);
        Assert.Equal("学生-联通-200M", derived);
    }

    [Fact]
    public void DeriveFromClicks_IgnoresLoginOnlySequence()
    {
        Assert.Null(PortalPackageSelector.DeriveFromClicks(["登录 / Log In", "Login"]));
    }

    [Fact]
    public void DeriveFromClicks_SkipsOverlongText()
    {
        var derived = PortalPackageSelector.DeriveFromClicks([new string('长', 40), "学生-联通-200M"]);
        Assert.Equal("学生-联通-200M", derived);
    }

    [Fact]
    public void DeriveFromClicks_SkipsTransientDialogButtons()
    {
        Assert.Equal("教师-自动选路", PortalPackageSelector.DeriveFromClicks(["登录 / Log In", "教师-自动选路", "知道了"]));
        Assert.Equal("教师-自动选路", PortalPackageSelector.DeriveFromClicks(["教师-自动选路", "否 / No"]));
    }

    [Fact]
    public void DeriveFromFollowUps_ReadsOpenNetPackage()
    {
        var followUps = new[]
        {
            new PortalFollowUp("POST", new Uri("http://cc.nsu.edu.cn/Auth.ashx"), "{\"DoWhat\":\"GetInfo\"}"),
            new PortalFollowUp("POST", new Uri("http://cc.nsu.edu.cn/Auth.ashx"), "{\"DoWhat\":\"OpenNet\",\"Package\":\"教师-自动选路\"}", PortalBodyFormat.Json)
        };

        Assert.Equal("教师-自动选路", PortalPackageSelector.DeriveFromFollowUps(followUps));
    }

    [Fact]
    public void DeriveRecorded_PrefersFollowUpOverWrongStoredPackageAndModalClicks()
    {
        var followUps = new[]
        {
            new PortalFollowUp("POST", new Uri("http://cc.nsu.edu.cn/Auth.ashx"), "{\"DoWhat\":\"OpenNet\",\"Package\":\"教师-自动选路\"}", PortalBodyFormat.Json)
        };

        Assert.Equal("教师-自动选路", PortalPackageSelector.DeriveRecorded(followUps, "否 / No", ["登录 / Log In", "教师-自动选路", "知道了"]));
    }

    [Theory]
    [InlineData("知道了", true)]
    [InlineData("否 / No", true)]
    [InlineData("是 / Yes", true)]
    [InlineData("确定", true)]
    [InlineData("教师-自动选路", false)]
    public void IsTransientClickLabel_RecognizesDialogButtons(string label, bool expected)
    {
        Assert.Equal(expected, PortalPackageSelector.IsTransientClickLabel(label));
    }
}
