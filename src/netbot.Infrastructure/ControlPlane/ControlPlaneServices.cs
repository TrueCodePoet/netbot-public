using netbot.App;
using netbot.Core.Runtime;
using netbot.Core.Storage;
using netbot.Infrastructure.Channels;
using netbot.Infrastructure.Storage;
using System.Text.Json;

namespace netbot.Infrastructure.ControlPlane;

public sealed class ControlPlaneStateService(string rootPath)
{
    private readonly string rootPath = string.IsNullOrWhiteSpace(rootPath)
        ? Directory.GetCurrentDirectory()
        : rootPath;

    public async Task<IReadOnlyList<ControlPlaneAgentSummary>> GetAgentsAsync(CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var groups = await store.GetAllRegisteredGroupsAsync(cancellationToken);
        var sessions = await store.GetAllSessionsAsync(cancellationToken);

        return groups
            .OrderBy(pair => pair.Value.Folder, StringComparer.Ordinal)
            .Select(pair =>
            {
                sessions.TryGetValue(pair.Value.Folder, out var sessionId);
                return new ControlPlaneAgentSummary(
                    AgentId: pair.Value.AgentId ?? pair.Value.Folder,
                    Jid: pair.Key,
                    Name: pair.Value.Name,
                    Folder: pair.Value.Folder,
                    RequiresTrigger: pair.Value.RequiresTrigger,
                    TriggerPattern: pair.Value.TriggerPattern,
                    ParentFolder: pair.Value.ParentFolder,
                    IsEphemeral: pair.Value.IsEphemeral,
                    AgentSessionId: pair.Value.AgentSessionId,
                    CurrentRuntimeSessionId: sessionId,
                    AccessKeyConfigured: !string.IsNullOrWhiteSpace(pair.Value.AgentApiKeyHash),
                    LastHeartbeatAt: pair.Value.LastHeartbeatAt,
                        LastHeartbeatStatus: pair.Value.LastHeartbeatStatus,
                        LastHeartbeatDetailsJson: pair.Value.LastHeartbeatDetailsJson);
            })
            .ToArray();
    }

    public async Task<ControlPlaneSessionSummary> GetSessionAsync(string groupFolder, CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var sessions = await store.GetAllSessionsAsync(cancellationToken);
        sessions.TryGetValue(groupFolder, out var persistedSessionId);

        var runtimeSessionDirectory = Path.Combine(rootPath, "data", "sessions", groupFolder);
        var directoryExists = Directory.Exists(runtimeSessionDirectory);
        var fileCount = directoryExists
            ? Directory.EnumerateFiles(runtimeSessionDirectory, "*", SearchOption.AllDirectories).Count()
            : 0;

        return new ControlPlaneSessionSummary(
            GroupFolder: groupFolder,
            PersistedSessionId: persistedSessionId,
            RuntimeSessionDirectory: runtimeSessionDirectory,
            DirectoryExists: directoryExists,
            FileCount: fileCount,
            HasArtifacts: fileCount > 0);
    }

    public async Task<IReadOnlyList<ControlPlaneSessionSummary>> GetSessionsAsync(CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var sessions = await store.GetAllSessionsAsync(cancellationToken);
        var results = new List<ControlPlaneSessionSummary>(sessions.Count);

        foreach (var pair in sessions.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            results.Add(await GetSessionAsync(pair.Key, cancellationToken));
        }

        return results;
    }

    public async Task<ControlPlaneTaskSummary?> GetTaskAsync(string taskId, CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var task = await store.GetTaskByIdAsync(taskId, cancellationToken);
        return task is null ? null : await BuildTaskSummaryAsync(store, task, cancellationToken);
    }

    public async Task<IReadOnlyList<ControlPlaneTaskSummary>> GetTasksAsync(CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var tasks = await store.GetAllTasksAsync(cancellationToken);
        var results = new List<ControlPlaneTaskSummary>(tasks.Count);

        foreach (var task in tasks.OrderBy(task => task.GroupFolder, StringComparer.Ordinal).ThenBy(task => task.Id, StringComparer.Ordinal))
        {
            results.Add(await BuildTaskSummaryAsync(store, task, cancellationToken));
        }

        return results;
    }

