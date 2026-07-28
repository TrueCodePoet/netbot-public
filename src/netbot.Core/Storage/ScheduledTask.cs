namespace netbot.Core.Storage;

public sealed record ScheduledTask(
    string Id,
    string GroupFolder,
    string ChatJid,
    string Prompt,
    string ScheduleType,
    string ScheduleValue,
    string ContextMode,
    DateTimeOffset? NextRun,
    DateTimeOffset? LastRun,
    string? LastResult,
    string Status,
    DateTimeOffset CreatedAt,
    string? LastStatus = null,
    string? LastError = null,
    int? LastDurationMs = null,
    int ConsecutiveFailureCount = 0,
    DateTimeOffset? DisabledAt = null,
    DateTimeOffset? LastAttemptedAt = null
);