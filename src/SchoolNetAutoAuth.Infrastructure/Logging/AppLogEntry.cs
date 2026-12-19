using SchoolNetAutoAuth.Core.Authentication;

namespace SchoolNetAutoAuth.Infrastructure.Logging;

public enum AppLogEvent
{
    ApplicationStarted,
    ApplicationStopped,
    StateChanged,
    AuthenticationAttempt,
    AuthenticationResult,
    SettingsSaved,
    RecordingStarted,
    RecordingCompleted,
    UninstallStarted,
    UninstallCompleted,
    UnexpectedError,
    PortalModeChanged,
    PortalAttempt,
    PortalSuccess,
    PortalFallback,
    PortalFail,
    RecordingProfileSkipped,
    RecordingProfileResolved,
    PortalDiagnostic
}

public sealed record AppLogEntry(
    AppLogEvent Event,
    AuthenticationState? State = null,
    AuthenticationOutcome? Outcome = null,
    ExternalActionKind? ExternalAction = null,
    int? Attempt = null,
    string? Message = null,
    Uri? Url = null,
    string? TechnicalDetail = null,
    string? ReasonCode = null,
    string? Protocol = null,
    long? ElapsedMs = null);
