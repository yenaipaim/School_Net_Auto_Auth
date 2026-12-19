using SchoolNetAutoAuth.Core.Configuration;

namespace SchoolNetAutoAuth.Infrastructure.Portal;

/// <summary>
/// 通用候选清单：录制结束时用它试算「门户到底用了什么变换」。
/// 这里只列常见组合（哈希系、以及密钥由账号派生的对称系），不针对任何一所学校；
/// 命中的结果会以数据形式写进协议，因此新增学校不需要改代码。
/// </summary>
public static class PortalCipherCatalog
{
    public static IEnumerable<PortalCipher> Candidates(string? submittedUsername)
    {
        foreach (var encoding in new[] { CipherEncoding.Utf8, CipherEncoding.Utf16Le })
        {
            foreach (var algorithm in new[] { CipherAlgorithm.Md5, CipherAlgorithm.Sha1, CipherAlgorithm.Sha256 })
            {
                yield return new PortalCipher(algorithm, Output: CipherOutput.HexLower, InputEncoding: encoding);
                yield return new PortalCipher(algorithm, Output: CipherOutput.Base64, InputEncoding: encoding);
            }
        }

        yield return new PortalCipher(CipherAlgorithm.Base64);
        yield return new PortalCipher(CipherAlgorithm.Md5, Output: CipherOutput.Base64);

        if (string.IsNullOrEmpty(submittedUsername)) yield break;

        // 对称系：密钥材料由账号派生，覆盖「账号本身 / 账号加固定盐 / 账号切片」几类常见写法。
        string[] keyTemplates =
        [
            "{username}",
            "{username}12345678",
            "{username}{username}",
            "{username:-4}{username}12345678",
            "{username:-4}{username}",
            "{username:-6}{username}654321"
        ];

        foreach (var template in keyTemplates)
        {
            foreach (var output in new[] { CipherOutput.HexLower, CipherOutput.Base64 })
            {
                yield return new PortalCipher(CipherAlgorithm.DesEcb, KeyTemplate: template, KeyBytes: 8, Output: output);
                yield return new PortalCipher(CipherAlgorithm.AesCbc, KeyTemplate: template, KeyBytes: 16, Output: output);
            }
        }
    }

    /// <summary>历史配置兼容：早期版本用 EncryptorId 记录算法，读取时映射成通用描述。</summary>
    public static bool TryMapLegacy(string encryptorId, out PortalCipher? cipher)
    {
        cipher = encryptorId.ToLowerInvariant() switch
        {
            "none" => new PortalCipher(CipherAlgorithm.None),
            "md5" => new PortalCipher(CipherAlgorithm.Md5),
            "sha1" => new PortalCipher(CipherAlgorithm.Sha1),
            "sha256" => new PortalCipher(CipherAlgorithm.Sha256),
            "base64" => new PortalCipher(CipherAlgorithm.Base64),
            "base64-md5" => new PortalCipher(CipherAlgorithm.Md5, Output: CipherOutput.Base64),
            _ => null
        };
        return cipher is not null;
    }
}
