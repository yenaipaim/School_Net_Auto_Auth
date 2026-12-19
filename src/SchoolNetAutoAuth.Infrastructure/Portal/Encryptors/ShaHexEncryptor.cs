using System.Security.Cryptography;
using System.Text;
using SchoolNetAutoAuth.Core.Configuration;

namespace SchoolNetAutoAuth.Infrastructure.Portal.Encryptors;

/// <summary>SHA-1 / SHA-256 小写十六进制，可选在末尾拼接盐。</summary>
public sealed class ShaHexEncryptor(string id, bool useSha256) : IValueEncryptor
{
    public const string Sha1Identifier = "sha1";
    public const string Sha256Identifier = "sha256";

    public string Id { get; } = id;

    public string Encrypt(string value, PortalCrypto? crypto, string? username = null)
    {
        var material = crypto?.Salt is { Length: > 0 } salt ? string.Concat(value, salt) : value;
        var bytes = Encoding.UTF8.GetBytes(material);
        var hash = useSha256 ? SHA256.HashData(bytes) : SHA1.HashData(bytes);
        return Convert.ToHexStringLower(hash);
    }
}
