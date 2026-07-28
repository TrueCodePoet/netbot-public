namespace netbot.Core.Queue;

public interface IGroupQueue
{
    void SetProcessMessagesHandler(Func<string, CancellationToken, Task<bool>> handler);
    void EnqueueMessageCheck(string groupJid);
    void EnqueueTask(string groupJid, string taskId, Func<CancellationToken, Task> taskWork);
    Task ShutdownAsync(CancellationToken cancellationToken = default);
}
