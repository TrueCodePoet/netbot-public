namespace netbot.Core.Storage;

public sealed record RouteBinding(
    string BindingId,
    string AgentId,
    string? ChannelId,
    string? InstanceId,
    string? ChatJid,
    int Priority,
    bool Enabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);