    public async Task<IReadOnlyList<ControlPlaneChannelSummary>> GetChannelsAsync(CancellationToken cancellationToken)
    {
        var manager = new ChannelServiceManager(rootPath);
        await manager.RefreshStatusesAsync(cancellationToken);
        var statuses = manager.GetStatuses();
        var results = new List<ControlPlaneChannelSummary>(statuses.Count);

        foreach (var status in statuses.OrderBy(status => status.ChannelId, StringComparer.Ordinal))
        {
            var report = await manager.ReadChannelStatusReportAsync(status.ChannelId, cancellationToken);
            results.Add(new ControlPlaneChannelSummary(
                ChannelId: status.ChannelId,
                ChannelName: status.ChannelName,
                State: status.State.ToString().ToLowerInvariant(),
                RestartCount: status.RestartCount,
                LastError: status.LastError,
                ReportedState: report?.State,
                ReportedSince: report?.Since,
                LastMessageAt: report?.LastMessageAt,
                ErrorCount: report?.ErrorCount));
        }

        return results;
    }

    public async Task<IReadOnlyList<ControlPlaneSystemHeartbeatSummary>> GetSystemHeartbeatsAsync(CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var heartbeats = await store.GetAllSystemHeartbeatsAsync(cancellationToken);
        return heartbeats
            .OrderBy(heartbeat => heartbeat.DisplayName, StringComparer.Ordinal)
            .ThenBy(heartbeat => heartbeat.ComponentId, StringComparer.Ordinal)
            .Select(heartbeat => new ControlPlaneSystemHeartbeatSummary(
                ComponentId: heartbeat.ComponentId,
                ComponentType: heartbeat.ComponentType,
                DisplayName: heartbeat.DisplayName,
                Status: heartbeat.Status,
                Detail: heartbeat.Detail,
                LastSeenAt: heartbeat.LastSeenAt,
                LastHealthyAt: heartbeat.LastHealthyAt,
                NextExpectedAt: heartbeat.NextExpectedAt,
                MetadataJson: heartbeat.MetadataJson))
            .ToArray();
    }

    public async Task<ControlPlaneRuntimeSummary> GetRuntimeAsync(CancellationToken cancellationToken)
    {
        var store = await CreateStoreAsync(cancellationToken);
        var sessions = await store.GetAllSessionsAsync(cancellationToken);
        var tasks = await store.GetAllTasksAsync(cancellationToken);
        var heartbeats = await GetSystemHeartbeatsAsync(cancellationToken);
        var nextTaskWake = await store.GetNextTaskWakeAsync(cancellationToken);
        var sessionRoot = Path.Combine(rootPath, "data", "sessions");
        var sessionDirectoryCount = Directory.Exists(sessionRoot)
            ? Directory.EnumerateDirectories(sessionRoot).Count()
            : 0;

        var credentialMode = GetRuntimeCredentialMode();
        var credentialStatus = GetRuntimeCredentialStatus();
        var botRuntimeImage = Environment.GetEnvironmentVariable("NETBOT_BOT_CONTAINER_IMAGE");
        var agentRuntimes = await GetAgentRuntimesAsync(store, sessions, credentialStatus, cancellationToken);

        return new ControlPlaneRuntimeSummary(
            Configured: !string.IsNullOrWhiteSpace(botRuntimeImage) && HasAnyRuntimeCredential(),
            Ready: !string.IsNullOrWhiteSpace(botRuntimeImage) && credentialStatus == "configured",
            Engine: Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ENGINE") ?? "copilot-sdk",
            Model: ResolveRuntimeModel(),
            ReasoningEffort: NormalizeReasoningEffort(
                Environment.GetEnvironmentVariable("NETBOT_RUNTIME_REASONING_EFFORT")
                ?? Environment.GetEnvironmentVariable("COPILOT_REASONING_EFFORT")),
            BotRuntimeImage: botRuntimeImage,
            CredentialMode: credentialMode,
            CredentialStatus: credentialStatus,
            StoredSessionCount: sessions.Count,
            SessionDirectoryCount: sessionDirectoryCount,
            NextTaskWake: nextTaskWake,
            ActiveTaskCount: tasks.Count(task => string.Equals(task.Status, "active", StringComparison.OrdinalIgnoreCase)),
            DisabledTaskCount: tasks.Count(task => string.Equals(task.Status, "disabled", StringComparison.OrdinalIgnoreCase)),
                Heartbeats: heartbeats,
                AgentRuntimes: agentRuntimes);
    }

