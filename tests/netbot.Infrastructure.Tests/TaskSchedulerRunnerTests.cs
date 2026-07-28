using netbot.Core.Channels;
using netbot.Core.Queue;
using netbot.Core.Runtime;
using netbot.Core.Storage;
using netbot.Infrastructure.Orchestration;
using netbot.Infrastructure.Scheduling;
using netbot.Infrastructure.Storage;

namespace netbot.Infrastructure.Tests;

public sealed class TaskSchedulerRunnerTests
{
    [Fact]
    public async Task RunDueTasksOnceAsync_ExecutesDueTaskAndPersistsRunLog()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetSessionAsync("group-a", "session-1");

            var now = DateTimeOffset.UtcNow;
            await store.CreateTaskAsync(new ScheduledTask(
                Id: "task-1",
                GroupFolder: "group-a",
                ChatJid: "group-a@g.us",
                Prompt: "summarize",
                ScheduleType: "interval",
                ScheduleValue: "60000",
                ContextMode: "group",
                NextRun: now.AddSeconds(-1),
                LastRun: null,
                LastResult: null,
                Status: "active",
                CreatedAt: now));

            var queue = new ImmediateGroupQueue();
            var runtime = new FakeRuntime(new AgentRunResult(true, "ok", "session-2", null));
            var scheduler = new TaskSchedulerRunner(store, queue, runtime);

            await scheduler.RunDueTasksOnceAsync(now);

            var task = await store.GetTaskByIdAsync("task-1");
            Assert.NotNull(task);
            Assert.Equal("active", task!.Status);
            Assert.NotNull(task.NextRun);
            Assert.True(task.NextRun > now);

            var sessions = await store.GetAllSessionsAsync();
            Assert.Equal("session-2", sessions["group-a"]);

            var logs = await store.GetTaskRunLogsAsync("task-1");
            Assert.Single(logs);
            Assert.Equal("success", logs[0].Status);
            Assert.Equal("ok", logs[0].Result);
            Assert.Null(logs[0].Error);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunDueTasksOnceAsync_IsolatedTaskStartsWithoutGroupSessionAndDoesNotOverwriteIt()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetSessionAsync("group-a", "group-session-1");

            var now = DateTimeOffset.UtcNow;
            await store.CreateTaskAsync(new ScheduledTask(
                Id: "task-isolated",
                GroupFolder: "group-a",
                ChatJid: "group-a@g.us",
                Prompt: "summarize privately",
                ScheduleType: "interval",
                ScheduleValue: "60000",
                ContextMode: "isolated",
                NextRun: now.AddSeconds(-1),
                LastRun: null,
                LastResult: null,
                Status: "active",
                CreatedAt: now));

            var queue = new ImmediateGroupQueue();
            var runtime = new CapturingRuntime(new AgentRunResult(true, "ok", "task-session-2", null));
            var scheduler = new TaskSchedulerRunner(store, queue, runtime);

            await scheduler.RunDueTasksOnceAsync(now);

            Assert.NotNull(runtime.LastRequest);
            Assert.Null(runtime.LastRequest!.SessionId);

            var sessions = await store.GetAllSessionsAsync();
            Assert.Equal("group-session-1", sessions["group-a"]);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunDueTasksOnceAsync_CompletesOnceTaskAfterRun()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            var now = DateTimeOffset.UtcNow;
            await store.CreateTaskAsync(new ScheduledTask(
                Id: "task-once",
                GroupFolder: "group-a",
                ChatJid: "group-a@g.us",
                Prompt: "one-time",
                ScheduleType: "once",
                ScheduleValue: now.AddMinutes(1).ToString("O"),
                ContextMode: "isolated",
                NextRun: now.AddSeconds(-1),
                LastRun: null,
                LastResult: null,
                Status: "active",
                CreatedAt: now));

            var scheduler = new TaskSchedulerRunner(store, new ImmediateGroupQueue(), new FakeRuntime(new AgentRunResult(true, "done", null, null)));
            await scheduler.RunDueTasksOnceAsync(now);

            var task = await store.GetTaskByIdAsync("task-once");
            Assert.NotNull(task);
            Assert.Equal("completed", task!.Status);
            Assert.Null(task.NextRun);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunDueTasksOnceAsync_LogsFailedRunWhenRuntimeThrows()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            var now = DateTimeOffset.UtcNow;
            await store.CreateTaskAsync(new ScheduledTask(
                Id: "task-fail",
                GroupFolder: "group-a",
                ChatJid: "group-a@g.us",
                Prompt: "failing",
                ScheduleType: "interval",
                ScheduleValue: "120000",
                ContextMode: "isolated",
                NextRun: now.AddSeconds(-1),
                LastRun: null,
                LastResult: null,
                Status: "active",
                CreatedAt: now));

