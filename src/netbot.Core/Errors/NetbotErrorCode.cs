namespace netbot.Core.Errors;

public enum NetbotErrorCode
{
    Unknown,
    InvalidRequest,
    Timeout,
    Unauthorized,
    PolicyViolation,
    RuntimeUnavailable,
    DependencyFailure
}
