namespace SchoolNetAutoAuth.Core.Authentication;

public enum AuthenticationState
{
    WaitingForTargetWifi,
    CheckingConnectivity,
    Online,
    Authenticating,
    WaitingForCredentials,
    RetryDelay,
    ExternalActionCooldown,
    Paused,
    ActionRequired
}

public enum AuthenticationOutcome
{
    Succeeded,
    Failed,
    CredentialsRequired,
    RecordingRequired,
    ExternalActionRequired,
    Cancelled
}

public enum ExternalActionKind
{
    PhoneVerification,
    DeviceLimit,

    /// <summary>需要在门户页面里完成一步（选择套餐/二次确认），之后网络才会放行。</summary>
    OpenPortal
}

public enum AuthenticationTrigger
{
    Background,
    Manual
}
