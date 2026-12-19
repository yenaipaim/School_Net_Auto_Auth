using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Core.Contracts;

namespace SchoolNetAutoAuth.Infrastructure.Portal;

/// <summary>
/// 把录制时标记为「加密未知」的字段升级成具体变换描述。
/// 前提是用户已把账号密码保存到凭据管理器：用明文试算录制到的提交值。
/// 账号前缀/后缀同样在这时从观察值推导，写回字段。
/// </summary>
public static class PortalProfileUpgrader
{
    /// <summary>返回升级后的协议；无法判定时返回 null，调用方保持原有待确认状态。</summary>
    public static PortalProfile? TryResolvePasswordEncryption(
        PortalProfile profile,
        IReadOnlyList<ObservedExchange> exchanges,
        PortalCredential credential)
    {
        if (profile is null || exchanges is null || exchanges.Count == 0) return null;

        var unknownFields = profile.Fields
            .Where(item => string.Equals(item.EncryptorId, PortalCrypto.Unknown, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (unknownFields.Length == 0) return null;

        var usernameField = profile.Fields
            .FirstOrDefault(item => item.Source == PortalValueSource.Username);
        var (prefix, suffix) = DeriveAffixes(usernameField, exchanges, credential.Username);
        var submittedUsername = string.Concat(prefix ?? string.Empty, credential.Username, suffix ?? string.Empty);

        foreach (var field in unknownFields)
        {
            var observed = FindObservedValue(exchanges, field.Name);
            if (observed is null) continue;

            var cipher = PortalPasswordFingerprint.TryMatch(credential.Password, observed, submittedUsername);
            if (cipher is null) continue;

            var fields = profile.Fields
                .Select(item =>
                {
                    if (string.Equals(item.Name, field.Name, StringComparison.Ordinal))
                        return item with { EncryptorId = null, Cipher = cipher };

                    if (usernameField is not null
                        && string.Equals(item.Name, usernameField.Name, StringComparison.Ordinal)
                        && (prefix is not null || suffix is not null))
                    {
                        return item with { Prefix = prefix, Suffix = suffix };
                    }

                    return item;
                })
                .ToArray();

            return profile with
            {
                Fields = fields,
                Protocol = PortalProtocol.HttpForm,
                Crypto = null,
                NeedsReview = false
            };
        }

        return null;
    }

    public static string DescribeEncryptor(PortalProfile profile) =>
        profile.Fields
            .Select(item => item.Cipher)
            .FirstOrDefault(cipher => cipher is not null) is { } cipher
            ? PortalPasswordFingerprint.Describe(cipher)
            : PortalCrypto.None;

    /// <summary>从观察到的账号值推导前缀/后缀（例如门户提交 "V"+账号）。</summary>
    private static (string? Prefix, string? Suffix) DeriveAffixes(
        PortalField? usernameField, IReadOnlyList<ObservedExchange> exchanges, string? account)
    {
        if (usernameField is null || string.IsNullOrEmpty(account)) return (null, null);

        var observed = FindObservedValue(exchanges, usernameField.Name);
        if (observed is null || observed.Length <= account.Length) return (null, null);

        if (observed.EndsWith(account, StringComparison.Ordinal))
            return (observed[..^account.Length], null);

        if (observed.StartsWith(account, StringComparison.Ordinal))
            return (null, observed[account.Length..]);

        return (null, null);
    }

    private static string? FindObservedValue(IReadOnlyList<ObservedExchange> exchanges, string fieldName)
    {
        foreach (var exchange in exchanges)
        {
            foreach (var pair in PortalProfileCapturer.ExtractPairs(exchange))
            {
                if (string.Equals(pair.Key, fieldName, StringComparison.Ordinal) && !string.IsNullOrEmpty(pair.Value))
                    return pair.Value;
            }
        }
        return null;
    }
}