            var scheduler = new TaskSchedulerRunner(store, new ImmediateGroupQueue(), new ThrowingRuntime());
            await scheduler.RunDueTasksOnceAsync(now);

            var logs = await store.GetTaskRunLogsAsync("task-fail");
            Assert.Single(logs);
            Assert.Equal("failed", logs[0].Status);
            Assert.NotNull(logs[0].Error);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunDueTasksOnceAsync_SendsResultMessageWhenConfigured()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            var now = DateTimeOffset.UtcNow;
            await store.CreateTaskAsync(new ScheduledTask(
                Id: "task-send",
                GroupFolder: "group-a",
                ChatJid: "group-a@g.us",
                Prompt: "send status",
                ScheduleType: "interval",
                ScheduleValue: "120000",
                ContextMode: "isolated",
                NextRun: now.AddSeconds(-1),
                LastRun: null,
                LastResult: null,
                Status: "active",
                CreatedAt: now));

            var sent = new List<(string Jid, string Text)>();
            var scheduler = new TaskSchedulerRunner(
                store,
                new ImmediateGroupQueue(),
                new FakeRuntime(new AgentRunResult(true, "done", null, null)),
                (jid, text, _) =>
                {
                    sent.Add((jid, text));
                    return Task.CompletedTask;
                });

            await scheduler.RunDueTasksOnceAsync(now);

            Assert.Single(sent);
            Assert.Equal("group-a@g.us", sent[0].Jid);
            Assert.Equal("done", sent[0].Text);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunDueTasksOnceAsync_UsesLiveUpdatesAndPublishesArtifactsWhenChannelProvided()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            var now = DateTimeOffset.UtcNow;
            await store.CreateTaskAsync(new ScheduledTask(
                Id: "task-live-assets",
                GroupFolder: "group-a",
                ChatJid: "group-a@g.us",
                Prompt: "create artifact",
                ScheduleType: "interval",
                ScheduleValue: "120000",
                ContextMode: "isolated",
                NextRun: now.AddSeconds(-1),
                LastRun: null,
                LastResult: null,
                Status: "active",
                CreatedAt: now));

            var sent = new List<(string Jid, string Text)>();
            var channel = new LiveAssetChannel();
            var scheduler = new TaskSchedulerRunner(
                store,
                new ImmediateGroupQueue(),
                new StreamingArtifactRuntime(root, "group-a"),
                skillPromptAugmentor: null,
                workspaceContextLoader: null,
                runtimeCapabilityProfileResolver: null,
                sendMessage: (jid, text, _) =>
                {
                    sent.Add((jid, text));
                    return Task.CompletedTask;
                },
                channel: channel,
                streamingStatusOptions: new StreamingStatusOptions(
                    Enabled: true,
                    InitialDelay: TimeSpan.FromMilliseconds(1),
                    MinInterval: TimeSpan.FromMilliseconds(1),
                    MaxMessages: 2,
                    CheckInterval: TimeSpan.FromMilliseconds(1)),
                rootPath: root);

            await scheduler.RunDueTasksOnceAsync(now);

            Assert.Empty(sent);
            Assert.True(channel.Live.Count >= 2);
            Assert.Equal("pending", channel.Live[0].State);
            Assert.Equal("completed", channel.Live[^1].State);
            Assert.Single(channel.PublishedAssets);
            Assert.Equal("ready", channel.PublishedAssets[0].Caption);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunDueTasksOnceAsync_DisablesTaskAfterRepeatedTimeouts()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            var now = DateTimeOffset.UtcNow;
            await store.CreateTaskAsync(new ScheduledTask(
                Id: "task-timeout",
                GroupFolder: "group-a",
                ChatJid: "group-a@g.us",
                Prompt: "slow",
                ScheduleType: "interval",
                ScheduleValue: "1000",
                ContextMode: "isolated",
                NextRun: now.AddSeconds(-1),
                LastRun: null,
                LastResult: null,
                Status: "active",
                CreatedAt: now));

            var scheduler = new TaskSchedulerRunner(
                store,
                new ImmediateGroupQueue(),
                new DelayedRuntime(TimeSpan.FromMilliseconds(200)),
                options: new SchedulerOptions(
                    PollInterval: TimeSpan.FromSeconds(5),
                    TaskTimeout: TimeSpan.FromMilliseconds(25),
                    MaxConsecutiveFailures: 2,
                    FailureBackoffCap: TimeSpan.FromSeconds(2)));

