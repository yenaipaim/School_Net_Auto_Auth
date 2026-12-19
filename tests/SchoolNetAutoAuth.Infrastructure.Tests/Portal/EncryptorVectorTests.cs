using System.Security.Cryptography;
using System.Text;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Infrastructure.Portal;
using SchoolNetAutoAuth.Infrastructure.Portal.Encryptors;

namespace SchoolNetAutoAuth.Infrastructure.Tests.Portal;

public sealed class EncryptorVectorTests
{
    [Fact]
    public void Md5Hex_MatchesKnownVector()
    {
        var encryptor = new Md5HexEncryptor();
        Assert.Equal("900150983cd24fb0d6963f7d28e17f72", encryptor.Encrypt("abc", null));
    }

    [Fact]
    public void Md5Hex_AppendsSaltBeforeHashing()
    {
        var expected = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes("abcSALT")));
        var encryptor = new Md5HexEncryptor();
        Assert.Equal(expected, encryptor.Encrypt("abc", new PortalCrypto("md5", Salt: "SALT")));
    }

    [Fact]
    public void Base64_MatchesKnownVector() =>
        Assert.Equal("YWJj", new Base64Encryptor().Encrypt("abc", null));

    [Fact]
    public void Identity_ReturnsPlainValue() =>
        Assert.Equal("abc", new IdentityEncryptor().Encrypt("abc", null));

    [Fact]
    public void AesCbc_RoundTripsWithDocumentedDerivation()
    {
        const string salt = "portal-salt";
        const string ivText = "iv-text";
        var crypto = new PortalCrypto("aes-cbc", Salt: salt, Iv: ivText);

        var cipher = new AesCbcEncryptor().Encrypt("p@ss word", crypto);

        // 测试侧独立复算：PBKDF2-SHA256(salt, 固定盐, 1000 轮, 32 字节) + MD5(ivText) 作为 IV。
        var key = Rfc2898DeriveBytes.Pbkdf2(
            salt, Encoding.UTF8.GetBytes("SchoolNetAutoAuth.portal"), 1000, HashAlgorithmName.SHA256, 32);
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = MD5.HashData(Encoding.UTF8.GetBytes(ivText));
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var decryptor = aes.CreateDecryptor();
        var cipherBytes = Convert.FromBase64String(cipher);
        var plain = decryptor.TransformFinalBlock(cipherBytes, 0, cipherBytes.Length);

        Assert.Equal("p@ss word", Encoding.UTF8.GetString(plain));
    }

    [Fact]
    public void AesCbc_RequiresSalt()
    {
        var error = Assert.Throws<PortalProtocolException>(() =>
            new AesCbcEncryptor().Encrypt("x", new PortalCrypto("aes-cbc")));
        Assert.Equal(PortalReasonCodes.CryptoFailed, error.ReasonCode);
    }

    [Theory]
    [InlineData("rsa-pkcs1")]
    [InlineData("rsa-oaep")]
    public void Rsa_EncryptsWithPublicKeyAndDecryptsWithPrivateKey(string kind)
    {
        using var rsa = RSA.Create(2048);
        var publicPem = rsa.ExportSubjectPublicKeyInfoPem();
        var encryptor = new PortalEncryptorRegistry().Resolve(kind);
        var cipher = encryptor.Encrypt("p@ss word", new PortalCrypto(kind, PublicKeyPem: publicPem));

        var padding = kind == "rsa-oaep" ? RSAEncryptionPadding.OaepSHA256 : RSAEncryptionPadding.Pkcs1;
        var plain = rsa.Decrypt(Convert.FromBase64String(cipher), padding);

        Assert.Equal("p@ss word", Encoding.UTF8.GetString(plain));
    }

    [Fact]
    public void Registry_ReturnsIdentityForNoneOrMissingId()
    {
        var registry = new PortalEncryptorRegistry();
        Assert.IsType<IdentityEncryptor>(registry.Resolve(null));
        Assert.IsType<IdentityEncryptor>(registry.Resolve(string.Empty));
        Assert.IsType<IdentityEncryptor>(registry.Resolve(PortalCrypto.None));
    }
}
