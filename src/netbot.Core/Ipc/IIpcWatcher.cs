namespace netbot.Core.Ipc;

public interface IIpcWatcher
{
    Task ProcessPendingAsync(CancellationToken cancellationToken = default);
}
