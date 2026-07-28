namespace netbot.Core.Storage;

public sealed record SystemHeartbeatRecord(
    string ComponentId,
    string ComponentType,
    string DisplayName,
    string Status,
    string? Detail,
    DateTimeOffset LastSeenAt,
    DateTimeOffset? LastHealthyAt = null,
    DateTimeOffset? NextExpectedAt = null,
    string? MetadataJson = null
);