using System.Text.Json;
using netbot.Core.Channels;
using netbot.Core.Queue;
using netbot.Core.Runtime;
using netbot.Core.Storage;
using netbot.Infrastructure.Orchestration;
using netbot.Infrastructure.Storage;

namespace netbot.Infrastructure.Tests;

public sealed class MessageOrchestratorTests
{
    [Fact]
    public async Task RunOnceAsync_ProcessesNewMessagesAndSendsReply()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));

            var incomingTimestamp = DateTimeOffset.UtcNow;
            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user",
                SenderName: "User",
                Content: "hello agent",
                Timestamp: incomingTimestamp,
                IsFromMe: false,
                IsBotMessage: false));

            var queue = new InlineProcessQueue();
            var runtime = new FixedRuntime(new AgentRunResult(true, "hi there", "session-2", null));
            var channel = new CapturingChannel(static jid =>
                jid.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase)
                || jid.EndsWith("@discord-ts", StringComparison.OrdinalIgnoreCase));
            var orchestrator = new MessageOrchestrator(store, queue, runtime, channel, botPrefix: "netbot");

            await orchestrator.RunOnceAsync();

            Assert.Single(channel.Sent);
            Assert.Equal("alpha@g.us", channel.Sent[0].Jid);
            Assert.Equal("hi there", channel.Sent[0].Text);

            var globalCursor = await store.GetRouterStateAsync("router.lastTimestamp");
            Assert.Equal(incomingTimestamp.ToString("O"), globalCursor);

            var groupCursor = await store.GetRouterStateAsync("router.group.alpha-folder.lastTimestamp");
            Assert.Equal(incomingTimestamp.ToString("O"), groupCursor);

            var sessions = await store.GetAllSessionsAsync();
            Assert.Equal("session-2", sessions["alpha-folder"]);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_RuntimeFailureReturnsNoOutbound()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));

            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user",
                SenderName: "User",
                Content: "hello agent",
                Timestamp: DateTimeOffset.UtcNow,
                IsFromMe: false,
                IsBotMessage: false));

            var queue = new InlineProcessQueue();
            var runtime = new FixedRuntime(new AgentRunResult(false, null, null, "runtime failed"));
            var channel = new CapturingChannel();
            var orchestrator = new MessageOrchestrator(store, queue, runtime, channel, botPrefix: "netbot");

            await orchestrator.RunOnceAsync();

            Assert.Empty(channel.Sent);
            Assert.Null(await store.GetRouterStateAsync("router.lastTimestamp"));
            Assert.Null(await store.GetRouterStateAsync("router.group.alpha-folder.lastTimestamp"));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_RuntimeFailure_DoesNotImmediatelyReprocessClaimedMessages()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));

            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user",
                SenderName: "User",
                Content: "hello agent",
                Timestamp: DateTimeOffset.UtcNow,
                IsFromMe: false,
                IsBotMessage: false));

            var failingQueue = new InlineProcessQueue();
            var failingRuntime = new FixedRuntime(new AgentRunResult(false, null, null, "runtime failed"));
            var failingChannel = new CapturingChannel();
            var failingOrchestrator = new MessageOrchestrator(store, failingQueue, failingRuntime, failingChannel, botPrefix: "netbot");

            await failingOrchestrator.RunOnceAsync();

            var retryQueue = new InlineProcessQueue();
            var retryRuntime = new ThrowingRuntime();
            var retryChannel = new CapturingChannel();
            var retryOrchestrator = new MessageOrchestrator(store, retryQueue, retryRuntime, retryChannel, botPrefix: "netbot");

            await retryOrchestrator.RunOnceAsync();

            Assert.Empty(failingChannel.Sent);
            Assert.Empty(retryChannel.Sent);
            Assert.Null(await store.GetRouterStateAsync("router.lastTimestamp"));
            Assert.Null(await store.GetRouterStateAsync("router.group.alpha-folder.lastTimestamp"));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_RequiresTriggerForNonMainWhenConfigured()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, true, null));

            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user",
                SenderName: "User",
                Content: "hello there",
                Timestamp: DateTimeOffset.UtcNow,
                IsFromMe: false,
                IsBotMessage: false));

            var queue = new InlineProcessQueue();
            var runtime = new FixedRuntime(new AgentRunResult(true, "hi", null, null));
            var channel = new CapturingChannel();
            var orchestrator = new MessageOrchestrator(store, queue, runtime, channel, botPrefix: "netbot");

            await orchestrator.RunOnceAsync();

            Assert.Empty(channel.Sent);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_DoesNotLeakSessionAcrossGroups()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));
            await store.SetRegisteredGroupAsync("beta@g.us", new RegisteredGroup("Beta", "beta-folder", "@netbot", DateTimeOffset.UtcNow, false, null));

            await store.SetSessionAsync("alpha-folder", "alpha-session");
            await store.SetSessionAsync("beta-folder", "beta-session");

            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user",
                SenderName: "User",
                Content: "hello alpha",
                Timestamp: DateTimeOffset.UtcNow,
                IsFromMe: false,
                IsBotMessage: false));

            var queue = new InlineProcessQueue();
            var runtime = new EchoSessionRuntime();
            var channel = new CapturingChannel();
            var orchestrator = new MessageOrchestrator(store, queue, runtime, channel, botPrefix: "netbot");

            await orchestrator.RunOnceAsync();

            var sessions = await store.GetAllSessionsAsync();
            Assert.Equal("alpha-next", sessions["alpha-folder"]);
            Assert.Equal("beta-session", sessions["beta-folder"]);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_RoutesSharedChatByInstanceBinding()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null, AgentId: "alpha-agent"));
            await store.SetRegisteredGroupAsync("beta@g.us", new RegisteredGroup("Beta", "beta-folder", "@netbot", DateTimeOffset.UtcNow, false, null, AgentId: "beta-agent"));
            await store.SetRouteBindingAsync(new RouteBinding(
                BindingId: "binding-discord-beta",
                AgentId: "beta-agent",
                ChannelId: "discord-ts",
                InstanceId: "discord-ts--discord-claude",
                ChatJid: "ops@discord-ts",
                Priority: 10,
                Enabled: true,
                CreatedAt: DateTimeOffset.UtcNow,
                UpdatedAt: DateTimeOffset.UtcNow));

            var incomingTimestamp = DateTimeOffset.UtcNow;
            await store.StoreChatMetadataAsync("ops@discord-ts", incomingTimestamp, "Ops");
            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-route-1",
                ChatJid: "ops@discord-ts",
                Sender: "user",
                SenderName: "User",
                Content: "hello beta",
                Timestamp: incomingTimestamp,
                IsFromMe: false,
                IsBotMessage: false,
                Route: new MessageRouteMetadata(
                    ChannelId: "discord-ts",
                    InstanceId: "discord-ts--discord-claude",
                    ExternalChatId: "ops@discord-ts",
                    ExternalThreadId: null,
                    RouteBindingId: "binding-discord-beta",
                    EndpointId: "discord-claude")));

            var queue = new InlineProcessQueue();
            var runtime = new FixedRuntime(new AgentRunResult(true, "beta reply", "beta-session-2", null));
            var channel = new CapturingChannel(static jid =>
                jid.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase)
                || jid.EndsWith("@discord-ts", StringComparison.OrdinalIgnoreCase));
            var orchestrator = new MessageOrchestrator(store, queue, runtime, channel, botPrefix: "netbot");

            await orchestrator.RunOnceAsync();

            Assert.Single(channel.Sent);
            Assert.Equal("ops@discord-ts", channel.Sent[0].Jid);
            var sessions = await store.GetAllSessionsAsync();
            Assert.Equal("beta-session-2", sessions["beta-folder"]);
            Assert.False(sessions.ContainsKey("alpha-folder"));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_DoesNotReprocessMessagesAfterRestart()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));

            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user",
                SenderName: "User",
                Content: "hello once",
                Timestamp: DateTimeOffset.UtcNow,
                IsFromMe: false,
                IsBotMessage: false));

            var firstQueue = new InlineProcessQueue();
            var firstRuntime = new FixedRuntime(new AgentRunResult(true, "first reply", "session-1", null));
            var firstChannel = new CapturingChannel();
            var firstOrchestrator = new MessageOrchestrator(store, firstQueue, firstRuntime, firstChannel, botPrefix: "netbot");

            await firstOrchestrator.RunOnceAsync();
            Assert.Single(firstChannel.Sent);

            var secondQueue = new InlineProcessQueue();
            var secondRuntime = new FixedRuntime(new AgentRunResult(true, "should not send", "session-2", null));
            var secondChannel = new CapturingChannel();
            var secondOrchestrator = new MessageOrchestrator(store, secondQueue, secondRuntime, secondChannel, botPrefix: "netbot");

            await secondOrchestrator.RunOnceAsync();

            Assert.Empty(secondChannel.Sent);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_ReplayedBatch_DedupesOutboundReply()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));

            var incomingTimestamp = DateTimeOffset.UtcNow;
            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user",
                SenderName: "User",
                Content: "hello once",
                Timestamp: incomingTimestamp,
                IsFromMe: false,
                IsBotMessage: false));

            var channel = new CapturingChannel();

            var firstQueue = new InlineProcessQueue();
            var firstRuntime = new FixedRuntime(new AgentRunResult(true, "first reply", "session-1", null));
            var firstOrchestrator = new MessageOrchestrator(store, firstQueue, firstRuntime, channel, botPrefix: "netbot");

            await firstOrchestrator.RunOnceAsync();

            await store.SetRouterStateAsync("router.lastTimestamp", DateTimeOffset.MinValue.ToString("O"));
            await store.SetRouterStateAsync("router.group.alpha-folder.lastTimestamp", DateTimeOffset.MinValue.ToString("O"));

            var secondQueue = new InlineProcessQueue();
            var secondRuntime = new FixedRuntime(new AgentRunResult(true, "first reply", "session-2", null));
            var secondOrchestrator = new MessageOrchestrator(store, secondQueue, secondRuntime, channel, botPrefix: "netbot");

            await secondOrchestrator.RunOnceAsync();

            Assert.Single(channel.Sent);
            Assert.Single(channel.DeliveredDedupeKeys);
            Assert.Equal("first reply", channel.Sent[0].Text);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_EnsuresWorkspaceBeforeRuntimeWhenHookProvided()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));

            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user",
                SenderName: "User",
                Content: "hello agent",
                Timestamp: DateTimeOffset.UtcNow,
                IsFromMe: false,
                IsBotMessage: false));

            var queue = new InlineProcessQueue();
            var runtime = new WorkspaceAssertingRuntime(root, "alpha-folder");
            var channel = new CapturingChannel();
            var ensuredFolders = new List<string>();
            var orchestrator = new MessageOrchestrator(
                store,
                queue,
                runtime,
                channel,
                ensureGroupWorkspaceReady: (groupFolder, _) =>
                {
                    ensuredFolders.Add(groupFolder);
                    Directory.CreateDirectory(Path.Combine(root, "groups", groupFolder, "skills"));
                    return Task.CompletedTask;
                },
                botPrefix: "netbot");

            await orchestrator.RunOnceAsync();

            Assert.Equal(new[] { "alpha-folder" }, ensuredFolders);
            Assert.Single(channel.Sent);
            Assert.Equal("workspace ready", channel.Sent[0].Text);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_UsesXmlPromptEnvelopeAndOutboundFormatting()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));

            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user@s.whatsapp.net",
                SenderName: "",
                Content: "hello   from\n\nagent",
                Timestamp: DateTimeOffset.UtcNow,
                IsFromMe: false,
                IsBotMessage: false));

            var queue = new InlineProcessQueue();
            var runtime = new CapturingRuntime(new AgentRunResult(true, "  reply with space  ", null, null));
            var channel = new CapturingChannel();
            var orchestrator = new MessageOrchestrator(store, queue, runtime, channel, botPrefix: "netbot");

            await orchestrator.RunOnceAsync();

            Assert.Single(runtime.Requests);
            Assert.Contains("<messages>", runtime.Requests[0].Prompt, StringComparison.Ordinal);
            Assert.Contains("<message sender=\"user@s.whatsapp.net\"", runtime.Requests[0].Prompt, StringComparison.Ordinal);
            Assert.Contains(">hello   from", runtime.Requests[0].Prompt, StringComparison.Ordinal);
            Assert.Contains("agent</message>", runtime.Requests[0].Prompt, StringComparison.Ordinal);

            Assert.Single(channel.Sent);
            Assert.Equal("reply with space", channel.Sent[0].Text);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_StreamingRuntime_AccumulatesChunksAndUpdatesSession()
    {
        // Verify that when StreamTurnAsync yields text chunks, the orchestrator
        // accumulates them into a single reply and updates the session from the stream.
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));

            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user",
                SenderName: "User",
                Content: "hello streaming",
                Timestamp: DateTimeOffset.UtcNow,
                IsFromMe: false,
                IsBotMessage: false));

            var queue = new InlineProcessQueue();
            // Yields two text chunks and a session ID via the stream.
            var runtime = new StreamingRuntime(
                new AgentStreamEvent("text", "hello ", "stream-session", DateTimeOffset.UtcNow),
                new AgentStreamEvent("text", "world", null, DateTimeOffset.UtcNow));
            var channel = new CapturingChannel();
            var orchestrator = new MessageOrchestrator(store, queue, runtime, channel, botPrefix: "netbot");

            await orchestrator.RunOnceAsync();

            // Chunks should be joined without extra spacing beyond what the events contain.
            Assert.Single(channel.Sent);
            Assert.Equal("hello world", channel.Sent[0].Text);

            // Session comes from the first event that provides a NewSessionId.
            var sessions = await store.GetAllSessionsAsync();
            Assert.Equal("stream-session", sessions["alpha-folder"]);

            // Typing was set on while processing, then cleared at the end.
            Assert.Contains(channel.TypingCalls, call => call.Jid == "alpha@g.us" && call.IsTyping);
            Assert.Contains(channel.TypingCalls, call => call.Jid == "alpha@g.us" && !call.IsTyping);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_StreamingRuntime_SendsProgressUpdatesBeforeFinalReply()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));

            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user",
                SenderName: "User",
                Content: "hello streaming",
                Timestamp: DateTimeOffset.UtcNow,
                IsFromMe: false,
                IsBotMessage: false));

            var queue = new InlineProcessQueue();
            var runtime = new DelayedStreamingRuntime(
                (new AgentStreamEvent(AgentStreamEventTypes.Reasoning, null, null, DateTimeOffset.UtcNow), TimeSpan.FromMilliseconds(20)),
                (new AgentStreamEvent(AgentStreamEventTypes.Tool, null, null, DateTimeOffset.UtcNow), TimeSpan.FromMilliseconds(20)),
                (new AgentStreamEvent(AgentStreamEventTypes.Text, "done", null, DateTimeOffset.UtcNow), TimeSpan.Zero));
            var channel = new CapturingChannel();
            var orchestrator = new MessageOrchestrator(
                store,
                queue,
                runtime,
                channel,
                streamingStatusOptions: new StreamingStatusOptions(
                    Enabled: true,
                    InitialDelay: TimeSpan.FromMilliseconds(1),
                    MinInterval: TimeSpan.FromMilliseconds(1),
                    MaxMessages: 2,
                    CheckInterval: TimeSpan.FromMilliseconds(1)),
                botPrefix: "netbot");

            await orchestrator.RunOnceAsync();

            Assert.Equal(3, channel.Sent.Count);
            Assert.Equal("netbot is thinking...", channel.Sent[0].Text);
            Assert.Equal("netbot is using tools...", channel.Sent[1].Text);
            Assert.Equal("done", channel.Sent[2].Text);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_StreamingRuntime_UsesProgressAwareChannelUpdates()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));

            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user",
                SenderName: "User",
                Content: "hello streaming",
                Timestamp: DateTimeOffset.UtcNow,
                IsFromMe: false,
                IsBotMessage: false));

            var queue = new InlineProcessQueue();
            var runtime = new DelayedStreamingRuntime(
                (new AgentStreamEvent(AgentStreamEventTypes.Reasoning, null, null, DateTimeOffset.UtcNow), TimeSpan.FromMilliseconds(20)),
                (new AgentStreamEvent(AgentStreamEventTypes.Tool, null, null, DateTimeOffset.UtcNow), TimeSpan.FromMilliseconds(20)),
                (new AgentStreamEvent(AgentStreamEventTypes.Text, "done", null, DateTimeOffset.UtcNow), TimeSpan.Zero));
            var channel = new ProgressCapturingChannel();
            var orchestrator = new MessageOrchestrator(
                store,
                queue,
                runtime,
                channel,
                streamingStatusOptions: new StreamingStatusOptions(
                    Enabled: true,
                    InitialDelay: TimeSpan.FromMilliseconds(1),
                    MinInterval: TimeSpan.FromMilliseconds(1),
                    MaxMessages: 2,
                    CheckInterval: TimeSpan.FromMilliseconds(1)),
                botPrefix: "netbot");

            await orchestrator.RunOnceAsync();

            Assert.Single(channel.Sent);
            Assert.Equal("done", channel.Sent[0].Text);
            Assert.Equal(3, channel.Progress.Count);
            Assert.Equal("netbot is thinking...", channel.Progress[0].Text);
            Assert.Equal("netbot is using tools...", channel.Progress[1].Text);
            Assert.True(channel.Progress[2].IsCompleted);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_StreamingRuntime_UsesLiveActivityUpdates()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));

            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user",
                SenderName: "User",
                Content: "hello streaming",
                Timestamp: DateTimeOffset.UtcNow,
                IsFromMe: false,
                IsBotMessage: false));

            var queue = new InlineProcessQueue();
            var runtime = new DelayedStreamingRuntime(
                (new AgentStreamEvent(AgentStreamEventTypes.Reasoning, null, null, DateTimeOffset.UtcNow), TimeSpan.FromMilliseconds(20)),
                (new AgentStreamEvent(AgentStreamEventTypes.Tool, null, null, DateTimeOffset.UtcNow), TimeSpan.FromMilliseconds(20)),
                (new AgentStreamEvent(AgentStreamEventTypes.Text, "done", null, DateTimeOffset.UtcNow), TimeSpan.Zero));
            var channel = new LiveCapturingChannel();
            var orchestrator = new MessageOrchestrator(
                store,
                queue,
                runtime,
                channel,
                streamingStatusOptions: new StreamingStatusOptions(
                    Enabled: true,
                    InitialDelay: TimeSpan.FromMilliseconds(1),
                    MinInterval: TimeSpan.FromMilliseconds(1),
                    MaxMessages: 2,
                    CheckInterval: TimeSpan.FromMilliseconds(1)),
                rootPath: root,
                botPrefix: "netbot");

            await orchestrator.RunOnceAsync();

            Assert.Single(channel.Sent);
            Assert.Equal("done", channel.Sent[0].Text);
            Assert.Equal(3, channel.Live.Count);
            Assert.Equal("pending", channel.Live[0].State);
            Assert.Equal("netbot is thinking...", channel.Live[0].Text);
            Assert.Equal("running", channel.Live[1].State);
            Assert.Equal("netbot is using tools...", channel.Live[1].Text);
            Assert.Equal("completed", channel.Live[2].State);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_PublishesRuntimeArtifactsAsOutboundAssets()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));

            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user",
                SenderName: "User",
                Content: "make a file",
                Timestamp: DateTimeOffset.UtcNow,
                IsFromMe: false,
                IsBotMessage: false));

            var queue = new InlineProcessQueue();
            var runtime = new ArtifactProducingRuntime(root, "alpha-folder", "chart.png", "png-bytes", new AgentRunResult(true, "see attached", null, null));
            var channel = new AssetCapturingChannel();
            var orchestrator = new MessageOrchestrator(
                store,
                queue,
                runtime,
                channel,
                rootPath: root,
                botPrefix: "netbot");

            await orchestrator.RunOnceAsync();

            Assert.Empty(channel.Sent);
            Assert.Single(channel.PublishedAssets);
            Assert.Equal("alpha@g.us", channel.PublishedAssets[0].Jid);
            Assert.Equal("image", channel.PublishedAssets[0].Asset.Kind);
            Assert.Equal("see attached", channel.PublishedAssets[0].Caption);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_DirectiveReset_ClearsSessionAndReplies()
    {
        // /reset should delete the group session and send a confirmation reply.
        // The runtime must NOT be called.
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));
            await store.SetSessionAsync("alpha-folder", "existing-session");

            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user",
                SenderName: "User",
                Content: "/reset",
                Timestamp: DateTimeOffset.UtcNow,
                IsFromMe: false,
                IsBotMessage: false));

            var queue = new InlineProcessQueue();
            var runtime = new ThrowingRuntime(); // must not be called
            var channel = new CapturingChannel();
            var orchestrator = new MessageOrchestrator(store, queue, runtime, channel, botPrefix: "netbot");

            await orchestrator.RunOnceAsync();

            // Session deleted.
            var sessions = await store.GetAllSessionsAsync();
            Assert.False(sessions.ContainsKey("alpha-folder"));

            // Confirmation reply sent.
            Assert.Single(channel.Sent);
            Assert.Contains("[Session reset. Starting fresh.]", channel.Sent[0].Text, StringComparison.Ordinal);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_DirectiveResetBang_ClearsSessionAndReplies()
    {
        // !reset (bang variant) must behave identically to /reset.
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));
            await store.SetSessionAsync("alpha-folder", "existing-session");

            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user",
                SenderName: "User",
                Content: "!reset",
                Timestamp: DateTimeOffset.UtcNow,
                IsFromMe: false,
                IsBotMessage: false));

            var queue = new InlineProcessQueue();
            var runtime = new ThrowingRuntime();
            var channel = new CapturingChannel();
            var orchestrator = new MessageOrchestrator(store, queue, runtime, channel, botPrefix: "netbot");

            await orchestrator.RunOnceAsync();

            var sessions = await store.GetAllSessionsAsync();
            Assert.False(sessions.ContainsKey("alpha-folder"));
            Assert.Single(channel.Sent);
            Assert.Contains("[Session reset. Starting fresh.]", channel.Sent[0].Text, StringComparison.Ordinal);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_DirectiveStatus_RepliesWithGroupInfo()
    {
        // /status should reply with group name, folder, session, and effective runtime settings — no runtime call.
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync(
                "alpha@g.us",
                new RegisteredGroup(
                    "Alpha",
                    "alpha-folder",
                    "@netbot",
                    DateTimeOffset.UtcNow,
                    false,
                    "{\"runtime\":{\"model\":\"gpt-5-mini\",\"reasoningEffort\":\"high\"}}"));
            await store.SetSessionAsync("alpha-folder", "my-session-id");

            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user",
                SenderName: "User",
                Content: "/status",
                Timestamp: DateTimeOffset.UtcNow,
                IsFromMe: false,
                IsBotMessage: false));

            var queue = new InlineProcessQueue();
            var runtime = new ThrowingRuntime();
            var channel = new CapturingChannel();
            var orchestrator = new MessageOrchestrator(store, queue, runtime, channel, botPrefix: "netbot");

            await orchestrator.RunOnceAsync();

            Assert.Single(channel.Sent);
            var reply = channel.Sent[0].Text;
            Assert.Contains("Alpha", reply, StringComparison.Ordinal);
            Assert.Contains("alpha-folder", reply, StringComparison.Ordinal);
            Assert.Contains("my-session-id", reply, StringComparison.Ordinal);
            Assert.Contains("gpt-5-mini", reply, StringComparison.Ordinal);
            Assert.Contains("high", reply, StringComparison.Ordinal);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_DirectiveModels_RepliesWithCurrentAndAllowedState()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync(
                "alpha@g.us",
                new RegisteredGroup(
                    "Alpha",
                    "alpha-folder",
                    "@netbot",
                    DateTimeOffset.UtcNow,
                    false,
                    "{\"runtime\":{\"model\":\"gpt-5-mini\"}}"));

            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user",
                SenderName: "User",
                Content: "/models",
                Timestamp: DateTimeOffset.UtcNow,
                IsFromMe: false,
                IsBotMessage: false));

            var queue = new InlineProcessQueue();
            var runtime = new ThrowingRuntime();
            var channel = new CapturingChannel();
            var orchestrator = new MessageOrchestrator(store, queue, runtime, channel, botPrefix: "netbot");

            await orchestrator.RunOnceAsync();

            Assert.Single(channel.Sent);
            Assert.Contains("Current model: gpt-5-mini", channel.Sent[0].Text, StringComparison.Ordinal);
            Assert.Contains("Allowed models: (not restricted)", channel.Sent[0].Text, StringComparison.Ordinal);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_DirectiveModel_PersistsPerGroupOverride()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));

            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user",
                SenderName: "User",
                Content: ":model gpt-5",
                Timestamp: DateTimeOffset.UtcNow,
                IsFromMe: false,
                IsBotMessage: false));

            var queue = new InlineProcessQueue();
            var runtime = new ThrowingRuntime();
            var channel = new CapturingChannel();
            var orchestrator = new MessageOrchestrator(store, queue, runtime, channel, botPrefix: "netbot");

            await orchestrator.RunOnceAsync();

            var groups = await store.GetAllRegisteredGroupsAsync();
            var updated = groups["alpha@g.us"];
            using var json = JsonDocument.Parse(updated.ContainerConfigJson!);
            Assert.Equal("gpt-5", json.RootElement.GetProperty("runtime").GetProperty("model").GetString());
            Assert.Single(channel.Sent);
            Assert.Contains("Runtime model set to gpt-5.", channel.Sent[0].Text, StringComparison.Ordinal);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_DirectiveThink_PersistsPerGroupReasoningOverride()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));

            await store.StoreMessageAsync(new NewMessage(
                Id: "msg-1",
                ChatJid: "alpha@g.us",
                Sender: "user",
                SenderName: "User",
                Content: ":think high",
                Timestamp: DateTimeOffset.UtcNow,
                IsFromMe: false,
                IsBotMessage: false));

            var queue = new InlineProcessQueue();
            var runtime = new ThrowingRuntime();
            var channel = new CapturingChannel();
            var orchestrator = new MessageOrchestrator(store, queue, runtime, channel, botPrefix: "netbot");

            await orchestrator.RunOnceAsync();

            var groups = await store.GetAllRegisteredGroupsAsync();
            var updated = groups["alpha@g.us"];
            using var json = JsonDocument.Parse(updated.ContainerConfigJson!);
            Assert.Equal("high", json.RootElement.GetProperty("runtime").GetProperty("reasoningEffort").GetString());
            Assert.Single(channel.Sent);
            Assert.Contains("Thinking set to high.", channel.Sent[0].Text, StringComparison.Ordinal);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RunOnceAsync_DirectiveInMultiMessageBatch_GoesToRuntime()
    {
        // When a batch has more than one message, directives are NOT intercepted —
        // the whole batch is forwarded to the runtime as normal.
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "@netbot", DateTimeOffset.UtcNow, false, null));

            var t = DateTimeOffset.UtcNow;
            await store.StoreMessageAsync(new NewMessage("msg-1", "alpha@g.us", "user", "User", "/reset", t, false, false));
            await store.StoreMessageAsync(new NewMessage("msg-2", "alpha@g.us", "user", "User", "hello", t.AddSeconds(1), false, false));

            var queue = new InlineProcessQueue();
            var runtime = new FixedRuntime(new AgentRunResult(true, "ok", null, null));
            var channel = new CapturingChannel();
            var orchestrator = new MessageOrchestrator(store, queue, runtime, channel, botPrefix: "netbot");

            await orchestrator.RunOnceAsync();

            // Runtime should have been called (two messages, directive bypass skipped).
            Assert.Single(channel.Sent);
            Assert.Equal("ok", channel.Sent[0].Text);
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "netbot-orchestrator-tests", Guid.NewGuid().ToString("N"));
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

    private sealed class InlineProcessQueue : IGroupQueue
    {
        private Func<string, CancellationToken, Task<bool>>? processHandler;

        public void SetProcessMessagesHandler(Func<string, CancellationToken, Task<bool>> handler)
        {
            processHandler = handler;
        }

        public void EnqueueMessageCheck(string groupJid)
        {
            processHandler?.Invoke(groupJid, CancellationToken.None).GetAwaiter().GetResult();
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

    private sealed class FixedRuntime : IAgentRuntime
    {
        private readonly AgentRunResult result;

        public FixedRuntime(AgentRunResult result)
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

    private sealed class EchoSessionRuntime : IAgentRuntime
    {
        public Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            var nextSession = string.Equals(request.GroupFolder, "alpha-folder", StringComparison.Ordinal)
                ? "alpha-next"
                : request.SessionId;

            return Task.FromResult(new AgentRunResult(true, "ok", nextSession, null));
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

    private sealed class WorkspaceAssertingRuntime : IAgentRuntime
    {
        private readonly string root;
        private readonly string groupFolder;

        public WorkspaceAssertingRuntime(string root, string groupFolder)
        {
            this.root = root;
            this.groupFolder = groupFolder;
        }

        public Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            Assert.True(Directory.Exists(Path.Combine(root, "groups", groupFolder, "skills")));
            return Task.FromResult(new AgentRunResult(true, "workspace ready", null, null));
        }

        public async IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(AgentRunRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class StreamingRuntime : IAgentRuntime
    {
        private readonly AgentStreamEvent[] events;
        private readonly string? newSessionId;

        public StreamingRuntime(params AgentStreamEvent[] events)
        {
            this.events = events;
            // Extract session ID from first event that provides one.
            this.newSessionId = events.FirstOrDefault(static e => !string.IsNullOrEmpty(e.NewSessionId))?.NewSessionId;
        }

        public Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            // Fallback — not expected to be called when streaming events are yielded.
            var text = string.Concat(events.Where(static e => !string.Equals(e.EventType, "error", StringComparison.Ordinal)).Select(static e => e.Text));
            return Task.FromResult(new AgentRunResult(true, text, newSessionId, null));
        }

        public async IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(AgentRunRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var evt in events)
            {
                yield return evt;
                await Task.Yield();
            }
        }
    }

    private sealed class DelayedStreamingRuntime : IAgentRuntime
    {
        private readonly (AgentStreamEvent Event, TimeSpan DelayAfter)[] steps;

        public DelayedStreamingRuntime(params (AgentStreamEvent Event, TimeSpan DelayAfter)[] steps)
        {
            this.steps = steps;
        }

        public Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            var text = string.Concat(steps.Where(static step => string.Equals(step.Event.EventType, AgentStreamEventTypes.Text, StringComparison.Ordinal)).Select(static step => step.Event.Text));
            return Task.FromResult(new AgentRunResult(true, text, null, null));
        }

        public async IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(AgentRunRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var (streamEvent, delayAfter) in steps)
            {
                yield return streamEvent;
                if (delayAfter > TimeSpan.Zero)
                {
                    await Task.Delay(delayAfter, cancellationToken);
                }
            }
        }
    }

    /// <summary>Runtime that throws if called — used to verify directives short-circuit before reaching the runtime.</summary>
    private sealed class ThrowingRuntime : IAgentRuntime
    {
        public Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("ThrowingRuntime: RunTurnAsync must not be called in this test.");
        }

        public async IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(AgentRunRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break; // Empty stream → falls back to RunTurnAsync above, which throws.
        }
    }

    private sealed class ArtifactProducingRuntime : IAgentRuntime
    {
        private readonly string root;
        private readonly string groupFolder;
        private readonly string fileName;
        private readonly string contents;
        private readonly AgentRunResult result;

        public ArtifactProducingRuntime(string root, string groupFolder, string fileName, string contents, AgentRunResult result)
        {
            this.root = root;
            this.groupFolder = groupFolder;
            this.fileName = fileName;
            this.contents = contents;
            this.result = result;
        }

        public Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            var filesDir = Path.Combine(root, "data", "sessions", groupFolder, "copilot-config", "session-state", Guid.NewGuid().ToString("N"), "files");
            Directory.CreateDirectory(filesDir);
            File.WriteAllText(Path.Combine(filesDir, fileName), contents);
            return Task.FromResult(result);
        }

        public async IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(AgentRunRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class CapturingChannel : IIdempotentOutboundChannel
    {
        private readonly Func<string, bool> ownsJid;

        public CapturingChannel(Func<string, bool>? ownsJid = null)
        {
            this.ownsJid = ownsJid ?? (static jid => jid.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase));
        }

        public string Name => "whatsapp";

        public bool IsConnected => true;

        public List<(string Jid, string Text)> Sent { get; } = new();
        public List<(string Jid, bool IsTyping)> TypingCalls { get; } = new();
        public HashSet<string> DeliveredDedupeKeys { get; } = new(StringComparer.Ordinal);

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
            return ownsJid(jid);
        }

        public Task SendMessageAsync(string jid, string text, CancellationToken cancellationToken = default)
        {
            Sent.Add((jid, text));
            return Task.CompletedTask;
        }

        public Task SendMessageAsync(string jid, string text, string? dedupeKey, CancellationToken cancellationToken = default)
        {
            if (!string.IsNullOrWhiteSpace(dedupeKey) && !DeliveredDedupeKeys.Add(dedupeKey))
            {
                return Task.CompletedTask;
            }

            Sent.Add((jid, text));
            return Task.CompletedTask;
        }

        public Task SetTypingAsync(string jid, bool isTyping, CancellationToken cancellationToken = default)
        {
            TypingCalls.Add((jid, isTyping));
            return Task.CompletedTask;
        }
    }

    private sealed class ProgressCapturingChannel : IIdempotentOutboundChannel, IProgressAwareChannel
    {
        public string Name => "whatsapp";

        public bool IsConnected => true;

        public List<(string Jid, string Text)> Sent { get; } = new();
        public List<(string Jid, string? Text, bool IsCompleted)> Progress { get; } = new();
        public List<(string Jid, bool IsTyping)> TypingCalls { get; } = new();
        public HashSet<string> DeliveredDedupeKeys { get; } = new(StringComparer.Ordinal);

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public bool OwnsJid(string jid) => jid.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase);

        public Task SendMessageAsync(string jid, string text, CancellationToken cancellationToken = default)
        {
            Sent.Add((jid, text));
            return Task.CompletedTask;
        }

        public Task SendMessageAsync(string jid, string text, string? dedupeKey, CancellationToken cancellationToken = default)
        {
            if (!string.IsNullOrWhiteSpace(dedupeKey) && !DeliveredDedupeKeys.Add(dedupeKey))
            {
                return Task.CompletedTask;
            }

            Sent.Add((jid, text));
            return Task.CompletedTask;
        }

        public Task SetTypingAsync(string jid, bool isTyping, CancellationToken cancellationToken = default)
        {
            TypingCalls.Add((jid, isTyping));
            return Task.CompletedTask;
        }

        public Task SendProgressAsync(string jid, string progressKey, string? text, bool isCompleted, CancellationToken cancellationToken = default)
        {
            Progress.Add((jid, text, isCompleted));
            return Task.CompletedTask;
        }
    }

    private sealed class LiveCapturingChannel : IIdempotentOutboundChannel, ILiveActivityAwareChannel
    {
        public string Name => "discord";

        public bool IsConnected => true;

        public List<(string Jid, string Text)> Sent { get; } = new();
        public List<ChannelLiveActivity> Live { get; } = new();
        public List<(string Jid, bool IsTyping)> TypingCalls { get; } = new();

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public bool OwnsJid(string jid) => jid.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase);

        public Task SendMessageAsync(string jid, string text, CancellationToken cancellationToken = default)
        {
            Sent.Add((jid, text));
            return Task.CompletedTask;
        }

        public Task SendMessageAsync(string jid, string text, string? dedupeKey, CancellationToken cancellationToken = default)
        {
            Sent.Add((jid, text));
            return Task.CompletedTask;
        }

        public Task SetTypingAsync(string jid, bool isTyping, CancellationToken cancellationToken = default)
        {
            TypingCalls.Add((jid, isTyping));
            return Task.CompletedTask;
        }

        public Task PublishLiveAsync(string jid, ChannelLiveActivity live, CancellationToken cancellationToken = default)
        {
            Live.Add(live);
            return Task.CompletedTask;
        }
    }

    private sealed class AssetCapturingChannel : IIdempotentOutboundChannel, IAssetAwareChannel
    {
        public string Name => "discord";

        public bool IsConnected => true;

        public List<(string Jid, string Text)> Sent { get; } = new();
        public List<(string Jid, ChannelOutboundAsset Asset, string? Caption)> PublishedAssets { get; } = new();

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public bool OwnsJid(string jid) => jid.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase);

        public Task SendMessageAsync(string jid, string text, CancellationToken cancellationToken = default)
        {
            Sent.Add((jid, text));
            return Task.CompletedTask;
        }

        public Task SendMessageAsync(string jid, string text, string? dedupeKey, CancellationToken cancellationToken = default)
        {
            Sent.Add((jid, text));
            return Task.CompletedTask;
        }

        public Task SetTypingAsync(string jid, bool isTyping, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task PublishAssetAsync(string jid, ChannelOutboundAsset asset, string? caption, ChannelFallbackPolicy fallback, CancellationToken cancellationToken = default)
        {
            PublishedAssets.Add((jid, asset, caption));
            return Task.CompletedTask;
        }
    }
}
