using System.Security.Cryptography;
using System.Text;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Core.Contracts;
using SchoolNetAutoAuth.Infrastructure.Portal;

namespace SchoolNetAutoAuth.Infrastructure.Tests.Portal;

public sealed class PortalPasswordFingerprintTests
{
    private const string Plain = "p@ssw0rd-2026";

    private static string Md5Hex(string value) =>
        Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(value)));

    private static string JsonBody(string username, string password) =>
        "{\"username\":\"" + username + "\",\"password\":\"" + password + "\"}";

    private static ObservedExchange JsonExchange(string username, string password) => new(
        "POST",
        "http://2.2.2.2:80/Auth.ashx",
        "application/json; charset=UTF-8",
        JsonBody(username, password));

    [Fact]
    public void TryMatch_DetectsPlainText()
    {
        var cipher = PortalPasswordFingerprint.TryMatch(Plain, Plain);
        Assert.NotNull(cipher);
        Assert.True(cipher!.IsPlain);
    }

    [Fact]
    public void TryMatch_DetectsMd5Hex()
    {
        var cipher = PortalPasswordFingerprint.TryMatch(Plain, Md5Hex(Plain));
        Assert.NotNull(cipher);
        Assert.Equal(CipherAlgorithm.Md5, cipher!.Algorithm);
        Assert.Equal(CipherOutput.HexLower, cipher.Output);
    }

    [Fact]
    public void TryMatch_DetectsMd5HexCaseInsensitively()
    {
        var cipher = PortalPasswordFingerprint.TryMatch(Plain, Md5Hex(Plain).ToUpperInvariant());
        Assert.Equal(CipherAlgorithm.Md5, cipher?.Algorithm);
    }

    [Fact]
    public void TryMatch_DetectsSha1Hex()
    {
        var observed = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(Plain)));
        Assert.Equal(CipherAlgorithm.Sha1, PortalPasswordFingerprint.TryMatch(Plain, observed)?.Algorithm);
    }

    [Fact]
    public void TryMatch_DetectsBase64()
    {
        var observed = Convert.ToBase64String(Encoding.UTF8.GetBytes(Plain));
        Assert.Equal(CipherAlgorithm.Base64, PortalPasswordFingerprint.TryMatch(Plain, observed)?.Algorithm);
    }

    [Fact]
    public void TryMatch_DetectsBase64OfMd5()
    {
        var observed = Convert.ToBase64String(MD5.HashData(Encoding.UTF8.GetBytes(Plain)));
        var cipher = PortalPasswordFingerprint.TryMatch(Plain, observed);
        Assert.Equal(CipherAlgorithm.Md5, cipher?.Algorithm);
        Assert.Equal(CipherOutput.Base64, cipher?.Output);
    }

    [Fact]
    public void TryMatch_DetectsAccountDerivedDes()
    {
        // 用一个「账号派生密钥 + DES」的假想门户，验证通用候选能命中，而不是靠某校专用代码。
        var cipher = new PortalCipher(
            CipherAlgorithm.DesEcb,
            KeyTemplate: "{username:-4}{username}12345678",
            KeyBytes: 8);
        var context = new PortalCipherContext("V2026001", Plain, DateTimeOffset.UtcNow,
            new Dictionary<string, string>(StringComparer.Ordinal));
        var observed = PortalCipherEngine.Apply(Plain, cipher, context);

        var detected = PortalPasswordFingerprint.TryMatch(Plain, observed, "V2026001");

        Assert.NotNull(detected);
        Assert.Equal(CipherAlgorithm.DesEcb, detected!.Algorithm);
        Assert.Equal("{username:-4}{username}12345678", detected.KeyTemplate);
        Assert.Equal(8, detected.KeyBytes);
    }

    [Fact]
    public void TryMatch_ReturnsNull_ForSaltedAlgorithmsOutsideCandidates() =>
        Assert.Null(PortalPasswordFingerprint.TryMatch(Plain, Md5Hex(Plain + "unknown-dynamic-salt")));

    [Fact]
    public void TryMatch_ReturnsNull_ForEmptyInputs()
    {
        Assert.Null(PortalPasswordFingerprint.TryMatch(null, "abc"));
        Assert.Null(PortalPasswordFingerprint.TryMatch("abc", null));
    }

    [Fact]
    public void ProfileWithUnknownEncryptor_IsNotExecutable()
    {
        var profile = CreateEncryptedProfile();
        Assert.True(profile.HasUnknownEncryptor);
        Assert.False(profile.IsExecutable);

        var settings = AppSettings.CreateDefault() with
        {
            TargetSsid = "CAMPUS",
            PortalUri = new Uri("http://2.2.2.2"),
            RecordedSequence = new RecordedClickSequence(
                1,
                DateTimeOffset.UtcNow,
                new RecordedCredentialLocators(new(LocatorStrategy.Label, "账号"), new(LocatorStrategy.Label, "密码")),
                [new RecordedClickStep(1, "page-1", "http://2.2.2.2", new(LocatorStrategy.Text, "登录"), "登录")],
                profile),
            AuthenticationMode = PortalMode.Http
        };

        Assert.False(settings.HasPortalProfile);
        Assert.Equal(PortalMode.Browser, settings.EffectiveAuthenticationMode);
    }

    [Fact]
    public void Upgrader_ResolvesMd5Password_AndKeepsProfileExecutable()
    {
        var upgraded = PortalProfileUpgrader.TryResolvePasswordEncryption(
            CreateEncryptedProfile(),
            [JsonExchange("s2026001", Md5Hex(Plain))],
            new PortalCredential("s2026001", Plain));

        Assert.NotNull(upgraded);
        Assert.Equal(CipherAlgorithm.Md5, upgraded!.Fields.Single(item => item.Name == "password").Cipher?.Algorithm);
        Assert.False(upgraded.NeedsReview);
        Assert.True(upgraded.IsExecutable);
    }

    [Fact]
    public void Upgrader_ResolvesAccountDerivedDes_AndRecordsAccountAffix()
    {
        var cipher = new PortalCipher(
            CipherAlgorithm.DesEcb,
            KeyTemplate: "{username:-4}{username}12345678",
            KeyBytes: 8);
        var context = new PortalCipherContext("V2026001", Plain, DateTimeOffset.UtcNow,
            new Dictionary<string, string>(StringComparer.Ordinal));
        var observed = PortalCipherEngine.Apply(Plain, cipher, context);

        var upgraded = PortalProfileUpgrader.TryResolvePasswordEncryption(
            CreateEncryptedProfile(),
            [JsonExchange("V2026001", observed)],
            new PortalCredential("2026001", Plain));

        Assert.NotNull(upgraded);
        var passwordField = upgraded!.Fields.Single(item => item.Name == "password");
        Assert.Equal(CipherAlgorithm.DesEcb, passwordField.Cipher?.Algorithm);
        Assert.Equal("V", upgraded.Fields.Single(item => item.Name == "username").Prefix);
        Assert.True(upgraded.IsExecutable);
    }

    [Fact]
    public void Upgrader_ReturnsNull_WhenAlgorithmDoesNotMatch()
    {
        Assert.Null(PortalProfileUpgrader.TryResolvePasswordEncryption(
            CreateEncryptedProfile(),
            [JsonExchange("s2026001", Md5Hex(Plain + "unknown-dynamic-salt"))],
            new PortalCredential("s2026001", Plain)));
    }

    private static PortalProfile CreateEncryptedProfile() => new(
        PortalProfile.CurrentVersion,
        PortalProtocol.HttpEncrypted,
        new Uri("http://2.2.2.2:80/Auth.ashx"),
        "POST",
        PortalBodyFormat.Json,
        [
            new PortalField("username", PortalValueSource.Username),
            new PortalField("password", PortalValueSource.Password, EncryptorId: PortalCrypto.Unknown),
            new PortalField("remember", PortalValueSource.Constant, "false"),
            new PortalField("DoWhat", PortalValueSource.Constant, "Login")
        ],
        new PortalSuccessRule(PortalSuccessKind.ProbeAfterPost),
        new PortalCrypto(PortalCrypto.Unknown),
        [new Uri("http://2.2.2.2:80/")],
        NeedsReview: true);
}
