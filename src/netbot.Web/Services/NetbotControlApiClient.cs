using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Runtime.CompilerServices;

namespace netbot.Web.Services;

internal sealed class NetbotControlApiClient(IHttpClientFactory httpClientFactory, ControlApiTokenProvider tokenProvider)
{
    public string ApiBaseUrl => tokenProvider.ApiBaseUrl;

    public bool HasBootstrapToken => tokenProvider.HasBootstrapToken;

    public void SetBootstrapToken(string bootstrapToken) => tokenProvider.SetBootstrapToken(bootstrapToken);

    public void ClearBootstrapToken() => tokenProvider.ClearBootstrapToken();

    public Task<SetupStatusSummary?> GetSetupStatusAsync(CancellationToken cancellationToken = default)
        => GetAnonymousAsync<SetupStatusSummary>("api/setup/status", cancellationToken);

    public Task<ControlActionResponse<BootstrappedAdminSummary>?> BootstrapAdminAsync(BootstrapAdminRequest request, CancellationToken cancellationToken = default)
        => PostAnonymousAsync<BootstrapAdminRequest, ControlActionResponse<BootstrappedAdminSummary>>("api/setup/bootstrap-admin", request, cancellationToken);

    public Task<TokenExchangeResponse?> ExchangeTokenAsync(string bootstrapToken, CancellationToken cancellationToken = default)
        => PostAnonymousAsync<TokenExchangeRequest, TokenExchangeResponse>("api/auth/token", new TokenExchangeRequest(bootstrapToken), cancellationToken);

    public Task<HealthSummary?> GetHealthAsync(CancellationToken cancellationToken = default)
        => GetAsync<HealthSummary>("api/health", cancellationToken);

    public Task<RuntimeSummary?> GetRuntimeAsync(CancellationToken cancellationToken = default)
        => GetAsync<RuntimeSummary>("api/runtime", cancellationToken);

    public async Task<IReadOnlyList<AgentSummary>> GetAgentsAsync(CancellationToken cancellationToken = default)
        => await GetAsync<List<AgentSummary>>("api/agents", cancellationToken) ?? [];

    public async Task<IReadOnlyList<SessionSummary>> GetSessionsAsync(CancellationToken cancellationToken = default)
        => await GetAsync<List<SessionSummary>>("api/sessions", cancellationToken) ?? [];

    public async Task<IReadOnlyList<TaskSummary>> GetTasksAsync(CancellationToken cancellationToken = default)
        => await GetAsync<List<TaskSummary>>("api/tasks", cancellationToken) ?? [];

    public async Task<IReadOnlyList<ChannelSummary>> GetChannelsAsync(CancellationToken cancellationToken = default)
        => await GetAsync<List<ChannelSummary>>("api/channels", cancellationToken) ?? [];

    public Task<ControlActionResponse<RotatedAdminTokenSummary>?> RotateBootstrapTokenAsync(string? newBootstrapToken, CancellationToken cancellationToken = default)
        => PostJsonAsync<RotateAdminBootstrapTokenRequest, ControlActionResponse<RotatedAdminTokenSummary>>("api/admin/bootstrap-token/rotate", new RotateAdminBootstrapTokenRequest(newBootstrapToken), cancellationToken);

    public Task<OperatorProfileSummary?> GetOperatorProfileAsync(CancellationToken cancellationToken = default)
        => GetAsync<OperatorProfileSummary>("api/admin/me", cancellationToken);

    public Task<ControlActionResponse<AgentAccessKeySummary>?> IssueAgentAccessKeyAsync(string agentId, CancellationToken cancellationToken = default)
        => PostAsync<ControlActionResponse<AgentAccessKeySummary>>($"api/agents/{Uri.EscapeDataString(agentId)}/access-key", cancellationToken);

    public Task<ControlActionResponse<AgentAccessKeyRevocationSummary>?> RevokeAgentAccessKeyAsync(string agentId, CancellationToken cancellationToken = default)
        => PostAsync<ControlActionResponse<AgentAccessKeyRevocationSummary>>($"api/agents/{Uri.EscapeDataString(agentId)}/access-key/revoke", cancellationToken);

    public Task<AgentConfigSummary?> GetAgentConfigAsync(string agentId, CancellationToken cancellationToken = default)
        => GetAsync<AgentConfigSummary>($"api/agents/{Uri.EscapeDataString(agentId)}/config", cancellationToken);

    public Task<ControlActionResponse<AgentConfigSummary>?> UpdateAgentConfigAsync(string agentId, AgentRuntimeConfigUpdateRequest request, CancellationToken cancellationToken = default)
        => PostJsonAsync<AgentRuntimeConfigUpdateRequest, ControlActionResponse<AgentConfigSummary>>($"api/agents/{Uri.EscapeDataString(agentId)}/config", request, cancellationToken);

