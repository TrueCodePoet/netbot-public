namespace netbot.Core.Channels;

public interface ILiveActivityAwareChannel : IChannel
{
    Task PublishLiveAsync(string jid, ChannelLiveActivity live, CancellationToken cancellationToken = default);
}