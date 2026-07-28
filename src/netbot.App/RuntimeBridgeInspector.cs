using System.Text.Json;
using netbot.Core.Containers;
using netbot.Core.Runtime;
using netbot.Infrastructure.Containers;

namespace netbot.App;

internal sealed class RuntimeBridgeInspector(
    string rootPath,
    ILinuxContainerRunner containerRunner,
    IContainerImageManager imageManager,
    string mainGroupFolder = "main")
{
    public async Task<RuntimeBridgeInspectionResult?> InspectAsync(
        string groupFolder,
        ContainerExecutionConfig config,
        RuntimeSelectionDecision selection,
        CancellationToken cancellationToken = default)
    {
        if (!selection.RunInBotContainer || string.IsNullOrWhiteSpace(selection.BotRuntimeImage))
        {
            return null;
        }

        var isMainGroup = string.Equals(groupFolder, mainGroupFolder, StringComparison.Ordinal);
        var hostGroupPath = Path.Combine(rootPath, "groups", groupFolder);
        var containerGroupPath = $"/workspace/groups/{groupFolder}";
        var hostRuntimeSessionPath = Path.Combine(rootPath, "data", "sessions", groupFolder);
        var containerRuntimeSessionPath = $"/tmp/netbot-runtime-sessions/{groupFolder}";
        var hostSkillsPath = Path.Combine(rootPath, "skills");
        var hostStorePath = Path.Combine(rootPath, "store");
        var containerSkillsPath = isMainGroup ? "/workspace/skills" : $"{containerGroupPath}/skills";
        var containerDataDir = isMainGroup ? "/workspace" : containerGroupPath;
        var hostAgentToolsPath = AgentToolMountBuilder.PrepareFilteredToolDirectory(rootPath, groupFolder, config.Runtime.ToolPolicy);
        var fallbackProfile = RuntimeCapabilityProfileFactory.Build(
            config.Runtime.Engine,
            config.Runtime.PermissionPolicy,
            config.Runtime.ToolPolicy,
            config.Runtime.ChannelPolicy);

        try
        {
            await imageManager.EnsureImageAvailableAsync(
                selection.BotRuntimeImage,
                build: null,
                allowPull: config.AutoPull,
                allowBuild: false,
                cancellationToken: cancellationToken);

            Directory.CreateDirectory(hostRuntimeSessionPath);

            var mounts = new List<ContainerMount>();
            if (isMainGroup)
            {
                var hostGroupsRoot = Path.Combine(rootPath, "groups");
                if (Directory.Exists(hostGroupsRoot))
                {
                    mounts.Add(new ContainerMount(hostGroupsRoot, "/workspace/groups", ReadOnly: true));
                }
            }

            if (Directory.Exists(hostGroupPath))
            {
                mounts.Add(new ContainerMount(hostGroupPath, containerGroupPath, ReadOnly: true));
            }

            if (Directory.Exists(hostSkillsPath))
            {
                mounts.Add(new ContainerMount(hostSkillsPath, containerSkillsPath, ReadOnly: true));
            }

            if (Directory.Exists(hostStorePath))
            {
                mounts.Add(new ContainerMount(hostStorePath, "/workspace/store", ReadOnly: true));
            }

            mounts.Add(new ContainerMount(hostRuntimeSessionPath, containerRuntimeSessionPath, ReadOnly: false));
            mounts.Add(new ContainerMount(hostAgentToolsPath, "/agent-tools", ReadOnly: true));

            var environment = new Dictionary<string, string>
            {
                ["NETBOT_DATA_DIR"] = containerDataDir,
                ["NETBOT_GROUP_FOLDER"] = groupFolder,
                ["NETBOT_SKILLS_DIR"] = containerSkillsPath,
                ["NETBOT_RUNTIME_SESSION_DIR"] = containerRuntimeSessionPath,
                ["NETBOT_RUNTIME_ENGINE"] = ToEngineValue(selection.Engine),
                ["NETBOT_RUNTIME_BRIDGE_MODE"] = selection.BridgeMode,
                ["NETBOT_RUNTIME_TOOLS_MODE"] = selection.CapabilityModeLabel,
                ["NETBOT_RUNTIME_CHAT_JID"] = string.Empty,
                ["NETBOT_AGENT_ALLOWED_TOOLS"] = string.Join(',', config.Runtime.ToolPolicy.NormalizedAllowedToolIds),
                ["NETBOT_AGENT_ALLOWED_CHANNELS"] = string.Join(',', config.Runtime.ChannelPolicy.NormalizedAllowedChannelIds),
                ["NETBOT_AGENT_DEFAULT_TARGET_JID"] = config.Runtime.ChannelPolicy.DefaultTargetJid ?? string.Empty,
                ["NETBOT_AGENT_ALLOW_CROSS_CHANNEL"] = config.Runtime.ChannelPolicy.AllowCrossChannelResponses ? "true" : "false",
                ["COPILOT_CLI_PATH"] = Environment.GetEnvironmentVariable("COPILOT_CLI_PATH") ?? "/usr/local/bin/copilot",
            };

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
            CopyEnvironmentIfPresent(environment, "AZURE_OPENAI_ENDPOINT");
            CopyEnvironmentIfPresent(environment, "AZURE_OPENAI_MODEL");
            CopyEnvironmentIfPresent(environment, "AZURE_API_VERSION");
            CopyEnvironmentIfPresent(environment, "ANTHROPIC_BASE_URL");
            CopyEnvironmentIfPresent(environment, "ANTHROPIC_MODEL");

            var request = new LinuxContainerRunRequest(
                Image: selection.BotRuntimeImage,
                Command: ["/agent-runtime/netbot-bot-runtime", "describe", "--group-folder", groupFolder],
                Mounts: mounts,
                Environment: environment,
                SecretEnvironment: BuildSecretEnvironment(),
                AdditionalAllowedContainerPaths: [containerRuntimeSessionPath, "/workspace/store", "/agent-tools"],
                GroupFolder: groupFolder,
                MainGroupFolder: mainGroupFolder,
                ContainerNamespaceRoot: "/workspace/groups",
                Timeout: TimeSpan.FromSeconds(45));

            var result = await containerRunner.RunAsync(request, cancellationToken);
        if (result.TimedOut)
        {
            return BuildFallbackInspectionResult(
                selection,
                config,
                fallbackProfile,
                hostRuntimeSessionPath,
                hostGroupPath,
                hostSkillsPath,
                "Runtime bridge describe timed out.");
        }

        var stdout = result.StandardOutput?.Trim();
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return BuildFallbackInspectionResult(
                selection,
                config,
                fallbackProfile,
                hostRuntimeSessionPath,
                hostGroupPath,
                hostSkillsPath,
                result.StandardError?.Trim() ?? $"Runtime bridge describe failed with exitCode={result.ExitCode}.");
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<RuntimeBridgeInspectionResult>(stdout, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            return parsed;
        }
        catch (JsonException ex)
        {
            return BuildFallbackInspectionResult(
                selection,
                config,
                fallbackProfile,
                hostRuntimeSessionPath,
                hostGroupPath,
                hostSkillsPath,
                $"Failed to parse runtime bridge describe output: {ex.Message}");
        }
        }
        catch (Exception ex)
        {
            return BuildFallbackInspectionResult(
                selection,
                config,
                fallbackProfile,
                hostRuntimeSessionPath,
                hostGroupPath,
                hostSkillsPath,
                ex.Message);
        }
    }

    private static RuntimeBridgeInspectionResult BuildFallbackInspectionResult(
        RuntimeSelectionDecision selection,
        ContainerExecutionConfig config,
        RuntimeCapabilityProfile fallbackProfile,
        string hostRuntimeSessionPath,
        string hostGroupPath,
        string hostSkillsPath,
        string healthError)
    {
        return new RuntimeBridgeInspectionResult(
            Engine: ToEngineValue(selection.Engine),
            BridgeMode: selection.BridgeMode,
            Model: config.Runtime.Model,
            Ready: false,
            HealthError: healthError,
            CredentialMode: null,
            CredentialStatus: null,
            SessionDirectory: hostRuntimeSessionPath,
            PersistedSessionId: null,
            SessionArtifactCount: Directory.Exists(hostRuntimeSessionPath)
                ? Directory.EnumerateFiles(hostRuntimeSessionPath, "*", SearchOption.AllDirectories).Count()
                : 0,
            DirectTools: fallbackProfile.DirectTools,
            Permissions: fallbackProfile.Permissions,
            Capabilities: fallbackProfile.CapabilityFlags(),
            CapabilitySource: "adapter+policy:host-fallback",
            WorkingDirectory: hostGroupPath,
            SkillDirectories: Directory.Exists(hostSkillsPath) ? [hostSkillsPath] : null,
            Supported: false);
    }

    private static Dictionary<string, string>? BuildSecretEnvironment()
    {
        return RuntimeCredentialResolver.BuildSecretEnvironment();
    }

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
}

internal sealed record RuntimeBridgeInspectionResult(
    string Engine,
    string BridgeMode,
    string? Model,
    bool Ready,
    string? HealthError,
    string? CredentialMode,
    string? CredentialStatus,
    string SessionDirectory,
    string? PersistedSessionId,
    int SessionArtifactCount,
    IReadOnlyList<string> DirectTools,
    IReadOnlyDictionary<string, bool> Permissions,
    IReadOnlyList<string> Capabilities,
    string CapabilitySource,
    string WorkingDirectory,
    IReadOnlyList<string>? SkillDirectories,
    bool Supported);