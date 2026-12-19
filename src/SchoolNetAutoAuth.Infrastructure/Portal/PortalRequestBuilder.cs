using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Core.Contracts;

namespace SchoolNetAutoAuth.Infrastructure.Portal;

/// <summary>
/// 把 PortalProfile + 运行期环境 + 凭据装配成一个 HTTP 请求。
/// 纯逻辑、不发网络请求，便于用固定向量与假门户测试。
/// </summary>
public sealed class PortalRequestBuilder(PortalEncryptorRegistry? encryptors = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        // 门户字段名与取值多为中文/大写混合，保持原样，不做 HTML 转义。
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly PortalEncryptorRegistry _encryptors = encryptors ?? PortalEncryptorRegistry.Default;

    public HttpRequestMessage Build(PortalProfile profile, PortalContext context, PortalCredential credential)
    {
        var errors = profile.Validate();
        if (errors.Count > 0)
            throw new PortalProtocolException(PortalReasonCodes.ProfileUnsupported, string.Join(" ", errors));

        // 先算出「提交用的账号」：门户可能要求固定前缀（由协议数据的 prefix 描述），
        // 密码加密又用这个账号派生密钥，所以必须先定型。
        string? submittedUsername = null;
        foreach (var field in profile.Fields)
        {
            if (field.Source != PortalValueSource.Username) continue;
            submittedUsername = ApplyAffixes(ResolveValue(field, context, credential), field);
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in profile.Fields)
        {
            if (values.ContainsKey(field.Name))
                throw new PortalProtocolException(
                    PortalReasonCodes.ProfileUnsupported, $"提交字段重复：{field.Name}。");

            var rawValue = field.Source == PortalValueSource.Username && submittedUsername is not null
                ? submittedUsername
                : ApplyAffixes(ResolveValue(field, context, credential), field);
            values[field.Name] = EncryptValue(
                field, rawValue, profile.Crypto, submittedUsername, credential.Password, context);
        }

        return profile.Method.ToUpperInvariant() switch
        {
            "GET" => BuildGet(profile.LoginUri, values),
            "POST" => BuildPost(profile, values),
            _ => throw new PortalProtocolException(
                PortalReasonCodes.ProfileUnsupported, $"不支持的提交方法：{profile.Method}。")
        };
    }

    private static HttpRequestMessage BuildGet(Uri loginUri, IReadOnlyDictionary<string, string> values)
    {
        var builder = new UriBuilder(loginUri);
        var encoded = string.Join('&', values.Select(pair =>
            $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
        builder.Query = string.IsNullOrEmpty(builder.Query)
            ? encoded
            : string.Concat(builder.Query.TrimStart('?'), "&", encoded);
        return new HttpRequestMessage(HttpMethod.Get, builder.Uri);
    }

    private static HttpRequestMessage BuildPost(PortalProfile profile, IReadOnlyDictionary<string, string> values)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, profile.LoginUri);
        // JSON 正文手写成 StringContent：JsonContent 走分块传输（无 Content-Length），
        // 老门户前面的 IIS/网关会直接丢包或拒收，实测表现为「提交了空正文」。
        request.Content = profile.BodyFormat == PortalBodyFormat.Json
            ? new StringContent(
                JsonSerializer.Serialize(values, JsonOptions),
                Encoding.UTF8,
                "application/json")
            : new FormUrlEncodedContent(values);
        return request;
    }

    private string EncryptValue(
        PortalField field,
        string rawValue,
        PortalCrypto? crypto,
        string? username,
        string plainPassword,
        PortalContext context)
    {
        // 1) 通用管线（新写法）：算法与密钥模板都来自数据。
        if (field.Cipher is { } cipher)
        {
            return PortalCipherEngine.Apply(
                rawValue, cipher, new PortalCipherContext(username, plainPassword, context.Now, context.Extracted));
        }

        if (string.IsNullOrWhiteSpace(field.EncryptorId)) return rawValue;

        // 2) 历史配置兼容：把 EncryptorId 映射成同等的通用描述。
        if (PortalCipherCatalog.TryMapLegacy(field.EncryptorId, out var mapped) && mapped is not null)
        {
            return PortalCipherEngine.Apply(
                rawValue, mapped, new PortalCipherContext(username, plainPassword, context.Now, context.Extracted));
        }

        // 3) 仍未识别的自定义实现，交给注册表（第三方扩展点）。
        return _encryptors.Resolve(field.EncryptorId).Encrypt(rawValue, crypto, username);
    }

    private static string ApplyAffixes(string value, PortalField field) =>
        string.Concat(field.Prefix ?? string.Empty, value, field.Suffix ?? string.Empty);

    private static string ResolveValue(PortalField field, PortalContext context, PortalCredential credential) =>
        field.Source switch
        {
            PortalValueSource.Constant => Require(field.ConstantValue, field.Name, "常量值"),
            PortalValueSource.Username => credential.Username,
            PortalValueSource.Password => credential.Password,
            PortalValueSource.ClientIp => Require(context.ClientIp, field.Name, "本机 IP"),
            PortalValueSource.Gateway => Require(context.Gateway, field.Name, "网关地址"),
            PortalValueSource.ClientMac => Require(context.ClientMac, field.Name, "本机 MAC"),
            PortalValueSource.Ssid => Require(context.Ssid, field.Name, "当前 Wi-Fi 名称"),
            PortalValueSource.Timestamp => context.Now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            PortalValueSource.Extracted or PortalValueSource.CsrfToken =>
                Require(context.FindExtracted(field.Name), field.Name, "认证页提取值"),
            _ => throw new PortalProtocolException(
                PortalReasonCodes.ProfileUnsupported, $"不支持的字段来源：{field.Source}。")
        };

    private static string Require(string? value, string fieldName, string what) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new PortalProtocolException(
                PortalReasonCodes.ContextMissing, $"字段 {fieldName} 缺少{what}。")
            : value;
}
