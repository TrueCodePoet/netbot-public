using System.Text.Json;
using netbot.App;
using netbot.Core.Containers;
using netbot.Core.Errors;
using netbot.Core.Runtime;
using netbot.Infrastructure.Containers;
using netbot.Infrastructure.Storage;
using netbot.Core.Storage;

namespace netbot.Integration.Tests;

public sealed class ContainerIsolationRuntimeTests
{
    // ---------------------------------------------------------------------------
    // §10: bot-container path — BotRuntimeImage is set
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task RunTurnAsync_BotRuntimeImage_RunsAgentInContainer_ReturnsResult()
    {
        var root = CreateTempRoot();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "groups", "main"));

            var containerRunner = new StubContainerRunner(new ContainerRunResult(
                ExitCode: 0,
                StandardOutput: BridgeResultLine(true, "Hello from container", "sess-1", null),
                StandardError: string.Empty,
                TimedOut: false));

            var config = BotContainerConfig("netbot-bot:local");
            var runtime = BuildRuntime(root, config, containerRunner);
            var request = new AgentRunRequest("main", "main@g.us", "hello", null);

            var result = await runtime.RunTurnAsync(request);

            Assert.True(result.Succeeded);
            Assert.Equal("Hello from container", result.Result);
            Assert.Equal("sess-1", result.NewSessionId);
            // Container runner was used, not inner runtime.
            Assert.NotNull(containerRunner.LastRequest);
            Assert.Equal("netbot-bot:local", containerRunner.LastRequest!.Image);
            Assert.Equal(["/agent-runtime/netbot-bot-runtime"], containerRunner.LastRequest.Command);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task RunTurnAsync_BotRuntimeImage_SeedsWorkspaceBeforeMounting()
    {
        var root = CreateTempRoot();
        try
        {
            var containerRunner = new StubContainerRunner(new ContainerRunResult(
                ExitCode: 0,
                StandardOutput: BridgeResultLine(true, "ok", null, null),
                StandardError: string.Empty,
                TimedOut: false));

            var runtime = BuildRuntime(root, BotContainerConfig("netbot-bot:local"), containerRunner);

            await runtime.RunTurnAsync(new AgentRunRequest("alpha", "alpha@g.us", "hello", null));

            var groupRoot = Path.Combine(root, "groups", "alpha");
            Assert.True(Directory.Exists(groupRoot));
            Assert.True(Directory.Exists(Path.Combine(groupRoot, "memory")));
            Assert.True(Directory.Exists(Path.Combine(groupRoot, "skills")));
            Assert.True(File.Exists(Path.Combine(groupRoot, "AGENTS.md")));
            Assert.True(File.Exists(Path.Combine(groupRoot, "USER.md")));
            Assert.True(File.Exists(Path.Combine(groupRoot, "TOOLS.md")));
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task RunTurnAsync_BotRuntimeImage_SetsDefaultTargetJidFromRouteBinding()
    {
        var root = CreateTempRoot();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "groups", "main"));

            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("main@g.us", new RegisteredGroup("Main", "main", ".*", DateTimeOffset.UtcNow, false, null));
            await store.SetRouteBindingAsync(new RouteBinding(
                BindingId: "binding-1",
                AgentId: "main",
                ChannelId: "test-channel",
                InstanceId: null,
                ChatJid: "alerts@test-channel",
                Priority: 10,
                Enabled: true,
                CreatedAt: DateTimeOffset.UtcNow,
                UpdatedAt: DateTimeOffset.UtcNow));

            var containerRunner = new StubContainerRunner(new ContainerRunResult(
                ExitCode: 0,
                StandardOutput: BridgeResultLine(true, "Hello from container", "sess-1", null),
                StandardError: string.Empty,
                TimedOut: false));

            var runtime = BuildRuntime(root, BotContainerConfig("netbot-bot:local"), containerRunner);

            var result = await runtime.RunTurnAsync(new AgentRunRequest("main", "control-session:main", "hello", null));

            Assert.True(result.Succeeded);
            Assert.NotNull(containerRunner.LastRequest);
            Assert.Equal("alerts@test-channel", containerRunner.LastRequest!.Environment!["NETBOT_AGENT_DEFAULT_TARGET_JID"]);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task RunTurnAsync_BotRuntimeImage_ContainerTimeout_ReturnsFailedResult()
    {
        var root = CreateTempRoot();
        try
        {
            var containerRunner = new StubContainerRunner(new ContainerRunResult(
                ExitCode: 1,
                StandardOutput: string.Empty,
                StandardError: "timed out",
                TimedOut: true));

            var config = BotContainerConfig("netbot-bot:local");
            var runtime = BuildRuntime(root, config, containerRunner);
            var request = new AgentRunRequest("main", "main@g.us", "hello", null);

            var result = await runtime.RunTurnAsync(request);

            Assert.False(result.Succeeded);
            Assert.Contains("timed out", result.Error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task RunTurnAsync_BotRuntimeImage_EmptyStdout_ReturnsFailedResult()
    {
        var root = CreateTempRoot();
        try
        {
            var containerRunner = new StubContainerRunner(new ContainerRunResult(
                ExitCode: 1,
                StandardOutput: string.Empty,
                StandardError: "some docker error",
                TimedOut: false));

            var config = BotContainerConfig("netbot-bot:local");
            var runtime = BuildRuntime(root, config, containerRunner);
            var request = new AgentRunRequest("main", "main@g.us", "hello", null);

            var result = await runtime.RunTurnAsync(request);

            Assert.False(result.Succeeded);
            Assert.NotNull(result.Error);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task StreamTurnAsync_BotRuntimeImage_WrapsResultAsSingleEvent()
    {
        var root = CreateTempRoot();
        try
        {
            var containerRunner = new StubContainerRunner(new ContainerRunResult(
                ExitCode: 0,
                StandardOutput: BridgeResultLine(true, "streamed reply", "sess-2", null),
                StandardError: string.Empty,
                TimedOut: false));

            var config = BotContainerConfig("netbot-bot:local");
            var runtime = BuildRuntime(root, config, containerRunner);
            var request = new AgentRunRequest("main", "main@g.us", "stream me", null);

            var events = new List<AgentStreamEvent>();
            await foreach (var e in runtime.StreamTurnAsync(request))
            {
                events.Add(e);
            }

            Assert.Single(events);
            Assert.Equal("result", events[0].EventType);
            Assert.Equal("streamed reply", events[0].Text);
            Assert.Equal("sess-2", events[0].NewSessionId);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task RunTurnAsync_BotRuntimeImage_SerializesRequestToStdin()
    {
        var root = CreateTempRoot();
        try
        {
            var containerRunner = new StubContainerRunner(new ContainerRunResult(
                ExitCode: 0,
                StandardOutput: BridgeResultLine(true, "ok", null, null),
                StandardError: string.Empty,
                TimedOut: false));

            var config = BotContainerConfig("netbot-bot:local");
            var runtime = BuildRuntime(root, config, containerRunner);
            var request = new AgentRunRequest("main", "main@g.us", "hello world", "session-123");

            await runtime.RunTurnAsync(request);

            Assert.NotNull(containerRunner.LastRequest!.StandardInput);
            // The stdin JSON should contain the group folder and prompt.
            var stdin = containerRunner.LastRequest.StandardInput!;
            Assert.Contains("main", stdin, StringComparison.Ordinal);
            Assert.Contains("hello world", stdin, StringComparison.Ordinal);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task RunTurnAsync_BotRuntimeImage_SerializesSystemPromptToStdin()
    {
        var root = CreateTempRoot();
        try
        {
            var containerRunner = new StubContainerRunner(new ContainerRunResult(
                ExitCode: 0,
                StandardOutput: BridgeResultLine(true, "ok", null, null),
                StandardError: string.Empty,
                TimedOut: false));

            var config = BotContainerConfig("netbot-bot:local");
            var runtime = BuildRuntime(root, config, containerRunner);
            var request = new AgentRunRequest(
                "main",
                "main@g.us",
                "hello world",
                "session-123",
                SystemPrompt: "# Workspace Context\n## AGENTS.md\nBe decisive.");

            await runtime.RunTurnAsync(request);

            Assert.NotNull(containerRunner.LastRequest!.StandardInput);
            var stdin = containerRunner.LastRequest.StandardInput!;
            Assert.Contains("SystemPrompt", stdin, StringComparison.Ordinal);
            Assert.Contains("Be decisive.", stdin, StringComparison.Ordinal);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task RunTurnAsync_BotRuntimeImage_CopilotSdk_PassesSessionMountAndCredentials()
    {
        var root = CreateTempRoot();
        var previousApiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        var previousModel = Environment.GetEnvironmentVariable("OPENAI_MODEL");
        var previousBaseUrl = Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
        var previousControlApiBase = Environment.GetEnvironmentVariable("NETBOT_CONTROL_API_BASE_URL");
        var previousContainerControlApiBase = Environment.GetEnvironmentVariable("NETBOT_CONTAINER_CONTROL_API_BASE_URL");
        var previousControlBootstrap = Environment.GetEnvironmentVariable("NETBOT_CONTROL_BOOTSTRAP_TOKEN");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "groups", "main"));
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("main@g.us", new RegisteredGroup("Main", "main", ".*", DateTimeOffset.UtcNow, false, null));
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", "test-openai-key");
            Environment.SetEnvironmentVariable("OPENAI_MODEL", "gpt-4.1-mini");
            Environment.SetEnvironmentVariable("OPENAI_BASE_URL", "http://127.0.0.1:5057/v1");
            Environment.SetEnvironmentVariable("NETBOT_CONTROL_API_BASE_URL", "http://127.0.0.1:5078/");
            Environment.SetEnvironmentVariable("NETBOT_CONTROL_BOOTSTRAP_TOKEN", "bootstrap-token-for-runtime");

            var containerRunner = new StubContainerRunner(new ContainerRunResult(
                ExitCode: 0,
                StandardOutput: BridgeResultLine(true, "ok", "sess-copilot", null),
                StandardError: string.Empty,
                TimedOut: false));

            var runtime = BuildRuntime(root, BotContainerConfig("netbot-bot:local"), containerRunner);

            var result = await runtime.RunTurnAsync(new AgentRunRequest("main", "main@g.us", "hello", null));

            Assert.True(result.Succeeded);
            Assert.NotNull(containerRunner.LastRequest);
            Assert.Equal("copilot-sdk", containerRunner.LastRequest!.Environment!["NETBOT_BOT_RUNTIME_MODE"]);
            Assert.Equal("copilot-sdk", containerRunner.LastRequest.Environment["NETBOT_RUNTIME_BRIDGE_MODE"]);
            Assert.Equal("copilot-sdk", containerRunner.LastRequest.Environment["NETBOT_RUNTIME_TOOLS_MODE"]);
            Assert.Equal("copilot-sdk", containerRunner.LastRequest.Environment["NETBOT_RUNTIME_ENGINE"]);
            Assert.Equal("true", containerRunner.LastRequest.Environment["NETBOT_RUNTIME_ALLOW_READ"]);
            Assert.Equal("true", containerRunner.LastRequest.Environment["NETBOT_RUNTIME_ALLOW_SHELL"]);
            Assert.Equal("true", containerRunner.LastRequest.Environment["NETBOT_RUNTIME_ALLOW_CUSTOM_TOOLS"]);
            Assert.Equal("gpt-4.1-mini", containerRunner.LastRequest.Environment["OPENAI_MODEL"]);
            Assert.Equal("http://host.docker.internal:5057/v1", containerRunner.LastRequest.Environment["OPENAI_BASE_URL"]);
            Assert.Equal("main", containerRunner.LastRequest.Environment["NETBOT_RUNTIME_AGENT_ID"]);
            Assert.Equal("main@g.us", containerRunner.LastRequest.Environment["NETBOT_RUNTIME_PRIMARY_JID"]);
            Assert.Equal("http://127.0.0.1:5078/", containerRunner.LastRequest.Environment["NETBOT_CONTROL_API_BASE_URL"]);
            Assert.Equal("/tmp/netbot-runtime-sessions/main", containerRunner.LastRequest.Environment["NETBOT_RUNTIME_SESSION_DIR"]);
            Assert.Equal("/usr/local/bin/copilot", containerRunner.LastRequest.Environment["COPILOT_CLI_PATH"]);
            Assert.NotNull(containerRunner.LastRequest.SecretEnvironment);
            Assert.Equal("test-openai-key", containerRunner.LastRequest.SecretEnvironment!["OPENAI_API_KEY"]);
            Assert.Equal("bootstrap-token-for-runtime", containerRunner.LastRequest.SecretEnvironment["NETBOT_CONTROL_BOOTSTRAP_TOKEN"]);
            Assert.Contains(containerRunner.LastRequest.Mounts!, mount =>
                mount.HostPath == Path.Combine(root, "data", "sessions", "main")
                && mount.ContainerPath == "/tmp/netbot-runtime-sessions/main"
                && !mount.ReadOnly);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", previousApiKey);
            Environment.SetEnvironmentVariable("OPENAI_MODEL", previousModel);
            Environment.SetEnvironmentVariable("OPENAI_BASE_URL", previousBaseUrl);
            Environment.SetEnvironmentVariable("NETBOT_CONTROL_API_BASE_URL", previousControlApiBase);
            Environment.SetEnvironmentVariable("NETBOT_CONTAINER_CONTROL_API_BASE_URL", previousContainerControlApiBase);
            Environment.SetEnvironmentVariable("NETBOT_CONTROL_BOOTSTRAP_TOKEN", previousControlBootstrap);
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task RunTurnAsync_BotRuntimeImage_PrefersContainerControlApiOverride()
    {
        var root = CreateTempRoot();
        var previousControlApiBase = Environment.GetEnvironmentVariable("NETBOT_CONTROL_API_BASE_URL");
        var previousContainerControlApiBase = Environment.GetEnvironmentVariable("NETBOT_CONTAINER_CONTROL_API_BASE_URL");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "groups", "main"));

            Environment.SetEnvironmentVariable("NETBOT_CONTROL_API_BASE_URL", "http://127.0.0.1:5078/");
            Environment.SetEnvironmentVariable("NETBOT_CONTAINER_CONTROL_API_BASE_URL", "http://host.docker.internal:5078/");

            var containerRunner = new StubContainerRunner(new ContainerRunResult(
                ExitCode: 0,
                StandardOutput: BridgeResultLine(true, "ok", "sess-copilot", null),
                StandardError: string.Empty,
                TimedOut: false));

            var runtime = BuildRuntime(root, BotContainerConfig("netbot-bot:local"), containerRunner);

            var result = await runtime.RunTurnAsync(new AgentRunRequest("main", "main@g.us", "hello", null));

            Assert.True(result.Succeeded);
            Assert.NotNull(containerRunner.LastRequest);
            Assert.Equal("http://host.docker.internal:5078/", containerRunner.LastRequest!.Environment!["NETBOT_CONTROL_API_BASE_URL"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NETBOT_CONTROL_API_BASE_URL", previousControlApiBase);
            Environment.SetEnvironmentVariable("NETBOT_CONTAINER_CONTROL_API_BASE_URL", previousContainerControlApiBase);
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task RunTurnAsync_BotRuntimeImage_MainGroup_UsesOnlyGroupScopedWorkspaceMounts()
    {
        var root = CreateTempRoot();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "groups", "main"));
            Directory.CreateDirectory(Path.Combine(root, "groups", "other-group"));
            Directory.CreateDirectory(Path.Combine(root, "skills"));

            var containerRunner = new StubContainerRunner(new ContainerRunResult(
                ExitCode: 0,
                StandardOutput: BridgeResultLine(true, "ok", "sess-main-scope", null),
                StandardError: string.Empty,
                TimedOut: false));

            var runtime = BuildRuntime(root, BotContainerConfig("netbot-bot:local"), containerRunner);

            var result = await runtime.RunTurnAsync(new AgentRunRequest("main", "main@g.us", "hello", null));

            Assert.True(result.Succeeded);
            var lastRequest = Assert.IsType<LinuxContainerRunRequest>(containerRunner.LastRequest);
            var environment = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(lastRequest.Environment);
            Assert.Equal("/workspace/groups/main", environment["NETBOT_DATA_DIR"]);
            Assert.Equal("/workspace/groups/main/skills", environment["NETBOT_SKILLS_DIR"]);

            var mounts = Assert.IsAssignableFrom<IReadOnlyList<ContainerMount>>(lastRequest.Mounts);
            Assert.DoesNotContain(mounts, mount =>
                mount.HostPath == Path.Combine(root, "groups")
                && mount.ContainerPath == "/workspace/groups");
            Assert.Contains(mounts, mount =>
                mount.HostPath == Path.Combine(root, "groups", "main")
                && mount.ContainerPath == "/workspace/groups/main"
                && !mount.ReadOnly);
            Assert.Contains(mounts, mount =>
                mount.HostPath == Path.Combine(root, "skills")
                && mount.ContainerPath == "/workspace/groups/main/skills"
                && mount.ReadOnly);
            Assert.Contains(mounts, mount =>
                mount.HostPath == Path.Combine(root, "data", "ipc", "main", "tasks")
                && mount.ContainerPath == "/workspace/groups/main/data/ipc/main/tasks"
                && !mount.ReadOnly);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task RunTurnAsync_BotRuntimeImage_PassesResolvedPermissionPolicyToContainer()
    {
        var root = CreateTempRoot();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "groups", "main"));

            var containerRunner = new StubContainerRunner(new ContainerRunResult(
                ExitCode: 0,
                StandardOutput: BridgeResultLine(true, "ok", "sess-policy", null),
                StandardError: string.Empty,
                TimedOut: false));

            var config = new ContainerExecutionConfig(
                ContainerGuardMode.Off,
                null,
                SkillExecutionMode.Host,
                new SkillContainerImages(null, null, null, null, null, null),
                false,
                false,
                new RuntimeExecutionConfig(
                    Engine: null,
                    Model: null,
                    BotRuntimeImage: "netbot-bot:local",
                    ReasoningEffort: "high",
                    PermissionPolicy: new RuntimePermissionPolicy(
                        AllowRead: true,
                        AllowWrite: false,
                        AllowShell: false,
                        AllowUrl: true,
                        AllowMcp: false,
                        AllowCustomTools: false),
                    ToolPolicy: AgentToolPolicy.Default,
                    ChannelPolicy: AgentChannelPolicy.Default));

            var runtime = BuildRuntime(root, config, containerRunner);
            var result = await runtime.RunTurnAsync(new AgentRunRequest("main", "main@g.us", "hello", null));

            Assert.True(result.Succeeded);
            var lastRequest = Assert.IsType<LinuxContainerRunRequest>(containerRunner.LastRequest);
            var environment = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(lastRequest.Environment);
            Assert.Equal("true", environment["NETBOT_RUNTIME_ALLOW_READ"]);
            Assert.Equal("false", environment["NETBOT_RUNTIME_ALLOW_WRITE"]);
            Assert.Equal("false", environment["NETBOT_RUNTIME_ALLOW_SHELL"]);
            Assert.Equal("true", environment["NETBOT_RUNTIME_ALLOW_URL"]);
            Assert.Equal("false", environment["NETBOT_RUNTIME_ALLOW_MCP"]);
            Assert.Equal("false", environment["NETBOT_RUNTIME_ALLOW_CUSTOM_TOOLS"]);
            Assert.Equal("high", environment["NETBOT_RUNTIME_REASONING_EFFORT"]);
            Assert.Equal("high", environment["COPILOT_REASONING_EFFORT"]);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task RunTurnAsync_BotRuntimeImage_ClaudeCli_PassesClaudeRuntimeConfiguration()
    {
        var root = CreateTempRoot();
        var previousAnthropicApiKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "groups", "main"));
            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", "anthropic-live-key");

            var containerRunner = new StubContainerRunner(new ContainerRunResult(
                ExitCode: 0,
                StandardOutput: BridgeResultLine(true, "ok", "sess-claude", null),
                StandardError: string.Empty,
                TimedOut: false));

            var config = new ContainerExecutionConfig(
                ContainerGuardMode.Off,
                null,
                SkillExecutionMode.Host,
                new SkillContainerImages(null, null, null, null, null, null),
                false,
                false,
                new RuntimeExecutionConfig(
                    Engine: "claude-cli",
                    Model: "claude-sonnet-4.5",
                    BotRuntimeImage: "netbot-bot:local",
                    ReasoningEffort: "medium",
                    PermissionPolicy: new RuntimePermissionPolicy(
                        AllowRead: true,
                        AllowWrite: true,
                        AllowShell: false,
                        AllowUrl: true,
                        AllowMcp: false,
                        AllowCustomTools: true),
                    ToolPolicy: AgentToolPolicy.Default,
                    ChannelPolicy: AgentChannelPolicy.Default));

            var runtime = BuildRuntime(root, config, containerRunner);
            var result = await runtime.RunTurnAsync(new AgentRunRequest("main", "main@g.us", "hello", null));

            Assert.True(result.Succeeded);
            var lastRequest = Assert.IsType<LinuxContainerRunRequest>(containerRunner.LastRequest);
            var environment = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(lastRequest.Environment);
            Assert.Equal("claude-cli", environment["NETBOT_BOT_RUNTIME_MODE"]);
            Assert.Equal("claude-cli", environment["NETBOT_RUNTIME_BRIDGE_MODE"]);
            Assert.Equal("claude-cli", environment["NETBOT_RUNTIME_ENGINE"]);
            Assert.Equal("claude-sonnet-4.5", environment["COPILOT_MODEL"]);
            Assert.Equal("medium", environment["NETBOT_RUNTIME_REASONING_EFFORT"]);
            Assert.Equal("true", environment["NETBOT_RUNTIME_ALLOW_CUSTOM_TOOLS"]);
            Assert.NotNull(lastRequest.SecretEnvironment);
            Assert.Equal("anthropic-live-key", lastRequest.SecretEnvironment!["ANTHROPIC_API_KEY"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", previousAnthropicApiKey);
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task RunTurnAsync_BotRuntimeImage_OpenAiCompat_PassesOpenAiCompatRuntimeConfiguration()
    {
        var root = CreateTempRoot();
        var previousOpenAiApiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        var previousOpenAiModel = Environment.GetEnvironmentVariable("OPENAI_MODEL");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "groups", "main"));
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", "openai-live-key");
            Environment.SetEnvironmentVariable("OPENAI_MODEL", "gpt-4.1-mini");

            var containerRunner = new StubContainerRunner(new ContainerRunResult(
                ExitCode: 0,
                StandardOutput: BridgeResultLine(true, "ok", "sess-openai", null),
                StandardError: string.Empty,
                TimedOut: false));

            var config = new ContainerExecutionConfig(
                ContainerGuardMode.Off,
                null,
                SkillExecutionMode.Host,
                new SkillContainerImages(null, null, null, null, null, null),
                false,
                false,
                new RuntimeExecutionConfig(
                    Engine: "openai-compat",
                    Model: "gpt-4.1-mini",
                    BotRuntimeImage: "netbot-bot:local",
                    ReasoningEffort: null,
                    PermissionPolicy: new RuntimePermissionPolicy(
                        AllowRead: false,
                        AllowWrite: false,
                        AllowShell: false,
                        AllowUrl: false,
                        AllowMcp: false,
                        AllowCustomTools: false),
                    ToolPolicy: AgentToolPolicy.Default,
                    ChannelPolicy: AgentChannelPolicy.Default));

            var runtime = BuildRuntime(root, config, containerRunner);
            var result = await runtime.RunTurnAsync(new AgentRunRequest("main", "main@g.us", "hello", null));

            Assert.True(result.Succeeded);
            var lastRequest = Assert.IsType<LinuxContainerRunRequest>(containerRunner.LastRequest);
            var environment = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(lastRequest.Environment);
            Assert.Equal("openai-compat", environment["NETBOT_BOT_RUNTIME_MODE"]);
            Assert.Equal("openai-compat", environment["NETBOT_RUNTIME_BRIDGE_MODE"]);
            Assert.Equal("openai-compat", environment["NETBOT_RUNTIME_ENGINE"]);
            Assert.Equal("gpt-4.1-mini", environment["COPILOT_MODEL"]);
            Assert.NotNull(lastRequest.SecretEnvironment);
            Assert.Equal("openai-live-key", lastRequest.SecretEnvironment!["OPENAI_API_KEY"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", previousOpenAiApiKey);
            Environment.SetEnvironmentVariable("OPENAI_MODEL", previousOpenAiModel);
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task StreamTurnAsync_BotRuntimeImage_ForwardsNdjsonStreamEvents()
    {
        var root = CreateTempRoot();
        try
        {
            var streamedEvents = new[]
            {
                new ContainerStreamEvent("stdout", BridgeEventLine("text", "chunk-1", "sess-3"), null, DateTimeOffset.UtcNow),
                new ContainerStreamEvent("stdout", BridgeEventLine("result", "final reply", "sess-3"), null, DateTimeOffset.UtcNow),
            };

            var containerRunner = new StubContainerRunner(
                new ContainerRunResult(
                    ExitCode: 0,
                    StandardOutput: string.Join("\n", streamedEvents.Select(evt => evt.Text)) + "\n" + BridgeResultLine(true, "final reply", "sess-3", null),
                    StandardError: string.Empty,
                    TimedOut: false),
                streamedEvents);

            var runtime = BuildRuntime(root, BotContainerConfig("netbot-bot:local"), containerRunner);
            var request = new AgentRunRequest("main", "main@g.us", "stream me", null);

            var events = new List<AgentStreamEvent>();
            await foreach (var e in runtime.StreamTurnAsync(request))
            {
                events.Add(e);
            }

            Assert.Equal(2, events.Count);
            Assert.Equal("text", events[0].EventType);
            Assert.Equal("chunk-1", events[0].Text);
            Assert.Equal("result", events[1].EventType);
            Assert.Equal("final reply", events[1].Text);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    // ---------------------------------------------------------------------------
    // Legacy path — no BotRuntimeImage
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task RunTurnAsync_NoBotRuntimeImage_GuardOff_DelegatesToInnerRuntime()
    {
        var root = CreateTempRoot();
        try
        {
            var inner = new CapturingRuntime(new AgentRunResult(true, "from inner", null, null));
            var config = new ContainerExecutionConfig(
                ContainerGuardMode.Off, null, SkillExecutionMode.Host,
                new SkillContainerImages(null, null, null, null, null, null),
                false, false, new RuntimeExecutionConfig(null, null, null, null, new RuntimePermissionPolicy(), AgentToolPolicy.Default, AgentChannelPolicy.Default));

            var runtime = BuildRuntime(root, config, new StubContainerRunner(), inner);
            var request = new AgentRunRequest("main", "main@g.us", "hi", null);

            var result = await runtime.RunTurnAsync(request);

            Assert.True(result.Succeeded);
            Assert.Equal("from inner", result.Result);
            Assert.NotNull(inner.LastRequest);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task RunTurnAsync_NoBotRuntimeImage_GuardOn_GuardFails_ThrowsNetbotException()
    {
        var root = CreateTempRoot();
        try
        {
            // Guard runner returns exit code 1 — group folder check fails.
            var guardRunner = new StubContainerRunner(new ContainerRunResult(
                ExitCode: 1,
                StandardOutput: string.Empty,
                StandardError: string.Empty,
                TimedOut: false));

            var config = new ContainerExecutionConfig(
                ContainerGuardMode.On, "alpine:latest", SkillExecutionMode.Host,
                new SkillContainerImages(null, null, null, null, null, null),
                false, false, new RuntimeExecutionConfig(null, null, null, null, new RuntimePermissionPolicy(), AgentToolPolicy.Default, AgentChannelPolicy.Default));

            var hostGroupPath = Path.Combine(root, "groups", "main");
            Directory.CreateDirectory(hostGroupPath);

            var runtime = BuildRuntime(root, config, guardRunner);
            var request = new AgentRunRequest("main", "main@g.us", "hi", null);

            var ex = await Assert.ThrowsAsync<NetbotException>(() => runtime.RunTurnAsync(request));
            Assert.Equal(NetbotErrorCode.PolicyViolation, ex.Code);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    // ---------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------

    private static ContainerIsolationRuntime BuildRuntime(
        string root,
        ContainerExecutionConfig config,
        StubContainerRunner containerRunner,
        IAgentRuntime? inner = null)
    {
        return new ContainerIsolationRuntime(
            rootPath: root,
            innerRuntime: inner ?? new CapturingRuntime(new AgentRunResult(true, "fallback", null, null)),
            containerRunner: containerRunner,
            configResolver: new StubConfigResolver(config),
            imageManager: new NoOpImageManager(),
            runtimeSelectionPolicy: new DeterministicRuntimeSelectionPolicy());
    }

    private static ContainerExecutionConfig BotContainerConfig(string botImage) =>
        new(ContainerGuardMode.Off, null, SkillExecutionMode.Host,
            new SkillContainerImages(null, null, null, null, null, null),
            false, false, new RuntimeExecutionConfig(null, null, botImage, null, new RuntimePermissionPolicy(), AgentToolPolicy.Default, AgentChannelPolicy.Default));

    private static string CreateTempRoot() =>
        Directory.CreateTempSubdirectory("netbot_test_").FullName;

    private static void SafeDelete(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch { /* best-effort */ }
    }

    private static string BridgeEventLine(string eventType, string? text, string? sessionId)
        => JsonSerializer.Serialize(new
        {
            kind = "event",
            eventType,
            text,
            sessionId,
            occurredAt = DateTimeOffset.UtcNow,
        });

    private static string BridgeResultLine(bool succeeded, string? result, string? newSessionId, string? error)
        => JsonSerializer.Serialize(new
        {
            kind = "result",
            succeeded,
            result,
            newSessionId,
            error,
        });

    // ---------------------------------------------------------------------------
    // Test doubles
    // ---------------------------------------------------------------------------

    private sealed class StubContainerRunner : ILinuxContainerRunner
    {
        private readonly ContainerRunResult result;
        private readonly IReadOnlyList<ContainerStreamEvent> streamedEvents;
        public LinuxContainerRunRequest? LastRequest { get; private set; }

        public StubContainerRunner(ContainerRunResult? result = null, IReadOnlyList<ContainerStreamEvent>? streamedEvents = null)
        {
            this.result = result ?? new ContainerRunResult(0, string.Empty, string.Empty, false);
            this.streamedEvents = streamedEvents ?? Array.Empty<ContainerStreamEvent>();
        }

        public Task<ContainerRunResult> RunAsync(LinuxContainerRunRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            foreach (var streamEvent in streamedEvents)
            {
                request.OnStreamEvent?.Invoke(streamEvent);
            }

            return Task.FromResult(this.result);
        }
    }

    private sealed class StubConfigResolver : IContainerExecutionConfigResolver
    {
        private readonly ContainerExecutionConfig config;
        public StubConfigResolver(ContainerExecutionConfig config) => this.config = config;

        public Task<ContainerExecutionConfig> ResolveAsync(string? groupFolder, CancellationToken cancellationToken = default)
            => Task.FromResult(config);
    }

    private sealed class NoOpImageManager : IContainerImageManager
    {
        public Task EnsureImageAvailableAsync(
            string image,
            ContainerImageBuild? build,
            bool allowPull,
            bool allowBuild,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class CapturingRuntime : IAgentRuntime
    {
        private readonly AgentRunResult fixedResult;
        public AgentRunRequest? LastRequest { get; private set; }

        public CapturingRuntime(AgentRunResult result) => fixedResult = result;

        public Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(fixedResult);
        }

        public async IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(AgentRunRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            yield return new AgentStreamEvent("result", fixedResult.Result, fixedResult.NewSessionId, DateTimeOffset.UtcNow);
            await Task.CompletedTask;
        }
    }
}
