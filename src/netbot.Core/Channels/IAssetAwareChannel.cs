namespace netbot.Core.Channels;

public interface IAssetAwareChannel : IChannel
{
    Task PublishAssetAsync(
        string jid,
        ChannelOutboundAsset asset,
        string? caption,
        ChannelFallbackPolicy fallback,
        CancellationToken cancellationToken = default);
}