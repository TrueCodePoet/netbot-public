using System.Security;
using netbot.Core.Channels;
using netbot.Core.Runtime;
using netbot.Core.Skills;
using netbot.Core.Storage;
using netbot.Infrastructure.Containers;
using netbot.Infrastructure.Hosting;
using netbot.Infrastructure.Prompts;
using netbot.Infrastructure.Runtime;
using netbot.Infrastructure.Skills;
using netbot.Infrastructure.Storage;
using netbot.Infrastructure.Workspace;
using System.Runtime.CompilerServices;

namespace netbot.App;

public sealed class RuntimeSessionChatService(string rootPath)
{
    private const string ControlChatPrefix = "control-session";
    private const string MissingSessionErrorPrefix = "Session not found:";

    private readonly string rootPath = string.IsNullOrWhiteSpace(rootPath)
        ? Directory.GetCurrentDirectory()
        : rootPath;

    public async Task<AgentSessionChatSnapshot?> GetChatAsync(string groupFolder, int limit = 100, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(groupFolder))
        {
            return null;
        }

        var store = await CreateStoreAsync(cancellationToken);
        var registration = await ResolveGroupAsync(store, groupFolder, cancellationToken);
        if (registration is null)
        {
            return null;
        }

        var sessions = await store.GetAllSessionsAsync(cancellationToken);
        sessions.TryGetValue(groupFolder, out var persistedSessionId);

