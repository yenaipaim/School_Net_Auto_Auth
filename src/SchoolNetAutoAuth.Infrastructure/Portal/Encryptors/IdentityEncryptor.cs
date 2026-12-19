using SchoolNetAutoAuth.Core.Configuration;

namespace SchoolNetAutoAuth.Infrastructure.Portal.Encryptors;

/// <summary>明文提交（门户未做任何前端处理）。</summary>
public sealed class IdentityEncryptor : IValueEncryptor
{
    public const string Identifier = "none";

    public string Id => Identifier;

    public string Encrypt(string value, PortalCrypto? crypto, string? username = null) => value;
}
