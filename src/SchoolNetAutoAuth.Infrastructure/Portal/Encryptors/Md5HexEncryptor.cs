using System.Security.Cryptography;
using System.Text;
using SchoolNetAutoAuth.Core.Configuration;

namespace SchoolNetAutoAuth.Infrastructure.Portal.Encryptors;

/// <summary>MD5 小写十六进制，可选在值后拼接盐（部分门户的 `password+challenge` 形态）。</summary>
public sealed class Md5HexEncryptor : IValueEncryptor
{
    public const string Identifier = "md5";

    public string Id => Identifier;

    public string Encrypt(string value, PortalCrypto? crypto, string? username = null)
    {
        var material = crypto?.Salt is { Length: > 0 } salt ? string.Concat(value, salt) : value;
        return Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(material)));
    }
}
