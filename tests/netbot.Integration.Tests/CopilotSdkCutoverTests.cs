using System.Diagnostics;
using System.Text.Json;
using netbot.App;
using netbot.Core.Channels;
using netbot.Core.Containers;
using netbot.Core.Queue;
using netbot.Core.Runtime;
using netbot.Core.Storage;
using netbot.Infrastructure.Containers;
using netbot.Infrastructure.Orchestration;
using netbot.Infrastructure.Queue;
using netbot.Infrastructure.Storage;
using netbot.Infrastructure.Workspace;

namespace netbot.Integration.Tests;

public sealed class CopilotSdkCutoverTests
{
    [Fact]
    public async Task Doctor_WithPlaceholderCopilotToken_FailsWithActionableCredentialError()
    {
        var root = CreateRoot();
        try
        {
            var result = await RunAppAsync(root, new Dictionary<string, string?>
            {
                ["NETBOT_WHATSAPP_WEBHOOK_URL"] = "https://example.invalid/webhook",
                ["NETBOT_CONTAINER_IMAGE"] = "ghcr.io/example/netbot-runtime:latest",
                ["NETBOT_BOT_CONTAINER_IMAGE"] = "ghcr.io/example/netbot-bot:latest",
                ["COPILOT_GITHUB_TOKEN"] = "test-token",
                ["OPENAI_API_KEY"] = string.Empty,
                ["AZURE_OPENAI_API_KEY"] = string.Empty,
                ["ANTHROPIC_API_KEY"] = string.Empty
            }, "doctor", "--json");

            using var json = JsonDocument.Parse(result.StdOut);
            Assert.Equal("copilot-github-token", json.RootElement.GetProperty("agentRuntimeAuthPath").GetString());
            Assert.Equal("invalid", json.RootElement.GetProperty("agentRuntimeCredentialStatus").GetString());
            Assert.False(json.RootElement.GetProperty("agentRuntimeConfigValid").GetBoolean());
            Assert.False(json.RootElement.GetProperty("agentRuntimeReady").GetBoolean());
            Assert.Contains("placeholder", json.RootElement.GetProperty("agentRuntimeConfigError").GetString(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task MessagePath_EndToEnd_UsesContainerBridgeRuntimeAndReplies()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));
            var groupDir = Path.Combine(root, "groups", "alpha-folder");
            Directory.CreateDirectory(groupDir);
            await File.WriteAllTextAsync(Path.Combine(groupDir, "AGENTS.md"), "# AGENTS.md\n- Operate crisply.");
            await File.WriteAllTextAsync(Path.Combine(groupDir, "RULES.md"), "# RULES.md\n- Decide quickly.");

            var inboundAt = DateTimeOffset.UtcNow;
            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user-1",
                SenderName: "User One",
                Content: "@netbot summarize latest",
                Timestamp: inboundAt,
                IsFromMe: false,
                IsBotMessage: false));

            var containerRunner = new StubContainerRunner(new ContainerRunResult(
                ExitCode: 0,
                StandardOutput: BridgeResultLine(true, "bridge reply", "session-bridge", null),
                StandardError: string.Empty,
                TimedOut: false));

            var runtime = BuildRuntime(root, containerRunner);
            var channel = new CapturingChannel();
            var queue = new GroupQueue(new GroupQueueOptions(MaxConcurrentGroups: 1, MaxMessageRetries: 0, BaseRetryDelay: TimeSpan.FromMilliseconds(10)));
            var orchestrator = new MessageOrchestrator(
                store,
                queue,
                runtime,
                channel,
                workspaceContextLoader: new WorkspaceContextLoader(root),
                botPrefix: "netbot");

            await orchestrator.RunOnceAsync();
            await WaitUntilAsync(() => channel.Sent.Count == 1, TimeSpan.FromSeconds(3));

            Assert.Single(channel.Sent);
            Assert.Equal("alpha@g.us", channel.Sent[0].Jid);
            Assert.Equal("bridge reply", channel.Sent[0].Text);
            Assert.NotNull(containerRunner.LastRequest);
            Assert.Equal("netbot-bot:local", containerRunner.LastRequest!.Image);
            Assert.Equal(["/agent-runtime/netbot-bot-runtime"], containerRunner.LastRequest.Command);

