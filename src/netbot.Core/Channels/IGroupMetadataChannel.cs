namespace netbot.Core.Channels;

public interface IGroupMetadataChannel
{
    Task<IReadOnlyList<ChannelGroupMetadata>> PullGroupMetadataAsync(CancellationToken cancellationToken = default);
}
