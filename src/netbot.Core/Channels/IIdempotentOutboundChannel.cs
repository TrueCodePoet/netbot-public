namespace netbot.Core.Channels;

public interface IIdempotentOutboundChannel : IChannel
{
    Task SendMessageAsync(string jid, string text, string? dedupeKey, CancellationToken cancellationToken = default);
}