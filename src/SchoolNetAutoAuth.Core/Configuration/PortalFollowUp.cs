namespace SchoolNetAutoAuth.Core.Configuration;

/// <summary>
/// 登录成功之后还需要提交的步骤（例如选择套餐、选择运营商）。
/// 用录制时观察到的真实请求描述，因此对任何「两段式」门户通用。
/// 只保存非静态、同源的请求；正文里若含凭据字段则不保存。
/// </summary>
public sealed record PortalFollowUp(
    string Method,
    Uri Uri,
    string? Body = null,
    PortalBodyFormat BodyFormat = PortalBodyFormat.FormUrlEncoded);
