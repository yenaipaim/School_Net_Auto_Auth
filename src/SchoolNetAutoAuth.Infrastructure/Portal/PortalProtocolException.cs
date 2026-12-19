namespace SchoolNetAutoAuth.Infrastructure.Portal;

/// <summary>
/// 直连协议在组装或执行阶段的确定性失败。ReasonCode 直接进入 AuthenticationResult，
/// 由协调器与日志消费，不向用户抛原始异常文本。
/// </summary>
public sealed class PortalProtocolException(string reasonCode, string message) : Exception(message)
{
    public string ReasonCode { get; } = reasonCode;
}

/// <summary>直连协议相关的固定原因码。</summary>
public static class PortalReasonCodes
{
    public const string ProfileMissing = "portal_profile_missing";
    public const string ProfileUnsupported = "portal_profile_unsupported";
    public const string ContextMissing = "portal_context_missing";
    public const string CryptoFailed = "portal_crypto_failed";
    public const string CredentialsRejected = "credentials_rejected";
    public const string ProtocolFailed = "portal_protocol_failed";

    /// <summary>登录成功但门户还要求选套餐，而本地没有可用的套餐名。</summary>
    public const string PackageRequired = "portal_package_required";

    /// <summary>门户拒绝了 OpenNet（套餐不可用/账号权限不足）。</summary>
    public const string PackageRejected = "portal_package_rejected";

    /// <summary>OpenNet 请求本身没走通。</summary>
    public const string OpenNetFailed = "portal_opennet_failed";

    /// <summary>登录成功但门户会话丢了：GetInfo 报需要重新登录。</summary>
    public const string SessionLost = "portal_session_lost";

    /// <summary>门户要求二次认证（通常是验证码/短信确认）。</summary>
    public const string ExternalActionNeeded = "portal_needs_external_action";

    /// <summary>门户已接受登录与开网，但网络始终没放行。</summary>
    public const string StillOffline = "portal_still_offline";

    /// <summary>新设备首次上线（OpenNet 返回 192）：门户在 ReConnect 等待期内仍未放行。</summary>
    public const string ReconnectTimeout = "portal_reconnect_timeout";

    /// <summary>新设备首次上线：门户在 ReConnect 里明确拒绝。</summary>
    public const string ReconnectFailed = "portal_reconnect_failed";

    /// <summary>门户要求先用套餐绑定的手机号做运营商侧验证（短信/电话）。</summary>
    public const string PhoneVerification = "phone_verification";

    /// <summary>旧原因码，保留为别名：老日志与统计脚本仍会读到它。</summary>
    public const string LoginOkButOfflineLegacy = "portal_login_ok_but_offline";
}
