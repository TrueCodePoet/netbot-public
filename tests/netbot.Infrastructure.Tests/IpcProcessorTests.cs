using System.Text.Json;
using netbot.Core.Ipc;
using netbot.Core.Storage;
using netbot.Infrastructure.Ipc;
using netbot.Infrastructure.Storage;

namespace netbot.Infrastructure.Tests;

public sealed class IpcProcessorTests
{
    [Fact]
    public async Task ProcessMessageAsync_BlocksUnauthorizedCrossGroupMessage()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("target@g.us", new RegisteredGroup("Target", "target-folder", "always", DateTimeOffset.UtcNow, true, null));

            var sent = new List<string>();
            var processor = new IpcProcessor(
                store,
                (jid, text, _) =>
                {
                    sent.Add($"{jid}:{text}");
                    return Task.CompletedTask;
                });

            await processor.ProcessMessageAsync(new IpcMessageRequest("message", "target@g.us", "hello"), "other-folder", isMain: false);

            Assert.Empty(sent);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ProcessTaskAsync_ScheduleTaskAllowsMainForAnyRegisteredTarget()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "always", DateTimeOffset.UtcNow, true, null));

            var processor = new IpcProcessor(store, (_, _, _) => Task.CompletedTask);

            await processor.ProcessTaskAsync(
                new IpcTaskRequest(
                    Type: "schedule_task",
                    Prompt: "run report",
                    ScheduleType: "interval",
                    ScheduleValue: "60000",
                    TargetJid: "alpha@g.us"),
                sourceGroup: "main",
                isMain: true);

            var dueOrFuture = await store.GetDueTasksAsync(DateTimeOffset.UtcNow.AddHours(1));
            Assert.Single(dueOrFuture);
            Assert.Equal("alpha-folder", dueOrFuture[0].GroupFolder);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ProcessTaskAsync_NonMainCannotCancelOtherGroupTask()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            await store.CreateTaskAsync(new ScheduledTask(
                Id: "task-1",
                GroupFolder: "alpha-folder",
                ChatJid: "alpha@g.us",
                Prompt: "hello",
                ScheduleType: "once",
                ScheduleValue: DateTimeOffset.UtcNow.AddHours(1).ToString("O"),
                ContextMode: "isolated",
                NextRun: DateTimeOffset.UtcNow.AddHours(1),
                LastRun: null,
                LastResult: null,
                Status: "active",
                CreatedAt: DateTimeOffset.UtcNow));

            var processor = new IpcProcessor(store, (_, _, _) => Task.CompletedTask);
            await processor.ProcessTaskAsync(new IpcTaskRequest("cancel_task", TaskId: "task-1"), sourceGroup: "other-folder", isMain: false);

            var existing = await store.GetTaskByIdAsync("task-1");
            Assert.NotNull(existing);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ProcessTaskAsync_RegisterGroupRestrictedToMain()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            var processor = new IpcProcessor(store, (_, _, _) => Task.CompletedTask);

            await processor.ProcessTaskAsync(
                new IpcTaskRequest(
                    Type: "register_group",
                    Jid: "new@g.us",
                    Name: "New",
                    Folder: "new-folder",
                    Trigger: "always"),
                sourceGroup: "other-folder",
                isMain: false);

            var groups = await store.GetAllRegisteredGroupsAsync();
            Assert.DoesNotContain("new@g.us", groups.Keys);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task IpcWatcher_QuarantinesMalformedTaskPayload()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            var processor = new IpcProcessor(store, (_, _, _) => Task.CompletedTask);
            var watcher = new IpcWatcher(root, processor);

            var tasksDir = Path.Combine(root, "data", "ipc", "main", "tasks");
            Directory.CreateDirectory(tasksDir);
            await File.WriteAllTextAsync(Path.Combine(tasksDir, "bad.json"), "{ invalid json");

            await watcher.ProcessPendingAsync();

            var quarantined = Path.Combine(root, "data", "ipc", "errors", "main-bad.json");
            Assert.True(File.Exists(quarantined));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task IpcWatcher_ProcessesValidMessageFile()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@g.us", new RegisteredGroup("Alpha", "alpha-folder", "always", DateTimeOffset.UtcNow, true, null));

            var sent = new List<string>();
            var processor = new IpcProcessor(
                store,
                (jid, text, _) =>
                {
                    sent.Add($"{jid}:{text}");
                    return Task.CompletedTask;
                });

            var watcher = new IpcWatcher(root, processor);

            var messagesDir = Path.Combine(root, "data", "ipc", "alpha-folder", "messages");
            Directory.CreateDirectory(messagesDir);
            var payload = JsonSerializer.Serialize(new IpcMessageRequest("message", "alpha@g.us", "ping"));
            await File.WriteAllTextAsync(Path.Combine(messagesDir, "message.json"), payload);

            await watcher.ProcessPendingAsync();

            Assert.Single(sent);
            Assert.Equal("alpha@g.us:ping", sent[0]);
            Assert.False(File.Exists(Path.Combine(messagesDir, "message.json")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task IpcWatcher_ProcessesCamelCaseScheduleTaskFile()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("alpha@discord-ts", new RegisteredGroup("Alpha", "alpha-folder", "always", DateTimeOffset.UtcNow, false, null));

            var processor = new IpcProcessor(store, (_, _, _) => Task.CompletedTask);
            var watcher = new IpcWatcher(root, processor);

            var tasksDir = Path.Combine(root, "data", "ipc", "main", "tasks");
            Directory.CreateDirectory(tasksDir);
            await File.WriteAllTextAsync(
                Path.Combine(tasksDir, "schedule.json"),
                """
                {
                  "type": "schedule_task",
                  "prompt": "run report",
                  "scheduleType": "once",
                  "scheduleValue": "2099-01-01T00:00:00Z",
                  "contextMode": "group",
                  "targetJid": "alpha@discord-ts"
                }
                """);

            await watcher.ProcessPendingAsync();

            var tasks = await store.GetDueTasksAsync(DateTimeOffset.UtcNow.AddYears(100));
            Assert.Single(tasks);
            Assert.Equal("alpha-folder", tasks[0].GroupFolder);
            Assert.Equal("alpha@discord-ts", tasks[0].ChatJid);
            Assert.False(File.Exists(Path.Combine(tasksDir, "schedule.json")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ProcessTaskAsync_SpawnAgent_CreatesEphemeralGroupAndStoresMessage()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            // Parent group must exist so the sub-agent can reference it.
            await store.SetRegisteredGroupAsync("main@g.us", new RegisteredGroup("Main", "main", "always", DateTimeOffset.UtcNow, false, null));

            var enqueued = new List<string>();
            var processor = new IpcProcessor(
                store,
                (_, _, _) => Task.CompletedTask,
                rootPath: root,
                onGroupFolderReady: folder => enqueued.Add(folder));

            await processor.ProcessTaskAsync(
                new IpcTaskRequest(
                    Type: "spawn_agent",
                    SpawnName: "researcher",
                    SpawnPrompt: "Research the topic X",
                    SpawnSessionId: "ses1"),
                sourceGroup: "main",
                isMain: true);

            var groups = await store.GetAllRegisteredGroupsAsync();
            var sub = groups.Values.FirstOrDefault(g => g.IsEphemeral);

            Assert.NotNull(sub);
            Assert.Equal("sub-main-researcher", sub!.Folder);
            Assert.Equal("main", sub.ParentFolder);
            Assert.Equal("ses1", sub.AgentSessionId);
            Assert.True(sub.IsEphemeral);

            // Sub-agent folder should exist on disk.
            Assert.True(Directory.Exists(Path.Combine(root, "groups", "sub-main-researcher")));

            // Queue should have been notified.
            Assert.Contains("sub-main-researcher", enqueued);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ProcessTaskAsync_ReportResult_DeliversToParentAndCleansUp()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            // Set up parent group.
            await store.SetRegisteredGroupAsync("main@g.us", new RegisteredGroup("Main", "main", "always", DateTimeOffset.UtcNow, false, null));

            // Set up ephemeral sub-agent.
            var subJid = "ses1-researcher@sub-agent";
            await store.SetRegisteredGroupAsync(subJid, new RegisteredGroup(
                Name: "researcher",
                Folder: "sub-main-researcher",
                TriggerPattern: ".*",
                AddedAt: DateTimeOffset.UtcNow,
                RequiresTrigger: false,
                ContainerConfigJson: null,
                AllowFrom: null,
                ParentFolder: "main",
                IsEphemeral: true,
                AgentSessionId: "ses1"));

            var enqueued = new List<string>();
            var processor = new IpcProcessor(
                store,
                (_, _, _) => Task.CompletedTask,
                rootPath: root,
                onGroupFolderReady: folder => enqueued.Add(folder));

            await processor.ProcessTaskAsync(
                new IpcTaskRequest(Type: "report_result", ResultText: "Here is the research output"),
                sourceGroup: "sub-main-researcher",
                isMain: false);

            // Parent should be enqueued.
            Assert.Contains("main", enqueued);

            // Ephemeral sub-agent should be deregistered.
            var groups = await store.GetAllRegisteredGroupsAsync();
            Assert.DoesNotContain(subJid, groups.Keys);

            // A synthetic message should exist for the parent.
            var messages = await store.GetNewMessagesAsync(["main@g.us"], null);
            Assert.Single(messages.Messages);
            Assert.Contains("sub-main-researcher", messages.Messages[0].Content);
            Assert.Contains("Here is the research output", messages.Messages[0].Content);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ProcessTaskAsync_SpawnAgent_InheritsClaude_md_FromParent()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            // Create parent group with a CLAUDE.md.
            var parentGroupDir = Path.Combine(root, "groups", "main");
            Directory.CreateDirectory(parentGroupDir);
            await File.WriteAllTextAsync(Path.Combine(parentGroupDir, "CLAUDE.md"), "# Main agent instructions\n");

            await store.SetRegisteredGroupAsync("main@g.us", new RegisteredGroup("Main", "main", "always", DateTimeOffset.UtcNow, false, null));

            var processor = new IpcProcessor(
                store,
                (_, _, _) => Task.CompletedTask,
                rootPath: root);

            await processor.ProcessTaskAsync(
                new IpcTaskRequest(Type: "spawn_agent", SpawnName: "writer", SpawnPrompt: "Write a doc"),
                sourceGroup: "main",
                isMain: true);

            var subClaude = Path.Combine(root, "groups", "sub-main-writer", "CLAUDE.md");
            Assert.True(File.Exists(subClaude));
            Assert.Contains("Main agent instructions", await File.ReadAllTextAsync(subClaude));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ProcessTaskAsync_SendToAgent_InjectsMessageToTargetGroup()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            // Register target sub-agent group.
            await store.SetRegisteredGroupAsync(
                "abc-worker@sub-agent",
                new RegisteredGroup("Worker", "sub-main-worker", ".*", DateTimeOffset.UtcNow, false, null));

            var wokeFolder = new List<string>();
            var processor = new IpcProcessor(
                store,
                (_, _, _) => Task.CompletedTask,
                rootPath: root,
                onGroupFolderReady: wokeFolder.Add);

            await processor.ProcessTaskAsync(
                new IpcTaskRequest(Type: "send_to_agent", SpawnName: "sub-main-worker", SpawnPrompt: "continue the analysis"),
                sourceGroup: "main",
                isMain: true);

            // Verify an inbound message was stored for the target JID.
            var (messages, _) = await store.GetNewMessagesAsync(["abc-worker@sub-agent"], null);
            Assert.Single(messages);
            Assert.Equal("continue the analysis", messages[0].Content);
            Assert.Equal("abc-worker@sub-agent", messages[0].ChatJid);

            // Verify the target group queue was woken.
            Assert.Single(wokeFolder);
            Assert.Equal("sub-main-worker", wokeFolder[0]);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ProcessTaskAsync_SendToAgent_NoOpsWhenTargetFolderNotFound()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            var wokeFolder = new List<string>();
            var processor = new IpcProcessor(
                store,
                (_, _, _) => Task.CompletedTask,
                rootPath: root,
                onGroupFolderReady: wokeFolder.Add);

            await processor.ProcessTaskAsync(
                new IpcTaskRequest(Type: "send_to_agent", SpawnName: "nonexistent-folder", SpawnPrompt: "hello"),
                sourceGroup: "main",
                isMain: true);

            // No messages stored, no queue woken.
            var allGroups = await store.GetAllRegisteredGroupsAsync();
            Assert.Empty(allGroups);
            Assert.Empty(wokeFolder);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ProcessTaskAsync_SendToAgent_UsesTargetAgentIdWhenProvided()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            await store.SetRegisteredGroupAsync("main@g.us", new RegisteredGroup("Main", "main", ".*", DateTimeOffset.UtcNow, false, null, AgentId: "main-agent"));
            await store.SetRegisteredGroupAsync(
                "worker@sub-agent",
                new RegisteredGroup("Worker", "sub-main-worker", ".*", DateTimeOffset.UtcNow, false, null, AgentId: "worker-agent"));

            var wokeFolder = new List<string>();
            var processor = new IpcProcessor(
                store,
                (_, _, _) => Task.CompletedTask,
                rootPath: root,
                onGroupFolderReady: wokeFolder.Add);

            await processor.ProcessTaskAsync(
                new IpcTaskRequest(Type: "send_to_agent", TargetAgentId: "worker-agent", SpawnPrompt: "continue"),
                sourceGroup: "main",
                isMain: true);

            var (messages, _) = await store.GetNewMessagesAsync(["worker@sub-agent"], null);
            Assert.Single(messages);
            Assert.Equal("continue", messages[0].Content);
            Assert.Contains("sub-main-worker", wokeFolder);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ProcessTaskAsync_SendToAgent_RespectsAgentLinkPolicy()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            await store.SetRegisteredGroupAsync("main@g.us", new RegisteredGroup("Main", "main", ".*", DateTimeOffset.UtcNow, false, null, AgentId: "main-agent"));
            await store.SetRegisteredGroupAsync(
                "worker@sub-agent",
                new RegisteredGroup("Worker", "sub-main-worker", ".*", DateTimeOffset.UtcNow, false, null, AgentId: "worker-agent"));
            await store.SetAgentLinkPolicyAsync(new AgentLinkPolicy(
                SourceAgentId: "main-agent",
                TargetAgentId: "worker-agent",
                AllowMessages: false,
                AllowExternalDelivery: false,
                AllowedChannelIds: null,
                CreatedAt: DateTimeOffset.UtcNow,
                UpdatedAt: DateTimeOffset.UtcNow));

            var processor = new IpcProcessor(store, (_, _, _) => Task.CompletedTask, rootPath: root);

            await processor.ProcessTaskAsync(
                new IpcTaskRequest(Type: "send_to_agent", TargetAgentId: "worker-agent", SpawnPrompt: "blocked"),
                sourceGroup: "main",
                isMain: true);

            var (messages, _) = await store.GetNewMessagesAsync(["worker@sub-agent"], null);
            Assert.Empty(messages);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ProcessTaskAsync_SendToAgent_NoOpsOnMissingFields()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            var processor = new IpcProcessor(store, (_, _, _) => Task.CompletedTask);

            // Missing spawnName
            await processor.ProcessTaskAsync(
                new IpcTaskRequest(Type: "send_to_agent", SpawnPrompt: "hello"),
                sourceGroup: "main",
                isMain: true);

            // Missing spawnPrompt
            await processor.ProcessTaskAsync(
                new IpcTaskRequest(Type: "send_to_agent", SpawnName: "some-folder"),
                sourceGroup: "main",
                isMain: true);

            // Should not throw; nothing stored.
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ProcessTaskAsync_NotifyParent_DeliversMessageToParentWithoutCleanup()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            // Register parent group.
            await store.SetRegisteredGroupAsync("main@g.us", new RegisteredGroup("Main", "main", "always", DateTimeOffset.UtcNow, false, null));

            // Register non-ephemeral sub-agent with a parent pointer.
            var subJid = "notifier-agent@netbot-agent";
            await store.SetRegisteredGroupAsync(subJid, new RegisteredGroup(
                Name: "Notifier",
                Folder: "notifier-agent",
                TriggerPattern: ".*",
                AddedAt: DateTimeOffset.UtcNow,
                RequiresTrigger: false,
                ContainerConfigJson: null,
                AllowFrom: null,
                ParentFolder: "main",
                IsEphemeral: false,
                AgentSessionId: "named-agent"));

            var enqueued = new List<string>();
            var processor = new IpcProcessor(
                store,
                (_, _, _) => Task.CompletedTask,
                rootPath: root,
                onGroupFolderReady: folder => enqueued.Add(folder));

            await processor.ProcessTaskAsync(
                new IpcTaskRequest(Type: "notify_parent", ResultText: "Work completed"),
                sourceGroup: "notifier-agent",
                isMain: false);

            // Parent queue should be woken.
            Assert.Contains("main", enqueued);

            // Agent registration should NOT be deleted (persistent notify).
            var groups = await store.GetAllRegisteredGroupsAsync();
            Assert.Contains(subJid, groups.Keys);

            // A synthetic message should be stored for the parent.
            var messages = await store.GetNewMessagesAsync(["main@g.us"], null);
            Assert.Single(messages.Messages);
            Assert.Contains("notifier-agent", messages.Messages[0].Content);
            Assert.Contains("Work completed", messages.Messages[0].Content);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ProcessTaskAsync_NotifyParent_NoOpsWhenSourceHasNoParent()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteNetbotStore(root);
            await store.InitializeAsync();

            // Register a group with no parent.
            await store.SetRegisteredGroupAsync("standalone@g.us", new RegisteredGroup("Standalone", "standalone", "always", DateTimeOffset.UtcNow, false, null));

            var enqueued = new List<string>();
            var processor = new IpcProcessor(
                store,
                (_, _, _) => Task.CompletedTask,
                rootPath: root,
                onGroupFolderReady: folder => enqueued.Add(folder));

            await processor.ProcessTaskAsync(
                new IpcTaskRequest(Type: "notify_parent", ResultText: "no-op expected"),
                sourceGroup: "standalone",
                isMain: false);

            // Nothing should be enqueued or stored.
            Assert.Empty(enqueued);
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "netbot-ipc-tests", Guid.NewGuid().ToString("N"));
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