    public Task<ControlActionResponse<SessionSummary>?> ResetSessionAsync(string groupFolder, CancellationToken cancellationToken = default)
        => PostAsync<ControlActionResponse<SessionSummary>>($"api/sessions/{Uri.EscapeDataString(groupFolder)}/reset", cancellationToken);

    public Task<AgentSessionChatSnapshot?> GetSessionChatAsync(string groupFolder, CancellationToken cancellationToken = default)
        => GetAsync<AgentSessionChatSnapshot>($"api/sessions/{Uri.EscapeDataString(groupFolder)}/chat", cancellationToken);

    public Task<AgentSessionChatTurnResult?> SendSessionChatAsync(string groupFolder, SessionChatTurnRequest request, CancellationToken cancellationToken = default)
        => PostJsonAsync<SessionChatTurnRequest, AgentSessionChatTurnResult>($"api/sessions/{Uri.EscapeDataString(groupFolder)}/chat", request, cancellationToken);

    public async IAsyncEnumerable<SessionChatStreamEnvelope> StreamSessionChatAsync(
        string groupFolder,
        SessionChatTurnRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var client = httpClientFactory.CreateClient();
        client.BaseAddress = new Uri(tokenProvider.ApiBaseUrl);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await tokenProvider.GetAccessTokenAsync(cancellationToken));

        using var message = new HttpRequestMessage(HttpMethod.Post, $"api/sessions/{Uri.EscapeDataString(groupFolder)}/chat/stream")
        {
            Content = JsonContent.Create(request)
        };

        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);

        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                yield break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var envelope = JsonSerializer.Deserialize<SessionChatStreamEnvelope>(line, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            });

            if (envelope is not null)
            {
                yield return envelope;
            }
        }
    }

    public Task<ControlActionResponse<TaskSummary>?> PauseTaskAsync(string taskId, CancellationToken cancellationToken = default)
        => PostAsync<ControlActionResponse<TaskSummary>>($"api/tasks/{Uri.EscapeDataString(taskId)}/pause", cancellationToken);

    public Task<ControlActionResponse<TaskSummary>?> ResumeTaskAsync(string taskId, CancellationToken cancellationToken = default)
        => PostAsync<ControlActionResponse<TaskSummary>>($"api/tasks/{Uri.EscapeDataString(taskId)}/resume", cancellationToken);

    public Task<ControlActionResponse<DeletedTaskSummary>?> CancelTaskAsync(string taskId, CancellationToken cancellationToken = default)
        => PostAsync<ControlActionResponse<DeletedTaskSummary>>($"api/tasks/{Uri.EscapeDataString(taskId)}/cancel", cancellationToken);

    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken, bool includeBearer = true)
    {
        var client = httpClientFactory.CreateClient();
        client.BaseAddress = new Uri(tokenProvider.ApiBaseUrl);
        if (includeBearer)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await tokenProvider.GetAccessTokenAsync(cancellationToken));
        }
        return await client.GetFromJsonAsync<T>(path, cancellationToken);
    }

    private async Task<T?> PostAsync<T>(string path, CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient();
        client.BaseAddress = new Uri(tokenProvider.ApiBaseUrl);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await tokenProvider.GetAccessTokenAsync(cancellationToken));
        using var response = await client.PostAsync(path, content: null, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken);
    }

    private async Task<TResponse?> PostJsonAsync<TRequest, TResponse>(string path, TRequest request, CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient();
        client.BaseAddress = new Uri(tokenProvider.ApiBaseUrl);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await tokenProvider.GetAccessTokenAsync(cancellationToken));
        using var response = await client.PostAsJsonAsync(path, request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TResponse>(cancellationToken: cancellationToken);
    }

    private async Task<T?> GetAnonymousAsync<T>(string path, CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient();
        client.BaseAddress = new Uri(tokenProvider.ApiBaseUrl);
        return await client.GetFromJsonAsync<T>(path, cancellationToken);
    }

    private async Task<TResponse?> PostAnonymousAsync<TRequest, TResponse>(string path, TRequest request, CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient();
        client.BaseAddress = new Uri(tokenProvider.ApiBaseUrl);
        using var response = await client.PostAsJsonAsync(path, request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TResponse>(cancellationToken: cancellationToken);
    }
}

internal sealed record SetupStatusSummary(bool NeedsBootstrap, int AdminCount, bool InstallBootstrapConfigured);

internal sealed record BootstrapAdminRequest(string InstallToken, string? DisplayName, string? BootstrapToken);

internal sealed record BootstrappedAdminSummary(string AdminId, string DisplayName, string BootstrapToken, DateTimeOffset CreatedAt);

internal sealed record RotateAdminBootstrapTokenRequest(string? NewBootstrapToken);

internal sealed record RotatedAdminTokenSummary(string AdminId, string DisplayName, string BootstrapToken, DateTimeOffset RotatedAt);

