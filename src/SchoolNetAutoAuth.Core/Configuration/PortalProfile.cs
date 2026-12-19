namespace SchoolNetAutoAuth.Core.Configuration;

/// <summary>
/// 直连认证可复现的协议形态。Browser 表示没有直连协议，只能走录制重放。
/// 新增成员只能追加在末尾：枚举按数字落盘，插值会让老配置指向错误的协议。
/// </summary>
public enum PortalProtocol
{
    Browser,
    HttpForm,
    HttpEncrypted,

    /// <summary>WebCC / Dr.COM 系门户：登录后还需 GetInfo → OpenNet(套餐) 才真正放行。</summary>
    WebCc
}

public enum PortalBodyFormat
{
    FormUrlEncoded,
    Json
}

/// <summary>字段取值来源。除 Constant 外一律在每次认证时现场解析，不落盘。</summary>
public enum PortalValueSource
{
    Constant,
    Username,
    Password,
    ClientIp,
    Gateway,
    ClientMac,
    Ssid,
    Timestamp,
    Extracted,
    CsrfToken
}

public enum PortalSuccessKind
{
    Status,
    JsonField,
    RedirectHost,
    ProbeAfterPost
}

/// <summary>一个提交字段：名字 + 值来源（+ 可选加密器标识）。</summary>
public sealed record PortalField(
    string Name,
    PortalValueSource Source,
    string? ConstantValue = null,
    string? EncryptorId = null,
    string? Prefix = null,
    string? Suffix = null,
    PortalCipher? Cipher = null);

/// <summary>成功判定规则。Expression 为 JSON 字段名或期望的重定向主机。</summary>
public sealed record PortalSuccessRule(
    PortalSuccessKind Kind,
    string? Expression = null,
    int? ExpectedStatus = null);

/// <summary>
/// 加密参数。只存放公钥、盐、IV、编码等公开材料，绝不存放密码或会话令牌。
/// </summary>
public sealed record PortalCrypto(
    string Kind,
    string? PublicKeyPem = null,
    string? Salt = null,
    string? Iv = null,
    string? Encoding = null)
{
    public const string None = "none";

    /// <summary>录制时发现密码被加密但算法尚未确认，运行期不可执行。</summary>
    public const string Unknown = "unknown";

    public bool IsEncrypted =>
        !string.IsNullOrWhiteSpace(Kind) && !string.Equals(Kind, None, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 从一次成功的浏览器录制中提炼出来的直连协议描述。
/// 只描述结构与公开材料；账号密码仍从 Windows 凭据管理器读取。
/// </summary>
public sealed record PortalProfile(
    int Version,
    PortalProtocol Protocol,
    Uri LoginUri,
    string Method,
    PortalBodyFormat BodyFormat,
    IReadOnlyList<PortalField> Fields,
    PortalSuccessRule SuccessRule,
    PortalCrypto? Crypto = null,
    IReadOnlyList<Uri>? WarmupUris = null,
    bool NeedsReview = false,
    IReadOnlyList<PortalFollowUp>? FollowUps = null,
    string? PackageName = null)
{
    public const int CurrentVersion = 2;

    /// <summary>门户约定的动作字段名：WebCC 系门户靠它分派 Login / GetInfo / OpenNet。</summary>
    public const string ActionFieldName = "DoWhat";

    private static readonly string[] SupportedMethods = ["GET", "POST"];

    /// <summary>是否存在尚未确认算法、无法复现的加密字段。</summary>
    public bool HasUnknownEncryptor => Fields is not null
        && Fields.Any(item => string.Equals(item.EncryptorId, PortalCrypto.Unknown, StringComparison.OrdinalIgnoreCase));

    /// <summary>协议是否可以直接执行：结构合法且没有未确认的加密字段。</summary>
    public bool IsExecutable => !HasUnknownEncryptor && Validate().Count == 0;

    /// <summary>
    /// 是否为「登录后还要开网」的门户：存在 DoWhat 这类动作字段，而且登录之后仍有 OpenNet 可做。
    /// </summary>
    public bool SupportsPackageOpen =>
        Fields is not null
        && Fields.Any(item => string.Equals(item.Name, ActionFieldName, StringComparison.OrdinalIgnoreCase));

    /// <summary>是否同时声明了账号字段与密码字段。</summary>
    public bool HasCredentialFields =>
        Fields is not null
        && Fields.Any(item => item.Source == PortalValueSource.Username)
        && Fields.Any(item => item.Source == PortalValueSource.Password);

    /// <summary>校验协议描述是否可执行；返回空列表表示可用。</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (Version < 1) errors.Add("直连协议版本无效。");
        if (PackageName is { Length: > 64 }) errors.Add("套餐名称过长。");
        if (Protocol == PortalProtocol.Browser) return errors;

        if (LoginUri is null || !LoginUri.IsAbsoluteUri
            || (LoginUri.Scheme != Uri.UriSchemeHttp && LoginUri.Scheme != Uri.UriSchemeHttps))
        {
            errors.Add("直连协议的登录地址必须是完整 HTTP(S) 地址。");
        }

        if (!SupportedMethods.Contains(Method ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            errors.Add("直连协议只支持 GET 或 POST。");

        if (Fields is null || Fields.Count == 0)
        {
            errors.Add("直连协议缺少提交字段。");
        }
        else
        {
            if (Fields.Any(field => string.IsNullOrWhiteSpace(field.Name)))
                errors.Add("直连协议存在空字段名。");
            if (!HasCredentialFields)
                errors.Add("直连协议必须同时包含账号字段与密码字段。");
        }

        if (SuccessRule is null)
        {
            errors.Add("直连协议缺少成功判定规则。");
        }
        else
        {
            switch (SuccessRule.Kind)
            {
                case PortalSuccessKind.Status when SuccessRule.ExpectedStatus is not (>= 100 and <= 599):
                    errors.Add("状态码判定需要 100 到 599 之间的期望状态码。");
                    break;
                case PortalSuccessKind.JsonField or PortalSuccessKind.RedirectHost
                    when string.IsNullOrWhiteSpace(SuccessRule.Expression):
                    errors.Add("该成功判定规则需要填写表达式。");
                    break;
            }
        }

        return errors;
    }
}
