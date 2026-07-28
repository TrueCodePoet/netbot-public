namespace netbot.Core.Channels;

public interface IInboundMessageChannel
{
    Task<IReadOnlyList<NewMessage>> PullMessagesAsync(DateTimeOffset? since, CancellationToken cancellationToken = default);
}
