using netbot.Core.Channels;
using netbot.Core.Storage;
using netbot.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

namespace netbot.Infrastructure.Tests;

public sealed class SqliteNetbotStoreTests
{
    [Fact]
    public async Task InitializeAsync_CreatesDatabaseAndSupportsRouterStateRoundTrip()
    {
        var root = NewRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            await store.SetRouterStateAsync("last_timestamp", "2026-02-16T00:00:00.0000000Z");
            var value = await store.GetRouterStateAsync("last_timestamp");

            Assert.Equal("2026-02-16T00:00:00.0000000Z", value);
            Assert.True(File.Exists(Path.Combine(root, "store", "messages.db")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task InitializeAsync_RecordsAppliedMigrations_AndIsIdempotent()
    {
        var root = NewRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.InitializeAsync();

            var databasePath = Path.Combine(root, "store", "messages.db");
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString());
            await connection.OpenAsync();

            var countCommand = connection.CreateCommand();
            countCommand.CommandText = "SELECT COUNT(1) FROM schema_migrations;";
            var count = (long)(await countCommand.ExecuteScalarAsync() ?? 0L);
            Assert.True(count >= 1);

            var distinctCommand = connection.CreateCommand();
            distinctCommand.CommandText = "SELECT COUNT(DISTINCT version) FROM schema_migrations;";
            var distinct = (long)(await distinctCommand.ExecuteScalarAsync() ?? 0L);

            Assert.Equal(distinct, count);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task GetNewMessagesAsync_FiltersBotMessagesAndReturnsNewestCursor()
    {
        var root = NewRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            var baseTime = DateTimeOffset.UtcNow;
            await store.StoreMessageAsync(new NewMessage(
                Id: "m1",
                ChatJid: "group-1@g.us",
                Sender: "alice@s.whatsapp.net",
                SenderName: "Alice",
                Content: "hello",
                Timestamp: baseTime,
                IsFromMe: false,
                IsBotMessage: false));

            await store.StoreMessageAsync(new NewMessage(
                Id: "m2",
                ChatJid: "group-1@g.us",
                Sender: "bot@s.whatsapp.net",
                SenderName: "Bot",
                Content: "Andy: bot response",
                Timestamp: baseTime.AddSeconds(1),
                IsFromMe: true,
                IsBotMessage: true));

            var (messages, newest) = await store.GetNewMessagesAsync(
                jids: ["group-1@g.us"],
                lastTimestamp: baseTime.AddSeconds(-1));

            Assert.Single(messages);
            Assert.Equal("m1", messages[0].Id);
            Assert.Equal(baseTime, newest);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task TaskLifecycle_CreatesFindsDueAndUpdatesAfterRun()
    {
        var root = NewRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            var task = new ScheduledTask(
                Id: "task-1",
                GroupFolder: "main",
                ChatJid: "main@s.whatsapp.net",
                Prompt: "summarize",
                ScheduleType: "interval",
                ScheduleValue: "60000",
                ContextMode: "group",
                NextRun: DateTimeOffset.UtcNow.AddMinutes(-1),
                LastRun: null,
                LastResult: null,
                Status: "active",
                CreatedAt: DateTimeOffset.UtcNow.AddMinutes(-2));

            await store.CreateTaskAsync(task);

            var due = await store.GetDueTasksAsync(DateTimeOffset.UtcNow);
            Assert.Single(due);
            Assert.Equal("task-1", due[0].Id);

            await store.LogTaskRunAsync(new TaskRunLogEntry(
                TaskId: "task-1",
                RunAt: DateTimeOffset.UtcNow,
                DurationMs: 150,
                Status: "success",
                Result: "ok",
                Error: null));

            var nextRun = DateTimeOffset.UtcNow.AddMinutes(1);
            await store.UpdateTaskAfterRunAsync("task-1", nextRun, "ok");

            var updated = await store.GetTaskByIdAsync("task-1");
            Assert.NotNull(updated);
            Assert.Equal("ok", updated!.LastResult);
            Assert.NotNull(updated.LastRun);
            Assert.Equal(nextRun.ToUniversalTime().ToString("O"), updated.NextRun!.Value.ToUniversalTime().ToString("O"));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ClaimDueTasksAsync_HidesClaimedTasksUntilLeaseExpires()
    {
        var root = NewRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            var dueAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await store.CreateTaskAsync(new ScheduledTask(
                Id: "task-claim",
                GroupFolder: "main",
                ChatJid: "main@s.whatsapp.net",
                Prompt: "summarize",
                ScheduleType: "interval",
                ScheduleValue: "60000",
                ContextMode: "group",
                NextRun: dueAt,
                LastRun: null,
                LastResult: null,
                Status: "active",
                CreatedAt: dueAt.AddMinutes(-1)));

            var claimTime = DateTimeOffset.UtcNow;
            var claimed = await store.ClaimDueTasksAsync(claimTime, "runner-1", TimeSpan.FromMinutes(2));
            var claimedAgain = await store.ClaimDueTasksAsync(claimTime, "runner-2", TimeSpan.FromMinutes(2));
            var visibleDue = await store.GetDueTasksAsync(claimTime);
            var nextWake = await store.GetNextTaskWakeAsync();

            Assert.Single(claimed);
            Assert.Empty(claimedAgain);
            Assert.Empty(visibleDue);
            Assert.NotNull(nextWake);
            Assert.True(nextWake >= claimTime.AddMinutes(2).AddSeconds(-2));
            Assert.True(nextWake <= claimTime.AddMinutes(2).AddSeconds(2));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ClaimDueTasksAsync_ExpiredLeaseMakesTaskClaimableAgain()
    {
        var root = NewRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            var dueAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await store.CreateTaskAsync(new ScheduledTask(
                Id: "task-expired-claim",
                GroupFolder: "main",
                ChatJid: "main@s.whatsapp.net",
                Prompt: "summarize",
                ScheduleType: "interval",
                ScheduleValue: "60000",
                ContextMode: "group",
                NextRun: dueAt,
                LastRun: null,
                LastResult: null,
                Status: "active",
                CreatedAt: dueAt.AddMinutes(-1)));

            var claimTime = DateTimeOffset.UtcNow;
            await store.ClaimDueTasksAsync(claimTime, "runner-1", TimeSpan.FromSeconds(30));

            var reclaimed = await store.ClaimDueTasksAsync(claimTime.AddSeconds(31), "runner-2", TimeSpan.FromMinutes(1));

            Assert.Single(reclaimed);
            Assert.Equal("task-expired-claim", reclaimed[0].Id);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ControlPlaneIdentity_PersistsAdminsAndAgentHeartbeatMetadata()
    {
        var root = NewRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            await store.SetControlAdminAsync(new ControlAdminRecord(
                AdminId: "admin-main",
                DisplayName: "Main Admin",
                BootstrapTokenHash: "hash-1",
                CreatedAt: DateTimeOffset.UtcNow,
                LastLoginAt: null));
            await store.UpdateControlAdminLastLoginAsync("admin-main", DateTimeOffset.UtcNow);

            await store.SetRegisteredGroupAsync("main@g.us", new RegisteredGroup(
                Name: "Main",
                Folder: "main",
                TriggerPattern: ".*",
                AddedAt: DateTimeOffset.UtcNow,
                RequiresTrigger: false,
                ContainerConfigJson: null,
                AgentSessionId: "named-agent",
                AgentId: "main-agent",
                AgentApiKeyHash: "agent-hash",
                LastHeartbeatAt: DateTimeOffset.UtcNow,
                LastHeartbeatStatus: "online",
                LastHeartbeatDetailsJson: "{\"details\":\"ok\"}"));

            var admins = await store.GetAllControlAdminsAsync();
            var groups = await store.GetAllRegisteredGroupsAsync();

            Assert.Single(admins);
            Assert.Equal("admin-main", admins[0].AdminId);
            Assert.NotNull(admins[0].LastLoginAt);

            Assert.True(groups.TryGetValue("main@g.us", out var group));
            Assert.Equal("main-agent", group!.AgentId);
            Assert.Equal("agent-hash", group.AgentApiKeyHash);
            Assert.Equal("online", group.LastHeartbeatStatus);
            Assert.NotNull(group.LastHeartbeatAt);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ChannelRoutingModels_RoundTripThroughStore()
    {
        var root = NewRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            var now = DateTimeOffset.UtcNow;
            await store.SetChannelEndpointAsync(new ChannelEndpoint(
                EndpointId: "discord-claude",
                ChannelId: "discord-ts",
                DisplayName: "Claude Discord",
                AccountId: "claude",
                Enabled: true,
                SettingsJson: "{\"CLIENT_ID\":\"123\"}",
                SecretBindingsJson: "{\"BOT_TOKEN\":\"secret-1\"}",
                CreatedAt: now,
                UpdatedAt: now));

            await store.SetRouteBindingAsync(new RouteBinding(
                BindingId: "binding-1",
                AgentId: "claude-agent",
                ChannelId: "discord-ts",
                InstanceId: "discord-ts--discord-claude",
                ChatJid: "ops@discord-ts",
                Priority: 10,
                Enabled: true,
                CreatedAt: now,
                UpdatedAt: now));

            await store.SetAgentLinkPolicyAsync(new AgentLinkPolicy(
                SourceAgentId: "planner-agent",
                TargetAgentId: "claude-agent",
                AllowMessages: true,
                AllowExternalDelivery: false,
                AllowedChannelIds: ["discord-ts"],
                CreatedAt: now,
                UpdatedAt: now));

            var endpoints = await store.GetChannelEndpointsAsync();
            var bindings = await store.GetRouteBindingsAsync();
            var policies = await store.GetAgentLinkPoliciesAsync();

            Assert.Single(endpoints);
            Assert.Equal("discord-claude", endpoints[0].EndpointId);
            Assert.Single(bindings);
            Assert.Equal("discord-ts--discord-claude", bindings[0].InstanceId);
            Assert.Single(policies);
            Assert.Equal("planner-agent", policies[0].SourceAgentId);
            Assert.Equal(["discord-ts"], policies[0].AllowedChannelIds);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task StoreMessageAsync_PersistsRouteMetadata()
    {
        var root = NewRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            var timestamp = DateTimeOffset.UtcNow;
            await store.StoreMessageAsync(new NewMessage(
                Id: "route-msg-1",
                ChatJid: "ops@discord-ts",
                Sender: "u1",
                SenderName: "User",
                Content: "hello",
                Timestamp: timestamp,
                IsFromMe: false,
                IsBotMessage: false,
                Route: new MessageRouteMetadata("discord-ts", "discord-ts--discord-claude", "ops@discord-ts", null, EndpointId: "discord-claude")));

            var messages = await store.GetChatMessagesAsync("ops@discord-ts");

            Assert.Single(messages);
            Assert.NotNull(messages[0].Route);
            Assert.Equal("discord-ts", messages[0].Route!.ChannelId);
            Assert.Equal("discord-ts--discord-claude", messages[0].Route.InstanceId);
            Assert.Equal("discord-claude", messages[0].Route.EndpointId);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ApplyTaskExecutionStateAsync_PersistsOperationalFields_AndNextWake()
    {
        var root = NewRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            var createdAt = DateTimeOffset.UtcNow.AddMinutes(-5);
            await store.CreateTaskAsync(new ScheduledTask(
                Id: "task-health",
                GroupFolder: "main",
                ChatJid: "main@s.whatsapp.net",
                Prompt: "summarize",
                ScheduleType: "interval",
                ScheduleValue: "60000",
                ContextMode: "group",
                NextRun: createdAt.AddMinutes(1),
                LastRun: null,
                LastResult: null,
                Status: "active",
                CreatedAt: createdAt));

            var claimTime = DateTimeOffset.UtcNow.AddSeconds(-30);
            var claimed = await store.ClaimDueTasksAsync(claimTime, "runner-1", TimeSpan.FromMinutes(2));
            Assert.Single(claimed);

            var attemptedAt = DateTimeOffset.UtcNow;
            var nextRun = attemptedAt.AddMinutes(2);
            await store.ApplyTaskExecutionStateAsync(
                "task-health",
                new TaskExecutionStateUpdate(
                    LastAttemptedAt: attemptedAt,
                    LastRun: attemptedAt,
                    NextRun: nextRun,
                    Status: "active",
                    LastStatus: "failed",
                    LastResult: null,
                    LastError: "timeout",
                    LastDurationMs: 1200,
                    ConsecutiveFailureCount: 2));

            var updated = await store.GetTaskByIdAsync("task-health");
            Assert.NotNull(updated);
            Assert.Equal("failed", updated!.LastStatus);
            Assert.Equal("timeout", updated.LastError);
            Assert.Equal(1200, updated.LastDurationMs);
            Assert.Equal(2, updated.ConsecutiveFailureCount);
            Assert.Equal(attemptedAt.ToUniversalTime().ToString("O"), updated.LastAttemptedAt!.Value.ToUniversalTime().ToString("O"));

            var nextWake = await store.GetNextTaskWakeAsync();
            Assert.Equal(nextRun.ToUniversalTime().ToString("O"), nextWake!.Value.ToUniversalTime().ToString("O"));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task SystemHeartbeats_RoundTripThroughStore()
    {
        var root = NewRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            var heartbeat = new SystemHeartbeatRecord(
                ComponentId: "scheduler",
                ComponentType: "scheduler",
                DisplayName: "Task scheduler",
                Status: "healthy",
                Detail: "Idle",
                LastSeenAt: DateTimeOffset.UtcNow,
                LastHealthyAt: DateTimeOffset.UtcNow,
                NextExpectedAt: DateTimeOffset.UtcNow.AddSeconds(5),
                MetadataJson: "{\"inFlightTasks\":0}");

            await store.UpsertSystemHeartbeatAsync(heartbeat);

            var fetched = await store.GetSystemHeartbeatAsync("scheduler");
            var all = await store.GetAllSystemHeartbeatsAsync();

            Assert.NotNull(fetched);
            Assert.Equal("healthy", fetched!.Status);
            Assert.Single(all);
            Assert.Equal("scheduler", all[0].ComponentId);
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "netbot-store-tests", Guid.NewGuid().ToString("N"));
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
}