            await scheduler.RunDueTasksOnceAsync(now);

            var firstAttempt = await store.GetTaskByIdAsync("task-timeout");
            Assert.NotNull(firstAttempt);
            Assert.Equal("active", firstAttempt!.Status);
            Assert.Equal(1, firstAttempt.ConsecutiveFailureCount);
            Assert.Equal("failed", firstAttempt.LastStatus);
            Assert.NotNull(firstAttempt.LastError);

            await store.UpdateTaskAsync("task-timeout", new TaskUpdate(NextRun: DateTimeOffset.UtcNow.AddSeconds(-1)));
            await scheduler.RunDueTasksOnceAsync(DateTimeOffset.UtcNow);

            var secondAttempt = await store.GetTaskByIdAsync("task-timeout");
            Assert.NotNull(secondAttempt);
            Assert.Equal("disabled", secondAttempt!.Status);
            Assert.Equal(2, secondAttempt.ConsecutiveFailureCount);
            Assert.NotNull(secondAttempt.DisabledAt);
            Assert.Null(secondAttempt.NextRun);
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "netbot-scheduler-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ImmediateGroupQueue : IGroupQueue
    {
        public void SetProcessMessagesHandler(Func<string, CancellationToken, Task<bool>> handler)
        {
        }

        public void EnqueueMessageCheck(string groupJid)
        {
        }

        public void EnqueueTask(string groupJid, string taskId, Func<CancellationToken, Task> taskWork)
        {
            taskWork(CancellationToken.None).GetAwaiter().GetResult();
        }

        public Task ShutdownAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    private sealed class FakeRuntime : IAgentRuntime
    {
        private readonly AgentRunResult result;

        public FakeRuntime(AgentRunResult result)
        {
            this.result = result;
        }

        public Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(result);
        }

        public async IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(AgentRunRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class CapturingRuntime : IAgentRuntime
    {
        private readonly AgentRunResult result;

        public CapturingRuntime(AgentRunResult result)
        {
            this.result = result;
        }

        public AgentRunRequest? LastRequest { get; private set; }

        public Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(result);
        }

        public async IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(AgentRunRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class ThrowingRuntime : IAgentRuntime
    {
        public Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("runtime exploded");
        }

        public async IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(AgentRunRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class DelayedRuntime : IAgentRuntime
    {
        private readonly TimeSpan delay;

        public DelayedRuntime(TimeSpan delay)
        {
            this.delay = delay;
        }

        public async Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            await Task.Delay(delay, cancellationToken);
            return new AgentRunResult(true, "slow", null, null);
        }

        public async IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(AgentRunRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class StreamingArtifactRuntime : IAgentRuntime
    {
        private readonly string root;
        private readonly string groupFolder;

        public StreamingArtifactRuntime(string root, string groupFolder)
        {
            this.root = root;
            this.groupFolder = groupFolder;
        }

        public Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new AgentRunResult(true, "ready", null, null));
        }

        public async IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(AgentRunRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var filesDir = Path.Combine(root, "data", "sessions", groupFolder, "copilot-config", "session-state", Guid.NewGuid().ToString("N"), "files");
            Directory.CreateDirectory(filesDir);
            await File.WriteAllTextAsync(Path.Combine(filesDir, "report.pdf"), "pdf-bytes", cancellationToken);

            yield return new AgentStreamEvent(AgentStreamEventTypes.Reasoning, null, null, DateTimeOffset.UtcNow);
            await Task.Delay(20, cancellationToken);
            yield return new AgentStreamEvent(AgentStreamEventTypes.Text, "ready", null, DateTimeOffset.UtcNow);
        }
    }

    private sealed class LiveAssetChannel : IChannel, ILiveActivityAwareChannel, IAssetAwareChannel
    {
        public string Name => "discord";

        public bool IsConnected => true;

        public List<ChannelLiveActivity> Live { get; } = new();

        public List<(ChannelOutboundAsset Asset, string? Caption)> PublishedAssets { get; } = new();

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public bool OwnsJid(string jid) => jid.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase);

        public Task SendMessageAsync(string jid, string text, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task SetTypingAsync(string jid, bool isTyping, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task PublishLiveAsync(string jid, ChannelLiveActivity live, CancellationToken cancellationToken = default)
        {
            Live.Add(live);
            return Task.CompletedTask;
        }

        public Task PublishAssetAsync(string jid, ChannelOutboundAsset asset, string? caption, ChannelFallbackPolicy fallback, CancellationToken cancellationToken = default)
        {
            PublishedAssets.Add((asset, caption));
            return Task.CompletedTask;
        }
    }
}
