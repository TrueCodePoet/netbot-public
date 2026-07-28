namespace netbot.Core.Storage;

public sealed record RegisteredGroup(
    string Name,
    string Folder,
    string TriggerPattern,
    DateTimeOffset AddedAt,
    bool RequiresTrigger,
    string? ContainerConfigJson,
    // Allowlist of sender IDs permitted to trigger this group.
    // null = unrestricted; empty list = block all; ["*"] = explicit allow all; otherwise exact IDs (case-insensitive).
    IReadOnlyList<string>? AllowFrom = null,
    // Sub-agent fields — null on normal groups.
    string? ParentFolder = null,
    bool IsEphemeral = false,
    string? AgentSessionId = null,
    string? AgentId = null,
    string? AgentApiKeyHash = null,
    DateTimeOffset? LastHeartbeatAt = null,
    string? LastHeartbeatStatus = null,
    string? LastHeartbeatDetailsJson = null
);