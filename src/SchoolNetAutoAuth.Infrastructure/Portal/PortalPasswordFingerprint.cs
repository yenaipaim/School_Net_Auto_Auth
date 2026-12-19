using SchoolNetAutoAuth.Core.Configuration;

namespace SchoolNetAutoAuth.Infrastructure.Portal;

/// <summary>
/// 用已知明文与录制到的提交值试算，判断门户对密码用了哪种变换。
/// 候选来自 <see cref="PortalCipherCatalog"/>（通用组合），命中后返回对应的数据描述，
/// 明文只在内存里参与计算，不写日志、不落盘。
/// </summary>
public static class PortalPasswordFingerprint
{
    public static PortalCipher? TryMatch(string? plain, string? observed, string? submittedUsername = null)
    {
        if (string.IsNullOrEmpty(plain) || string.IsNullOrEmpty(observed)) return null;

        if (string.Equals(plain, observed, StringComparison.Ordinal))
            return new PortalCipher(CipherAlgorithm.None);

        var context = new PortalCipherContext(
            submittedUsername,
            plain,
            DateTimeOffset.UtcNow,
            new Dictionary<string, string>(StringComparer.Ordinal));

        foreach (var cipher in PortalCipherCatalog.Candidates(submittedUsername))
        {
            try
            {
                var candidate = PortalCipherEngine.Apply(plain, cipher, context);
                if (string.Equals(candidate, observed, StringComparison.OrdinalIgnoreCase)) return cipher;
            }
            catch (PortalProtocolException)
            {
                // 某条候选不适用（例如密钥材料不足）时继续试下一条。
            }
        }

        return null;
    }

    /// <summary>命中后用一句可读文本写日志。</summary>
    public static string Describe(PortalCipher cipher)
    {
        if (cipher.IsPlain) return CipherAlgorithm.None;
        if (string.IsNullOrEmpty(cipher.KeyTemplate)) return $"{cipher.Algorithm}/{cipher.Output}";
        return $"{cipher.Algorithm}/{cipher.Output}/key={cipher.KeyTemplate}";
    }
}