    public async Task<ControlPlaneHealthSummary> GetHealthAsync(CancellationToken cancellationToken)
    {
        var runtime = await GetRuntimeAsync(cancellationToken);
        var agents = await GetAgentsAsync(cancellationToken);
        var tasks = await GetTasksAsync(cancellationToken);
        var channels = await GetChannelsAsync(cancellationToken);
        var degradedHeartbeatCount = runtime.Heartbeats.Count(heartbeat =>
            !string.Equals(heartbeat.Status, "healthy", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(heartbeat.Status, "running", StringComparison.OrdinalIgnoreCase));

        var requiredDirectories = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            ["groups"] = Directory.Exists(Path.Combine(rootPath, "groups")),
            ["store"] = Directory.Exists(Path.Combine(rootPath, "store")),
            ["data/ipc"] = Directory.Exists(Path.Combine(rootPath, "data", "ipc")),
            ["data/sessions"] = Directory.Exists(Path.Combine(rootPath, "data", "sessions"))
        };

        return new ControlPlaneHealthSummary(
            RootPath: rootPath,
            Runtime: runtime,
            AgentCount: agents.Count,
            TaskCount: tasks.Count,
            ChannelCount: channels.Count,
                DegradedHeartbeatCount: degradedHeartbeatCount,
            Directories: requiredDirectories,
            GeneratedAt: DateTimeOffset.UtcNow);
    }

    private async Task<SqliteNetbotStore> CreateStoreAsync(CancellationToken cancellationToken)
    {
        var store = new SqliteNetbotStore(rootPath);
        await store.InitializeAsync(cancellationToken);
        return store;
    }

    private static async Task<ControlPlaneTaskSummary> BuildTaskSummaryAsync(
        SqliteNetbotStore store,
        ScheduledTask task,
        CancellationToken cancellationToken)
    {
        var latestRun = (await store.GetTaskRunLogsAsync(task.Id, cancellationToken))
            .OrderByDescending(log => log.RunAt)
            .FirstOrDefault();

        return new ControlPlaneTaskSummary(
            Id: task.Id,
            GroupFolder: task.GroupFolder,
            ChatJid: task.ChatJid,
            Prompt: task.Prompt,
            ScheduleType: task.ScheduleType,
            ScheduleValue: task.ScheduleValue,
            ContextMode: task.ContextMode,
            Status: task.Status,
            NextRun: task.NextRun,
            LastRun: task.LastRun,
                LastAttemptedAt: task.LastAttemptedAt,
            LastResult: task.LastResult,
                LastStatus: task.LastStatus,
                LastError: task.LastError,
                LastDurationMs: task.LastDurationMs,
                ConsecutiveFailureCount: task.ConsecutiveFailureCount,
                DisabledAt: task.DisabledAt,
            LatestRunStatus: latestRun?.Status,
            LatestRunAt: latestRun?.RunAt);
    }

    private static string? ResolveRuntimeModel()
    {
        return Environment.GetEnvironmentVariable("COPILOT_MODEL")
            ?? Environment.GetEnvironmentVariable("OPENAI_MODEL")
            ?? Environment.GetEnvironmentVariable("AZURE_OPENAI_MODEL")
            ?? Environment.GetEnvironmentVariable("ANTHROPIC_MODEL");
    }

    private static string? NormalizeReasoningEffort(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim().ToLowerInvariant();
        return normalized is "low" or "medium" or "high" ? normalized : null;
    }

    private static bool HasAnyRuntimeCredential()
    {
        return RuntimeCredentialResolver.HasAnyRuntimeCredential();
    }

    private static string GetRuntimeCredentialMode()
    {
        return RuntimeCredentialResolver.GetRuntimeCredentialMode();
    }

    private static string GetRuntimeCredentialStatus()
    {
        return RuntimeCredentialResolver.GetRuntimeCredentialStatus();
    }