internal sealed record OperatorProfileSummary(string AdminId, string DisplayName, bool Persisted, DateTimeOffset? CreatedAt, DateTimeOffset? LastLoginAt);

internal sealed record AgentAccessKeySummary(string AgentId, string AgentName, string AccessKey, DateTimeOffset IssuedAt);

internal sealed record AgentAccessKeyRevocationSummary(string AgentId, string AgentName, DateTimeOffset RevokedAt);

internal sealed record AgentSummary(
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

internal sealed record AgentConfigSummary(
    string AgentId,
    string Jid,
    string Name,
    string Folder,
    string? ParentFolder,
    bool IsEphemeral,
    string TriggerPattern,
    bool RequiresTrigger,
    string? CurrentRuntimeSessionId,
    AgentRuntimeConfigSummary Runtime,
    DateTimeOffset GeneratedAt);

internal sealed record AgentRuntimeConfigSummary(
    string Engine,
    string? Model,
    string? ReasoningEffort,
    string? BotRuntimeImage,
    string CredentialStatus,
    IReadOnlyList<string> AllowedPermissions,
    IReadOnlyList<string> AllowedAgentTools,
    IReadOnlyList<AgentToolSummary> AvailableAgentTools,
    IReadOnlyList<string> AllowedChannels,
    string? DefaultTargetJid,
    bool AllowCrossChannelResponses,
    string OverrideSource);

internal sealed record AgentToolSummary(
    string Id,
    string DisplayName,
    string Description,
    bool SupportsSubAgents,
    bool SupportsTaskScheduling);

internal sealed record AgentRuntimeConfigUpdateRequest(
    string? Engine,
    string? Model,
    string? ReasoningEffort,
    string? BotRuntimeImage,
    IReadOnlyList<string> AllowedPermissions,
    IReadOnlyList<string> AllowedAgentTools,
    IReadOnlyList<string> AllowedChannels,
    string? DefaultTargetJid,
    bool AllowCrossChannelResponses);

internal sealed record SessionSummary(
    string GroupFolder,
    string? PersistedSessionId,
    string RuntimeSessionDirectory,
    bool DirectoryExists,
    int FileCount,
    bool HasArtifacts);

internal sealed record SessionChatTurnRequest(string Message, bool StartNewSession);

internal sealed record AgentSessionChatSnapshot(
    string GroupFolder,
    string AgentId,
    string AgentName,
    string? PersistedSessionId,
    IReadOnlyList<AgentSessionChatMessage> Transcript);

internal sealed record AgentSessionChatTurnResult(
    string GroupFolder,
    string AgentId,
    string AgentName,
    string? PreviousSessionId,
    string? PersistedSessionId,
    bool StartedNewSession,
    bool RetriedWithFreshSession,
    bool Succeeded,
    string? Result,
    string? Error,
    IReadOnlyList<AgentSessionChatMessage> Transcript);

internal sealed record AgentSessionChatMessage(
    string Sender,
    string Content,
    DateTimeOffset Timestamp,
    bool IsOperator,
    bool IsAgent);

internal sealed record AgentSessionChatEvent(
    string EventType,
    string? Text,
    string? NewSessionId,
    DateTimeOffset OccurredAt);

internal sealed record SessionChatStreamEnvelope(
    string Kind,
    AgentSessionChatEvent? Event,
    AgentSessionChatTurnResult? Result);

internal sealed record TaskSummary(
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

internal sealed record DeletedTaskSummary(
    string Id,
    string GroupFolder,
    string PreviousStatus,
    DateTimeOffset DeletedAt);

internal sealed record ChannelSummary(
    string ChannelId,
    string ChannelName,
    string State,
    int RestartCount,
    string? LastError,
    string? ReportedState,
    DateTimeOffset? ReportedSince,
    DateTimeOffset? LastMessageAt,
    int? ErrorCount);

internal sealed record RuntimeSummary(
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
    IReadOnlyList<SystemHeartbeatSummary> Heartbeats,
    IReadOnlyList<AgentRuntimeSummary> AgentRuntimes);

internal sealed record AgentRuntimeSummary(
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

internal sealed record SystemHeartbeatSummary(
    string ComponentId,
    string ComponentType,
    string DisplayName,
    string Status,
    string? Detail,
    DateTimeOffset LastSeenAt,
    DateTimeOffset? LastHealthyAt,
    DateTimeOffset? NextExpectedAt,
    string? MetadataJson);

internal sealed record HealthSummary(
    string RootPath,
    RuntimeSummary Runtime,
    int AgentCount,
    int TaskCount,
    int ChannelCount,
    int DegradedHeartbeatCount,
    IReadOnlyDictionary<string, bool> Directories,
    DateTimeOffset GeneratedAt);

internal sealed record ControlActionResponse<T>(bool Success, bool NotFound, string Message, T? Payload);