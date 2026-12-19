using System.Security.Cryptography;
using System.Text;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Infrastructure.Portal;

namespace SchoolNetAutoAuth.Infrastructure.Tests.Portal;

/// <summary>通用加密管线的执行语义：模板、算法、填充、输出编码。</summary>
public sealed class PortalCipherEngineTests
{
    private static readonly PortalCipherContext Context = new(
        "V2026001",
        "p@ssw0rd-2026",
        new DateTimeOffset(2026, 11, 15, 4, 0, 0, TimeSpan.Zero),
        new Dictionary<string, string>(StringComparer.Ordinal) { ["nasip"] = "10.0.0.9" });

    [Theory]
    [InlineData("{username}", "V2026001")]
    [InlineData("{username:-4}", "6001")]
    [InlineData("{username:4}", "V202")]
    [InlineData("{username:-4}{username}12345678", "6001V202600112345678")]
    [InlineData("{nasip}", "10.0.0.9")]
    [InlineData("{timestamp}", "1794715200")]
    public void ResolveTemplate_SupportsTokensAndSlices(string template, string expected) =>
        Assert.Equal(expected, PortalCipherEngine.ResolveTemplate(template, Context));

    [Fact]
    public void Md5_MatchesKnownVector() =>
        Assert.Equal("900150983cd24fb0d6963f7d28e17f72",
            PortalCipherEngine.Apply("abc", new PortalCipher(CipherAlgorithm.Md5), Context));

    [Fact]
    public void Md5Base64_MatchesKnownVector() =>
        Assert.Equal(Convert.ToBase64String(MD5.HashData(Encoding.UTF8.GetBytes("abc"))),
            PortalCipherEngine.Apply("abc", new PortalCipher(CipherAlgorithm.Md5, Output: CipherOutput.Base64), Context));

    [Fact]
    public void Sha256_MatchesKnownVector() =>
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("abc"))),
            PortalCipherEngine.Apply("abc", new PortalCipher(CipherAlgorithm.Sha256), Context));

    [Fact]
    public void Utf16Encoding_ChangesHash()
    {
        var utf8 = PortalCipherEngine.Apply("abc", new PortalCipher(CipherAlgorithm.Md5), Context);
        var utf16 = PortalCipherEngine.Apply(
            "abc", new PortalCipher(CipherAlgorithm.Md5, InputEncoding: CipherEncoding.Utf16Le), Context);
        Assert.NotEqual(utf8, utf16);
        Assert.Equal(Convert.ToHexStringLower(MD5.HashData(Encoding.Unicode.GetBytes("abc"))), utf16);
    }

    [Fact]
    public void Base64_And_Salt_AreApplied()
    {
        Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("abc")),
            PortalCipherEngine.Apply("abc", new PortalCipher(CipherAlgorithm.Base64), Context));

        var salted = PortalCipherEngine.Apply("abc", new PortalCipher(CipherAlgorithm.Md5, Salt: "S"), Context);
        Assert.Equal(Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes("abcS"))), salted);
    }

    [Fact]
    public void DesEcb_RoundTrips_WithTemplateDerivedKey()
    {
        const string keyTemplate = "{username:-4}{username}12345678";
        var cipher = new PortalCipher(CipherAlgorithm.DesEcb, KeyTemplate: keyTemplate, KeyBytes: 8);
        var observed = PortalCipherEngine.Apply("p@ssw0rd-2026", cipher, Context);

        using var des = DES.Create();
        des.Mode = CipherMode.ECB;
        des.Padding = PaddingMode.PKCS7;
        des.Key = Encoding.UTF8.GetBytes(PortalCipherEngine.ResolveTemplate(keyTemplate, Context))[..8];
        using var decryptor = des.CreateDecryptor();
        var bytes = Convert.FromHexString(observed);

        Assert.Equal("p@ssw0rd-2026", Encoding.UTF8.GetString(decryptor.TransformFinalBlock(bytes, 0, bytes.Length)));
    }

    [Fact]
    public void AesCbc_RoundTrips_WithIv()
    {
        const string keyTemplate = "{username:-4}{username}12345678";
        var cipher = new PortalCipher(
            CipherAlgorithm.AesCbc, KeyTemplate: keyTemplate, KeyBytes: 16, IvTemplate: "{nasip}", Output: CipherOutput.Base64);
        var observed = PortalCipherEngine.Apply("p@ssw0rd-2026", cipher, Context);

        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = Encoding.UTF8.GetBytes(PortalCipherEngine.ResolveTemplate(keyTemplate, Context))[..16];
        var iv = new byte[16];
        Encoding.UTF8.GetBytes(PortalCipherEngine.ResolveTemplate("{nasip}", Context)).CopyTo(iv, 0);
        aes.IV = iv;
        using var decryptor = aes.CreateDecryptor();
        var bytes = Convert.FromBase64String(observed);

        Assert.Equal("p@ssw0rd-2026", Encoding.UTF8.GetString(decryptor.TransformFinalBlock(bytes, 0, bytes.Length)));
    }

    [Fact]
    public void HexUpper_And_None_BehaveAsDescribed()
    {
        var upper = PortalCipherEngine.Apply("abc", new PortalCipher(CipherAlgorithm.Md5, Output: CipherOutput.HexUpper), Context);
        Assert.Equal(upper.ToUpperInvariant(), upper);
        Assert.Equal("abc", PortalCipherEngine.Apply("abc", new PortalCipher(CipherAlgorithm.None), Context));
    }

    [Fact]
    public void BlockCipherWithoutKeyTemplate_ReportsCryptoFailed()
    {
        var error = Assert.Throws<PortalProtocolException>(() =>
            PortalCipherEngine.Apply("abc", new PortalCipher(CipherAlgorithm.DesEcb), Context));
        Assert.Equal(PortalReasonCodes.CryptoFailed, error.ReasonCode);
    }

    [Fact]
    public void UnknownAlgorithm_ReportsCryptoFailed()
    {
        var error = Assert.Throws<PortalProtocolException>(() =>
            PortalCipherEngine.Apply("abc", new PortalCipher("rot13"), Context));
        Assert.Equal(PortalReasonCodes.CryptoFailed, error.ReasonCode);
    }
}
