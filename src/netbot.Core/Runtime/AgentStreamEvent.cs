namespace netbot.Core.Runtime;

public sealed record AgentStreamEvent(
    string EventType,
    string? Text,
    string? NewSessionId,
    DateTimeOffset OccurredAt
);