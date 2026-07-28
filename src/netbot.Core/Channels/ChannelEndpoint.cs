namespace netbot.Core.Channels;

public sealed record ChannelEndpoint(
    string EndpointId,
    string ChannelId,
    string DisplayName,
    string? AccountId,
    bool Enabled,
    string? SettingsJson,
    string? SecretBindingsJson,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);