    private async Task<IReadOnlyList<ControlPlaneAgentRuntimeSummary>> GetAgentRuntimesAsync(
        SqliteNetbotStore store,
        IReadOnlyDictionary<string, string> sessions,
        string credentialStatus,
        CancellationToken cancellationToken)
    {
        var groups = await store.GetAllRegisteredGroupsAsync(cancellationToken);
        var baseConfig = ContainerExecutionConfig.FromEnvironment(rootPath);

        return groups
            .OrderBy(pair => pair.Value.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(pair => pair.Value.Folder, StringComparer.Ordinal)
            .Select(pair =>
            {
                var group = pair.Value;
                sessions.TryGetValue(group.Folder, out var sessionId);

                var resolvedConfig = baseConfig.ApplyOverrides(ContainerExecutionConfig.ParseOverrides(group.ContainerConfigJson));
                var overrideSource = string.IsNullOrWhiteSpace(group.ContainerConfigJson) ? "default" : "group-override";
                var healthStatus = ResolveAgentRuntimeHealthStatus(group, sessionId);
                var (heartbeatDetails, heartbeatRuntimeSessionId) = ParseHeartbeatDetails(group.LastHeartbeatDetailsJson);
                var configured = !string.IsNullOrWhiteSpace(resolvedConfig.Runtime.Engine)
                    && !string.IsNullOrWhiteSpace(resolvedConfig.Runtime.BotRuntimeImage);

                return new ControlPlaneAgentRuntimeSummary(
                    AgentId: group.AgentId ?? group.Folder,
                    Jid: pair.Key,
                    Name: group.Name,
                    Folder: group.Folder,
                    IsEphemeral: group.IsEphemeral,
                    CurrentRuntimeSessionId: sessionId,
                    Configured: configured,
                    Ready: configured && string.Equals(credentialStatus, "configured", StringComparison.OrdinalIgnoreCase) && IsHealthyRuntimeStatus(healthStatus),
                    HealthStatus: healthStatus,
                    HealthDetails: heartbeatDetails,
                    LastHeartbeatAt: group.LastHeartbeatAt,
                    LastHeartbeatRuntimeSessionId: heartbeatRuntimeSessionId,
                    Engine: resolvedConfig.Runtime.Engine ?? "copilot-sdk",
                    Model: resolvedConfig.Runtime.Model,
                    ReasoningEffort: resolvedConfig.Runtime.ReasoningEffort,
                    BotRuntimeImage: resolvedConfig.Runtime.BotRuntimeImage,
                    CredentialStatus: credentialStatus,
                    AllowedPermissions: resolvedConfig.Runtime.PermissionPolicy.AllowedPermissionKinds(),
                    AllowedAgentTools: resolvedConfig.Runtime.ToolPolicy.NormalizedAllowedToolIds,
                    AllowedChannels: resolvedConfig.Runtime.ChannelPolicy.NormalizedAllowedChannelIds,
                    DefaultTargetJid: resolvedConfig.Runtime.ChannelPolicy.DefaultTargetJid,
                    AllowCrossChannelResponses: resolvedConfig.Runtime.ChannelPolicy.AllowCrossChannelResponses,
                    OverrideSource: overrideSource);
            })
            .ToArray();
    }

    private static string ResolveAgentRuntimeHealthStatus(RegisteredGroup group, string? sessionId)
    {
        if (!string.IsNullOrWhiteSpace(group.LastHeartbeatStatus))
        {
            return group.LastHeartbeatStatus.Trim();
        }

        return string.IsNullOrWhiteSpace(sessionId) ? "inactive" : "no-heartbeat";
    }

    private static bool IsHealthyRuntimeStatus(string? status)
        => status?.Trim().ToLowerInvariant() switch
        {
            "healthy" or "running" or "idle" or "ready" => true,
            _ => false
        };

    private static (string? Details, string? RuntimeSessionId) ParseHeartbeatDetails(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return (null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var details = root.TryGetProperty("details", out var detailsValue) && detailsValue.ValueKind == JsonValueKind.String
                ? detailsValue.GetString()
                : null;
            var runtimeSessionId = root.TryGetProperty("runtimeSessionId", out var runtimeSessionValue) && runtimeSessionValue.ValueKind == JsonValueKind.String
                ? runtimeSessionValue.GetString()
                : null;
            return (details, runtimeSessionId);
        }
        catch
        {
            return (null, null);
        }
    }
}

public sealed class ControlPlaneMutationService(string rootPath)
{
    private static readonly HashSet<string> SupportedTaskStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "active",
        "paused"
    };

