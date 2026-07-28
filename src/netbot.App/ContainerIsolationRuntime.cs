using System.Text.Json;
using System.Threading.Channels;
using netbot.Core.Containers;
using netbot.Core.Errors;
using netbot.Core.Runtime;
using netbot.Infrastructure.Containers;
using netbot.Infrastructure.ControlPlane;
using netbot.Infrastructure.Hosting;
using netbot.Infrastructure.Storage;

namespace netbot.App;

public sealed class ContainerIsolationRuntime : IAgentRuntime
{
    private readonly string rootPath;
    private readonly IAgentRuntime innerRuntime;
    private readonly ILinuxContainerRunner containerRunner;
    private readonly IContainerExecutionConfigResolver configResolver;
    private readonly IContainerImageManager imageManager;
    private readonly IRuntimeSelectionPolicy runtimeSelectionPolicy;
    private readonly string mainGroupFolder;
    private const string BotRuntimeModeEnvVar = "NETBOT_BOT_RUNTIME_MODE";

    public ContainerIsolationRuntime(
        string rootPath,
        IAgentRuntime innerRuntime,
        ILinuxContainerRunner containerRunner,
        IContainerExecutionConfigResolver configResolver,
        IContainerImageManager imageManager,
        IRuntimeSelectionPolicy runtimeSelectionPolicy,
        string mainGroupFolder = "main")
    {
        this.rootPath = rootPath;
        this.innerRuntime = innerRuntime;
        this.containerRunner = containerRunner;
        this.configResolver = configResolver;
        this.imageManager = imageManager;
        this.runtimeSelectionPolicy = runtimeSelectionPolicy;
        this.mainGroupFolder = mainGroupFolder;
    }

    public async Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
    {
        var config = await configResolver.ResolveAsync(request.GroupFolder, cancellationToken);
        var selection = runtimeSelectionPolicy.Select(request, BuildSelectionContext(config));

        if (selection.RunInBotContainer)
        {
            return await RunAgentInContainerAsync(request, config, selection, onStreamEvent: null, cancellationToken);
        }

        await EnforceGroupContainerIsolationAsync(request, config, cancellationToken);
        return await innerRuntime.RunTurnAsync(request, cancellationToken);
    }

    public async IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(
        AgentRunRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var config = await configResolver.ResolveAsync(request.GroupFolder, cancellationToken);
        var selection = runtimeSelectionPolicy.Select(request, BuildSelectionContext(config));

        if (selection.RunInBotContainer)
        {
            var eventChannel = Channel.CreateUnbounded<AgentStreamEvent>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = true,
            });
            var sawTerminalStreamEvent = false;

            var runTask = Task.Run(async () =>
            {
                try
                {
                    var run = await RunAgentInContainerAsync(
                        request,
                        config,
                        selection,
                        streamEvent =>
                        {
                            if (string.Equals(streamEvent.EventType, AgentStreamEventTypes.Result, StringComparison.Ordinal)
                                || string.Equals(streamEvent.EventType, AgentStreamEventTypes.Error, StringComparison.Ordinal))
                            {
                                sawTerminalStreamEvent = true;
                            }

                            eventChannel.Writer.TryWrite(streamEvent);
                        },
                        cancellationToken);

                    if (!sawTerminalStreamEvent)
                    {
                        eventChannel.Writer.TryWrite(new AgentStreamEvent(
                            EventType: run.Succeeded ? AgentStreamEventTypes.Result : AgentStreamEventTypes.Error,
                            Text: run.Succeeded ? run.Result : run.Error,
                            NewSessionId: run.NewSessionId,
                            OccurredAt: DateTimeOffset.UtcNow));
                    }
                    eventChannel.Writer.TryComplete();
                }
                catch (OperationCanceledException)
                {
                    eventChannel.Writer.TryComplete();
                }
                catch (Exception ex)
                {
                    eventChannel.Writer.TryWrite(new AgentStreamEvent(
                        EventType: AgentStreamEventTypes.Error,
                        Text: ex.Message,
                        NewSessionId: request.SessionId,
                        OccurredAt: DateTimeOffset.UtcNow));
                    eventChannel.Writer.TryComplete(ex);
                }
            }, CancellationToken.None);

            await foreach (var streamEvent in eventChannel.Reader.ReadAllAsync(cancellationToken))
            {
                yield return streamEvent;
            }