            var request = JsonSerializer.Deserialize<AgentRunRequest>(containerRunner.LastRequest.StandardInput!, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            });
            Assert.NotNull(request);
            Assert.NotNull(request!.SystemPrompt);
            Assert.Contains("## AGENTS.md", request.SystemPrompt, StringComparison.Ordinal);
            Assert.Contains("## RULES.md", request.SystemPrompt, StringComparison.Ordinal);
            Assert.DoesNotContain("# Workspace Context", request.Prompt, StringComparison.Ordinal);
            Assert.StartsWith("<messages>", request.Prompt, StringComparison.Ordinal);

            var sessions = await store.GetAllSessionsAsync();
            Assert.Equal("session-bridge", sessions["alpha-folder"]);

            await queue.ShutdownAsync();
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void FunctionalWorkflowScript_ResolvesBothPublishedExecutableNames()
    {
        var scriptPath = Path.Combine(FindRepoRoot(), "functional", "llm", "run.ps1");
        var script = File.ReadAllText(scriptPath);

        Assert.Contains("netbot.exe", script, StringComparison.Ordinal);
        Assert.Contains("netbot.App.exe", script, StringComparison.Ordinal);
    }

    [Fact]
    public void BotRuntimeProgram_UsesCaseInsensitiveRequestDeserialization()
    {
        var programPath = Path.Combine(FindRepoRoot(), "containers", "bot", "agent-runtime", "Program.cs");
        var programSource = File.ReadAllText(programPath);

        Assert.Contains("PropertyNameCaseInsensitive = true", programSource, StringComparison.Ordinal);
    }

    [Fact]
    public void BotRuntimeProgram_UsesSystemPromptAsSessionBootstrap()
    {
        var programPath = Path.Combine(FindRepoRoot(), "containers", "bot", "agent-runtime", "Program.cs");
        var programSource = File.ReadAllText(programPath);

        Assert.Contains("SystemMessage = BuildSystemMessage(systemPrompt)", programSource, StringComparison.Ordinal);
        Assert.Contains("BuildSystemMessage", programSource, StringComparison.Ordinal);
    }

    [Fact]
    public void BotRuntimeProgram_WiresClaudeSdkAdapterInsteadOfUnsupportedStub()
    {
        var programPath = Path.Combine(FindRepoRoot(), "containers", "bot", "agent-runtime", "Program.cs");
        var programSource = File.ReadAllText(programPath);

        Assert.Contains("new ClaudeSdkEngineAdapter()", programSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Claude CLI runtime bridge is not implemented yet.", programSource, StringComparison.Ordinal);
    }

    [Fact]
    public void ClaudeBridgeHelper_UsesAgentSdkAndNetbotMcpTools()
    {
        var helperPath = Path.Combine(FindRepoRoot(), "containers", "bot", "agent-runtime", "js", "claude-bridge.mjs");
        var helperSource = File.ReadAllText(helperPath);

        Assert.Contains("@anthropic-ai/claude-agent-sdk", helperSource, StringComparison.Ordinal);
        Assert.Contains("createSdkMcpServer", helperSource, StringComparison.Ordinal);
        Assert.Contains("mcp__netbot__", helperSource, StringComparison.Ordinal);
    }

    [Fact]
    public void AgentRunner_PassthroughsStructuredStdoutWithoutFallbackEnvelope()
    {
        var runnerPath = Path.Combine(FindRepoRoot(), "containers", "bot", "agent-runner", "index.mjs");
        var runnerSource = File.ReadAllText(runnerPath);

        Assert.Contains("let sawStdout = false;", runnerSource, StringComparison.Ordinal);
        Assert.Contains("if (sawStdout)", runnerSource, StringComparison.Ordinal);
        Assert.DoesNotContain("AF_RUN_URL", runnerSource, StringComparison.Ordinal);
    }

    private static ContainerIsolationRuntime BuildRuntime(string root, StubContainerRunner containerRunner)
    {
        var config = new ContainerExecutionConfig(
            ContainerGuardMode.Off,
            null,
            SkillExecutionMode.Host,
            new SkillContainerImages(null, null, null, null, null, null),
            false,
            false,
            new RuntimeExecutionConfig(null, null, "netbot-bot:local", null, new RuntimePermissionPolicy(), AgentToolPolicy.Default, AgentChannelPolicy.Default));

        return new ContainerIsolationRuntime(
            rootPath: root,
            innerRuntime: new NoOpRuntime(),
            containerRunner: containerRunner,
            configResolver: new StubConfigResolver(config),
            imageManager: new NoOpImageManager(),
            runtimeSelectionPolicy: new DeterministicRuntimeSelectionPolicy());
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunAppAsync(
        string workingDirectory,
        IReadOnlyDictionary<string, string?> environment,
        params string[] args)
    {
        var appDllPath = ResolveAppDllPath();
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        psi.ArgumentList.Add(appDllPath);
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        foreach (var (key, value) in environment)
        {
            psi.Environment[key] = value;
        }

        psi.Environment["NETBOT_DATA_DIR"] = workingDirectory;

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start netbot app process.");
        var stdOutTask = process.StandardOutput.ReadToEndAsync();
        var stdErrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdOutTask, await stdErrTask);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var started = DateTime.UtcNow;
        while (!condition())
        {
            if (DateTime.UtcNow - started > timeout)
            {
                throw new TimeoutException("Timed out waiting for expected condition.");
            }

            await Task.Delay(25);
        }
    }

    private static string BridgeResultLine(bool succeeded, string? result, string? newSessionId, string? error)
        => JsonSerializer.Serialize(new
        {
            kind = "result",
            succeeded,
            result,
            newSessionId,
            error,
        });

    private static string ResolveAppDllPath()
    {
        foreach (var name in new[] { "netbot.dll", "netbot.App.dll" })
        {
            var candidate = Path.Combine(AppContext.BaseDirectory, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("Could not locate netbot.dll (or netbot.App.dll) in test output directory.",
            Path.Combine(AppContext.BaseDirectory, "netbot.dll"));
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "netbot.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Unable to locate repository root containing netbot.slnx.");
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "netbot-copilot-cutover", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Cleanup(string root)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        try { Directory.Delete(root, recursive: true); } catch { }
    }

    private sealed class StubContainerRunner : ILinuxContainerRunner
    {
        private readonly ContainerRunResult result;
        public LinuxContainerRunRequest? LastRequest { get; private set; }

        public StubContainerRunner(ContainerRunResult result)
        {
            this.result = result;
        }

        public Task<ContainerRunResult> RunAsync(LinuxContainerRunRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(result);
        }
    }

    private sealed class StubConfigResolver : IContainerExecutionConfigResolver
    {
        private readonly ContainerExecutionConfig config;

        public StubConfigResolver(ContainerExecutionConfig config)
        {
            this.config = config;
        }

        public Task<ContainerExecutionConfig> ResolveAsync(string? groupFolder, CancellationToken cancellationToken = default)
            => Task.FromResult(config);
    }

    private sealed class NoOpImageManager : IContainerImageManager
    {
        public Task EnsureImageAvailableAsync(string image, ContainerImageBuild? build, bool allowPull, bool allowBuild, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class CapturingChannel : IChannel
    {
        public string Name => "capturing";
        public bool IsConnected => true;
        public List<(string Jid, string Text)> Sent { get; } = new();

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public bool OwnsJid(string jid) => true;
        public Task SendMessageAsync(string jid, string text, CancellationToken cancellationToken = default)
        {
            Sent.Add((jid, text));
            return Task.CompletedTask;
        }

        public Task SetTypingAsync(string jid, bool isTyping, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoOpRuntime : IAgentRuntime
    {
        public Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new AgentRunResult(false, null, request.SessionId, "inner runtime should not be used"));

        public async IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(AgentRunRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}