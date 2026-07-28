namespace netbot.Core.Storage;

public sealed record AgentLinkPolicy(
    string SourceAgentId,
    string TargetAgentId,
    bool AllowMessages,
    bool AllowExternalDelivery,
    IReadOnlyList<string>? AllowedChannelIds,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);