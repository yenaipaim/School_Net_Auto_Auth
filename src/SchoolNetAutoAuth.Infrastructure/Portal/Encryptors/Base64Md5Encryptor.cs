using System.Security.Cryptography;
using System.Text;
using SchoolNetAutoAuth.Core.Configuration;

namespace SchoolNetAutoAuth.Infrastructure.Portal.Encryptors;

/// <summary>先 MD5 再 Base64（部分自定义 Auth.ashx 门户的写法）。</summary>
public sealed class Base64Md5Encryptor : IValueEncryptor
{
    public const string Identifier = "base64-md5";

    public string Id => Identifier;

    public string Encrypt(string value, PortalCrypto? crypto, string? username = null)
    {
        var material = crypto?.Salt is { Length: > 0 } salt ? string.Concat(value, salt) : value;
        return Convert.ToBase64String(MD5.HashData(Encoding.UTF8.GetBytes(material)));
    }
}
