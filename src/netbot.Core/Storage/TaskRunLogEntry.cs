namespace netbot.Core.Storage;

public sealed record TaskRunLogEntry(
    string TaskId,
    DateTimeOffset RunAt,
    int DurationMs,
    string Status,
    string? Result,
    string? Error
);