using System.Security.Cryptography;
using System.Text;
using SchoolNetAutoAuth.Core.Configuration;

namespace SchoolNetAutoAuth.Infrastructure.Portal.Encryptors;

/// <summary>
/// AES-256-CBC + PKCS7，输出 Base64。
/// 约定：密钥由 <see cref="PortalCrypto.Salt"/> 经 PBKDF2-SHA256（1000 轮）派生，
/// IV 由 <see cref="PortalCrypto.Iv"/> 的 MD5 得到（缺省全零 IV）。
/// 真实门户若使用别的派生方式，按抓包结果新增独立加密器，而不是改这里。
/// </summary>
public sealed class AesCbcEncryptor : IValueEncryptor
{
    public const string Identifier = "aes-cbc";
    private const int KeyBytes = 32;
    private const int Iterations = 1000;
    private static readonly byte[] FixedSalt = Encoding.UTF8.GetBytes("SchoolNetAutoAuth.portal");

    public string Id => Identifier;

    public string Encrypt(string value, PortalCrypto? crypto, string? username = null)
    {
        if (string.IsNullOrWhiteSpace(crypto?.Salt))
            throw new PortalProtocolException(PortalReasonCodes.CryptoFailed, "aes-cbc 缺少 Salt 密钥材料。");

        var key = Rfc2898DeriveBytes.Pbkdf2(crypto.Salt, FixedSalt, Iterations, HashAlgorithmName.SHA256, KeyBytes);
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = DeriveIv(crypto.Iv);
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var encryptor = aes.CreateEncryptor();
        var plain = Encoding.UTF8.GetBytes(value);
        return Convert.ToBase64String(encryptor.TransformFinalBlock(plain, 0, plain.Length));
    }

    /// <summary>测试与自定义派生共用：IV 文本的 MD5 作为 16 字节 IV。</summary>
    internal static byte[] DeriveIv(string? iv) =>
        string.IsNullOrWhiteSpace(iv) ? new byte[16] : MD5.HashData(Encoding.UTF8.GetBytes(iv));
}
