namespace netbot.Core.Storage;

public sealed record ControlAdminRecord(
    string AdminId,
    string DisplayName,
    string BootstrapTokenHash,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastLoginAt
);