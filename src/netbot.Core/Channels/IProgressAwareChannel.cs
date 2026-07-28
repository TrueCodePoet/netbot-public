namespace netbot.Core.Channels;

public interface IProgressAwareChannel : IChannel
{
    Task SendProgressAsync(
        string jid,
        string progressKey,
        string? text,
        bool isCompleted,
        CancellationToken cancellationToken = default);
}