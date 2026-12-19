using System.Security.Cryptography;
using System.Text;
using SchoolNetAutoAuth.Core.Configuration;

namespace SchoolNetAutoAuth.Infrastructure.Portal.Encryptors;

/// <summary>用门户下发的 PEM 公钥加密。支持 PKCS#1 v1.5 与 OAEP-SHA256 两种填充。</summary>
public sealed class RsaPublicKeyEncryptor(string id, bool useOaep) : IValueEncryptor
{
    public string Id { get; } = id;

    public string Encrypt(string value, PortalCrypto? crypto, string? username = null)
    {
        if (string.IsNullOrWhiteSpace(crypto?.PublicKeyPem))
            throw new PortalProtocolException(PortalReasonCodes.CryptoFailed, $"{Id} 缺少公钥。");

        using var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(crypto.PublicKeyPem);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            throw new PortalProtocolException(PortalReasonCodes.CryptoFailed, $"{Id} 的公钥无法解析。");
        }

        var padding = useOaep ? RSAEncryptionPadding.OaepSHA256 : RSAEncryptionPadding.Pkcs1;
        return Convert.ToBase64String(rsa.Encrypt(Encoding.UTF8.GetBytes(value), padding));
    }
}
