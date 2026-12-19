namespace SchoolNetAutoAuth.Core.Configuration;

/// <summary>
/// 门户密码/参数变换的通用描述：算法 + 密钥来源 + 填充 + 输出编码。
/// 用数据表达，不在代码里为任何一所学校写死算法。
/// </summary>
public sealed record PortalCipher(
    string Algorithm,
    string? KeyTemplate = null,
    int? KeyBytes = null,
    string? IvTemplate = null,
    string Padding = CipherPadding.Pkcs7,
    string Output = CipherOutput.HexLower,
    string InputEncoding = CipherEncoding.Utf8,
    string? Salt = null,
    string? PublicKeyPem = null)
{
    public bool IsPlain => string.Equals(Algorithm, CipherAlgorithm.None, StringComparison.OrdinalIgnoreCase);
}

public static class CipherAlgorithm
{
    public const string None = "none";
    public const string Base64 = "base64";
    public const string Md5 = "md5";
    public const string Sha1 = "sha1";
    public const string Sha256 = "sha256";
    public const string Sha512 = "sha512";
    public const string DesEcb = "des-ecb";
    public const string DesCbc = "des-cbc";
    public const string AesEcb = "aes-ecb";
    public const string AesCbc = "aes-cbc";
    public const string RsaPkcs1 = "rsa-pkcs1";
    public const string RsaOaep = "rsa-oaep";
}

public static class CipherPadding
{
    public const string Pkcs7 = "pkcs7";
    public const string None = "none";
    public const string Zero = "zero";
}

public static class CipherOutput
{
    public const string HexLower = "hex-lower";
    public const string HexUpper = "hex-upper";
    public const string Base64 = "base64";
}

public static class CipherEncoding
{
    public const string Utf8 = "utf8";
    public const string Utf16Le = "utf16le";
}
