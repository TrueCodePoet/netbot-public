namespace netbot.Core.Channels;

public sealed record MessageRouteMetadata(
    string? ChannelId,
    string? InstanceId,
    string? ExternalChatId,
    string? ExternalThreadId,
    string? RouteBindingId = null,
    string? EndpointId = null);

public sealed record NewMessage(
    string Id,
    string ChatJid,
    string Sender,
    string SenderName,
    string Content,
    DateTimeOffset Timestamp,
    bool IsFromMe = false,
    bool IsBotMessage = false,
    MessageRouteMetadata? Route = null
);