using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SchoolNetAutoAuth.Core.Configuration;

namespace SchoolNetAutoAuth.Infrastructure.Portal;

/// <summary>执行密码/参数变换时可见的上下文（只含本次提交需要的值）。</summary>
public sealed record PortalCipherContext(
    string? Username,
    string? Password,
    DateTimeOffset Now,
    IReadOnlyDictionary<string, string> Values);

/// <summary>
/// 通用加密管线执行器：按 PortalCipher 描述的算法、密钥模板、填充与输出编码执行。
/// 不在代码里为任何具体门户写死算法，门户差异全部落在配置数据上。
/// </summary>
public static partial class PortalCipherEngine
{
    public static string Apply(string value, PortalCipher cipher, PortalCipherContext context)
    {
        var algorithm = cipher.Algorithm.ToLowerInvariant();
        return algorithm switch
        {
            CipherAlgorithm.None => value,
            // Base64 是编码而非加密，输出固定为 base64，不受 Output 影响。
            CipherAlgorithm.Base64 => Convert.ToBase64String(EncodingOf(value, cipher.InputEncoding)),
            CipherAlgorithm.Md5 => Encode(Hash(HashAlgorithmName.MD5, value, cipher), cipher.Output),
            CipherAlgorithm.Sha1 => Encode(Hash(HashAlgorithmName.SHA1, value, cipher), cipher.Output),
            CipherAlgorithm.Sha256 => Encode(Hash(HashAlgorithmName.SHA256, value, cipher), cipher.Output),
            CipherAlgorithm.Sha512 => Encode(Hash(HashAlgorithmName.SHA512, value, cipher), cipher.Output),
            CipherAlgorithm.DesEcb => Encode(Block(value, cipher, context, useAes: false, cbc: false), cipher.Output),
            CipherAlgorithm.DesCbc => Encode(Block(value, cipher, context, useAes: false, cbc: true), cipher.Output),
            CipherAlgorithm.AesEcb => Encode(Block(value, cipher, context, useAes: true, cbc: false), cipher.Output),
            CipherAlgorithm.AesCbc => Encode(Block(value, cipher, context, useAes: true, cbc: true), cipher.Output),
            CipherAlgorithm.RsaPkcs1 => Encode(Rsa(value, cipher, oaep: false), cipher.Output),
            CipherAlgorithm.RsaOaep => Encode(Rsa(value, cipher, oaep: true), cipher.Output),
            _ => throw new PortalProtocolException(
                PortalReasonCodes.CryptoFailed, $"不支持的加密算法：{cipher.Algorithm}。")
        };
    }

    /// <summary>
    /// 解析密钥/IV 模板。支持 {username}、{password}、{timestamp}、{salt}、{任意提取字段}，
    /// 以及切片写法：{username:4} 取前 4 个字符、{username:-4} 取末 4 个字符。
    /// </summary>
    public static string ResolveTemplate(string template, PortalCipherContext context) =>
        TemplateTokenRegex().Replace(template, match =>
        {
            var token = match.Groups["name"].Value;
            var slice = match.Groups["slice"].Value;
            var raw = token.ToLowerInvariant() switch
            {
                "username" => context.Username,
                "password" => context.Password,
                "timestamp" => context.Now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                _ => context.Values.TryGetValue(token, out var extracted) ? extracted : null
            } ?? string.Empty;

            if (string.IsNullOrEmpty(slice) || raw.Length == 0) return raw;
            if (!int.TryParse(slice, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)) return raw;
            if (count >= 0) return raw[..Math.Min(count, raw.Length)];
            var take = -count;
            return raw.Length <= take ? raw : raw[^take..];
        });

    private static byte[] Hash(HashAlgorithmName name, string value, PortalCipher cipher)
    {
        var material = string.IsNullOrEmpty(cipher.Salt) ? value : string.Concat(value, cipher.Salt);
        using var hash = IncrementalHash.CreateHash(name);
        hash.AppendData(EncodingOf(material, cipher.InputEncoding));
        return hash.GetHashAndReset();
    }

    private static byte[] Block(
        string value, PortalCipher cipher, PortalCipherContext context, bool useAes, bool cbc)
    {
        using SymmetricAlgorithm algorithm = useAes ? Aes.Create() : DES.Create();
        algorithm.Mode = cbc ? CipherMode.CBC : CipherMode.ECB;
        algorithm.Padding = cipher.Padding.ToLowerInvariant() switch
        {
            CipherPadding.None => PaddingMode.None,
            CipherPadding.Zero => PaddingMode.Zeros,
            _ => PaddingMode.PKCS7
        };
        algorithm.Key = ResolveKey(cipher, context);
        if (cbc) algorithm.IV = ResolveIv(cipher, context, algorithm.BlockSize / 8);
        using var encryptor = algorithm.CreateEncryptor();
        var plain = EncodingOf(value, cipher.InputEncoding);
        return encryptor.TransformFinalBlock(plain, 0, plain.Length);
    }

    private static byte[] ResolveKey(PortalCipher cipher, PortalCipherContext context)
    {
        if (string.IsNullOrEmpty(cipher.KeyTemplate))
            throw new PortalProtocolException(
                PortalReasonCodes.CryptoFailed, $"{cipher.Algorithm} 需要 KeyTemplate 才能派生密钥。");

        var material = Encoding.UTF8.GetBytes(ResolveTemplate(cipher.KeyTemplate, context));
        var size = cipher.KeyBytes ?? material.Length;
        if (material.Length < size)
            throw new PortalProtocolException(
                PortalReasonCodes.CryptoFailed, $"密钥材料只有 {material.Length} 字节，不足 {size} 字节。");
        return material[..size];
    }

    private static byte[] ResolveIv(PortalCipher cipher, PortalCipherContext context, int size)
    {
        if (string.IsNullOrEmpty(cipher.IvTemplate)) return new byte[size];
        var material = Encoding.UTF8.GetBytes(ResolveTemplate(cipher.IvTemplate, context));
        if (material.Length >= size) return material[..size];
        var iv = new byte[size];
        material.CopyTo(iv, 0);
        return iv;
    }

    private static byte[] Rsa(string value, PortalCipher cipher, bool oaep)
    {
        if (string.IsNullOrWhiteSpace(cipher.PublicKeyPem))
            throw new PortalProtocolException(PortalReasonCodes.CryptoFailed, "RSA 需要公钥。");

        using var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(cipher.PublicKeyPem);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            throw new PortalProtocolException(PortalReasonCodes.CryptoFailed, "RSA 公钥无法解析。");
        }

        var padding = oaep ? RSAEncryptionPadding.OaepSHA256 : RSAEncryptionPadding.Pkcs1;
        return rsa.Encrypt(EncodingOf(value, cipher.InputEncoding), padding);
    }

    private static byte[] EncodingOf(string value, string encoding) =>
        string.Equals(encoding, CipherEncoding.Utf16Le, StringComparison.OrdinalIgnoreCase)
            ? Encoding.Unicode.GetBytes(value)
            : Encoding.UTF8.GetBytes(value);

    private static string Encode(byte[] data, string output) => output.ToLowerInvariant() switch
    {
        CipherOutput.Base64 => Convert.ToBase64String(data),
        CipherOutput.HexUpper => Convert.ToHexString(data),
        _ => Convert.ToHexStringLower(data)
    };

    [GeneratedRegex("[{](?<name>[A-Za-z0-9_]+)(?::(?<slice>-?[0-9]+))?[}]", RegexOptions.CultureInvariant)]
    private static partial Regex TemplateTokenRegex();
}
