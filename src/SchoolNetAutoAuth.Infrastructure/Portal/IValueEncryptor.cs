using SchoolNetAutoAuth.Core.Configuration;

namespace SchoolNetAutoAuth.Infrastructure.Portal;

/// <summary>
/// 单值加密器。门户把密码做哈希/加密后提交，这里把算法封装成可替换单元，
/// 真实门户的算法在 Task 0 抓包确认后据此扩充。
/// </summary>
public interface IValueEncryptor
{
    string Id { get; }

    /// <summary>
    /// 加密单值。<paramref name="username"/> 是本次提交的账号（已含前缀），
    /// 供「密钥由账号派生」的门户使用；其余加密器忽略它。
    /// </summary>
    string Encrypt(string value, PortalCrypto? crypto, string? username = null);
}

/// <summary>加密器注册表：按 PortalField.EncryptorId 查表，未知标识返回 portal_crypto_failed。</summary>
public sealed class PortalEncryptorRegistry
{
    private readonly Dictionary<string, IValueEncryptor> _encryptors;

    public PortalEncryptorRegistry(IEnumerable<IValueEncryptor>? encryptors = null)
    {
        var list = encryptors?.ToArray() ?? DefaultEncryptors;
        _encryptors = list.ToDictionary(encryptor => encryptor.Id, StringComparer.OrdinalIgnoreCase);
    }

    // 注意顺序：DefaultEncryptors 必须先于 Default 初始化，否则静态构造会拿到 null。
    public static IReadOnlyList<IValueEncryptor> DefaultEncryptors { get; } =
    [
        new Encryptors.IdentityEncryptor(),
        new Encryptors.Md5HexEncryptor(),
        new Encryptors.ShaHexEncryptor(Encryptors.ShaHexEncryptor.Sha1Identifier, useSha256: false),
        new Encryptors.ShaHexEncryptor(Encryptors.ShaHexEncryptor.Sha256Identifier, useSha256: true),
        new Encryptors.Base64Encryptor(),
        new Encryptors.Base64Md5Encryptor(),
        new Encryptors.AesCbcEncryptor(),
        new Encryptors.RsaPublicKeyEncryptor("rsa-pkcs1", useOaep: false),
        new Encryptors.RsaPublicKeyEncryptor("rsa-oaep", useOaep: true)
    ];

    public static PortalEncryptorRegistry Default { get; } = new();

    public IValueEncryptor Resolve(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || string.Equals(id, PortalCrypto.None, StringComparison.OrdinalIgnoreCase))
            return _encryptors[Encryptors.IdentityEncryptor.Identifier];
        if (_encryptors.TryGetValue(id, out var encryptor)) return encryptor;
        throw new PortalProtocolException(
            PortalReasonCodes.CryptoFailed,
            $"未知的加密器标识：{id}。请在抓包确认算法后补充对应加密器。");
    }
}