    private readonly string rootPath = string.IsNullOrWhiteSpace(rootPath)
        ? Directory.GetCurrentDirectory()
        : rootPath;

    public async Task<ControlPlaneActionResult<ControlPlaneSessionSummary>> ResetSessionAsync(string groupFolder, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(groupFolder))
        {
            return ControlPlaneActionResult<ControlPlaneSessionSummary>.CreateFailure("group-folder is required.");
        }

        var store = await CreateStoreAsync(cancellationToken);
        await store.DeleteSessionAsync(groupFolder, cancellationToken);

        var runtimeSessionDirectory = Path.Combine(rootPath, "data", "sessions", groupFolder);
        if (Directory.Exists(runtimeSessionDirectory))
        {
            Directory.Delete(runtimeSessionDirectory, recursive: true);
        }

        Directory.CreateDirectory(runtimeSessionDirectory);

        var snapshot = await new ControlPlaneStateService(rootPath).GetSessionAsync(groupFolder, cancellationToken);
        return ControlPlaneActionResult<ControlPlaneSessionSummary>.CreateSuccess(snapshot, $"reset runtime session for {groupFolder}");
    }

    public async Task<ControlPlaneActionResult<ControlPlaneTaskSummary>> SetTaskStatusAsync(string taskId, string status, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return ControlPlaneActionResult<ControlPlaneTaskSummary>.CreateFailure("task id is required.");
        }

        if (!SupportedTaskStatuses.Contains(status))
        {
            return ControlPlaneActionResult<ControlPlaneTaskSummary>.CreateFailure($"unsupported task status '{status}'.");
        }

        var store = await CreateStoreAsync(cancellationToken);
        var task = await store.GetTaskByIdAsync(taskId, cancellationToken);
        if (task is null)
        {
            return ControlPlaneActionResult<ControlPlaneTaskSummary>.CreateNotFound($"task '{taskId}' was not found.");
        }

        await store.UpdateTaskAsync(taskId, new TaskUpdate(Status: status.ToLowerInvariant()), cancellationToken);
        var updated = await new ControlPlaneStateService(rootPath).GetTaskAsync(taskId, cancellationToken);
        return ControlPlaneActionResult<ControlPlaneTaskSummary>.CreateSuccess(updated!, $"updated task {taskId} => {status.ToLowerInvariant()}");
    }

    public async Task<ControlPlaneActionResult<ControlPlaneDeletedTaskSummary>> CancelTaskAsync(string taskId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return ControlPlaneActionResult<ControlPlaneDeletedTaskSummary>.CreateFailure("task id is required.");
        }

        var store = await CreateStoreAsync(cancellationToken);
        var task = await store.GetTaskByIdAsync(taskId, cancellationToken);
        if (task is null)
        {
            return ControlPlaneActionResult<ControlPlaneDeletedTaskSummary>.CreateNotFound($"task '{taskId}' was not found.");
        }

        await store.DeleteTaskAsync(taskId, cancellationToken);
        return ControlPlaneActionResult<ControlPlaneDeletedTaskSummary>.CreateSuccess(
            new ControlPlaneDeletedTaskSummary(task.Id, task.GroupFolder, task.Status, DateTimeOffset.UtcNow),
            $"cancelled task {taskId}");
    }

    private async Task<SqliteNetbotStore> CreateStoreAsync(CancellationToken cancellationToken)
    {
        var store = new SqliteNetbotStore(rootPath);
        await store.InitializeAsync(cancellationToken);
        return store;
    }
}

public sealed record ControlPlaneActionResult<T>(bool Success, bool NotFound, string Message, T? Payload)
{
    public static ControlPlaneActionResult<T> CreateFailure(string message) => new(false, false, message, default);

