namespace netbot.Core.Storage;

public sealed record TaskUpdate(
    string? Prompt = null,
    string? ScheduleType = null,
    string? ScheduleValue = null,
    string? ContextMode = null,
    DateTimeOffset? NextRun = null,
    string? Status = null,
    string? LastResult = null,
    DateTimeOffset? LastRun = null
);