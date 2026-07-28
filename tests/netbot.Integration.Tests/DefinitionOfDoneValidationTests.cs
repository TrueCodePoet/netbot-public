using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using netbot.Core.Channels;
using netbot.Core.Queue;
using netbot.Core.Runtime;
using netbot.Core.Storage;
using netbot.Infrastructure.Orchestration;
using netbot.Infrastructure.Queue;
using netbot.Infrastructure.Scheduling;
using netbot.Infrastructure.Storage;

namespace netbot.Integration.Tests;

public sealed class DefinitionOfDoneValidationTests
{
    [Fact]
    public async Task MessagePath_EndToEnd_WhatsAppToStoreQueueRuntimeAndReply()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));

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

            var runtime = new CapturingRuntime(new AgentRunResult(true, "summary ready", "session-2", null));
            var channel = new CapturingChannel();
            var queue = new GroupQueue(new GroupQueueOptions(MaxConcurrentGroups: 1, MaxMessageRetries: 0, BaseRetryDelay: TimeSpan.FromMilliseconds(10)));
            var orchestrator = new MessageOrchestrator(store, queue, runtime, channel, botPrefix: "netbot");

            await orchestrator.RunOnceAsync();
            await WaitUntilAsync(() => channel.Sent.Count == 1, TimeSpan.FromSeconds(3));
            await WaitUntilAsync(async () =>
                await store.GetRouterStateAsync("router.lastTimestamp") is not null
                && await store.GetRouterStateAsync("router.group.alpha-folder.lastTimestamp") is not null,
                TimeSpan.FromSeconds(3));

            Assert.Single(channel.Sent);
            Assert.Equal("alpha@g.us", channel.Sent[0].Jid);
            Assert.Equal("summary ready", channel.Sent[0].Text);

            Assert.Single(runtime.Requests);
            Assert.Equal("alpha-folder", runtime.Requests[0].GroupFolder);
            Assert.Equal("alpha@g.us", runtime.Requests[0].ChatJid);
            Assert.False(runtime.Requests[0].IsScheduledTask);
            Assert.Contains("summarize latest", runtime.Requests[0].Prompt, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(runtime.Requests[0].SystemPrompt);
            Assert.Contains("no direct agent-invoked tools", runtime.Requests[0].SystemPrompt, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("toolSupport=none", runtime.Requests[0].SystemPrompt, StringComparison.Ordinal);

            var sessions = await store.GetAllSessionsAsync();
            Assert.Equal("session-2", sessions["alpha-folder"]);

            var globalCursor = await store.GetRouterStateAsync("router.lastTimestamp");
            var groupCursor = await store.GetRouterStateAsync("router.group.alpha-folder.lastTimestamp");
            Assert.Equal(inboundAt.ToString("O"), globalCursor);
            Assert.Equal(inboundAt.ToString("O"), groupCursor);

            await queue.ShutdownAsync();
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ScheduledTaskPath_EndToEnd_TaskSchedulerQueueRuntimeAndRunLog()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetSessionAsync("alpha-folder", "session-1");

            var now = DateTimeOffset.UtcNow;
            await store.CreateTaskAsync(new ScheduledTask(
                Id: "task-1",
                GroupFolder: "alpha-folder",
                ChatJid: "alpha@g.us",
                Prompt: "daily digest",
                ScheduleType: "interval",
                ScheduleValue: "60000",
                ContextMode: "isolated",
                NextRun: now.AddSeconds(-5),
                LastRun: null,
                LastResult: null,
                Status: "active",
                CreatedAt: now));

            var runtime = new CapturingRuntime(new AgentRunResult(true, "task completed", "session-2", null));
            var queue = new GroupQueue(new GroupQueueOptions(MaxConcurrentGroups: 1, MaxMessageRetries: 0, BaseRetryDelay: TimeSpan.FromMilliseconds(10)));
            var scheduler = new TaskSchedulerRunner(store, queue, runtime);

            await scheduler.RunDueTasksOnceAsync(now);
            await WaitUntilAsync(() => runtime.Requests.Count == 1, TimeSpan.FromSeconds(3));

            Assert.Single(runtime.Requests);
            Assert.True(runtime.Requests[0].IsScheduledTask);
            Assert.Contains("daily digest", runtime.Requests[0].Prompt);
            Assert.NotNull(runtime.Requests[0].SystemPrompt);
            Assert.Contains("no direct agent-invoked tools", runtime.Requests[0].SystemPrompt, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("toolSupport=none", runtime.Requests[0].SystemPrompt, StringComparison.Ordinal);

            var logs = await store.GetTaskRunLogsAsync("task-1");
            Assert.Single(logs);
            Assert.Equal("success", logs[0].Status);
            Assert.Equal("task completed", logs[0].Result);

            var updatedTask = await store.GetTaskByIdAsync("task-1");
            Assert.NotNull(updatedTask);
            Assert.Equal("active", updatedTask!.Status);
            Assert.NotNull(updatedTask.NextRun);
            Assert.True(updatedTask.NextRun > now);

            var sessions = await store.GetAllSessionsAsync();
            Assert.Equal("session-1", sessions["alpha-folder"]);

            await queue.ShutdownAsync();
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void RuntimePath_UsesContainerBridge_WithoutSimulationShim()
    {
        var programPath = Path.Combine(FindRepoRoot(), "src", "netbot.App", "Program.cs");
        var runtimePath = Path.Combine(FindRepoRoot(), "src", "netbot.App", "ContainerIsolationRuntime.cs");

        var programSource = File.ReadAllText(programPath);
        var runtimeSource = File.ReadAllText(runtimePath);

        Assert.Contains("CreateRuntime(rootPath, skillExecutionEngine, containerConfigResolver)", programSource, StringComparison.Ordinal);
        Assert.Contains("new ContainerIsolationRuntime(", programSource, StringComparison.Ordinal);
        Assert.Contains("NETBOT_BOT_CONTAINER_IMAGE", programSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Simulation", programSource, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("MockRuntime", programSource, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("RuntimeBridgeProtocol", runtimeSource, StringComparison.Ordinal);
        Assert.Contains("COPILOT_CLI_PATH", runtimeSource, StringComparison.Ordinal);
        Assert.DoesNotContain("simulation", runtimeSource, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CliOperations_CoverSetupHealthAndRecoveryFlows()
    {
        var root = CreateRoot();
        try
        {
            var setup = await RunAppAsync(root, "setup", "--json");
            Assert.Equal(0, setup.ExitCode);

            using var setupJson = JsonDocument.Parse(setup.StdOut);
            Assert.True(setupJson.RootElement.TryGetProperty("databasePath", out _));
            Assert.True(setupJson.RootElement.TryGetProperty("whatsAppConnectivity", out _));

            var status = await RunAppAsync(root, "status", "--json");
            Assert.Equal(0, status.ExitCode);
            using var statusJson = JsonDocument.Parse(status.StdOut);
            Assert.Equal(0, statusJson.RootElement.GetProperty("registeredGroups").GetInt32());

            var doctor = await RunAppAsync(root, "doctor", "--json");
            Assert.Equal(0, doctor.ExitCode);
            using var doctorJson = JsonDocument.Parse(doctor.StdOut);
            Assert.True(doctorJson.RootElement.GetProperty("rootExists").GetBoolean());
            Assert.True(doctorJson.RootElement.GetProperty("groupsDir").GetBoolean());
            Assert.True(doctorJson.RootElement.GetProperty("storeDir").GetBoolean());
            Assert.True(doctorJson.RootElement.GetProperty("agentRuntimeConfigured").GetBoolean());
            Assert.Equal("copilot-github-token", doctorJson.RootElement.GetProperty("agentRuntimeAuthPath").GetString());
            Assert.Equal("configured", doctorJson.RootElement.GetProperty("agentRuntimeCredentialStatus").GetString());
            Assert.True(doctorJson.RootElement.GetProperty("agentRuntimeConfigValid").GetBoolean());

            var skillsList = await RunAppAsync(root, "skills", "list", "--json");
            Assert.Equal(0, skillsList.ExitCode);
            using var skillsListJson = JsonDocument.Parse(skillsList.StdOut);
            Assert.Equal(JsonValueKind.Array, skillsListJson.RootElement.ValueKind);

            var skillsDoctor = await RunAppAsync(root, "skills", "doctor", "--json");
            Assert.Equal(0, skillsDoctor.ExitCode);
            using var skillsDoctorJson = JsonDocument.Parse(skillsDoctor.StdOut);
            Assert.Equal(JsonValueKind.Array, skillsDoctorJson.RootElement.ValueKind);
            Assert.True(skillsDoctorJson.RootElement.GetArrayLength() >= 3);

            var skillsValidate = await RunAppAsync(root, "skills", "validate", "--json");
            Assert.Equal(0, skillsValidate.ExitCode);
            using var skillsValidateJson = JsonDocument.Parse(skillsValidate.StdOut);
            var totalFiles = skillsValidateJson.RootElement.GetProperty("TotalFiles").GetInt32();
            var validFiles = skillsValidateJson.RootElement.GetProperty("ValidFiles").GetInt32();
            var invalidFiles = skillsValidateJson.RootElement.GetProperty("InvalidFiles").GetInt32();
            Assert.True(totalFiles >= 0);
            Assert.True(validFiles >= 0);
            Assert.True(invalidFiles >= 0);
            Assert.Equal(totalFiles, validFiles + invalidFiles);

            var skillsExplain = await RunAppAsync(root, "skills", "explain", "--input", "weekly digest report", "--json");
            Assert.Equal(0, skillsExplain.ExitCode);
            using var skillsExplainJson = JsonDocument.Parse(skillsExplain.StdOut);
            Assert.True(skillsExplainJson.RootElement.TryGetProperty("Matched", out _));
            Assert.True(skillsExplainJson.RootElement.TryGetProperty("Candidates", out var candidates));
            Assert.Equal(JsonValueKind.Array, candidates.ValueKind);

            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            var taskDue = DateTimeOffset.UtcNow.AddMinutes(10);
            await store.CreateTaskAsync(new ScheduledTask(
                Id: "recover-task",
                GroupFolder: "main",
                ChatJid: "main@g.us",
                Prompt: "recovery prompt",
                ScheduleType: "once",
                ScheduleValue: taskDue.ToString("O"),
                ContextMode: "isolated",
                NextRun: taskDue,
                LastRun: null,
                LastResult: null,
                Status: "active",
                CreatedAt: DateTimeOffset.UtcNow));

            var pause = await RunAppAsync(root, "tasks", "pause", "--id", "recover-task");
            Assert.Equal(0, pause.ExitCode);
            var pausedStore = new SqliteNetbotStore(root);
            await pausedStore.InitializeAsync();
            var paused = await pausedStore.GetTaskByIdAsync("recover-task");
            Assert.Equal("paused", paused!.Status);

            var resume = await RunAppAsync(root, "tasks", "resume", "--id", "recover-task");
            Assert.Equal(0, resume.ExitCode);
            var resumedStore = new SqliteNetbotStore(root);
            await resumedStore.InitializeAsync();
            var resumed = await resumedStore.GetTaskByIdAsync("recover-task");
            Assert.Equal("active", resumed!.Status);

            var cancel = await RunAppAsync(root, "tasks", "cancel", "--id", "recover-task");
            Assert.Equal(0, cancel.ExitCode);
            var deletedStore = new SqliteNetbotStore(root);
            await deletedStore.InitializeAsync();
            var deleted = await deletedStore.GetTaskByIdAsync("recover-task");
            Assert.Null(deleted);

            var schedule = await RunAppAsync(
                root,
                "schedule",
                "--group-folder", "main",
                "--chat-jid", "main@g.us",
                "--prompt", "scheduled by cli",
                "--type", "interval",
                "--value", "60000");
            Assert.Equal(0, schedule.ExitCode);

            var scheduledTasks = await store.GetAllTasksAsync();
            Assert.Contains(scheduledTasks, task => task.ChatJid == "main@g.us" && task.Prompt == "scheduled by cli");

            var programSource = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "netbot.App", "Program.cs"));
            Assert.Contains("case \"run\":", programSource, StringComparison.Ordinal);
            Assert.Contains("await RunAsync(rootPath", programSource, StringComparison.Ordinal);
            Assert.Contains("case \"send\":", programSource, StringComparison.Ordinal);
            Assert.Contains("case \"schedule\":", programSource, StringComparison.Ordinal);
            Assert.Contains("case \"skills\":", programSource, StringComparison.Ordinal);
            Assert.Contains("case \"validate\":", programSource, StringComparison.Ordinal);
            Assert.Contains("case \"explain\":", programSource, StringComparison.Ordinal);
        }
        finally
        {
            Cleanup(root);
        }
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

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Condition not met within {timeout}.");
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunAppAsync(string workingDirectory, params string[] args)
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

        psi.Environment["NETBOT_WHATSAPP_WEBHOOK_URL"] = "https://example.invalid/webhook";
        psi.Environment["NETBOT_CONTAINER_IMAGE"] = "ghcr.io/example/netbot-runtime:latest";
        psi.Environment["NETBOT_BOT_CONTAINER_IMAGE"] = "ghcr.io/example/netbot-bot:latest";
        psi.Environment["COPILOT_GITHUB_TOKEN"] = "github_pat_test";
        psi.Environment["NETBOT_DATA_DIR"] = workingDirectory;

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start netbot app process.");
        var stdOutTask = process.StandardOutput.ReadToEndAsync();
        var stdErrTask = process.StandardError.ReadToEndAsync();

        await process.WaitForExitAsync();

        return (process.ExitCode, await stdOutTask, await stdErrTask);
    }

    private static string ResolveAppDllPath()
    {
        // AssemblyName was set to "netbot" in netbot.App.csproj; fall back to legacy name for CI compat.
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
        var root = Path.Combine(Path.GetTempPath(), "netbot-dod-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Cleanup(string root)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        // SQLite may hold a brief lock on WAL/SHM files after the connection is garbage
        // collected. Retry with small backoffs before giving up (temp files; not fatal).
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(root, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(100 * (attempt + 1));
            }
            catch
            {
                // Best-effort cleanup; OS temp dir will eventually reclaim.
                return;
            }
        }
    }

    private sealed class CapturingRuntime : IAgentRuntime
    {
        private readonly AgentRunResult result;

        public CapturingRuntime(AgentRunResult result)
        {
            this.result = result;
        }

        public List<AgentRunRequest> Requests { get; } = new();

        public Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(result);
        }

        public async IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(AgentRunRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class CapturingChannel : IChannel
    {
        public string Name => "whatsapp";

        public bool IsConnected => true;

        public List<(string Jid, string Text)> Sent { get; } = new();

        public Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public bool OwnsJid(string jid)
        {
            return jid.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase);
        }

        public Task SendMessageAsync(string jid, string text, CancellationToken cancellationToken = default)
        {
            Sent.Add((jid, text));
            return Task.CompletedTask;
        }

        public Task SetTypingAsync(string jid, bool isTyping, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }
}