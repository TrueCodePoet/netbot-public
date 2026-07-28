using netbot.Core.Channels;

namespace netbot.Core.Storage;

public interface INetbotStore
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task StoreChatMetadataAsync(string chatJid, DateTimeOffset timestamp, string? name = null, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ChatInfo>> GetAllChatsAsync(CancellationToken cancellationToken = default);

    Task StoreMessageAsync(NewMessage message, CancellationToken cancellationToken = default);

    Task<(IReadOnlyList<NewMessage> Messages, DateTimeOffset? NewTimestamp)> GetNewMessagesAsync(
        IReadOnlyCollection<string> jids,
        DateTimeOffset? lastTimestamp,
        string? processingGroupFolder = null,
        CancellationToken cancellationToken = default);

    Task ClaimMessageBatchAsync(
        string groupFolder,
        IReadOnlyCollection<NewMessage> messages,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default);

    Task ReleaseMessageBatchAsync(
        string groupFolder,
        IReadOnlyCollection<NewMessage> messages,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<NewMessage>> GetMessagesSinceAsync(
        string chatJid,
        DateTimeOffset? sinceTimestamp,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<NewMessage>> GetChatMessagesAsync(
        string chatJid,
        int limit = 100,
        CancellationToken cancellationToken = default);

    Task<string?> GetRouterStateAsync(string key, CancellationToken cancellationToken = default);

    Task SetRouterStateAsync(string key, string value, CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, string>> GetAllSessionsAsync(CancellationToken cancellationToken = default);

    Task SetSessionAsync(string groupFolder, string sessionId, CancellationToken cancellationToken = default);

    Task DeleteSessionAsync(string groupFolder, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ChannelEndpoint>> GetChannelEndpointsAsync(CancellationToken cancellationToken = default);

    Task<ChannelEndpoint?> GetChannelEndpointAsync(string endpointId, CancellationToken cancellationToken = default);

    Task SetChannelEndpointAsync(ChannelEndpoint endpoint, CancellationToken cancellationToken = default);

    Task DeleteChannelEndpointAsync(string endpointId, CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, RegisteredGroup>> GetAllRegisteredGroupsAsync(CancellationToken cancellationToken = default);

    Task SetRegisteredGroupAsync(string jid, RegisteredGroup group, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RouteBinding>> GetRouteBindingsAsync(CancellationToken cancellationToken = default);

    Task<RouteBinding?> GetRouteBindingAsync(string bindingId, CancellationToken cancellationToken = default);

    Task SetRouteBindingAsync(RouteBinding binding, CancellationToken cancellationToken = default);

    Task DeleteRouteBindingAsync(string bindingId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentLinkPolicy>> GetAgentLinkPoliciesAsync(CancellationToken cancellationToken = default);

    Task<AgentLinkPolicy?> GetAgentLinkPolicyAsync(string sourceAgentId, string targetAgentId, CancellationToken cancellationToken = default);

    Task SetAgentLinkPolicyAsync(AgentLinkPolicy policy, CancellationToken cancellationToken = default);

    Task DeleteAgentLinkPolicyAsync(string sourceAgentId, string targetAgentId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ControlAdminRecord>> GetAllControlAdminsAsync(CancellationToken cancellationToken = default);

    Task<ControlAdminRecord?> GetControlAdminByIdAsync(string adminId, CancellationToken cancellationToken = default);

    Task SetControlAdminAsync(ControlAdminRecord admin, CancellationToken cancellationToken = default);

    Task UpdateControlAdminLastLoginAsync(string adminId, DateTimeOffset loginAt, CancellationToken cancellationToken = default);

    Task CreateTaskAsync(ScheduledTask task, CancellationToken cancellationToken = default);

    Task<ScheduledTask?> GetTaskByIdAsync(string taskId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ScheduledTask>> GetAllTasksAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ScheduledTask>> GetDueTasksAsync(DateTimeOffset now, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ScheduledTask>> ClaimDueTasksAsync(
        DateTimeOffset now,
        string claimOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default);

    Task<DateTimeOffset?> GetNextTaskWakeAsync(CancellationToken cancellationToken = default);

    Task UpdateTaskAsync(string taskId, TaskUpdate update, CancellationToken cancellationToken = default);

    Task ApplyTaskExecutionStateAsync(string taskId, TaskExecutionStateUpdate update, CancellationToken cancellationToken = default);

    Task DeleteTaskAsync(string taskId, CancellationToken cancellationToken = default);

    Task DeleteRegisteredGroupAsync(string jid, CancellationToken cancellationToken = default);

    Task LogTaskRunAsync(TaskRunLogEntry logEntry, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TaskRunLogEntry>> GetTaskRunLogsAsync(string taskId, CancellationToken cancellationToken = default);

    Task UpdateTaskAfterRunAsync(string taskId, DateTimeOffset? nextRun, string? resultSummary, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SystemHeartbeatRecord>> GetAllSystemHeartbeatsAsync(CancellationToken cancellationToken = default);

    Task<SystemHeartbeatRecord?> GetSystemHeartbeatAsync(string componentId, CancellationToken cancellationToken = default);

    Task UpsertSystemHeartbeatAsync(SystemHeartbeatRecord heartbeat, CancellationToken cancellationToken = default);
}