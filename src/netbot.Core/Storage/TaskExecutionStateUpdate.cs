namespace netbot.Core.Storage;

public sealed record TaskExecutionStateUpdate(
    DateTimeOffset LastAttemptedAt,
    DateTimeOffset? LastRun,
    DateTimeOffset? NextRun,
    string Status,
    string LastStatus,
    string? LastResult,
    string? LastError,
    int? LastDurationMs,
    int ConsecutiveFailureCount,
    DateTimeOffset? DisabledAt = null
);