namespace netbot.Core.Ipc;

public interface IIpcProcessor
{
    Task ProcessMessageAsync(IpcMessageRequest request, string sourceGroup, bool isMain, CancellationToken cancellationToken = default);
    Task ProcessTaskAsync(IpcTaskRequest request, string sourceGroup, bool isMain, CancellationToken cancellationToken = default);
}