            await runTask.ConfigureAwait(false);

            yield break;
        }

        await EnforceGroupContainerIsolationAsync(request, config, cancellationToken);
        await foreach (var streamEvent in innerRuntime.StreamTurnAsync(request, cancellationToken))
        {
            yield return streamEvent;
        }
    }

    private async Task<AgentRunResult> RunAgentInContainerAsync(
        AgentRunRequest request,
        ContainerExecutionConfig config,
        RuntimeSelectionDecision selection,
        Action<AgentStreamEvent>? onStreamEvent,
        CancellationToken cancellationToken)
    {
        var bootstrapper = new RuntimeFoldersBootstrapper();
        await bootstrapper.SeedGroupWorkspaceAsync(rootPath, request.GroupFolder, cancellationToken);

        var image = selection.BotRuntimeImage!;
        await imageManager.EnsureImageAvailableAsync(
            image,
            build: null,
            allowPull: config.AutoPull,
            allowBuild: false,
            cancellationToken: cancellationToken);

        string? memoryLimit = null;
        string? cpuLimit = null;
        if (!string.Equals(request.GroupFolder, mainGroupFolder, StringComparison.Ordinal)
            && request.GroupFolder.StartsWith("sub-", StringComparison.Ordinal))
        {
            memoryLimit = Environment.GetEnvironmentVariable("NETBOT_SUBAGENT_MEMORY_LIMIT");
            cpuLimit = Environment.GetEnvironmentVariable("NETBOT_SUBAGENT_CPU_LIMIT");
        }

        var hostGroupPath = Path.Combine(rootPath, "groups", request.GroupFolder);
        var containerGroupPath = $"/workspace/groups/{request.GroupFolder}";
        var hostIpcTasksPath = Path.Combine(rootPath, "data", "ipc", request.GroupFolder, "tasks");
        var hostRuntimeSessionPath = Path.Combine(rootPath, "data", "sessions", request.GroupFolder);
        var containerRuntimeSessionPath = $"/tmp/netbot-runtime-sessions/{request.GroupFolder}";
        var hostSkillsPath = Path.Combine(rootPath, "skills");
        var containerSkillsPath = $"{containerGroupPath}/skills";
        var containerDataDir = containerGroupPath;
        var containerIpcTasksPath = $"{containerGroupPath}/data/ipc/{request.GroupFolder}/tasks";
        var hostStorePath = Path.Combine(rootPath, "store");


        var hostAgentToolsPath = AgentToolMountBuilder.PrepareFilteredToolDirectory(rootPath, request.GroupFolder, config.Runtime.ToolPolicy);
        var routingInfo = await ResolveAgentRoutingInfoAsync(request.GroupFolder, cancellationToken);

        var mountList = new List<ContainerMount>();

        Directory.CreateDirectory(hostGroupPath);
        mountList.Add(new ContainerMount(hostGroupPath, containerGroupPath, ReadOnly: false));

        if (Directory.Exists(hostSkillsPath))
        {
            mountList.Add(new ContainerMount(hostSkillsPath, containerSkillsPath, ReadOnly: true));
        }

        if (Directory.Exists(hostStorePath))
        {
            mountList.Add(new ContainerMount(hostStorePath, "/workspace/store", ReadOnly: true));
        }

        Directory.CreateDirectory(hostIpcTasksPath);
        Directory.CreateDirectory(hostRuntimeSessionPath);

        mountList.Add(new ContainerMount(hostIpcTasksPath, containerIpcTasksPath, ReadOnly: false));
        mountList.Add(new ContainerMount(hostRuntimeSessionPath, containerRuntimeSessionPath, ReadOnly: false));
        mountList.Add(new ContainerMount(hostAgentToolsPath, "/agent-tools", ReadOnly: true));

        IReadOnlyList<ContainerMount>? mounts = mountList.Count > 0 ? mountList : null;

        var environment = new Dictionary<string, string>
        {
            ["NETBOT_DATA_DIR"] = containerDataDir,
            ["NETBOT_GROUP_FOLDER"] = request.GroupFolder,
            ["NETBOT_SKILLS_DIR"] = containerSkillsPath,
            ["NETBOT_RUNTIME_SESSION_DIR"] = containerRuntimeSessionPath,
            ["NETBOT_RUNTIME_ENGINE"] = ToEngineValue(selection.Engine),
            ["NETBOT_RUNTIME_BRIDGE_MODE"] = selection.BridgeMode,
            [BotRuntimeModeEnvVar] = selection.BridgeMode,
            ["NETBOT_RUNTIME_TOOLS_MODE"] = selection.CapabilityModeLabel,
            ["NETBOT_AGENT_ALLOWED_TOOLS"] = string.Join(',', config.Runtime.ToolPolicy.NormalizedAllowedToolIds),
            ["NETBOT_AGENT_ALLOWED_CHANNELS"] = string.Join(',', config.Runtime.ChannelPolicy.NormalizedAllowedChannelIds),
            ["NETBOT_RUNTIME_CHAT_JID"] = request.ChatJid,
            ["NETBOT_AGENT_DEFAULT_TARGET_JID"] = config.Runtime.ChannelPolicy.DefaultTargetJid
                ?? routingInfo.PrimaryJid
                ?? string.Empty,
            ["NETBOT_AGENT_ALLOW_CROSS_CHANNEL"] = config.Runtime.ChannelPolicy.AllowCrossChannelResponses ? "true" : "false",
            ["COPILOT_CLI_PATH"] = Environment.GetEnvironmentVariable("COPILOT_CLI_PATH") ?? "/usr/local/bin/copilot",
        };

        if (!string.IsNullOrWhiteSpace(routingInfo.AgentId))
        {
            environment["NETBOT_RUNTIME_AGENT_ID"] = routingInfo.AgentId;
        }

        if (!string.IsNullOrWhiteSpace(routingInfo.PrimaryJid))
        {
            environment["NETBOT_RUNTIME_PRIMARY_JID"] = routingInfo.PrimaryJid;
        }

        if (!string.IsNullOrWhiteSpace(config.Runtime.Model))
        {
            environment["COPILOT_MODEL"] = config.Runtime.Model;
        }

        if (!string.IsNullOrWhiteSpace(config.Runtime.ReasoningEffort))
        {
            environment["NETBOT_RUNTIME_REASONING_EFFORT"] = config.Runtime.ReasoningEffort;
            environment["COPILOT_REASONING_EFFORT"] = config.Runtime.ReasoningEffort;
        }

        ApplyRuntimePermissionEnvironment(environment, config.Runtime.PermissionPolicy);

        CopyEnvironmentIfPresent(environment, "OPENAI_MODEL");
        CopyContainerCompatibleEnvironmentIfPresent(environment, "OPENAI_BASE_URL");
        CopyEnvironmentIfPresent(environment, "OPENAI_TEMPERATURE");
        CopyEnvironmentIfPresent(environment, "AZURE_OPENAI_ENDPOINT");
        CopyEnvironmentIfPresent(environment, "AZURE_OPENAI_MODEL");
        CopyEnvironmentIfPresent(environment, "AZURE_API_VERSION");
        CopyEnvironmentIfPresent(environment, "ANTHROPIC_BASE_URL");
        CopyEnvironmentIfPresent(environment, "ANTHROPIC_MODEL");
        CopyEnvironmentIfPresent(environment, "COPILOT_MODEL");

        var controlApiBaseUrl = ResolveContainerControlApiBaseUrl();
        if (!string.IsNullOrWhiteSpace(controlApiBaseUrl))
        {
            environment["NETBOT_CONTROL_API_BASE_URL"] = controlApiBaseUrl;
        }

        var secretEnvironment = BuildSecretEnvironment() ?? new Dictionary<string, string>(StringComparer.Ordinal);
        PreferClaudeAuthToken(secretEnvironment, selection.Engine);
        CopyEnvironmentIfPresent(secretEnvironment, "NETBOT_CONTROL_BOOTSTRAP_TOKEN");

        var containerRequest = new LinuxContainerRunRequest(
            Image: image,
            Command: ["/agent-runtime/netbot-bot-runtime"],
            Mounts: mounts,
            Environment: environment,
            SecretEnvironment: secretEnvironment.Count == 0 ? null : secretEnvironment,
            AdditionalAllowedContainerPaths: [containerRuntimeSessionPath, "/workspace/store", "/agent-tools"],
            StandardInput: JsonSerializer.Serialize(request),
            GroupFolder: request.GroupFolder,
            MainGroupFolder: mainGroupFolder,
            ContainerNamespaceRoot: "/workspace/groups",
            Timeout: TimeSpan.FromMinutes(5),
            MemoryLimit: memoryLimit,
            CpuLimit: cpuLimit,
            OnStreamEvent: onStreamEvent is null ? null : streamEvent =>
            {
                if (streamEvent.Type == "stdout"
                    && RuntimeBridgeProtocol.TryParseStreamEvent(streamEvent.Text ?? string.Empty, out var parsedEvent)
                    && parsedEvent is not null)
                {
                    onStreamEvent(parsedEvent);
                }
            });

        var result = await containerRunner.RunAsync(containerRequest, cancellationToken);

        if (result.TimedOut)
        {
            return new AgentRunResult(false, null, request.SessionId,
                $"Bot container execution timed out for group '{request.GroupFolder}'.");
        }

        var parsedResult = RuntimeBridgeProtocol.TryParseFinalResult(result.StandardOutput?.Trim());
        if (parsedResult is not null)
        {
            return parsedResult;
        }

        var stdout = result.StandardOutput?.Trim();
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return new AgentRunResult(false, null, request.SessionId,
                $"Bot container produced no output (exitCode={result.ExitCode}). stderr: {result.StandardError?.Trim()}");
        }

        return new AgentRunResult(false, null, request.SessionId,
            $"Failed to parse bot container bridge output. Output: {stdout[..Math.Min(200, stdout.Length)]}");
    }

    private static void ApplyRuntimePermissionEnvironment(
        IDictionary<string, string> environment,
        RuntimePermissionPolicy policy)
    {
        environment["NETBOT_RUNTIME_ALLOW_READ"] = policy.AllowRead ? "true" : "false";
        environment["NETBOT_RUNTIME_ALLOW_WRITE"] = policy.AllowWrite ? "true" : "false";
        environment["NETBOT_RUNTIME_ALLOW_SHELL"] = policy.AllowShell ? "true" : "false";
        environment["NETBOT_RUNTIME_ALLOW_URL"] = policy.AllowUrl ? "true" : "false";
        environment["NETBOT_RUNTIME_ALLOW_MCP"] = policy.AllowMcp ? "true" : "false";
        environment["NETBOT_RUNTIME_ALLOW_CUSTOM_TOOLS"] = policy.AllowCustomTools ? "true" : "false";
    }

    private static RuntimeSelectionContext BuildSelectionContext(ContainerExecutionConfig config)
    {
        return new RuntimeSelectionContext(
            BotRuntimeImage: config.Runtime.BotRuntimeImage,
            ExplicitEngine: config.Runtime.Engine);
    }

    private static string ToEngineValue(RuntimeEngineKind engine)
    {
        return engine switch
        {
            RuntimeEngineKind.HostFallback => "host",
            RuntimeEngineKind.OpenAiCompat => "openai-compat",
            RuntimeEngineKind.CopilotSdk => "copilot-sdk",
            RuntimeEngineKind.ClaudeCli => "claude-cli",
            _ => "host"
        };
    }

    private static Dictionary<string, string>? BuildSecretEnvironment()
    {
        return RuntimeCredentialResolver.BuildSecretEnvironment();
    }

    private static void PreferClaudeAuthToken(IDictionary<string, string> secretEnvironment, RuntimeEngineKind engine)
    {
        if (engine != RuntimeEngineKind.ClaudeCli)
        {
            return;
        }

        if (!secretEnvironment.ContainsKey("ANTHROPIC_AUTH_TOKEN"))
        {
            return;
        }

        secretEnvironment.Remove("ANTHROPIC_API_KEY");
    }

    private static string? ResolveContainerControlApiBaseUrl()
    {
        var containerOverride = Environment.GetEnvironmentVariable("NETBOT_CONTAINER_CONTROL_API_BASE_URL");
        if (!string.IsNullOrWhiteSpace(containerOverride))
        {
            return containerOverride;
        }

        return Environment.GetEnvironmentVariable("NETBOT_CONTROL_API_BASE_URL");
    }

    private async Task<AgentRoutingInfo> ResolveAgentRoutingInfoAsync(string groupFolder, CancellationToken cancellationToken)
    {
        var store = new SqliteNetbotStore(rootPath);
        await store.InitializeAsync(cancellationToken);
        var groups = await store.GetAllRegisteredGroupsAsync(cancellationToken);
        var registration = groups
            .FirstOrDefault(pair => string.Equals(pair.Value.Folder, groupFolder, StringComparison.Ordinal));

        if (!string.IsNullOrWhiteSpace(registration.Key))
        {
            var agentId = registration.Value.AgentId ?? registration.Value.Folder;
            var routeTarget = (await store.GetRouteBindingsAsync(cancellationToken))
                .Where(binding => binding.Enabled && string.Equals(binding.AgentId, agentId, StringComparison.Ordinal))
                .OrderByDescending(binding => binding.Priority)
                .ThenBy(binding => binding.BindingId, StringComparer.Ordinal)
                .Select(binding => binding.ChatJid)
                .FirstOrDefault();

            return new AgentRoutingInfo(
                agentId,
                routeTarget ?? registration.Key);
        }

        return new AgentRoutingInfo(groupFolder, null);
    }

    private sealed record AgentRoutingInfo(string AgentId, string? PrimaryJid);

    private static void CopyEnvironmentIfPresent(IDictionary<string, string> target, string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (!string.IsNullOrWhiteSpace(value))
        {
            target[name] = value;
        }
    }

    private static void CopyContainerCompatibleEnvironmentIfPresent(IDictionary<string, string> target, string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        target[name] = ResolveContainerCompatibleUrl(value);
    }

    private static string ResolveContainerCompatibleUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return value;
        }

        if (!string.Equals(uri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        var overrideValue = Environment.GetEnvironmentVariable("NETBOT_CONTAINER_OPENAI_BASE_URL");
        if (!string.IsNullOrWhiteSpace(overrideValue))
        {
            return overrideValue;
        }

        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()))
        {
            return value;
        }

        var builder = new UriBuilder(uri)
        {
            Host = "host.docker.internal",
        };

        return builder.Uri.ToString().TrimEnd('/');
    }

    private async Task EnforceGroupContainerIsolationAsync(
        AgentRunRequest request,
        ContainerExecutionConfig config,
        CancellationToken cancellationToken)
    {
        if (config.GuardMode == ContainerGuardMode.Off)
        {
            return;
        }

        var image = config.GuardImage;
        if (string.IsNullOrWhiteSpace(image))
        {
            throw new NetbotException(
                NetbotErrorCode.RuntimeUnavailable,
                "NETBOT_CONTAINER_IMAGE is required to enforce container-isolated execution.");
        }

        await imageManager.EnsureImageAvailableAsync(
            image,
            build: null,
            allowPull: config.AutoPull,
            allowBuild: false,
            cancellationToken: cancellationToken);

        var hostGroupPath = Path.Combine(rootPath, "groups", request.GroupFolder);
        if (!Directory.Exists(hostGroupPath))
        {
            throw new NetbotException(
                NetbotErrorCode.InvalidRequest,
                $"Group folder does not exist: {hostGroupPath}");
        }

        var guardContainerPath = $"/groups/{request.GroupFolder}";
        string? memoryLimit = null;
        string? cpuLimit = null;
        if (!string.Equals(request.GroupFolder, mainGroupFolder, StringComparison.Ordinal)
            && request.GroupFolder.StartsWith("sub-", StringComparison.Ordinal))
        {
            memoryLimit = Environment.GetEnvironmentVariable("NETBOT_SUBAGENT_MEMORY_LIMIT");
            cpuLimit = Environment.GetEnvironmentVariable("NETBOT_SUBAGENT_CPU_LIMIT");
        }

        var guardRequest = new LinuxContainerRunRequest(
            Image: image,
            Command:
            [
                "sh",
                "-lc",
                $"test -d {guardContainerPath} && printf ok"
            ],
            Mounts:
            [
                new ContainerMount(hostGroupPath, guardContainerPath, ReadOnly: true)
            ],
            GroupFolder: request.GroupFolder,
            MainGroupFolder: mainGroupFolder,
            ContainerNamespaceRoot: "/groups",
            Timeout: TimeSpan.FromSeconds(30),
            MemoryLimit: memoryLimit,
            CpuLimit: cpuLimit);

        var result = await containerRunner.RunAsync(guardRequest, cancellationToken);
        if (result.TimedOut || result.ExitCode != 0)
        {
            throw new NetbotException(
                NetbotErrorCode.PolicyViolation,
                $"Container isolation guard failed for group '{request.GroupFolder}' (exitCode={result.ExitCode}, timedOut={result.TimedOut}).");
        }
    }
}