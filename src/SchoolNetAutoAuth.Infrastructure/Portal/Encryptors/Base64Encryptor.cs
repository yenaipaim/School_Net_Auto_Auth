using System.Text;
using SchoolNetAutoAuth.Core.Configuration;

namespace SchoolNetAutoAuth.Infrastructure.Portal.Encryptors;

/// <summary>UTF-8 后 Base64 编码。</summary>
public sealed class Base64Encryptor : IValueEncryptor
{
    public const string Identifier = "base64";

    public string Id => Identifier;

    public string Encrypt(string value, PortalCrypto? crypto, string? username = null) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
}