        var transcript = await ReadTranscriptAsync(store, groupFolder, limit, cancellationToken);
        return new AgentSessionChatSnapshot(
            GroupFolder: groupFolder,
            AgentId: registration.AgentId ?? registration.Folder,
            AgentName: registration.Name,
            PersistedSessionId: persistedSessionId,
            Transcript: transcript);
    }

    public async Task<AgentSessionChatTurnResult?> SendChatAsync(
        string groupFolder,
        string message,
        bool startNewSession,
        CancellationToken cancellationToken = default)
        => await RunChatAsync(groupFolder, message, startNewSession, onEvent: null, cancellationToken);

    public async Task<AgentSessionChatTurnResult?> StreamChatAsync(
        string groupFolder,
        string message,
        bool startNewSession,
        Func<AgentSessionChatEvent, ValueTask>? onEvent,
        CancellationToken cancellationToken = default)
        => await RunChatAsync(groupFolder, message, startNewSession, onEvent, cancellationToken);

    private async Task<AgentSessionChatTurnResult?> RunChatAsync(
        string groupFolder,
        string message,
        bool startNewSession,
        Func<AgentSessionChatEvent, ValueTask>? onEvent,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(groupFolder))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            throw new InvalidOperationException("message is required.");
        }

        var store = await CreateStoreAsync(cancellationToken);
        var registration = await ResolveGroupAsync(store, groupFolder, cancellationToken);
        if (registration is null)
        {
            return null;
        }

        await EnsureGroupRuntimeFoldersAsync(groupFolder, cancellationToken);

        var sessions = await store.GetAllSessionsAsync(cancellationToken);
        sessions.TryGetValue(groupFolder, out var storedSessionId);
        var effectiveSessionId = startNewSession ? null : storedSessionId;
        var controlChatJid = BuildControlChatJid(groupFolder);
        var operatorMessage = new NewMessage(
            Id: Guid.NewGuid().ToString("N"),
            ChatJid: controlChatJid,
            Sender: "operator",
            SenderName: "Operator",
            Content: message.Trim(),
            Timestamp: DateTimeOffset.UtcNow,
            IsFromMe: false,
            IsBotMessage: false);

        var configResolver = new ContainerExecutionConfigResolver(rootPath, store);
        var skillExecutionEngine = CreateSkillExecutionEngine(configResolver);
        var runtime = CreateRuntime(skillExecutionEngine, configResolver);
        var skillPromptAugmentor = new AutoSkillPromptAugmentor(rootPath);
        var workspaceContextLoader = new WorkspaceContextLoader(rootPath);
        var runtimeCapabilityProfileResolver = new RuntimeCapabilityProfileResolver(configResolver);

        var workspaceContext = await workspaceContextLoader.LoadAsync(groupFolder, isScheduledTask: false, isSubAgent: false, cancellationToken);
        var skillManifest = await skillPromptAugmentor.GetSkillManifestAsync(groupFolder, cancellationToken);
        var capabilityProfile = await runtimeCapabilityProfileResolver.ResolveAsync(groupFolder, cancellationToken);
        var workspacePreamble = WorkspacePromptComposer.BuildWorkspacePreamble(
            workspaceContext,
            groupFolder,
            controlChatJid,
            capabilityProfile,
            skillManifest);

        var prompt = BuildPrompt([operatorMessage]);
        prompt = await skillPromptAugmentor.AugmentPromptAsync(prompt, operatorMessage.Content, groupFolder, cancellationToken);

        var execution = await ExecuteChatTurnAsync(runtime, groupFolder, controlChatJid, prompt, effectiveSessionId, workspacePreamble, onEvent, cancellationToken);
        var retriedWithFreshSession = false;

        if (!startNewSession && !string.IsNullOrWhiteSpace(storedSessionId) && IsMissingSessionError(execution.Error))
        {
            retriedWithFreshSession = true;
            await store.DeleteSessionAsync(groupFolder, cancellationToken);
            execution = await ExecuteChatTurnAsync(runtime, groupFolder, controlChatJid, prompt, sessionId: null, workspacePreamble, onEvent, cancellationToken);
        }

        await store.StoreMessageAsync(operatorMessage, cancellationToken);

        var resolvedSessionId = execution.NewSessionId ?? effectiveSessionId;
        if (!string.IsNullOrWhiteSpace(execution.NewSessionId))
        {
            await store.SetSessionAsync(groupFolder, execution.NewSessionId!, cancellationToken);
        }
        else if (retriedWithFreshSession)
        {
            resolvedSessionId = null;
        }

        if (!string.IsNullOrWhiteSpace(execution.Result))
        {
            await store.StoreMessageAsync(
                new NewMessage(
                    Id: Guid.NewGuid().ToString("N"),
                    ChatJid: controlChatJid,
                    Sender: registration.AgentId ?? registration.Folder,
                    SenderName: registration.Name,
                    Content: execution.Result,
                    Timestamp: DateTimeOffset.UtcNow,
                    IsFromMe: true,
                    IsBotMessage: true),
                cancellationToken);
        }

        var transcript = await ReadTranscriptAsync(store, groupFolder, 100, cancellationToken);
        return new AgentSessionChatTurnResult(
            GroupFolder: groupFolder,
            AgentId: registration.AgentId ?? registration.Folder,
            AgentName: registration.Name,
            PreviousSessionId: storedSessionId,
            PersistedSessionId: resolvedSessionId,
            StartedNewSession: startNewSession,
            RetriedWithFreshSession: retriedWithFreshSession,
            Succeeded: execution.Succeeded,
            Result: execution.Result,
            Error: execution.Error,
            Transcript: transcript);
    }

    private static async Task<RuntimeTurnExecutionResult> ExecuteChatTurnAsync(
        IAgentRuntime runtime,
        string groupFolder,
        string controlChatJid,
        string prompt,
        string? sessionId,
        string? systemPrompt,
        Func<AgentSessionChatEvent, ValueTask>? onEvent,
        CancellationToken cancellationToken)
    {
        return await RuntimeTurnExecutor.ExecuteAsync(
            runtime,
            new AgentRunRequest(
                GroupFolder: groupFolder,
                ChatJid: controlChatJid,
                Prompt: prompt,
                SessionId: sessionId,
                IsScheduledTask: false,
                CorrelationId: $"control-chat-{groupFolder}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                SystemPrompt: systemPrompt),
            onEvent: onEvent is null
                ? null
                : streamEvent => onEvent(new AgentSessionChatEvent(
                    streamEvent.EventType,
                    streamEvent.Text,
                    streamEvent.NewSessionId,
                    streamEvent.OccurredAt)),
            cancellationToken: cancellationToken);
    }

    private async Task<SqliteNetbotStore> CreateStoreAsync(CancellationToken cancellationToken)
    {
        var store = new SqliteNetbotStore(rootPath);
        await store.InitializeAsync(cancellationToken);
        return store;
    }

    private async Task<RegisteredGroup?> ResolveGroupAsync(INetbotStore store, string groupFolder, CancellationToken cancellationToken)
    {
        var groups = await store.GetAllRegisteredGroupsAsync(cancellationToken);
        return groups.Values.FirstOrDefault(group => string.Equals(group.Folder, groupFolder, StringComparison.Ordinal));
    }

    private async Task<IReadOnlyList<AgentSessionChatMessage>> ReadTranscriptAsync(
        INetbotStore store,
        string groupFolder,
        int limit,
        CancellationToken cancellationToken)
    {
        var messages = await store.GetChatMessagesAsync(BuildControlChatJid(groupFolder), limit, cancellationToken);
        return [.. messages.Select(static message => new AgentSessionChatMessage(
            Sender: string.IsNullOrWhiteSpace(message.SenderName) ? message.Sender : message.SenderName,
            Content: message.Content,
            Timestamp: message.Timestamp,
            IsOperator: !message.IsBotMessage,
            IsAgent: message.IsBotMessage))];
    }

    private static string BuildControlChatJid(string groupFolder) => $"{ControlChatPrefix}:{groupFolder}";

    private static bool IsMissingSessionError(string? error)
        => !string.IsNullOrWhiteSpace(error)
            && error.Contains(MissingSessionErrorPrefix, StringComparison.OrdinalIgnoreCase);

    private async Task EnsureGroupRuntimeFoldersAsync(string groupFolder, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.Combine(rootPath, "groups", groupFolder));
        Directory.CreateDirectory(Path.Combine(rootPath, "data", "sessions", groupFolder));
        Directory.CreateDirectory(Path.Combine(rootPath, "data", "ipc", groupFolder, "messages"));
        Directory.CreateDirectory(Path.Combine(rootPath, "data", "ipc", groupFolder, "tasks"));
        Directory.CreateDirectory(Path.Combine(rootPath, "data", "ipc", groupFolder, "input"));

        var bootstrapper = new RuntimeFoldersBootstrapper();
        await bootstrapper.SeedGroupWorkspaceAsync(rootPath, groupFolder, cancellationToken);
    }

    private IAgentRuntime CreateRuntime(
        ISkillExecutionEngine skillExecutionEngine,
        IContainerExecutionConfigResolver configResolver)
    {
        IAgentRuntime runtime = new OpenAiCompatibleHostRuntime(rootPath);
        var hostMountPolicy = IsContainerGuardEnabled()
            ? new HostMountAllowlistPolicy(HostMountAllowlistPolicy.GetDefaultPath())
            : null;
        var processRunner = new ProcessContainerRunner(hostMountPolicy);
        var linuxRunner = new LinuxContainerRunner(processRunner);
        var imageManager = new ContainerImageManager();
        var runtimeSelectionPolicy = new DeterministicRuntimeSelectionPolicy();
        runtime = new ContainerIsolationRuntime(rootPath, runtime, linuxRunner, configResolver, imageManager, runtimeSelectionPolicy);
        runtime = new SkillExecutionRuntimeDecorator(rootPath, runtime, skillExecutionEngine);
        return runtime;
    }

    private ISkillExecutionEngine CreateSkillExecutionEngine(IContainerExecutionConfigResolver configResolver)
    {
        var runtimes = new ISkillScriptRuntime[]
        {
            new DotNetSkillScriptRuntime(),
            new PythonSkillScriptRuntime(),
            new TypeScriptSkillScriptRuntime()
        };

        var hostEngine = new SkillExecutionEngine(runtimes);
        var hostMountPolicy = IsRunningInsideBotContainer()
            ? null
            : new HostMountAllowlistPolicy(HostMountAllowlistPolicy.GetDefaultPath());
        var processRunner = new ProcessContainerRunner(hostMountPolicy);
        var linuxRunner = new LinuxContainerRunner(processRunner);
        var imageManager = new ContainerImageManager();
        var containerEngine = new ContainerizedSkillExecutionEngine(linuxRunner, imageManager);
        return new ConfigurableSkillExecutionEngine(hostEngine, containerEngine, configResolver);
    }

    private static bool IsRunningInsideBotContainer()
    {
        var value = Environment.GetEnvironmentVariable("NETBOT_BOT_CONTAINERIZED");
        return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsContainerGuardEnabled()
    {
        var mode = Environment.GetEnvironmentVariable("NETBOT_CONTAINER_GUARD_MODE");
        return !string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildPrompt(IEnumerable<NewMessage> messages)
    {
        var lines = messages.Select(message =>
        {
            var senderName = string.IsNullOrWhiteSpace(message.SenderName)
                ? (string.IsNullOrWhiteSpace(message.Sender) ? "unknown" : message.Sender)
                : message.SenderName;

            return $"<message sender=\"{EscapeXml(senderName)}\" time=\"{message.Timestamp:O}\">{EscapeXml(message.Content ?? string.Empty)}</message>";
        });

        var messagesBlock = $"<messages>{Environment.NewLine}{string.Join(Environment.NewLine, lines)}{Environment.NewLine}</messages>";
        return messagesBlock;
    }

    private static string EscapeXml(string value) => SecurityElement.Escape(value) ?? string.Empty;
}

public sealed record AgentSessionChatSnapshot(
    string GroupFolder,
    string AgentId,
    string AgentName,
    string? PersistedSessionId,
    IReadOnlyList<AgentSessionChatMessage> Transcript);

public sealed record AgentSessionChatTurnResult(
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

public sealed record AgentSessionChatMessage(
    string Sender,
    string Content,
    DateTimeOffset Timestamp,
    bool IsOperator,
    bool IsAgent);

public sealed record AgentSessionChatEvent(
    string EventType,
    string? Text,
    string? NewSessionId,
    DateTimeOffset OccurredAt);