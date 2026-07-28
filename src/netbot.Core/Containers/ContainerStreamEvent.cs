namespace netbot.Core.Containers;

public sealed record ContainerStreamEvent(
    string Type,
    string? Text,
    string? SessionId,
    DateTimeOffset OccurredAt
);
