namespace netbot.Core.Channels;

public static class ChannelCapability
{
    public const string OutboundText = "outbound.text";
    public const string OutboundTyping = "outbound.typing";
    public const string OutboundReaction = "outbound.reaction";
    public const string OutboundLiveReplace = "outbound.live.replace";
    public const string OutboundLiveAppend = "outbound.live.append";
    public const string OutboundAssetImage = "outbound.asset.image";
    public const string OutboundAssetAudio = "outbound.asset.audio";
    public const string OutboundAssetVideo = "outbound.asset.video";
    public const string OutboundAssetFile = "outbound.asset.file";
    public const string OutboundAssetExternalUrl = "outbound.asset.external-url";
}

/// <summary>
/// Inbound message written by a channel container to data/ipc/channels/{id}/inbound/{ts}-{uuid}.json.
/// The orchestrator reads these files, converts them to NewMessage records, then deletes them.
/// </summary>
public sealed record ChannelInboundMessage(
    string Protocol,
    string Type,
    string Id,
    string ChannelId,
    string? InstanceId,
    string ChatJid,
    string? ChatName,
    string Sender,
    string SenderName,
    string? Body,
    DateTimeOffset Timestamp,
    bool IsGroup,
    string? MediaType,
    string? MediaRef);

public sealed record ChannelMessageBody(
    string? Text);

public sealed record ChannelAssetDescriptor(
    string AssetId,
    string Kind,
    string? Name,
    string? ContentType,
    long? SizeBytes,
    string StagedPath,
    string? PreviewText,
    string? Sha256);

public sealed record ChannelReplyReference(
    string? MessageId,
    string? Sender,
    string? Excerpt);

public sealed record ChannelV2InboundMessage(
    string Protocol,
    string Kind,
    string Type,
    string Id,
    string ChannelId,
    string? InstanceId,
    string ChatJid,
    string? ChatName,
    string Sender,
    string SenderName,
    ChannelMessageBody? Body,
    DateTimeOffset Timestamp,
    bool IsGroup,
    ChannelReplyReference? ReplyTo,
    IReadOnlyList<ChannelAssetDescriptor> Assets);

/// <summary>
/// Outbound message written by the orchestrator to data/ipc/channels/{id}/outbound/{ts}-{uuid}.json.
/// The channel container polls this folder, delivers the action, then deletes the file.
/// </summary>
public sealed record ChannelOutboundMessage(
    string Protocol,
    string Type,
    string Id,
    string ChatJid,
    string? DedupeKey,
    string? Body,
    bool? IsTyping,
    string? TargetMessageId,
    string? Emoji,
    string? ProgressKey,
    bool? IsCompleted,
    DateTimeOffset Timestamp)
{
    public static ChannelOutboundMessage Send(string chatJid, string body, string? dedupeKey = null)
    {
        var id = $"out-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}";
        return new ChannelOutboundMessage(
            Protocol: "1",
            Type: "send",
            Id: id,
            ChatJid: chatJid,
            DedupeKey: dedupeKey,
            Body: body,
            IsTyping: null,
            TargetMessageId: null,
            Emoji: null,
                ProgressKey: null,
                IsCompleted: null,
            Timestamp: DateTimeOffset.UtcNow);
    }

    public static ChannelOutboundMessage Typing(string chatJid, bool isTyping)
    {
        var id = $"out-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}";
        return new ChannelOutboundMessage(
            Protocol: "1",
            Type: "typing",
            Id: id,
            ChatJid: chatJid,
            DedupeKey: null,
            Body: null,
            IsTyping: isTyping,
            TargetMessageId: null,
            Emoji: null,
                ProgressKey: null,
                IsCompleted: null,
            Timestamp: DateTimeOffset.UtcNow);
    }

    public static ChannelOutboundMessage Reaction(string chatJid, string targetMessageId, string emoji)
    {
        var id = $"out-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}";
        return new ChannelOutboundMessage(
            Protocol: "1",
            Type: "reaction",
            Id: id,
            ChatJid: chatJid,
            DedupeKey: null,
            Body: null,
            IsTyping: null,
            TargetMessageId: targetMessageId,
            Emoji: emoji,
            ProgressKey: null,
            IsCompleted: null,
            Timestamp: DateTimeOffset.UtcNow);
    }

    public static ChannelOutboundMessage Progress(string chatJid, string progressKey, string? body, bool isCompleted)
    {
        var id = $"out-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}";
        return new ChannelOutboundMessage(
            Protocol: "1",
            Type: "progress",
            Id: id,
            ChatJid: chatJid,
            DedupeKey: null,
            Body: body,
            IsTyping: null,
            TargetMessageId: null,
            Emoji: null,
            ProgressKey: progressKey,
            IsCompleted: isCompleted,
            Timestamp: DateTimeOffset.UtcNow);
    }
}

public sealed record ChannelLiveProgress(
    int? Current,
    int? Total,
    string? Unit,
    double? Percent);

