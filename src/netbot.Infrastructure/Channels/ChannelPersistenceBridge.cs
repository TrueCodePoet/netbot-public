using netbot.Core.Channels;
using netbot.Core.Observability;
using netbot.Core.Storage;

namespace netbot.Infrastructure.Channels;

public sealed class ChannelPersistenceBridge
{
    private readonly IChannel channel;
    private readonly INetbotStore store;

    public ChannelPersistenceBridge(IChannel channel, INetbotStore store)
    {
        this.channel = channel;
        this.store = store;
    }

    public async Task<DateTimeOffset?> IngestInboundMessagesAsync(DateTimeOffset? since, CancellationToken cancellationToken = default)
    {
        if (channel is not IInboundMessageChannel inbound)
        {
            return since;
        }

        var messages = await inbound.PullMessagesAsync(since, cancellationToken);
        NetbotLog.Info("channel.inbound.pull", new Dictionary<string, object?>
        {
            ["channel"] = channel.Name,
            ["messageCount"] = messages.Count,
            ["since"] = since
        });

        DateTimeOffset? newest = since;

        foreach (var message in messages.OrderBy(message => message.Timestamp))
        {
            await store.StoreChatMetadataAsync(message.ChatJid, message.Timestamp, cancellationToken: cancellationToken);
            await store.StoreMessageAsync(message, cancellationToken);

            if (newest is null || message.Timestamp > newest.Value)
            {
                newest = message.Timestamp;
            }
        }

        return newest;
    }

    public async Task SyncGroupMetadataAsync(CancellationToken cancellationToken = default)
    {
        if (channel is not IGroupMetadataChannel groups)
        {
            return;
        }

        var metadata = await groups.PullGroupMetadataAsync(cancellationToken);
        NetbotLog.Info("channel.groups.sync", new Dictionary<string, object?>
        {
            ["channel"] = channel.Name,
            ["groupCount"] = metadata.Count
        });

        var now = DateTimeOffset.UtcNow;

        foreach (var group in metadata.Where(group => !string.IsNullOrWhiteSpace(group.Jid)))
        {
            await store.StoreChatMetadataAsync(group.Jid, now, group.Name, cancellationToken);
        }
    }
}