    public static ControlPlaneActionResult<T> CreateNotFound(string message) => new(false, true, message, default);

    public static ControlPlaneActionResult<T> CreateSuccess(T payload, string message) => new(true, false, message, payload);
}

public sealed record ControlPlaneAgentSummary(
    string AgentId,
    string Jid,
    string Name,
    string Folder,
    bool RequiresTrigger,
    string TriggerPattern,
    string? ParentFolder,
    bool IsEphemeral,
    string? AgentSessionId,
    string? CurrentRuntimeSessionId,
    bool AccessKeyConfigured,
    DateTimeOffset? LastHeartbeatAt,
    string? LastHeartbeatStatus,
    string? LastHeartbeatDetailsJson);

public sealed record ControlPlaneSessionSummary(
    string GroupFolder,
    string? PersistedSessionId,
    string RuntimeSessionDirectory,
    bool DirectoryExists,
    int FileCount,
    bool HasArtifacts);

public sealed record ControlPlaneTaskSummary(
    string Id,
    string GroupFolder,
    string ChatJid,
    string Prompt,
    string ScheduleType,
    string ScheduleValue,
    string ContextMode,
    string Status,
    DateTimeOffset? NextRun,
    DateTimeOffset? LastRun,
    DateTimeOffset? LastAttemptedAt,
    string? LastResult,
    string? LastStatus,
    string? LastError,
    int? LastDurationMs,
    int ConsecutiveFailureCount,
    DateTimeOffset? DisabledAt,
    string? LatestRunStatus,
    DateTimeOffset? LatestRunAt);

public sealed record ControlPlaneDeletedTaskSummary(
    string Id,
    string GroupFolder,
    string PreviousStatus,
    DateTimeOffset DeletedAt);

public sealed record ControlPlaneChannelSummary(
    string ChannelId,
    string ChannelName,
    string State,
    int RestartCount,
    string? LastError,
    string? ReportedState,
    DateTimeOffset? ReportedSince,
    DateTimeOffset? LastMessageAt,
    int? ErrorCount);

public sealed record ControlPlaneRuntimeSummary(
    bool Configured,
    bool Ready,
    string Engine,
    string? Model,
    string? ReasoningEffort,
    string? BotRuntimeImage,
    string CredentialMode,
    string CredentialStatus,
    int StoredSessionCount,
    int SessionDirectoryCount,
    DateTimeOffset? NextTaskWake,
    int ActiveTaskCount,
    int DisabledTaskCount,
    IReadOnlyList<ControlPlaneSystemHeartbeatSummary> Heartbeats,
    IReadOnlyList<ControlPlaneAgentRuntimeSummary> AgentRuntimes);

public sealed record ControlPlaneAgentRuntimeSummary(
    string AgentId,
    string Jid,
    string Name,
    string Folder,
    bool IsEphemeral,
    string? CurrentRuntimeSessionId,
    bool Configured,
    bool Ready,
    string HealthStatus,
    string? HealthDetails,
    DateTimeOffset? LastHeartbeatAt,
    string? LastHeartbeatRuntimeSessionId,
    string Engine,
    string? Model,
    string? ReasoningEffort,
    string? BotRuntimeImage,
    string CredentialStatus,
    IReadOnlyList<string> AllowedPermissions,
    IReadOnlyList<string> AllowedAgentTools,
    IReadOnlyList<string> AllowedChannels,
    string? DefaultTargetJid,
    bool AllowCrossChannelResponses,
    string OverrideSource);

public sealed record ControlPlaneSystemHeartbeatSummary(
    string ComponentId,
    string ComponentType,
    string DisplayName,
    string Status,
    string? Detail,
    DateTimeOffset LastSeenAt,
    DateTimeOffset? LastHealthyAt,
    DateTimeOffset? NextExpectedAt,
    string? MetadataJson);

public sealed record ControlPlaneHealthSummary(
    string RootPath,
    ControlPlaneRuntimeSummary Runtime,
    int AgentCount,
    int TaskCount,
    int ChannelCount,
    int DegradedHeartbeatCount,
    IReadOnlyDictionary<string, bool> Directories,
    DateTimeOffset GeneratedAt);