public sealed record ChannelLiveActivity(
    string LiveId,
    string Surface,
    string Mode,
    string State,
    string? Text,
    string? IconHint,
    ChannelLiveProgress? Progress,
    string? FallbackText);

public sealed record ChannelFallbackPolicy(
    bool AllowExternalUrl,
    bool AllowTextOnly,
    string? TextTemplate);

public sealed record ChannelOutboundAsset(
    string Kind,
    string SourcePath,
    string? FileName,
    string? ContentType,
    string? PreviewText = null,
    string? ExternalUrl = null);

public sealed record ChannelV2Envelope(
    string Protocol,
    string Kind,
    string Type,
    string Id,
    string ChannelId,
    string? InstanceId,
    string ChatJid,
    string? DedupeKey,
    DateTimeOffset Timestamp,
    ChannelMessageBody? Body = null,
    ChannelReplyPresentation? Presentation = null,
    string? TargetMessageId = null,
    string? Emoji = null,
    ChannelTypingState? Typing = null,
    ChannelLiveActivity? Live = null,
    ChannelAssetDescriptor? Asset = null,
    ChannelFallbackPolicy? Fallback = null)
{
    private static string NewId()
        => $"out-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}";

    public static ChannelV2Envelope MessageCreate(
        string channelId,
        string chatJid,
        string text,
        string? dedupeKey = null,
        string? instanceId = null,
        string? replyToMessageId = null,
        bool preferEphemeral = false)
        => new(
            Protocol: "2",
            Kind: "action",
            Type: "message.create",
            Id: NewId(),
            ChannelId: channelId,
            InstanceId: instanceId,
            ChatJid: chatJid,
            DedupeKey: dedupeKey,
            Timestamp: DateTimeOffset.UtcNow,
            Body: new ChannelMessageBody(text),
            Presentation: new ChannelReplyPresentation(replyToMessageId, preferEphemeral));

    public static ChannelV2Envelope TypingSet(string channelId, string chatJid, bool isTyping, string? instanceId = null)
        => new(
            Protocol: "2",
            Kind: "action",
            Type: "typing.set",
            Id: NewId(),
            ChannelId: channelId,
            InstanceId: instanceId,
            ChatJid: chatJid,
            DedupeKey: null,
            Timestamp: DateTimeOffset.UtcNow,
            Typing: new ChannelTypingState(isTyping));

    public static ChannelV2Envelope MessageReact(string channelId, string chatJid, string targetMessageId, string emoji, string? instanceId = null)
        => new(
            Protocol: "2",
            Kind: "action",
            Type: "message.react",
            Id: NewId(),
            ChannelId: channelId,
            InstanceId: instanceId,
            ChatJid: chatJid,
            DedupeKey: null,
            Timestamp: DateTimeOffset.UtcNow,
            TargetMessageId: targetMessageId,
            Emoji: emoji);

    public static ChannelV2Envelope LiveUpdate(
        string channelId,
        string chatJid,
        ChannelLiveActivity live,
        string? instanceId = null,
        string? dedupeKey = null)
        => new(
            Protocol: "2",
            Kind: "action",
            Type: live.State switch
            {
                "pending" => "live.begin",
                "completed" or "failed" or "cancelled" => "live.end",
                _ => "live.update"
            },
            Id: NewId(),
            ChannelId: channelId,
            InstanceId: instanceId,
            ChatJid: chatJid,
            DedupeKey: dedupeKey,
            Timestamp: DateTimeOffset.UtcNow,
            Live: live);

    public static ChannelV2Envelope AssetPublish(
        string channelId,
        string chatJid,
        ChannelAssetDescriptor asset,
        string? caption,
        ChannelFallbackPolicy? fallback,
        string? instanceId = null,
        string? dedupeKey = null)
        => new(
            Protocol: "2",
            Kind: "action",
            Type: "asset.publish",
            Id: NewId(),
            ChannelId: channelId,
            InstanceId: instanceId,
            ChatJid: chatJid,
            DedupeKey: dedupeKey,
            Timestamp: DateTimeOffset.UtcNow,
            Body: new ChannelMessageBody(caption),
            Asset: asset,
            Fallback: fallback);
}

public sealed record ChannelReplyPresentation(
    string? ReplyToMessageId,
    bool PreferEphemeral);

public sealed record ChannelTypingState(bool IsTyping);

public sealed record ChannelDeliveryReceipt(
    string Protocol,
    string Kind,
    string Type,
    string Id,
    string ChannelId,
    string? InstanceId,
    string ChatJid,
    string ActionId,
    string Result,
    string? ChannelMessageId,
    string? FallbackMode,
    DateTimeOffset Timestamp,
    string? Detail = null);

/// <summary>
/// Written by the channel container to data/ipc/channels/{id}/status/current.json
/// on state change and on a regular heartbeat interval.
/// </summary>
public sealed record ChannelStatusReport(
    string Protocol,
    string ChannelId,
    string? InstanceId,
    string State,
    DateTimeOffset Since,
    string? Details,
    DateTimeOffset? LastMessageAt,
    int ErrorCount,
    string? LastError,
    string? Kind = null,
    string? Type = null);
